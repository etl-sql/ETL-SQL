using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Multitenancy;

namespace ETL_SQL.App;

/// <summary>State for the single verified assignment in this sandbox process.</summary>
internal sealed class SandboxStateSession
{
    private SandboxWorkerState? _assignment;
    public AssignmentJobStateView View { get; private set; } = null!;

    public async Task<string> StartAsync(CancellationToken ct)
    {
        _assignment = await SandboxWorkerState.ReadSnapshotAsync(
            Path.Combine(SandboxIdentityEnvelope.WorkerDirectory, SandboxWorkerState.SnapshotFile), ct);
        View = new AssignmentJobStateView(_assignment.Snapshot);
        return _assignment.JobId;
    }

    public Task FinishAsync(CancellationToken ct) =>
        _assignment!.WriteResultAsync(Path.Combine(SandboxWorkerState.ResultDirectory, SandboxWorkerState.ResultFile), View, ct);
}

/// <summary>Trusted CLI bootstrap for an assignment-local, read-only sandbox identity mount.</summary>
internal static class SandboxWorkerIdentityLoader
{
    public static async Task<ExecutionIdentity?> ReadAsync(string scriptPath, byte[] sourceBytes,
        Action<TenantStorageCapability> acceptStorage, CancellationToken cancellationToken)
    {
        var required = Environment.GetEnvironmentVariable("ETLSQL_SANDBOX_IDENTITY_REQUIRED");
        if (required is null) return null;
        if (required != "1") throw new UnauthorizedAccessException("Invalid sandbox identity protocol requirement.");
        var file = new FileInfo(SandboxIdentityEnvelope.WorkerFile);
        if (!file.Exists || file.Length > SandboxIdentityEnvelope.MaximumBytes
            || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Required sandbox execution identity is missing or invalid.");
        await using var input = File.OpenRead(file.FullName);
        var envelope = await JsonSerializer.DeserializeAsync<SandboxIdentityEnvelope>(input, cancellationToken: cancellationToken)
            ?? throw new UnauthorizedAccessException("Required sandbox execution identity is empty.");
        if (!OperatingSystem.IsLinux() || scriptPath != "/workspace/input/job.etlsql"
            || (File.GetAttributes(scriptPath) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Invalid sandbox input path.");
        var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant();
        var identity = envelope.Validate(
            Environment.GetEnvironmentVariable("ETLSQL_SANDBOX_TENANT") ?? "",
            Environment.GetEnvironmentVariable("ETLSQL_SANDBOX_RUN") ?? "",
            Environment.GetEnvironmentVariable("ETLSQL_SANDBOX_ATTEMPT") ?? "", hash);

        acceptStorage(CreateStorage(envelope));
        return identity;
    }

    internal static TenantStorageCapability CreateStorage(SandboxIdentityEnvelope envelope)
    {
        // Keep the worker's outbox, caches and logs outside the script's writable roots.
        (string Name, string Root, TenantStorageAccess Access)[] mounts =
        [
            ("input", "/workspace/input", TenantStorageAccess.Read),
            ("output", "/workspace/output", TenantStorageAccess.All),
            ("scratch", "/workspace/scratch/work", TenantStorageAccess.All),
            ("checkpoint", "/workspace/scratch/checkpoints", TenantStorageAccess.All)
        ];
        var storage = TenantStorageCapability.FromServerAuthority(
            TenantContext.FromVerifiedCredential(envelope.TenantId), envelope.RunId, mounts);
        foreach (var mount in mounts)
        {
            if (storage.GetGrantRoot(mount.Name, mount.Access) != Path.GetFullPath(mount.Root))
                throw new UnauthorizedAccessException("Invalid sandbox storage mount.");
        }
        return storage;
    }
}
