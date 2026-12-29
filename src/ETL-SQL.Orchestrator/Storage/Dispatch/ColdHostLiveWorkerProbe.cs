namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>
/// Builds a fail-closed startup liveness probe for exclusive audit recovery.
/// Reports <c>true</c> (blocking startup recovery) whenever an active launch is tracked in memory,
/// the durable on-disk worker liveness registry reports a live/inconclusive process for this node,
/// an external tracker reports a live worker, or liveness cannot be conclusively determined.
/// </summary>
internal static class ColdHostLiveWorkerProbe
{
    internal static Func<CancellationToken, Task<bool>> Create(
        ColdJobDispatcher? dispatcher,
        Func<CancellationToken, Task<bool>>? hasExternalLiveWorkers = null,
        ColdWorkerLivenessRegistry? registry = null,
        string? nodeIncarnation = null) =>
        async ct =>
        {
            ct.ThrowIfCancellationRequested();
            if (dispatcher is not null && dispatcher.HasLiveWorkers)
                return true;

            if (registry is not null)
            {
                if (string.IsNullOrWhiteSpace(nodeIncarnation))
                    return true;
                if (await registry.HasLiveWorkerOnNodeAsync(nodeIncarnation, ct).ConfigureAwait(false))
                    return true;
            }

            if (hasExternalLiveWorkers is null)
                return false;

            try
            {
                return await hasExternalLiveWorkers(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fail closed: an inconclusive liveness check must block startup recovery.
                return true;
            }
        };
}
