using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Quality;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// Handles <c>ASSERT JOB</c>: evaluates run-level metric predicates against the values the
/// in-stream collector gathered during this run (never a post-run re-scan), routes failures through
/// the declared <c>ON FAILURE</c> actions, and throws only when <c>ON FAILURE THROW</c> is one of
/// them — severity is an action, so there is exactly one place that decides whether the run fails.
/// </summary>
public class AssertJobStatementHandler(
    ILogger logger,
    IConfiguration? config = null,
    IJobCatalogStore? catalog = null) : IStatementHandler
{
    private const int DefaultHistoryRuns = 5;
    private const int DefaultMinHistoryRuns = 3;
    private const int DefaultMinSigmaHistoryRuns = 10;

    /// <summary>
    /// Per-sigma relative tolerance used when the historical series has zero standard deviation.
    /// 1% per sigma, so <c>WITHIN 3 SIGMA</c> tolerates a 3% move off a perfectly flat baseline.
    /// </summary>
    private const decimal ZeroSigmaFallbackTolerance = 0.01m;
    private const int DefaultAlertRealertHours = 24;

    public Type SupportedStatementType => typeof(AssertJobStatement);

    /// <summary>Rendered alert notification payload shared across local and remote ASSERT JOB delivery.</summary>
    public sealed record AssertAlertMessage(
        string NotificationName,
        string AlertKind,
        string Title,
        string Text,
        string FailedPredicates,
        string FailingColumns,
        string Owners,
        decimal RowsValidated,
        decimal RowsQuarantined,
        decimal RowsWarned);

    public async Task Execute(Statement statement, IExecutionContext context) =>
        await ExecuteWithMetricsProviderAsync(
            (AssertJobStatement)statement,
            context,
            context.JobMetrics,
            (ctx, st, msg) => SendLocalAlertAsync(ctx, st, msg));

    /// <summary>
    /// Evaluates <paramref name="stmt"/> using the supplied metrics provider and alert sender,
    /// allowing remote orchestrator connectors to share the local evaluation and alert-suppression logic.
    /// </summary>
    public async Task ExecuteWithMetricsProviderAsync(
        AssertJobStatement stmt,
        IExecutionContext context,
        IJobMetricsProvider? metricsProvider,
        Func<IExecutionContext, AssertJobStatement, AssertAlertMessage, Task<bool>> sendAlertAsync)
    {
        var report = context.DataQuality;

        int historyRuns = ReadOption("Engine:DataQuality:HistoryRuns", DefaultHistoryRuns);
        int minHistoryRuns = ReadOption("Engine:DataQuality:MinHistoryRuns", DefaultMinHistoryRuns);
        int minSigmaHistoryRuns = ReadOption("Engine:DataQuality:MinSigmaHistoryRuns", DefaultMinSigmaHistoryRuns);
        int alertRealertHours = ReadOption("Engine:DataQuality:AlertRealertHours", DefaultAlertRealertHours);

        IReadOnlyList<Core.Data.JobRunMetrics>? history = null;
        bool historyLoaded = false;

        var failures = new List<string>();
        foreach (var predicate in stmt.Predicates)
        {
            if (predicate.Metric is JobMetricKind.RowsWritten or JobMetricKind.RowsQuarantined)
            {
                await EvaluateWriteMetricPredicateAsync(
                    stmt, predicate, context, metricsProvider, historyRuns, minHistoryRuns, minSigmaHistoryRuns, failures);
                continue;
            }

            var current = ResolveCurrentValue(predicate, context, report, stmt.JobName);
            if (current is null)
            {
                // The metric could not be observed this run (e.g. no rows carried the column).
                // Skip rather than assert on a value we do not have.
                Warn(context, $"ASSERT JOB {stmt.JobName}: skipping {predicate.Describe()} — " +
                    "the metric was not observed during this run.");
                continue;
            }

            if (!predicate.IsHistorical)
            {
                var bound = predicate.IntervalBound != null
                    ? (decimal)predicate.IntervalBound.ToTimeSpan().TotalSeconds
                    : predicate.Bound!.Value;
                if (!Compare(current.Value, predicate.Op!.Value, bound))
                    failures.Add($"{predicate.Describe()} (actual {Format(current.Value)})");
                continue;
            }

            if (predicate.Metric == JobMetricKind.NullPercent)
            {
                var columnHistoryLimit = predicate.UsesSigma
                    ? Math.Max(historyRuns, minSigmaHistoryRuns)
                    : historyRuns;
                var columnHistory = await LoadColumnHistoryAsync(metricsProvider, context, stmt.JobName, predicate, columnHistoryLimit);
                if (columnHistory is null)
                {
                    throw new ExecutionException(
                        $"ASSERT JOB {stmt.JobName}: '{predicate.Describe()}' requires orchestrator column run history, " +
                        "which is not available in this execution context.",
                        null, stmt.Line, stmt.Column);
                }

                var ratios = columnHistory
                    .Where(h => h.TotalRows > 0)
                    .Select(h => (decimal)h.NullRows / h.TotalRows)
                    .ToList();
                EvaluateHistoricalSeries(stmt, predicate, current.Value, ratios, minHistoryRuns, minSigmaHistoryRuns, failures, context);
                continue;
            }

            if (!historyLoaded)
            {
                var historyLimit = stmt.Predicates.Any(p => p.IsHistorical && p.UsesSigma)
                    ? Math.Max(historyRuns, minSigmaHistoryRuns)
                    : historyRuns;
                history = await LoadHistoryAsync(metricsProvider, context, stmt.JobName, historyLimit);
                historyLoaded = true;
            }

            if (history is null)
            {
                throw new ExecutionException(
                    $"ASSERT JOB {stmt.JobName}: '{predicate.Describe()}' requires orchestrator run history, " +
                    "which is not available in this execution context. Run the script as a scheduled job, " +
                    "or use a direct comparison instead of OF HISTORICAL.",
                    null, stmt.Line, stmt.Column);
            }

            EvaluateHistoricalSeries(
                stmt,
                predicate,
                current.Value,
                HistoricalSeries(predicate, history),
                minHistoryRuns,
                minSigmaHistoryRuns,
                failures,
                context);
        }

        if (failures.Count == 0)
        {
            if (stmt.FailureNotification != null)
                await HandleAlertTransitionAsync(context, stmt, metricsProvider, sendAlertAsync, failed: false, failures, alertRealertHours);

            logger.Debug("ASSERT JOB {JobName}: all {Count} predicate(s) passed.", stmt.JobName, stmt.Predicates.Count);
            return;
        }

        var summary = $"ASSERT JOB {stmt.JobName} failed {failures.Count} of {stmt.Predicates.Count} predicate(s): "
            + string.Join("; ", failures);
        logger.Warning("{AssertJobFailure}", summary);

        // Notify before throwing, whatever order the author wrote the blocks in: an alert that
        // only fires when the run survives is not an alert. Delivery failure keeps its own policy
        // (log and continue) and never decides the run's outcome — only THROW does.
        if (stmt.FailureNotification != null)
            await HandleAlertTransitionAsync(context, stmt, metricsProvider, sendAlertAsync, failed: true, failures, alertRealertHours, summary);

        if (stmt.ThrowOnFailure)
            throw new ExecutionException(summary, null, stmt.Line, stmt.Column);
    }

    private async Task EvaluateWriteMetricPredicateAsync(
        AssertJobStatement stmt,
        JobMetricPredicate predicate,
        IExecutionContext context,
        IJobMetricsProvider? metricsProvider,
        int historyRuns,
        int minHistoryRuns,
        int minSigmaHistoryRuns,
        List<string> failures)
    {
        var metricKind = predicate.Metric == JobMetricKind.RowsQuarantined
            ? WriteMetricKind.Quarantined
            : WriteMetricKind.Written;
        var targetRef = predicate.TargetReference ?? new TableReference(predicate.TargetName!);
        var targetId = TargetIdentityResolver.Resolve(targetRef, context, out var isUnqualified);
        var eval = context.TargetWriteOutcomes.Evaluate(targetId, metricKind, context.IsWhatIf, isUnqualified, stmt.JobName);
        var dryVerb = metricKind == WriteMetricKind.Quarantined ? "quarantine" : "write";

        switch (eval.Status)
        {
            case TargetEvaluationStatus.UnevaluatedUnobserved:
                failures.Add($"{predicate.Describe()} could not be evaluated [unevaluated:unobserved]: {eval.DiagnosticDetail}");
                return;
            case TargetEvaluationStatus.UnevaluatedPending:
                failures.Add($"{predicate.Describe()} could not be evaluated [unevaluated:pending]: {eval.DiagnosticDetail}");
                return;
            case TargetEvaluationStatus.UnevaluatedUnknown:
                failures.Add($"{predicate.Describe()} could not be evaluated [unevaluated:unknown]: {eval.DiagnosticDetail}");
                return;
            case TargetEvaluationStatus.DryRunUnsupported:
                failures.Add($"DRY RUN: {predicate.Describe()} could not be evaluated [unevaluated:dry_run_unsupported]: {eval.DiagnosticDetail}");
                return;
            case TargetEvaluationStatus.DryRunSettled:
                if (!predicate.IsHistorical)
                {
                    if (Compare(eval.Value, predicate.Op!.Value, predicate.Bound!.Value))
                    {
                        context.Log(
                            $"DRY RUN PASS: {predicate.Describe()} (would {dryVerb} {Format(eval.Value)})",
                            ConsoleColor.Yellow);
                    }
                    else
                    {
                        failures.Add($"DRY RUN: {predicate.Describe()} (would {dryVerb} {Format(eval.Value)})");
                    }
                    return;
                }
                break;
        }

        if (!predicate.IsHistorical)
        {
            if (!Compare(eval.Value, predicate.Op!.Value, predicate.Bound!.Value))
            {
                var detail = BuildOutcomeDetailSuffix(metricKind, eval);
                failures.Add($"{predicate.Describe()} (actual {Format(eval.Value)}{detail})");
            }
            return;
        }

        var writeHistoryLimit = predicate.UsesSigma
            ? Math.Max(historyRuns, minSigmaHistoryRuns)
            : historyRuns;
        if (metricsProvider is null)
        {
            throw new ExecutionException(
                $"ASSERT JOB {stmt.JobName}: '{predicate.Describe()}' requires orchestrator target write history, " +
                "which is not available in this execution context.",
                null, stmt.Line, stmt.Column);
        }

        var writeHistory = await metricsProvider.GetRecentTargetWriteMetricsAsync(
            CatalogStatementSupport.ActingTenant(context), stmt.JobName, targetId.HistoryKey, writeHistoryLimit, context.CancellationToken);
        var series = writeHistory
            .Where(h => !h.IsReplayRun)
            .Select(h => metricKind == WriteMetricKind.Quarantined ? h.RowsQuarantined : h.RowsWritten)
            .Where(v => v.HasValue)
            .Select(v => (decimal)v!.Value)
            .ToList();

        var beforeCount = failures.Count;
        EvaluateHistoricalSeries(stmt, predicate, eval.Value, series, minHistoryRuns, minSigmaHistoryRuns, failures, context);
        if (eval.Status == TargetEvaluationStatus.DryRunSettled)
        {
            if (failures.Count > beforeCount)
                failures[failures.Count - 1] = "DRY RUN: " + failures[failures.Count - 1];
            else
                context.Log(
                    $"DRY RUN PASS: {predicate.Describe()} (would {dryVerb} {Format(eval.Value)})",
                    ConsoleColor.Yellow);
        }
    }

    private static string BuildOutcomeDetailSuffix(WriteMetricKind metricKind, TargetMetricEvaluation eval)
    {
        if (metricKind == WriteMetricKind.Quarantined)
        {
            if (eval.RejectedRows > 0 && eval.RolledBackRows > 0)
                return $"; {eval.RejectedRows:N0} rejected, {eval.RolledBackRows:N0} quarantine rows rolled back";
            if (eval.RolledBackRows > 0)
                return $"; {eval.RolledBackRows:N0} quarantine rows rolled back";
            if (eval.RejectedRows > 0 && eval.RejectedRows != eval.Value)
                return $"; {eval.RejectedRows:N0} rejected";
            return string.Empty;
        }

        return eval.RolledBackRows > 0 ? $"; {eval.RolledBackRows:N0} rolled back" : string.Empty;
    }

    /// <summary>
    /// Resolves a predicate's current-run value. ROW_COUNT matches the engine telemetry persisted
    /// to job history; percentages come from the in-stream data-quality collector.
    /// </summary>
    private static decimal? ResolveCurrentValue(
        JobMetricPredicate predicate, IExecutionContext context, DataQualityReport report, string jobName)
    {
        switch (predicate.Metric)
        {
            case JobMetricKind.RowCount:
                return context.Telemetry.RowsProcessed;

            case JobMetricKind.QuarantinePercent:
                return report.RowsValidated == 0 ? null : (decimal)report.RowsQuarantined / report.RowsValidated;

            case JobMetricKind.WarnPercent:
                return report.RowsValidated == 0 ? null : (decimal)report.RowsWarned / report.RowsValidated;

            case JobMetricKind.NullPercent:
                // Unqualified NULL_PERCENT resolves across this run's sink writes; an ambiguous
                // name is a clean error rather than a silently-wrong metric.
                if (report.IsNullTrackedColumnAmbiguous(predicate.TargetName, predicate.ColumnName!))
                {
                    throw new ExecutionException(
                        $"ASSERT JOB {jobName}: NULL_PERCENT({predicate.ColumnName}) is ambiguous — more than one " +
                        "sink statement in this run writes a column with that name. Use qualified " +
                        "NULL_PERCENT(target.column), rename one of the columns, or split the assertion into separate jobs.");
                }
                return report.GetNullPercent(predicate.TargetName, predicate.ColumnName!);

            case JobMetricKind.Freshness:
                var maxTimestamp = report.GetMaxTimestamp(predicate.TargetName, predicate.ColumnName!);
                return maxTimestamp == null
                    ? null
                    : (decimal)Math.Max(0, (DateTimeOffset.UtcNow - maxTimestamp.Value).TotalSeconds);

            default:
                return null;
        }
    }

    private static List<decimal> HistoricalSeries(JobMetricPredicate predicate, IReadOnlyList<Core.Data.JobRunMetrics> history) =>
        predicate.Metric switch
        {
            JobMetricKind.RowCount => history.Select(h => (decimal)h.RowsProcessed).ToList(),
            // Same denominator as the current run's percentage. A run that did not record its validated
            // rows has no comparable rate, so it is left out rather than measured against another count.
            JobMetricKind.QuarantinePercent => history.Where(h => h.RowsValidated > 0)
                .Select(h => (decimal)h.RowsQuarantined / h.RowsValidated!.Value).ToList(),
            JobMetricKind.WarnPercent => history.Where(h => h.RowsValidated > 0)
                .Select(h => (decimal)h.RowsWarned / h.RowsValidated!.Value).ToList(),
            _ => []
        };

    private void EvaluateHistoricalSeries(
        AssertJobStatement stmt,
        JobMetricPredicate predicate,
        decimal current,
        IReadOnlyList<decimal> series,
        int minHistoryRuns,
        int minSigmaHistoryRuns,
        List<string> failures,
        IExecutionContext context)
    {
        var required = predicate.UsesSigma ? minSigmaHistoryRuns : minHistoryRuns;
        if (series.Count < required)
        {
            Warn(context, $"ASSERT JOB {stmt.JobName}: skipping {predicate.Describe()} — " +
                $"insufficient history: {series.Count} of {required} runs.");
            return;
        }

        var baseline = series.Average();
        if (predicate.UsesSigma)
        {
            var variance = series.Select(v => Math.Pow((double)(v - baseline), 2)).Average();
            var sigma = (decimal)Math.Sqrt(variance);
            if (sigma == 0m)
            {
                // A perfectly stable history collapses the band to equality, which would fail the
                // run on a single extra row — the alert-storm behavior sigma exists to avoid. Fall
                // back to a relative tolerance around the mean instead, scaled by the requested
                // sigma count so a wider band stays wider.
                if (baseline == 0m)
                {
                    Warn(context, $"ASSERT JOB {stmt.JobName}: skipping {predicate.Describe()} — " +
                        "the historical baseline and sigma are both zero, so no band is defined.");
                    return;
                }

                var fallbackTolerance = predicate.Tolerance!.Value * ZeroSigmaFallbackTolerance;
                var fallbackDrift = Math.Abs(current - baseline) / Math.Abs(baseline);
                Warn(context, $"ASSERT JOB {stmt.JobName}: {predicate.Describe()} has zero historical sigma; " +
                    $"falling back to a relative tolerance of {Format(fallbackTolerance)} around the mean.");
                if (fallbackDrift > fallbackTolerance)
                {
                    failures.Add($"{predicate.Describe()} (actual {Format(current)}, baseline {Format(baseline)}, " +
                        $"sigma 0, drift {Format(fallbackDrift)} > {Format(fallbackTolerance)})");
                }
                return;
            }

            var distance = Math.Abs(current - baseline);
            var band = predicate.Tolerance!.Value * sigma;
            if (distance > band)
            {
                failures.Add($"{predicate.Describe()} (actual {Format(current)}, baseline {Format(baseline)}, " +
                    $"sigma {Format(sigma)}, distance {Format(distance)})");
            }
            return;
        }

        if (baseline == 0m)
        {
            Warn(context, $"ASSERT JOB {stmt.JobName}: skipping {predicate.Describe()} — " +
                "the historical baseline is zero or unavailable, so a relative tolerance is undefined.");
            return;
        }

        var drift = Math.Abs(current - baseline) / Math.Abs(baseline);
        if (drift > predicate.Tolerance!.Value)
        {
            failures.Add($"{predicate.Describe()} (actual {Format(current)}, " +
                $"baseline {Format(baseline)}, drift {Format(drift)})");
        }
    }

    private static async Task<IReadOnlyList<Core.Data.JobRunMetrics>?> LoadHistoryAsync(
        IJobMetricsProvider? provider, IExecutionContext context, string jobName, int limit)
    {
        if (provider is null) return null;
        return await provider.GetRecentRunMetricsAsync(
            CatalogStatementSupport.ActingTenant(context), jobName, limit, context.CancellationToken);
    }

    private static async Task<IReadOnlyList<Core.Data.ColumnRunMetrics>?> LoadColumnHistoryAsync(
        IJobMetricsProvider? provider, IExecutionContext context, string jobName, JobMetricPredicate predicate, int limit)
    {
        if (provider is null) return null;
        return await provider.GetRecentColumnMetricsAsync(
            CatalogStatementSupport.ActingTenant(context),
            jobName, predicate.TargetName, predicate.ColumnName!, limit, context.CancellationToken);
    }

    /// <summary>
    /// Posts a failure summary through the named catalog notification. Metric values and counts
    /// only — never sample data, so a PII column's values cannot reach an alerting channel.
    /// Delivery failure has its own policy (log and continue), independent of ON FAILURE THROW:
    /// a broken alerting channel must not decide whether the run fails.
    /// </summary>
    private static async Task HandleAlertTransitionAsync(
        IExecutionContext context,
        AssertJobStatement stmt,
        IJobMetricsProvider? provider,
        Func<IExecutionContext, AssertJobStatement, AssertAlertMessage, Task<bool>> sendAlertAsync,
        bool failed,
        List<string> failures,
        int alertRealertHours,
        string? failureSummary = null)
    {
        if (context.IsWhatIf)
        {
            // A preview neither delivers nor records: saved alert state would make the next real
            // run treat its first failure as a repeat, or lose the recovery it still owes.
            if (failed)
                context.Log($"WHAT IF: ASSERT JOB {stmt.JobName} failed; notification '{stmt.FailureNotification}' " +
                    "was not sent and alert state was not changed.", ConsoleColor.Yellow);
            return;
        }

        if (provider is null)
        {
            if (failed)
            {
                var payload = BuildAlertMessage(context, stmt, "FAILURE", failures, failureSummary!);
                await sendAlertAsync(context, stmt, payload);
            }
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var key = BuildAssertionKey(stmt);
        var prior = await provider.GetAssertJobAlertStateAsync(
            CatalogStatementSupport.ActingTenant(context), stmt.JobName, key, context.CancellationToken);

        bool deliveredFailure = false;
        if (failed)
        {
            var shouldAlert = prior is null
                || !prior.LastFailed
                || prior.LastFailureAlertedAtUtc is null
                || now - prior.LastFailureAlertedAtUtc.Value >= TimeSpan.FromHours(alertRealertHours);

            if (shouldAlert)
            {
                var payload = BuildAlertMessage(context, stmt, "FAILURE", failures, failureSummary!);
                deliveredFailure = await sendAlertAsync(context, stmt, payload);
            }
            else if (prior?.LastFailureAlertedAtUtc is DateTimeOffset lastAlerted)
            {
                var message = $"ASSERT JOB {stmt.JobName}: suppressing repeated alert for {stmt.Predicates.Count} predicate(s); " +
                    $"last failure alert was {lastAlerted:O}.";
                context.Log(message, ConsoleColor.Yellow);
            }

            await provider.SaveAssertJobAlertStateAsync(
                CatalogStatementSupport.ActingTenant(context),
                stmt.JobName,
                key,
                new AssertJobAlertState(
                    LastFailed: true,
                    LastFailureAlertedAtUtc: deliveredFailure ? now : prior?.LastFailureAlertedAtUtc,
                    UpdatedAtUtc: now),
                context.CancellationToken);
            return;
        }

        if (prior?.LastFailed == true)
        {
            var summary = $"ASSERT JOB {stmt.JobName} recovered: all {stmt.Predicates.Count} predicate(s) passed.";
            var payload = BuildAlertMessage(context, stmt, "RECOVERY", [], summary);
            await sendAlertAsync(context, stmt, payload);
        }

        await provider.SaveAssertJobAlertStateAsync(
            CatalogStatementSupport.ActingTenant(context),
            stmt.JobName,
            key,
            new AssertJobAlertState(
                LastFailed: false,
                LastFailureAlertedAtUtc: prior?.LastFailureAlertedAtUtc,
                UpdatedAtUtc: now),
            context.CancellationToken);
    }

    private static AssertAlertMessage BuildAlertMessage(
        IExecutionContext context,
        AssertJobStatement stmt,
        string alertKind,
        List<string> failures,
        string summary)
    {
        var report = context.DataQuality;
        var title = alertKind.Equals("RECOVERY", StringComparison.OrdinalIgnoreCase)
            ? $"Data quality recovery: {stmt.JobName}"
            : $"Data quality alert: {stmt.JobName}";

        // Name the columns that actually failed and who owns them, so the alert reaches
        // someone who can act rather than only stating that a threshold moved. Column names
        // and stewards only — never sample values, which may be PII.
        var failingColumns = report.Failures
            .Select(f => f.Column)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var owners = report.Failures
            .Where(f => !string.IsNullOrWhiteSpace(f.Owner))
            .Select(f => f.Owner!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(o => o, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var text = owners.Count > 0
            ? $"{summary} Owner(s): {string.Join(", ", owners)}."
            : summary;

        return new AssertAlertMessage(
            NotificationName: stmt.FailureNotification!,
            AlertKind: alertKind,
            Title: title,
            Text: text,
            FailedPredicates: string.Join("; ", failures),
            FailingColumns: string.Join(", ", failingColumns),
            Owners: string.Join(", ", owners),
            RowsValidated: report.RowsValidated,
            RowsQuarantined: report.RowsQuarantined,
            RowsWarned: report.RowsWarned);
    }

    private async Task<bool> SendLocalAlertAsync(
        IExecutionContext context,
        AssertJobStatement stmt,
        AssertAlertMessage message)
    {
        var notification = await ResolveFailureNotificationAsync(stmt, CatalogStatementSupport.ActingTenant(context));
        if (notification is null) return false;

        try
        {
            if (!context.Connections.TryGetValue(notification.ConnectionName, out var sink))
            {
                logger.Warning(
                    "ASSERT JOB {JobName}: notification '{Notification}' references connection '{Connection}', which is not defined; skipping the notification.",
                    stmt.JobName, stmt.FailureNotification, notification.ConnectionName);
                return false;
            }

            var table = new DataTable();
            table.SetColumns(["Title", "Text", "JobName", "AlertKind", "FailedPredicates",
                "RowsValidated", "RowsQuarantined", "RowsWarned", "Owners", "FailingColumns", "Recipient"]);
            var row = table.NewRow();
            row["Title"] = message.Title;
            row["Text"] = message.Text;
            row["JobName"] = stmt.JobName;
            row["AlertKind"] = message.AlertKind;
            row["FailedPredicates"] = message.FailedPredicates;
            row["RowsValidated"] = message.RowsValidated;
            row["RowsQuarantined"] = message.RowsQuarantined;
            row["RowsWarned"] = message.RowsWarned;
            row["FailingColumns"] = message.FailingColumns;
            row["Owners"] = message.Owners;
            row["Recipient"] = notification.Recipient ?? "";

            await table.AddRowAsync(row);

            await MutationGuard.WriteBatches(sink, SingleBatch(table), append: true, context.CancellationToken);
            logger.Info(
                "ASSERT JOB {JobName}: notification '{Notification}' delivered through connection '{Connection}'.",
                stmt.JobName, stmt.FailureNotification, notification.ConnectionName);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warning("ASSERT JOB {JobName}: notification delivery through '{Notification}' failed: {Message}",
                stmt.JobName, stmt.FailureNotification, ETL_SQL.Core.Common.SecretRedactor.Redact(ex.Message));
            return false;
        }
    }

    private async Task<NotificationDefinition?> ResolveFailureNotificationAsync(
        AssertJobStatement stmt, string? tenantId)
    {
        if (catalog is null)
            throw new ExecutionException(
                $"ASSERT JOB {stmt.JobName}: ON FAILURE NOTIFY requires an Orchestrator notification catalog. " +
                "Run the script in an orchestrator context or remove the NOTIFY clause.",
                null, stmt.Line, stmt.Column);

        var notification = await catalog.GetNotificationAsync(tenantId, stmt.FailureNotification!);
        if (notification is null)
        {
            logger.Warning(
                "ASSERT JOB {JobName}: notification '{Notification}' does not exist; skipping the notification.",
                stmt.JobName, stmt.FailureNotification);
            return null;
        }

        if (!notification.IsEnabled)
        {
            logger.Info(
                "ASSERT JOB {JobName}: notification '{Notification}' is disabled; skipping the notification.",
                stmt.JobName, stmt.FailureNotification);
            return null;
        }

        return notification;
    }

    private static string BuildAssertionKey(AssertJobStatement stmt)
    {
        var payload = string.Join("|", stmt.Predicates.Select(p => p.Describe()));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static async IAsyncEnumerable<DataTable> SingleBatch(DataTable table)
    {
        yield return table;
        await Task.CompletedTask;
    }

    private static bool Compare(decimal actual, CompareOp op, decimal bound) => op switch
    {
        CompareOp.GreaterOrEqual => actual >= bound,
        CompareOp.LessOrEqual => actual <= bound,
        CompareOp.Greater => actual > bound,
        CompareOp.Less => actual < bound,
        _ => actual == bound
    };

    private void Warn(IExecutionContext context, string message)
    {
        logger.Warning("{AssertJobSkip}", message);
        context.Log(message, ConsoleColor.Yellow);
    }

    private int ReadOption(string key, int fallback)
    {
        var configured = config?.GetValue<int?>(key);
        return configured is > 0 ? configured.Value : fallback;
    }

    private static string Format(decimal value) =>
        value == decimal.Truncate(value)
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.####", CultureInfo.InvariantCulture);
}
