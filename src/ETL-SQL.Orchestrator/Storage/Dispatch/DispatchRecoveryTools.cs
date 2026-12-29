using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>The loss interval of a restore: from the store's last authority record to the recorded fence.</summary>
    internal sealed record RecoveryInterval(long LastAuthorityUs, long FencedAtUs);

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>
        /// <c>admin dispatch recovery-report</c>: the interval runs from the restored store's last
        /// authority record (the latest admission, grant, resolution or occurrence it holds) to the latest recorded fence.
        /// With no fence recorded the end cannot be bounded, so it is refused and the deployment stays suspended.
        /// </summary>
        public Task<DispatchOutcome<RecoveryInterval>> ReadRecoveryIntervalAsync(CancellationToken ct = default) =>
            RunAsync("RECOVERY-REPORT", LockTarget.None, null, async tx =>
            {
                var fenced = await tx.ScalarAsync("SELECT MAX(created_at_us) FROM reconciliation_dispositions WHERE kind = 'FENCE';").ConfigureAwait(false);
                if (fenced is null or DBNull) return Decision<RecoveryInterval>.Refuse(DispatchCodes.IntervalInvalid);
                var last = await tx.ScalarAsync("""
                    SELECT MAX(t) FROM (
                        SELECT MAX(created_at_us) AS t FROM dispatch_attempts
                        UNION ALL SELECT MAX(authorized_at_us) FROM dispatch_attempts
                        UNION ALL SELECT MAX(terminal_at_us) FROM dispatch_attempts
                        UNION ALL SELECT MAX(created_at_us) FROM occurrences
                        UNION ALL SELECT MAX(resolved_at_us) FROM occurrences
                    ) x;
                    """).ConfigureAwait(false);
                var fencedAt = Convert.ToInt64(fenced, CultureInfo.InvariantCulture);
                // A store with no authority record at all bounds the interval by the fence itself: everything in it is suspect.
                var lastAuthority = last is null or DBNull ? 0L : Convert.ToInt64(last, CultureInfo.InvariantCulture);
                return Decision<RecoveryInterval>.Replay(new RecoveryInterval(Math.Min(lastAuthority, fencedAt), fencedAt));
            }, ct);
    }

    /// <summary>What the fence did on each node: whose activation record it removed and which nodes it could not reach.</summary>
    internal sealed record NodeFenceReport(FenceRecord Store, IReadOnlyList<string> Cleared, IReadOnlyList<string> Unreachable);

    /// <summary>
    /// The operator side of the offline recovery procedure. Dormant: the admin commands call it once
    /// activation wires them.
    /// </summary>
    internal static class DispatchRecoveryTools
    {
        /// <summary>
        /// <c>admin dispatch fence</c>, step 1: fence the store (suspend, advance the generation, inventory), then delete
        /// the external activation record on every node given. A node whose record cannot be deleted is reported as
        /// unreachable: the procedure requires it to be stopped and verified, or excluded, and recorded. The generation
        /// advance already makes its record stale.
        /// </summary>
        public static async Task<DispatchOutcome<NodeFenceReport>> FenceAsync(
            DispatchAuthorityStore store, IReadOnlyList<(string NodeId, NodeAuthorityStore Authority)> nodes, string actor, string reason,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(store);
            ArgumentNullException.ThrowIfNull(nodes);
            var fenced = await store.FenceAsync(actor, reason, ct).ConfigureAwait(false);
            if (fenced is not { Kind: DispatchOutcomeKind.Acknowledged, Value: { } record })
                return new(fenced.Kind, null, fenced.Code, fenced.Error);
            var cleared = new List<string>();
            var unreachable = new List<string>();
            foreach (var (nodeId, authority) in nodes)
            {
                try
                {
                    authority.DeleteActivation();
                    cleared.Add(nodeId);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
                {
                    unreachable.Add(nodeId + ": " + ex.GetType().Name + ": " + ex.Message);
                }
            }
            return new(DispatchOutcomeKind.Acknowledged, new NodeFenceReport(record, cleared, unreachable), null, null);
        }
    }
}
