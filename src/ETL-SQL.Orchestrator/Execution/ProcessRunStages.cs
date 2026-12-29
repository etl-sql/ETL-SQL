using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Multitenancy;

namespace ETL_SQL.Orchestrator.Execution;

/// <summary>
/// A one-shot run prepared before AUTH: its tenant partition, its worker memory reservation and its single-run
/// identity key. Nothing is staged and no process exists. Disposing it releases the reservation.
/// </summary>
internal sealed class PreparedProcessRun(
    string tenantPartition, long workerGrantBytes, IDisposable? workerReservation, string? identityKey) : IDisposable
{
    public string TenantPartition { get; } = tenantPartition;
    public long WorkerGrantBytes { get; } = workerGrantBytes;
    public bool BackedByBufferManager { get; } = workerReservation is not null;
    public string? IdentityKey { get; } = identityKey;

    public void Dispose() => workerReservation?.Dispose();
}

/// <summary>What a one-shot run observed of its child, for producer retirement.</summary>
internal sealed class ProcessRunObservation
{
    /// <summary>The child process was started.</summary>
    public bool ChildStarted { get; set; }

    /// <summary>The child's exit was confirmed: it ended, or it was killed and seen to have exited.</summary>
    public bool ChildExited { get; set; }

    /// <summary>The result came from the child's own envelope, not from its exit code alone.</summary>
    public bool EnvelopeRead { get; set; }
}

/// <summary>The run's protected directory, its staged script and its caller identity envelope.</summary>
internal sealed class StagedProcessRun(string runDirectory, string scriptFile) : IDisposable
{
    public string ScriptFile { get; } = scriptFile;
    public string? EnvelopeFile { get; private set; }
    /// <summary>Held while this process works on the run, so that no cleanup takes its folder.</summary>
    public IDisposable? Owner { get; set; }
    public Func<CancellationToken, Task<string>>? WriteEnvelope { get; set; }

    /// <summary>Writes the caller envelope again: a child that read it consumed it.</summary>
    public async Task RewriteEnvelopeAsync(CancellationToken cancellationToken)
    {
        if (WriteEnvelope is not null) EnvelopeFile = await WriteEnvelope(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        Owner?.Dispose();
        try
        {
            Directory.Delete(runDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort, as before: JobRunFolders.RemoveAbandoned removes it later.
            System.Diagnostics.Trace.TraceWarning($"Job run directory not deleted: {ex.GetType().Name}");
        }
    }
}

/// <summary>
/// A sandbox run prepared before AUTH: its tenant, its server policy and its sandbox admission. The admission is
/// handed to the coordinator when the run starts; one never handed over is released on disposal.
/// </summary>
internal sealed class PreparedSandboxRun(TenantContext tenant, ResolvedSandboxWorkloadPolicy policy, SandboxAdmissionLease admission)
    : IAsyncDisposable
{
    private SandboxAdmissionLease? _admission = admission;

    public TenantContext Tenant { get; } = tenant;
    public ResolvedSandboxWorkloadPolicy Policy { get; } = policy;

    /// <summary>Passes the admission to its new owner; a second call throws.</summary>
    public SandboxAdmissionLease HandOver() =>
        Interlocked.Exchange(ref _admission, null) ?? throw new InvalidOperationException("The sandbox admission was already handed over.");

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _admission, null) is { } unused) await unused.ReleaseAsync().ConfigureAwait(false);
    }
}
