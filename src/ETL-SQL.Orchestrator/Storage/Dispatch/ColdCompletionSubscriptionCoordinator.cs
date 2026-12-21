namespace ETL_SQL.Orchestrator.Storage.Dispatch;

internal enum CompletionDeliveryState
{
    Delivered,
    Uncertain,
    Failed
}

internal sealed record CompletionDeliveryResult(
    int Delivered,
    int Uncertain,
    int Failed,
    int SkippedUnverified,
    int AlreadyDelivered,
    int HeldCount = 0);

/// <summary>
/// Coordinates idempotent downstream delivery (e.g., Portal subscriptions) from the durable
/// <c>completion_outbox</c>. Never delivers unverified/unknown statuses, excludes skipped and
/// held entries from blocking later completions, durably records delivery intent as
/// <c>Uncertain</c> before invoking the transport, never resends uncertain outcomes automatically,
/// and acknowledges a completion ONLY after confirmed delivery.
/// </summary>
internal sealed class ColdCompletionSubscriptionCoordinator(
    DispatchAuthorityStore store,
    string consumerId)
{
    private static readonly HashSet<string> DeliverableStatuses = new(StringComparer.Ordinal)
    {
        CompletionStatuses.Success,
        CompletionStatuses.Failure,
        CompletionStatuses.Cancelled,
        CompletionStatuses.ReconciledFailed,
        CompletionStatuses.ReconciledCompletedPerReceipt,
    };

    public Task<DispatchOutcome<bool>> RegisterConsumerAsync(CancellationToken ct = default) =>
        store.RegisterConsumerAsync(consumerId, ct);

    public Task<DispatchOutcome<IReadOnlyList<HeldCompletionDelivery>>> ListHeldDeliveriesAsync(
        int limit = 100, CancellationToken ct = default) =>
        store.ListHeldCompletionDeliveriesAsync(consumerId, limit, ct);

    public Task<DispatchOutcome<bool>> SettleHeldDeliveryAsync(
        string completionId, HeldDeliveryResolution resolution,
        string actor, string reason, string operationId, CancellationToken ct = default) =>
        store.SettleHeldCompletionDeliveryAsync(consumerId, completionId, resolution, actor, reason, operationId, ct);

    public Task<DispatchOutcome<bool>> AttestSenderLostAsync(
        string completionId, string actor, string reason, string operationId, CancellationToken ct = default) =>
        store.AttestCompletionDeliverySenderLostAsync(consumerId, completionId, actor, reason, operationId, ct);

    public async Task<CompletionDeliveryResult> DeliverPendingAsync(
        Func<CompletionRecord, CancellationToken, Task<CompletionDeliveryState>> deliver,
        int limit = 100,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(deliver);
        var read = await store.ReadDeliverableUnacknowledgedAsync(consumerId, limit, ct).ConfigureAwait(false);
        if (read.Kind != DispatchOutcomeKind.Replayed)
            return new CompletionDeliveryResult(0, 0, 1, 0, 0, 0);

        var (records, skipped, priorHeld) = read.Value;
        int delivered = 0, uncertain = 0, failed = 0, already = 0;

        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();

            if (!DeliverableStatuses.Contains(record.Status))
            {
                skipped++;
                continue;
            }

            // Durably record intent as Uncertain BEFORE invoking downstream transport so a crash
            // or cancellation between send and acknowledgement never causes an automatic resend.
            var claim = await store.ClaimCompletionDeliveryAsync(consumerId, record.CompletionId, ct).ConfigureAwait(false);
            if (claim.Kind is not (DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed))
            {
                uncertain++;
                continue;
            }

            if (!claim.Value.Claimed)
            {
                if (string.Equals(claim.Value.State, "Sent", StringComparison.Ordinal))
                {
                    await store.AcknowledgeAsync(consumerId, record.CompletionId, ct).ConfigureAwait(false);
                    already++;
                }
                else
                {
                    // Previously claimed and held as Uncertain/Failed: never resend automatically.
                    uncertain++;
                }
                continue;
            }

            CompletionDeliveryState outcome;
            try
            {
                outcome = await deliver(record, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await store.MarkCompletionDeliveryStateAsync(consumerId, record.CompletionId, "Uncertain", CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            catch
            {
                outcome = CompletionDeliveryState.Uncertain;
            }

            switch (outcome)
            {
                case CompletionDeliveryState.Delivered:
                    var marked = await store.MarkCompletionDeliveryStateAsync(consumerId, record.CompletionId, "Sent", ct).ConfigureAwait(false);
                    if (marked.Kind is DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed && marked.Value)
                    {
                        var ack = await store.AcknowledgeAsync(consumerId, record.CompletionId, ct).ConfigureAwait(false);
                        if (ack.Kind is DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed)
                            delivered++;
                        else
                            uncertain++;
                    }
                    else
                    {
                        // Delivery claim was already moved to Uncertain/settled elsewhere; do not report Delivered.
                        uncertain++;
                    }
                    break;
                case CompletionDeliveryState.Failed:
                    await store.MarkCompletionDeliveryStateAsync(consumerId, record.CompletionId, "Failed", ct).ConfigureAwait(false);
                    failed++;
                    break;
                default:
                    // Uncertain outcomes remain durably held and unacknowledged; never resent automatically.
                    await store.MarkCompletionDeliveryStateAsync(consumerId, record.CompletionId, "Uncertain", CancellationToken.None).ConfigureAwait(false);
                    uncertain++;
                    break;
            }
        }

        return new CompletionDeliveryResult(delivered, uncertain, failed, skipped, already, priorHeld + uncertain + failed);
    }
}
