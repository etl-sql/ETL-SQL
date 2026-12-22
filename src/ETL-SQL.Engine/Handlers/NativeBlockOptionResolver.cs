using System;
using System.Globalization;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Engine.Handlers;

internal sealed record ResolvedNativeBlockOptions(
    RawSqlExecutionOptions RawOptions,
    int RetryCount);

internal static class NativeBlockOptionResolver
{
    public const string MaxTimeoutPolicyKey = "Engine:MaxNativeBlockTimeoutSeconds";
    public const string MaxRetriesPolicyKey = "Engine:MaxNativeBlockRetries";

    public static async Task<ResolvedNativeBlockOptions> ResolveAsync(
        NativeExecutionOptions? options,
        bool allowBareQuestionMark,
        IExecutionContext context)
    {
        if (options == null)
            return new ResolvedNativeBlockOptions(
                new RawSqlExecutionOptions(AllowBareQuestionMark: allowBareQuestionMark),
                RetryCount: 0);

        var config = context.ServiceProvider.GetService<IConfiguration>();
        int? timeoutSeconds = null;
        int retryCount = 0;

        if (options.TimeoutSeconds != null)
        {
            var raw = await context.EvaluateOperand(options.TimeoutSeconds, new Row());
            if (!TryToInt32(raw, out var parsed) || parsed <= 0)
            {
                throw new ExecutionException("OPTION (TIMEOUT_SECONDS) must evaluate to a positive integer.");
            }

            EnforceCeiling(
                context,
                MaxTimeoutPolicyKey,
                "TIMEOUT_SECONDS",
                parsed,
                DefaultThresholds.MaxNativeBlockTimeoutSeconds(config));

            timeoutSeconds = parsed;
        }

        if (options.RetryCount != null)
        {
            var raw = await context.EvaluateOperand(options.RetryCount, new Row());
            if (!TryToInt32(raw, out var parsed) || parsed < 0)
            {
                throw new ExecutionException("OPTION (RETRY) must evaluate to a non-negative integer.");
            }

            EnforceCeiling(
                context,
                MaxRetriesPolicyKey,
                "RETRY",
                parsed,
                DefaultThresholds.MaxNativeBlockRetries(config));

            if (parsed > 0 && context.TranCount > 0)
            {
                throw new ExecutionException(
                    "OPTION (RETRY) cannot be used inside BEGIN TRANSACTION: a deadlock or serialization failure " +
                    "rolls back the entire transaction, not just this block. Run the block outside a transaction " +
                    "or retry the whole transaction.");
            }

            retryCount = parsed;
        }

        return new ResolvedNativeBlockOptions(
            new RawSqlExecutionOptions(
                AllowBareQuestionMark: allowBareQuestionMark,
                TimeoutSeconds: timeoutSeconds),
            RetryCount: retryCount);
    }

    private static void EnforceCeiling(
        IExecutionContext context,
        string policyKey,
        string optionName,
        int parsed,
        int localCeiling)
    {
        var label = $"OPTION ({optionName})";
        var snapshot = OperationPolicyBoundary.Refresh(context, label);
        if (snapshot.IsEnrolled
            && OperationPolicyBoundary.TryGetGovernedLong(snapshot, policyKey, out var policyCeiling)
            && policyCeiling <= localCeiling
            && parsed > policyCeiling)
        {
            throw new OperationPolicyDeniedException(OperationPolicyDecision.Deny(
                snapshot,
                policyKey,
                label,
                $"<= {policyCeiling}",
                $"Enterprise policy limits {policyKey} to {policyCeiling}; OPTION ({optionName} = {parsed}) exceeds it."));
        }

        if (parsed > localCeiling)
        {
            throw new ExecutionException(
                $"OPTION ({optionName} = {parsed}) exceeds the governance ceiling {policyKey} ({localCeiling}).");
        }
    }

    /// <summary>
    /// Executes a native SQL call with opt-in retry on classified transient errors
    /// (SQL Server deadlock 1205, PostgreSQL SQLSTATE 40001, and lost connection before the first row).
    /// Never retries once any row has been received.
    /// </summary>
    public static async Task<T> ExecuteWithRetryAsync<T>(
        int maxRetries,
        string connectionName,
        IExecutionContext context,
        Func<Action, Task<T>> attemptAction)
    {
        for (int attempt = 0; ; attempt++)
        {
            bool anyRowReceived = false;
            // route SQL-NATIVE: no named safe-retry contract, so an attempt that began a send
            // is not retried while a register is attached.
            var mark = MutationGuard.RetryMark();
            try
            {
                return await attemptAction(() => anyRowReceived = true);
            }
            catch (ExecutionException ex) when (
                maxRetries > 0
                && attempt < maxRetries
                && !anyRowReceived
                && ex.TransientKind != TransientFailureKind.None
                && MutationGuard.MayRetry(mark)
                && MayRetryOnThisRun(context, connectionName, ex.TransientKind))
            {
                var delayMs = (50 * (1 << Math.Min(attempt, 5))) + Random.Shared.Next(0, 50);
                context.Log(
                    $"Native SQL on {connectionName} hit transient {ex.TransientKind} " +
                    $"(retry {attempt + 1}/{maxRetries}); retrying in {delayMs}ms...",
                    ConsoleColor.Yellow);
                await Task.Delay(delayMs, context.CancellationToken);
            }
        }
    }

    /// <summary>
    /// PO RG10: an unattended hosted run retries only after positive evidence that the failed attempt took no effect.
    /// None of the transient kinds is that evidence for a native block: a lost connection can follow a commit, and a
    /// deadlock or serialization failure rolls back only the failing statement of a multi-statement autocommit batch,
    /// which a retry would run again from its start. So a hosted run reports the failure instead of retrying.
    /// Standalone runs keep the opted-in retry.
    /// </summary>
    private static bool MayRetryOnThisRun(IExecutionContext context, string connectionName, TransientFailureKind kind)
    {
        // COMPAT_BREAK: 0.24 — OPTION (RETRY = n) used to apply in hosted runs too.
        if (!HostedExecution.IsActive) return true;
        context.Log(
            $"Native SQL on {connectionName} hit transient {kind}. Hosted runs do not retry it automatically, " +
            "because some of the block may already have taken effect. Reconcile before running it again.",
            ConsoleColor.Yellow);
        return false;
    }

    private static bool TryToInt32(object? value, out int result)
    {
        result = 0;
        if (value == null || value == DBNull.Value) return false;
        switch (value)
        {
            case int i:
                result = i;
                return true;
            case long l when l >= int.MinValue && l <= int.MaxValue:
                result = (int)l;
                return true;
            case decimal d when d == Math.Truncate(d) && d >= int.MinValue && d <= int.MaxValue:
                result = (int)d;
                return true;
            case double dbl when !double.IsNaN(dbl) && !double.IsInfinity(dbl) && dbl == Math.Truncate(dbl) && dbl >= int.MinValue && dbl <= int.MaxValue:
                result = (int)dbl;
                return true;
            case string s:
                return int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
            default:
                return false;
        }
    }
}
