using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>M-1: the verification receipt of the backup taken before the migration.</summary>
    internal sealed record BackupReceipt(string Reference, string Sha256, string VerifiedBy);

    /// <summary>
    /// What M-2 recorded. The report hash covers every inventoried row and what protects it, so M-3 can recheck coverage.
    /// <see cref="OldestRetainedStart"/> states the limit set by history already pruned before the migration.
    /// </summary>
    internal sealed record LegacyMigrationReport(
        string ReportId, int Inventoried, int Held, int Unattributable, string? OldestRetainedStart, string ReportSha256);

    /// <summary>M-3: whether the holds and dispositions recorded by M-2 still cover the legacy inventory.</summary>
    internal sealed record LegacyCoverage(int Inventoried, int Held, int Unattributable, IReadOnlyList<string> Problems)
    {
        public bool Valid => Problems.Count == 0;
    }

    /// <summary>A legacy release: the holds released, and whether the job is eligible again (no open hold of either kind).</summary>
    internal sealed record LegacyRelease(int Released, bool EligibilityRestored, long Generation);

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>Statuses that are always inventoried: the run may still be in progress or its outcome is unknown.</summary>
        private const string UnsettledStatusesSql = "('RUNNING','INTERRUPTED','AMBIGUOUS')";

        /// <summary>Statuses inventoried when the row recorded a start: the run began and did not succeed.</summary>
        private const string StartedFailureStatusesSql = "('FAILURE','FAILED','CANCELLED','TIMEOUT','TIMED_OUT')";

        /// <summary>
        /// The legacy inventory: every retained history row a pre-DD run
        /// left unsettled, and every started run that did not succeed. Rows a DD attempt already owns are excluded.
        /// The history has no separate pre-start refusal field: a refusal before start is BLOCKED, which is excluded.
        /// </summary>
        private static readonly string LegacyInventorySql = $"""
            SELECT h.id, h.job_id, h.tenant_id, h.job_name, h.status FROM job_history h
             WHERE NOT EXISTS (SELECT 1 FROM dispatch_attempts a WHERE a.history_id = h.id)
               AND (UPPER(h.status) IN {UnsettledStatusesSql}
                    OR (UPPER(h.status) IN {StartedFailureStatusesSql} AND h.start_time IS NOT NULL AND h.start_time <> ''))
             ORDER BY h.id;
            """;

        /// <summary>
        /// M-1 and M-2: with the verification receipt of a backup, applies the dispatch schema and records
        /// the legacy inventory in <b>one transaction</b>. Each inventoried row that belongs to a live job gets a legacy hold
        /// (idempotent on the history row, several per job), so the job stays ineligible until all are released. A row
        /// whose job no longer exists is recorded as <c>UNATTRIBUTABLE_RECORDED</c> and blocks nothing. Original statuses
        /// are kept: nothing is rewritten and no DD attempt is made up. The store must be suspended at AS-0. Replaying the
        /// same report id returns the recorded report; another report id is refused, because the inventory is taken once.
        /// </summary>
        public async Task<DispatchOutcome<LegacyMigrationReport>> MigrateLegacyAsync(
            string reportId, BackupReceipt? receipt, string actor, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
            if (receipt is null || string.IsNullOrWhiteSpace(receipt.Reference) || string.IsNullOrWhiteSpace(receipt.VerifiedBy)
                || receipt.Sha256 is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit))
                return new(DispatchOutcomeKind.Refused, null, DispatchCodes.BackupReceiptRequired, null);
            if (string.IsNullOrWhiteSpace(actor))
                return new(DispatchOutcomeKind.Refused, null, DispatchCodes.AcknowledgementRequired, null);

            return await RunAsync("M-2", LockTarget.None, null, async tx =>
            {
                var compat = await tx.SingleAsync("SELECT activation_level, dispatch_suspended FROM orchestrator_store_compat WHERE id = 1;")
                    .ConfigureAwait(false) is var row && row is not null ? row : null;
                if (compat is not null && (compat.Str("activation_level") != ActivationLevels.As0 || compat.Long("dispatch_suspended") != 1))
                    return Decision<LegacyMigrationReport>.Refuse(DispatchCodes.MigrationAfterActivation);

                if (compat is not null)
                {
                    var recorded = await RecordedReportAsync(tx).ConfigureAwait(false);
                    if (recorded is not null)
                        return recorded.ReportId == reportId
                            ? Decision<LegacyMigrationReport>.Replay(recorded)
                            : Decision<LegacyMigrationReport>.Refuse(DispatchCodes.AlreadyMigrated);
                }

                try
                {
                    await DispatchSchema.ApplyAsync(_provider, tx.Connection, tx.Transaction, tx.NowUs, tx.Ct).ConfigureAwait(false);
                }
                catch (DispatchSchemaException)
                {
                    return Decision<LegacyMigrationReport>.Refuse(DispatchCodes.SchemaInvalid);
                }

                var held = 0;
                var unattributable = 0;
                var inventory = await tx.QueryAsync(LegacyInventorySql).ConfigureAwait(false);
                foreach (var entry in inventory)
                {
                    var historyId = entry.Long("id")!.Value;
                    var jobId = await AttributeAsync(tx, entry).ConfigureAwait(false);
                    if (jobId is null)
                    {
                        await AppendDispositionAsync(tx, reportId, "UNATTRIBUTABLE_RECORDED", null, null, null, actor, "legacy migration", null,
                            string.Create(CultureInfo.InvariantCulture, $"report={reportId};history={historyId};status={entry.Str("status")}"))
                            .ConfigureAwait(false);
                        unattributable++;
                        continue;
                    }

                    // Idempotent on the history row. The guard trigger aborts any colliding insert, so an
                    // existing hold is skipped here; one from another report then fails the M-3 coverage check.
                    if (await CountAsync(tx, "SELECT COUNT(*) FROM legacy_holds WHERE source_history_id = @h;", ("@h", historyId)).ConfigureAwait(false) > 0)
                        continue;
                    held += await tx.ExecAsync("""
                        INSERT INTO legacy_holds (hold_id, tenant_key, job_id, source_history_id, original_status, migration_report_id, created_at_us)
                        VALUES (@id, @tenant, @job, @history, @status, @report, @now);
                        """,
                        ("@id", "legacy-" + Guid.NewGuid().ToString("N")), ("@tenant", TenantKeyOf(entry.Str("tenant_id"))), ("@job", jobId),
                        ("@history", historyId), ("@status", entry.Str("status")), ("@report", reportId), ("@now", tx.NowUs)).ConfigureAwait(false);
                }

                var oldest = await tx.TextAsync("SELECT MIN(start_time) FROM job_history;").ConfigureAwait(false);
                var digestText = await CoverageDigestAsync(tx, reportId).ConfigureAwait(false);
                var report = new LegacyMigrationReport(reportId, inventory.Count, held, unattributable, oldest, digestText);
                await AppendDispositionAsync(tx, reportId, "MIGRATION-REPORT", null, null, null, actor, "legacy migration",
                    receipt.Reference, JsonSerializer.Serialize(new ReportRecord(report, receipt))).ConfigureAwait(false);
                return Decision<LegacyMigrationReport>.Accept(report);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// M-3: the inventory, taken again now, must equal the holds plus the unattributable dispositions
        /// of the report; every inventoried row must have its protection; and the coverage hash must equal the recorded one.
        /// Any problem refuses with <see cref="DispatchCodes.MigrationCoverageInvalid"/>, and the procedure restores the
        /// M-1 backup. Read-only. <see cref="ReadLegacyCoverageAsync"/> gives the problems.
        /// </summary>
        public async Task<DispatchOutcome<LegacyCoverage>> ValidateLegacyCoverageAsync(string reportId, CancellationToken ct = default)
        {
            var coverage = await ReadLegacyCoverageAsync(reportId, ct).ConfigureAwait(false);
            return coverage is { Kind: DispatchOutcomeKind.Replayed, Value.Valid: false }
                ? new(DispatchOutcomeKind.Refused, null, DispatchCodes.MigrationCoverageInvalid, null)
                : coverage;
        }

        /// <summary>The M-3 coverage check as a report, valid or not, for the operator. Read-only.</summary>
        public Task<DispatchOutcome<LegacyCoverage>> ReadLegacyCoverageAsync(string reportId, CancellationToken ct = default) =>
            RunAsync("M-3", LockTarget.None, null, async tx =>
            {
                var recorded = await RecordedReportAsync(tx).ConfigureAwait(false);
                if (recorded is null || recorded.ReportId != reportId) return Decision<LegacyCoverage>.Refuse(DispatchCodes.NotFound);

                var problems = new List<string>();
                var inventory = await tx.QueryAsync(LegacyInventorySql).ConfigureAwait(false);
                var held = (int)await CountAsync(tx, "SELECT COUNT(*) FROM legacy_holds WHERE migration_report_id = @r;", ("@r", reportId)).ConfigureAwait(false);
                var unattributableRows = await UnattributableHistoryAsync(tx, reportId).ConfigureAwait(false);
                if (inventory.Count != held + unattributableRows.Count)
                    problems.Add(string.Create(CultureInfo.InvariantCulture, $"inventory {inventory.Count} != held {held} + unattributable {unattributableRows.Count}"));

                var protectedRows = new HashSet<long>(unattributableRows);
                foreach (var row in await tx.QueryAsync("SELECT source_history_id FROM legacy_holds WHERE migration_report_id = @r;", ("@r", reportId)).ConfigureAwait(false))
                    protectedRows.Add(row.Long("source_history_id")!.Value);
                foreach (var entry in inventory)
                {
                    var historyId = entry.Long("id")!.Value;
                    if (!protectedRows.Contains(historyId))
                        problems.Add(string.Create(CultureInfo.InvariantCulture, $"history {historyId} has no hold or disposition"));
                }

                if (await CoverageDigestAsync(tx, reportId).ConfigureAwait(false) != recorded.ReportSha256)
                    problems.Add("coverage hash differs from the recorded report");

                return Decision<LegacyCoverage>.Replay(new LegacyCoverage(inventory.Count, held, unattributableRows.Count, problems));
            }, ct);

        /// <summary>
        /// T10-D for a legacy hold: records the operator's disposition and keeps the original status. A legacy run has no
        /// receipt, so "completed per receipt" is refused. It never changes eligibility.
        /// </summary>
        public async Task<DispatchOutcome<bool>> RecordLegacyDispositionAsync(
            string holdId, HoldDisposition disposition, string actor, string reason, string opId, CancellationToken ct = default)
        {
            var jobLookup = await LegacyHoldJobAsync(holdId, ct).ConfigureAwait(false);
            if (jobLookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<string, bool>(jobLookup);
            return await RunAsync("T10-D-LEGACY", LockTarget.Job(jobLookup.Value!), null, tx => DisposeLegacyAsync(tx, holdId, disposition, actor, reason, opId), ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// T10-R for legacy holds: releases the listed holds of one job, each open and disposed. Unlike T10-R for a DD
        /// hold, other open holds do not refuse it (several legacy holds per job, the design contract): the job becomes eligible
        /// again only when no hold of either kind is open, and only then is eligibility restored as T10-R restores it.
        /// </summary>
        public Task<DispatchOutcome<LegacyRelease>> ReleaseLegacyAsync(
            string jobId, IReadOnlyList<string> holdIds, string actor, string reason, string opId, CancellationToken ct = default) =>
            RunAsync("T10-R-LEGACY", LockTarget.Job(jobId), null, tx => ReleaseLegacyHoldsAsync(tx, jobId, holdIds, actor, reason, opId), ct);

        /// <summary>
        /// Bulk legacy reconciliation (PO-42-3): for each listed job, disposes every open legacy hold with one disposition
        /// and one reason, and releases them, each job in its own audited transaction. A job's other open DD holds keep it
        /// ineligible. Results are per job; a refusal for one job leaves the others unaffected. Replays by operation id.
        /// </summary>
        public async Task<IReadOnlyDictionary<string, DispatchOutcome<LegacyRelease>>> ReconcileLegacyBulkAsync(
            IReadOnlyList<string> jobIds, HoldDisposition disposition, string actor, string reason, string opId, CancellationToken ct = default)
        {
            var results = new Dictionary<string, DispatchOutcome<LegacyRelease>>(StringComparer.Ordinal);
            foreach (var jobId in jobIds.Distinct(StringComparer.Ordinal))
            {
                var jobOp = opId + ":" + jobId;
                results[jobId] = await RunAsync("T10-LEGACY-BULK", LockTarget.Job(jobId), null, async tx =>
                {
                    // The bulk request is recorded on its own: what it asked, not which holds happened to be open.
                    var requestHash = RequestHash(jobId, disposition.ToString(), actor, reason);
                    var recorded = await RecordedOperationAsync(tx, jobOp, "T10-LEGACY-BULK", jobId, requestHash).ConfigureAwait(false);
                    if (recorded is { Matches: false }) return Decision<LegacyRelease>.Refuse(DispatchCodes.OperationIdReused);
                    if (recorded is not null) return Decision<LegacyRelease>.Replay(JsonSerializer.Deserialize<LegacyRelease>(recorded.Result)!);

                    var open = await tx.QueryAsync("SELECT hold_id, disposition FROM legacy_holds WHERE job_id = @j AND released_at_us IS NULL ORDER BY hold_id;",
                        ("@j", jobId)).ConfigureAwait(false);
                    if (open.Count == 0) return Decision<LegacyRelease>.Refuse(DispatchCodes.HoldNotOpen);
                    foreach (var hold in open.Where(h => h.Str("disposition") is null))
                    {
                        var disposed = await DisposeLegacyAsync(tx, hold.Str("hold_id")!, disposition, actor, reason, jobOp + ":d:" + hold.Str("hold_id"))
                            .ConfigureAwait(false);
                        if (!disposed.Commit && !disposed.Replayed) return Decision<LegacyRelease>.Refuse(disposed.Code!);
                    }

                    var released = await ReleaseLegacyHoldsAsync(tx, jobId, open.Select(h => h.Str("hold_id")!).ToList(), actor, reason, jobOp + ":r")
                        .ConfigureAwait(false);
                    if (!released.Commit) return released;
                    await RecordOperationAsync(tx, jobOp, "T10-LEGACY-BULK", jobId, requestHash, JsonSerializer.Serialize(released.Value)).ConfigureAwait(false);
                    return released;
                }, ct).ConfigureAwait(false);
            }

            return results;
        }

        // ---- helpers ----------------------------------------------------------------------------------

        private sealed record ReportRecord(LegacyMigrationReport Report, BackupReceipt Receipt);

        private async Task<Decision<bool>> DisposeLegacyAsync(
            DispatchTx tx, string holdId, HoldDisposition disposition, string actor, string reason, string opId)
        {
            var requestHash = RequestHash(holdId, disposition.ToString(), actor, reason);
            var recorded = await RecordedOperationAsync(tx, opId, "T10-D-LEGACY", holdId, requestHash).ConfigureAwait(false);
            if (recorded is { Matches: false }) return Decision<bool>.Refuse(DispatchCodes.OperationIdReused);
            if (recorded is not null) return Decision<bool>.Replay(true);
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason)) return Decision<bool>.Refuse(DispatchCodes.AcknowledgementRequired);
            if (disposition == HoldDisposition.CompletedPerReceipt) return Decision<bool>.Refuse(DispatchCodes.ReceiptRequired);
            var row = await tx.SingleAsync("SELECT released_at_us FROM legacy_holds WHERE hold_id = @h;", ("@h", holdId)).ConfigureAwait(false);
            if (row is null || row.Long("released_at_us") is not null) return Decision<bool>.Refuse(DispatchCodes.HoldNotOpen);

            await tx.ExecExactAsync(1, "UPDATE legacy_holds SET disposition = @d WHERE hold_id = @h AND released_at_us IS NULL;",
                ("@d", disposition.ToString()), ("@h", holdId)).ConfigureAwait(false);
            await AppendDispositionAsync(tx, opId, "T10-D-LEGACY:" + disposition, holdId, null, null, actor, reason, null, null).ConfigureAwait(false);
            await RecordOperationAsync(tx, opId, "T10-D-LEGACY", holdId, requestHash, "true").ConfigureAwait(false);
            return Decision<bool>.Accept(true);
        }

        private async Task<Decision<LegacyRelease>> ReleaseLegacyHoldsAsync(
            DispatchTx tx, string jobId, IReadOnlyList<string> holdIds, string actor, string reason, string opId)
        {
            var ids = holdIds.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
            var requestHash = RequestHash(jobId, LegacyReleaseKey(ids), actor, reason);
            var recorded = await RecordedOperationAsync(tx, opId, "T10-R-LEGACY", jobId, requestHash).ConfigureAwait(false);
            if (recorded is { Matches: false }) return Decision<LegacyRelease>.Refuse(DispatchCodes.OperationIdReused);
            if (recorded is not null) return Decision<LegacyRelease>.Replay(JsonSerializer.Deserialize<LegacyRelease>(recorded.Result)!);
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason) || ids.Count == 0)
                return Decision<LegacyRelease>.Refuse(DispatchCodes.AcknowledgementRequired);
            if (await ReadJobAsync(tx, jobId).ConfigureAwait(false) is null) return Decision<LegacyRelease>.Refuse(DispatchCodes.NotFound);

            foreach (var holdId in ids)
            {
                var hold = await tx.SingleAsync("SELECT disposition, released_at_us FROM legacy_holds WHERE hold_id = @h AND job_id = @j;",
                    ("@h", holdId), ("@j", jobId)).ConfigureAwait(false);
                if (hold is null || hold.Long("released_at_us") is not null) return Decision<LegacyRelease>.Refuse(DispatchCodes.HoldNotOpen);
                if (hold.Str("disposition") is null) return Decision<LegacyRelease>.Refuse(DispatchCodes.HoldNotDisposed);
            }

            foreach (var holdId in ids)
            {
                await tx.ExecExactAsync(1, "UPDATE legacy_holds SET released_at_us = @now WHERE hold_id = @h AND released_at_us IS NULL;",
                    ("@now", tx.NowUs), ("@h", holdId)).ConfigureAwait(false);
                await AppendDispositionAsync(tx, opId, "T10-R-LEGACY", holdId, null, null, actor, reason, null, null).ConfigureAwait(false);
            }

            var restored = await OpenHoldCountAsync(tx, jobId).ConfigureAwait(false) == 0;
            var generation = restored
                ? await RestoreEligibilityAsync(tx, jobId).ConfigureAwait(false)
                : Convert.ToInt64(await tx.ScalarAsync("SELECT admission_generation FROM jobs WHERE id = @j;", ("@j", jobId)).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
            var result = new LegacyRelease(ids.Count, restored, generation);
            await RecordOperationAsync(tx, opId, "T10-R-LEGACY", jobId, requestHash, JsonSerializer.Serialize(result)).ConfigureAwait(false);
            return Decision<LegacyRelease>.Accept(result);
        }

        private static string LegacyReleaseKey(IEnumerable<string> holdIds) =>
            string.Join(",", holdIds.OrderBy(id => id, StringComparer.Ordinal));

        private Task<DispatchOutcome<string>> LegacyHoldJobAsync(string holdId, CancellationToken ct) =>
            RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var job = await tx.TextAsync("SELECT job_id FROM legacy_holds WHERE hold_id = @h;", ("@h", holdId)).ConfigureAwait(false);
                return job is null ? Decision<string>.Refuse(DispatchCodes.NotFound) : Decision<string>.Replay(job);
            }, ct);

        /// <summary>
        /// The live job a legacy row belongs to: its recorded job id when that job exists and is not deleted; for a row
        /// written before job ids were recorded, the one live job with that tenant and name. Otherwise none.
        /// </summary>
        private static async Task<string?> AttributeAsync(DispatchTx tx, Dictionary<string, object?> entry)
        {
            var recordedJob = entry.Str("job_id");
            if (!string.IsNullOrEmpty(recordedJob))
                return await CountAsync(tx, "SELECT COUNT(*) FROM jobs WHERE id = @j AND deleted_at_us IS NULL;", ("@j", recordedJob)).ConfigureAwait(false) == 1
                    ? recordedJob
                    : null;

            var candidates = await tx.QueryAsync(
                "SELECT id FROM jobs WHERE name = @n AND COALESCE(tenant_id, '') = @t AND deleted_at_us IS NULL;",
                ("@n", entry.Str("job_name") ?? string.Empty), ("@t", entry.Str("tenant_id") ?? string.Empty)).ConfigureAwait(false);
            return candidates.Count == 1 ? candidates[0].Str("id") : null;
        }

        private static async Task<List<long>> UnattributableHistoryAsync(DispatchTx tx, string reportId)
        {
            var ids = new List<long>();
            var prefix = "report=" + reportId + ";history=";
            foreach (var row in await tx.QueryAsync(
                         "SELECT details FROM reconciliation_dispositions WHERE kind = 'UNATTRIBUTABLE_RECORDED' AND op_id = @r;", ("@r", reportId))
                         .ConfigureAwait(false))
            {
                var details = row.Str("details") ?? string.Empty;
                if (!details.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var end = details.IndexOf(';', prefix.Length);
                if (long.TryParse(end < 0 ? details[prefix.Length..] : details[prefix.Length..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                    ids.Add(id);
            }

            return ids;
        }

        /// <summary>
        /// The coverage hash: one line per protected history row, in row order, naming the job that holds it or
        /// UNATTRIBUTABLE, and its original status.
        /// </summary>
        private static async Task<string> CoverageDigestAsync(DispatchTx tx, string reportId)
        {
            var lines = new SortedDictionary<long, string>();
            foreach (var row in await tx.QueryAsync(
                         "SELECT source_history_id, job_id, original_status FROM legacy_holds WHERE migration_report_id = @r;", ("@r", reportId))
                         .ConfigureAwait(false))
                lines[row.Long("source_history_id")!.Value] = row.Str("job_id") + "|" + row.Str("original_status");
            foreach (var historyId in await UnattributableHistoryAsync(tx, reportId).ConfigureAwait(false))
                lines[historyId] = "UNATTRIBUTABLE";

            var text = new StringBuilder(reportId).Append('\n');
            foreach (var (historyId, line) in lines)
                text.Append(historyId.ToString(CultureInfo.InvariantCulture)).Append('|').Append(line).Append('\n');
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
        }

        private static async Task<LegacyMigrationReport?> RecordedReportAsync(DispatchTx tx)
        {
            var details = await tx.TextAsync("SELECT details FROM reconciliation_dispositions WHERE kind = 'MIGRATION-REPORT' ORDER BY created_at_us LIMIT 1;")
                .ConfigureAwait(false);
            return details is null ? null : JsonSerializer.Deserialize<ReportRecord>(details)?.Report;
        }
    }
}
