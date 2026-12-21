using System;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// A job's fenced lease (T9), held by one start of the job, or the lease of one run without a job. From <see cref="KeepRenewed"/> on it is renewed at a third
    /// of its length. If that fails, <see cref="Running"/> is cancelled, because recovery may already hold the attempt.
    /// Disposal stops the renewal and releases the lease.
    /// </summary>
    internal sealed class HeldJobLease : IAsyncDisposable
    {
        private readonly Func<Task<DispatchOutcome<bool>>> _renew;
        private readonly Func<Task>? _release;
        private readonly long _leaseUs;
        private readonly CancellationTokenSource _running;
        private Task<string?>? _renewal;

        private HeldJobLease(Func<Task<DispatchOutcome<bool>>> renew, Func<Task>? release, long leaseUs, long fence, CancellationToken ct)
        {
            (_renew, _release, _leaseUs, Fence) = (renew, release, leaseUs, fence);
            _running = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }

        public long Fence { get; }

        /// <summary>Cancelled when the caller cancels or the lease is lost.</summary>
        public CancellationToken Running => _running.Token;

        /// <summary>The lease, or why there is none.</summary>
        public static async Task<(HeldJobLease? Lease, DispatchTriggerStatus Status, string? Code)> ClaimAsync(
            DispatchAuthorityStore store, string jobId, string owner, long leaseUs, CancellationToken ct)
        {
            var lease = await store.ClaimJobLeaseAsync(jobId, owner, leaseUs, ct).ConfigureAwait(false);
            return lease is { Kind: DispatchOutcomeKind.Acknowledged, Value: var fence }
                ? (new HeldJobLease(() => store.RenewJobLeaseAsync(jobId, owner, fence, leaseUs, CancellationToken.None),
                    () => store.ReleaseJobLeaseAsync(jobId, owner, fence, CancellationToken.None), leaseUs, fence, ct), DispatchTriggerStatus.Ran, null)
                : (null, lease.Code == DispatchCodes.LeaseHeld ? DispatchTriggerStatus.AlreadyRunning : DispatchTriggerStatus.Refused, lease.Code);
        }

        /// <summary>The lease that an admitted run without a job was given. It ends with the occurrence, so nothing releases it.</summary>
        public static HeldJobLease OfOccurrence(
            DispatchAuthorityStore store, string occurrenceId, string tenantKey, string owner, long leaseUs, CancellationToken ct) =>
            new(() => store.RenewOccurrenceLeaseAsync(occurrenceId, tenantKey, owner, leaseUs, CancellationToken.None), null, leaseUs, fence: 0, ct);

        public void KeepRenewed() => _renewal ??= RenewAsync();

        /// <summary>Stops renewing. Returns null if the lease held all along, otherwise why it was lost.</summary>
        public async Task<string?> StopAsync()
        {
            await _running.CancelAsync().ConfigureAwait(false);
            return _renewal is null ? null : await _renewal.ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
            _running.Dispose();
            // A release refused because the lease already lapsed changes nothing: the lease is no longer this owner's.
            if (_release is not null) await _release().ConfigureAwait(false);
        }

        // A renewal that throws is a lost lease too.
        private async Task<string?> RenewAsync()
        {
            var every = TimeSpan.FromMicroseconds(Math.Max(_leaseUs / 3, 1_000));
            while (true)
            {
                await Task.Delay(every, _running.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (_running.IsCancellationRequested)
                    return null;
                string? lost;
                try
                {
                    var renewed = await _renew().ConfigureAwait(false);
                    lost = renewed.Kind == DispatchOutcomeKind.Acknowledged ? null : renewed.Code ?? DispatchCodes.LeaseNotHeld;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    lost = "LEASE_RENEWAL_FAILED: " + ex.GetType().Name + ": " + ex.Message;
                }
                if (lost is null)
                    continue;
                await _running.CancelAsync().ConfigureAwait(false);
                return lost;
            }
        }
    }
}
