using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

internal sealed record AuditSweep(int Imported, int Removed, int Orphans, int Deferred, int Faults, int ScratchRemoved = 0);

internal sealed partial class DispatchAuthorityStore
{
    private readonly SemaphoreSlim _auditSweep = new(1, 1);

    // The first result is the startup barrier. The host must observe it before allowing launches.
    // Exclusive ownership of both roots is held for the entire lifetime of the sweep sequence.
    internal async IAsyncEnumerable<AuditSweep> AuditSweepsAsync(string quarantineRoot, ISecurityEventOutbox enrolled,
        TimeSpan interval, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
        Func<CancellationToken, Task<bool>>? hasLiveWorkers = null)
    {
        ArgumentNullException.ThrowIfNull(enrolled);
        var (runRoot, normalizedQuarantine) = ValidateAuditRoots(quarantineRoot);
        using var ownership = AuditRecoveryOwnershipLease.Acquire(runRoot, normalizedQuarantine);
        using var timer = new PeriodicTimer(interval);
        yield return await RecoverAuditsCoreAsync(runRoot, normalizedQuarantine, enrolled, startup: true, hasLiveWorkers, ct).ConfigureAwait(false);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            yield return await RecoverAuditsCoreAsync(runRoot, normalizedQuarantine, enrolled, startup: false, hasLiveWorkers, ct).ConfigureAwait(false);
    }

    // The host owns both private roots exclusively. Startup runs before launches and refuses if
    // any live worker is reported. Later sweeps only ingest terminal attempts after separate proof
    // that all producers have retired.
    internal async Task<AuditSweep> RecoverAuditsAsync(string quarantineRoot, ISecurityEventOutbox enrolled,
        bool startup, CancellationToken ct = default, Func<CancellationToken, Task<bool>>? hasLiveWorkers = null)
    {
        ArgumentNullException.ThrowIfNull(enrolled);
        var (runRoot, normalizedQuarantine) = ValidateAuditRoots(quarantineRoot);
        using var ownership = AuditRecoveryOwnershipLease.Acquire(runRoot, normalizedQuarantine);
        return await RecoverAuditsCoreAsync(runRoot, normalizedQuarantine, enrolled, startup, hasLiveWorkers, ct).ConfigureAwait(false);
    }

    internal async Task<AuditSweep> RecoverAuditsUnderLeaseAsync(
        AuditRecoveryOwnershipLease heldLease, string quarantineRoot, ISecurityEventOutbox enrolled,
        bool startup, CancellationToken ct, Func<CancellationToken, Task<bool>>? hasLiveWorkers)
    {
        ArgumentNullException.ThrowIfNull(heldLease);
        ArgumentNullException.ThrowIfNull(enrolled);
        var (runRoot, normalizedQuarantine) = ValidateAuditRoots(quarantineRoot);
        if (!heldLease.OwnsRoots(runRoot, normalizedQuarantine))
            throw new InvalidOperationException("Held audit recovery ownership lease does not cover the configured roots.");
        return await RecoverAuditsCoreAsync(runRoot, normalizedQuarantine, enrolled, startup, hasLiveWorkers, ct).ConfigureAwait(false);
    }

    private (string RunRoot, string QuarantineRoot) ValidateAuditRoots(string quarantineRoot)
    {
        if (_coldRunRoot is null || !Path.IsPathFullyQualified(quarantineRoot))
            throw new InvalidOperationException("Audit recovery requires configured roots.");
        quarantineRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(quarantineRoot));
        var runRoot = Path.TrimEndingDirectorySeparator(_coldRunRoot);
        if (Path.GetPathRoot(runRoot) == runRoot || Path.GetPathRoot(quarantineRoot) == quarantineRoot
            || IsWithin(runRoot, quarantineRoot) || IsWithin(quarantineRoot, runRoot))
            throw new InvalidOperationException("Audit recovery requires separate private directories.");
        return (runRoot, quarantineRoot);
    }

    private async Task<AuditSweep> RecoverAuditsCoreAsync(string runRoot, string quarantineRoot,
        ISecurityEventOutbox enrolled, bool startup, Func<CancellationToken, Task<bool>>? hasLiveWorkers,
        CancellationToken ct)
    {
        await _auditSweep.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!HasUnlinkedAncestors(runRoot) || !HasUnlinkedAncestors(quarantineRoot))
                throw new IOException("Audit recovery roots are unavailable or linked.");
            if (startup)
            {
                if (hasLiveWorkers is null)
                    throw new InvalidOperationException("Startup audit recovery requires a live-worker probe.");
                if (await hasLiveWorkers(ct).ConfigureAwait(false))
                    throw new InvalidOperationException("Audit recovery cannot start while a worker process is running.");
            }
            int imported = 0, removed = 0, orphans = 0, deferred = 0, faults = 0, scratch = 0;
            Guid? after = null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = await PendingAuditsAsync(after, ct).ConfigureAwait(false);
                if (page.Kind != DispatchOutcomeKind.Acknowledged || page.Value is null)
                    return new(imported, removed, orphans, deferred, faults + 1);
                if (page.Value.Count == 0) break;
                foreach (var id in page.Value)
                {
                    ct.ThrowIfCancellationRequested();
                    after = id;
                    DispatchOutcome<WorkerAuditIngestOutcome> result;
                    try
                    {
                        result = await IngestFinishedAuditAsync(id, runRoot, quarantineRoot, enrolled, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        faults++;
                        continue;
                    }
                    if (result.Kind == DispatchOutcomeKind.Acknowledged && result.Value is { } outcome)
                    {
                        if (outcome.MayDeleteRunDirectory) imported++;
                        else faults++;
                    }
                    else if (result.Kind == DispatchOutcomeKind.Refused && result.Code == DispatchCodes.ProducersOutstanding)
                        deferred++;
                    else faults++;
                }
            }

            // A crash can leave a directory behind after the import committed. Read back
            // the recorded source before cleanup, including after an uncertain commit.
            foreach (var root in new[] { runRoot, quarantineRoot })
            {
                foreach (var directory in Directory.EnumerateDirectories(root))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var name = Path.GetFileName(directory);
                        if (root == runRoot && string.Equals(name, ColdWorkerLivenessRegistry.RegistryDirectoryName, StringComparison.Ordinal))
                            continue;
                        if (!HasUnlinkedAncestors(directory)) { faults++; continue; }
                        if (root == quarantineRoot && name.StartsWith(WorkerAuditIngestor.ScratchPrefix, StringComparison.Ordinal))
                        {
                            // A private spool copy a crash left behind. Before launches nothing can be using it.
                            if (!startup) continue;
                            Directory.Delete(directory, recursive: true);
                            scratch++;
                            continue;
                        }
                        var orphan = !WorkerSpoolReconciler.TryReadAttemptId(name, out var id);
                        if (!orphan)
                        {
                            var state = await ReadAuditDirectoryAsync(id, directory, quarantineRoot, ct).ConfigureAwait(false);
                            if (state.Kind != DispatchOutcomeKind.Acknowledged) { faults++; continue; }
                            if (state.Value == AuditDirectory.Imported)
                            {
                                var other = Path.Combine(root == runRoot ? quarantineRoot : runRoot, name);
                                if (Path.Exists(other) || new DirectoryInfo(other).LinkTarget is not null)
                                {
                                    faults++;
                                    continue;
                                }
                                if (!HasUnlinkedAncestors(directory)) { faults++; continue; }
                                Directory.Delete(directory, recursive: true);
                                if (root == quarantineRoot) File.Delete(directory + WorkerAuditIngestor.GapMarkerSuffix);
                                removed++;
                            }
                            orphan = state.Value == AuditDirectory.Unknown;
                        }
                        if (startup && root == runRoot && orphan && WorkerSpoolReconciler.HasSpool(directory))
                        {
                            if (!WorkerSpoolReconciler.QuarantineOrphan(directory, name, quarantineRoot, enrolled)) faults++;
                            orphans++;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        faults++;
                    }
                }
            }
            return new(imported, removed, orphans, deferred, faults, scratch);
        }
        finally
        {
            _auditSweep.Release();
        }
    }

    private static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool HasUnlinkedAncestors(string path) => AuditRecoveryOwnershipLease.HasUnlinkedAncestors(path);

    private enum AuditDirectory { Unknown, Retained, Imported }

    private Task<DispatchOutcome<AuditDirectory>> ReadAuditDirectoryAsync(Guid id, string source, string quarantineRoot, CancellationToken ct) =>
        RunAsync("READ", LockTarget.None, null, async tx =>
        {
            var key = id.ToString("N");
            var row = await ReadAttemptAsync(tx, key).ConfigureAwait(false);
            if (row is null) return Decision<AuditDirectory>.Accept(AuditDirectory.Unknown);
            if (row.Str("spool_node_id") != _coldNodeId || row.Str("spool_path") != ColdSpoolPath(key))
                return Decision<AuditDirectory>.Refuse(DispatchCodes.WrongTarget);
            var imported = row.Str("audit_status") is "complete as reported" or "GAP(worker_fault)"
                && row.Str("audit_quarantine_path") == Path.Combine(quarantineRoot, key)
                && row.Str("audit_source_path") == source
                && await IsLocallyRetiredForAuditAsync(tx, key, row.Str("phase"), row.Long("producer_set_closed")).ConfigureAwait(false);
            return Decision<AuditDirectory>.Accept(imported ? AuditDirectory.Imported : AuditDirectory.Retained);
        }, ct);
}
