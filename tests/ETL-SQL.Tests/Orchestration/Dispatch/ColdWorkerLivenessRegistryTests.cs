using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Verifies durable on-disk cold-worker liveness tracking: atomic write-before-launch,
/// real OS child process blocking and exit release, PID start-time mismatch handling,
/// folder-wide blocking across node identities, and fail-closed behavior on corrupt or leftover records.
/// </summary>
public sealed class ColdWorkerLivenessRegistryTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"etlsql-live-reg-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    private static Process StartSleepProcess()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell", ["-NoProfile", "-Command", "Start-Sleep 30"])
            : new ProcessStartInfo("sh", ["-c", "sleep 30"]);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        return Process.Start(psi)!;
    }

    [Fact]
    public async Task RealChildProcess_BlocksProbeUntilExited_ThenAllowsRecovery()
    {
        var registry = new ColdWorkerLivenessRegistry(_root);
        using var child = StartSleepProcess();
        try
        {
            var record = ColdWorkerLivenessRecord.FromProcess(
                "att-live",
                "node-a#1",
                Path.Combine(_root, "att-live"),
                child,
                OperatingSystem.IsWindows() ? "powershell.exe" : "sh");

            registry.RecordBeforeLaunch(record);

            // Same node reports live worker.
            Assert.True(await registry.HasLiveWorkerOnNodeAsync("node-a#1"));
            // Any live worker on the same folders blocks startup regardless of node identity.
            Assert.True(await registry.HasLiveWorkerOnNodeAsync("node-b#1"));

            // Combined probe fails closed while process runs.
            var probe = ColdHostLiveWorkerProbe.Create(null, null, registry, "node-a#1");
            Assert.True(await probe(default));

            child.Kill(entireProcessTree: true);
            child.WaitForExit();

            // Once exited, probe reports no live worker without deleting the record prematurely.
            Assert.False(await registry.HasLiveWorkerOnNodeAsync("node-a#1"));
            Assert.True(File.Exists(registry.GetRecordPath("att-live")));

            // Explicit removal after retirement leaves registry clean.
            registry.RemoveAfterRetirement("att-live");
            Assert.False(File.Exists(registry.GetRecordPath("att-live")));
        }
        finally
        {
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); } catch { }
        }
    }

    [Fact]
    public async Task PidStartTimeMismatch_IsTreatedAsGone()
    {
        var registry = new ColdWorkerLivenessRegistry(_root);
        using var self = Process.GetCurrentProcess();
        var staleRecord = new ColdWorkerLivenessRecord(
            "att-reused-pid",
            "node-a#1",
            Path.Combine(_root, "att-reused-pid"),
            self.Id,
            self.StartTime.ToUniversalTime().Ticks - TimeSpan.FromHours(1).Ticks,
            "etl-sql",
            OperatingSystem.IsLinux() ? (ColdWorkerLivenessRegistry.TryReadLinuxStartTicks(self.Id) ?? 100) + 12345 : null,
            OperatingSystem.IsLinux() ? (ColdWorkerLivenessRegistry.TryReadLinuxBootId() ?? "boot-id") : null,
            ColdWorkerLivenessRegistry.GetCurrentHostIdentity(),
            ColdWorkerLivenessRegistry.GetCurrentContainerIdentity());

        registry.RecordBeforeLaunch(staleRecord);
        Assert.False(await registry.HasLiveWorkerOnNodeAsync("node-a#1"));
    }

    [Fact]
    public async Task ForeignOrMissingHostOrContainerIdentity_FailsClosedAsLive()
    {
        var registry = new ColdWorkerLivenessRegistry(_root);
        var host = ColdWorkerLivenessRegistry.GetCurrentHostIdentity();
        var container = ColdWorkerLivenessRegistry.GetCurrentContainerIdentity();
        const int deadPid = 999999;
        var nowTicks = DateTimeOffset.UtcNow.Ticks;

        // Control: matching host & container with nonexistent PID is treated as gone.
        registry.RecordBeforeLaunch(new ColdWorkerLivenessRecord(
            "att-local-dead", "node-a#1", _root, deadPid, nowTicks, "etl-sql",
            HostIdentity: host, ContainerIdentity: container));
        Assert.False(await registry.HasAnyLiveWorkerAsync());
        registry.RemoveAfterRetirement("att-local-dead");

        // Different host -> fail closed even for a dead local PID.
        registry.RecordBeforeLaunch(new ColdWorkerLivenessRecord(
            "att-foreign-host", "node-a#1", _root, deadPid, nowTicks, "etl-sql",
            HostIdentity: "other-host:abc", ContainerIdentity: container));
        Assert.True(await registry.HasAnyLiveWorkerAsync());
        registry.RemoveAfterRetirement("att-foreign-host");

        // Different container -> fail closed even for a dead local PID.
        registry.RecordBeforeLaunch(new ColdWorkerLivenessRecord(
            "att-foreign-container", "node-a#1", _root, deadPid, nowTicks, "etl-sql",
            HostIdentity: host, ContainerIdentity: "container:other"));
        Assert.True(await registry.HasAnyLiveWorkerAsync());
        registry.RemoveAfterRetirement("att-foreign-container");

        // Missing host/container identity -> fail closed.
        registry.RecordBeforeLaunch(new ColdWorkerLivenessRecord(
            "att-missing-id", "node-a#1", _root, deadPid, nowTicks, "etl-sql"));
        Assert.True(await registry.HasAnyLiveWorkerAsync());
    }

    [Fact]
    public void LinuxContainerIdentity_DistinguishesContainersSharingHostnameAndCgroup()
    {
        var c1 = ColdWorkerLivenessRegistry.ComputeLinuxContainerIdentity(
            hasContainerMarker: true,
            pidNsTarget: "pid:[4026532841]",
            mntNsTarget: "mnt:[4026532842]",
            pid1StartTicks: 1000,
            mountInfo: null,
            cgroup: "0::/",
            machineName: "etlsql");

        var c1Repeat = ColdWorkerLivenessRegistry.ComputeLinuxContainerIdentity(
            hasContainerMarker: true,
            pidNsTarget: "pid:[4026532841]",
            mntNsTarget: "mnt:[4026532842]",
            pid1StartTicks: 1000,
            mountInfo: null,
            cgroup: "0::/",
            machineName: "etlsql");

        var c2 = ColdWorkerLivenessRegistry.ComputeLinuxContainerIdentity(
            hasContainerMarker: true,
            pidNsTarget: "pid:[4026532999]",
            mntNsTarget: "mnt:[4026533000]",
            pid1StartTicks: 1005,
            mountInfo: null,
            cgroup: "0::/",
            machineName: "etlsql");

        var host = ColdWorkerLivenessRegistry.ComputeLinuxContainerIdentity(
            hasContainerMarker: false,
            pidNsTarget: "pid:[4026531836]",
            mntNsTarget: "mnt:[4026531841]",
            pid1StartTicks: 1,
            mountInfo: null,
            cgroup: "0::/",
            machineName: "etlsql");

        var missingNs = ColdWorkerLivenessRegistry.ComputeLinuxContainerIdentity(
            hasContainerMarker: true,
            pidNsTarget: null,
            mntNsTarget: null,
            pid1StartTicks: null,
            mountInfo: null,
            cgroup: "0::/",
            machineName: "etlsql");

        Assert.Equal(c1, c1Repeat);
        Assert.NotEqual(c1, c2);
        Assert.NotEqual(c1, host);
        Assert.StartsWith("ephemeral:", missingNs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CorruptOrTempEntry_FailsClosedAsLive()
    {
        var registry = new ColdWorkerLivenessRegistry(_root);
        Directory.CreateDirectory(registry.RegistryDirectory);
        var corruptPath = Path.Combine(registry.RegistryDirectory, "att-corrupt.json");
        await File.WriteAllTextAsync(corruptPath, "{not-valid-json");

        Assert.True(await registry.HasLiveWorkerOnNodeAsync("node-a#1"));

        File.Delete(corruptPath);
        var tempPath = Path.Combine(registry.RegistryDirectory, "att-half.json.tmp");
        await File.WriteAllTextAsync(tempPath, "{}");
        Assert.True(await registry.HasLiveWorkerOnNodeAsync("node-a#1"));
    }

    [Fact]
    public async Task ProbeWithRegistryAndNoNodeId_FailsClosed()
    {
        var registry = new ColdWorkerLivenessRegistry(_root);
        var probe = ColdHostLiveWorkerProbe.Create(null, null, registry, nodeIncarnation: null);
        Assert.True(await probe(default));
    }

    [Fact]
    public void RecordBeforeLaunch_RejectsInvalidAttemptIdOrIncompleteFields()
    {
        var registry = new ColdWorkerLivenessRegistry(_root);
        Assert.Throws<ArgumentException>(() => registry.RecordBeforeLaunch(new ColdWorkerLivenessRecord(
            "../escape", "node-a#1", _root, 1234, DateTimeOffset.UtcNow.Ticks, "etl-sql")));
        Assert.Throws<ArgumentException>(() => registry.RecordBeforeLaunch(new ColdWorkerLivenessRecord(
            "att-1", "node-a#1", _root, 0, DateTimeOffset.UtcNow.Ticks, "etl-sql")));
    }
}
