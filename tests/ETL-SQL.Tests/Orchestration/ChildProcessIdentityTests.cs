using System.Text.Json.Nodes;
using ETL_SQL.Orchestrator.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

public class ChildProcessIdentityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "etlsql-child-identity-" + Guid.NewGuid().ToString("N"));
    private string Store => Path.Combine(_directory, "children.json");
    private static readonly ChildProcessTracker.OrchestratorProcessIdentity DeadOrchestrator = new(999_999, 100L);
    private readonly FakeFactory _factory = new();

    private ChildProcessTracker DeadOwnerTracker() => new(
        NullLogger<ChildProcessTracker>.Instance,
        Store,
        _factory,
        sweepCoalesceInterval: null,
        orchestratorIdentity: DeadOrchestrator,
        isOrchestratorAlive: (_, _) => false);

    private ChildProcessTracker RestartTracker() => new(
        NullLogger<ChildProcessTracker>.Instance,
        Store,
        _factory,
        sweepCoalesceInterval: null,
        orchestratorIdentity: new ChildProcessTracker.OrchestratorProcessIdentity(Environment.ProcessId, 200L),
        isOrchestratorAlive: (_, _) => false);

    [Theory]
    [InlineData("start")]
    [InlineData("executable")]
    [InlineData("owner")]
    [InlineData("legacy")]
    public void RestartDoesNotKillUnverifiedProcess(string mismatch)
    {
        DeadOwnerTracker().Register(123, "owned-script.etlsql");
        switch (mismatch)
        {
            case "start": _factory.Process.Identity = new(456, "worker"); break;
            case "executable": _factory.Process.Identity = new(123, "unrelated"); break;
            case "owner":
                var entries = JsonNode.Parse(File.ReadAllText(Store))!;
                entries[0]!["Owner"] = "another-service-account";
                File.WriteAllText(Store, entries.ToJsonString());
                break;
            case "legacy": File.WriteAllText(Store, "[{\"Pid\":123,\"ScriptPath\":\"legacy\"}]"); break;
        }
        RestartTracker().CleanupOrphans();
        Assert.Equal(0, _factory.Process.Kills);
        Assert.Equal("[]", File.ReadAllText(Store));
    }

    [Fact]
    public void RestartKillsOnlyMatchingRegisteredChild()
    {
        DeadOwnerTracker().Register(123, "owned-script.etlsql");
        RestartTracker().CleanupOrphans();
        Assert.Equal(1, _factory.Process.Kills);
        Assert.Equal("[]", File.ReadAllText(Store));
    }

    [Fact]
    public void FailedTerminationRetainsIdentityForRetry()
    {
        DeadOwnerTracker().Register(123, "owned-script.etlsql");
        _factory.Process.FailKill = true;
        RestartTracker().CleanupOrphans();
        Assert.Contains("StartedUtcTicks", File.ReadAllText(Store));
        _factory.Process.FailKill = false;
        RestartTracker().CleanupOrphans();
        Assert.Equal(1, _factory.Process.Kills);
    }

    [Fact]
    public void CleanupOrphans_LeavesJobsOfRunningOrchestratorAlone_AndKeepsEntries()
    {
        var orchA = new ChildProcessTracker.OrchestratorProcessIdentity(1001, 100L);
        var orchB = new ChildProcessTracker.OrchestratorProcessIdentity(1002, 200L);
        using var trackerA = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, _factory, null, orchA,
            isOrchestratorAlive: (pid, start) => pid == orchA.Pid && start == orchA.StartedUtcTicks);
        using var trackerB = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, _factory, null, orchB,
            isOrchestratorAlive: (pid, start) => pid == orchA.Pid && start == orchA.StartedUtcTicks);

        trackerA.Register(123, "running-job.etlsql");
        trackerB.CleanupOrphans();

        Assert.Equal(0, _factory.Process.Kills);
        var entries = JsonNode.Parse(File.ReadAllText(Store))!.AsArray();
        Assert.Single(entries);
        Assert.Equal(123, entries[0]!["Pid"]!.GetValue<int>());
        Assert.Equal(orchA.Pid, entries[0]!["OrchestratorPid"]!.GetValue<int>());
        Assert.Equal(orchA.StartedUtcTicks, entries[0]!["OrchestratorStartedUtcTicks"]!.GetValue<long>());
    }

    [Fact]
    public void CleanupOrphans_KillsDeadOrchestratorOrphan_WhileLeavingLiveSiblingOrchestratorAlone()
    {
        var orchDead = new ChildProcessTracker.OrchestratorProcessIdentity(2001, 100L);
        var orchLive = new ChildProcessTracker.OrchestratorProcessIdentity(2002, 200L);
        var orchStarting = new ChildProcessTracker.OrchestratorProcessIdentity(2003, 300L);
        var factory = new MultiFactory();
        var deadChild = factory.Add(123);
        var liveChild = factory.Add(456);

        bool IsAlive(int pid, long start) => pid == orchLive.Pid && start == orchLive.StartedUtcTicks;

        using var deadTracker = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, factory, null, orchDead, IsAlive);
        using var liveTracker = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, factory, null, orchLive, IsAlive);
        using var startingTracker = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, factory, null, orchStarting, IsAlive);

        deadTracker.Register(123, "orphaned.etlsql");
        liveTracker.Register(456, "active.etlsql");

        startingTracker.CleanupOrphans();

        Assert.Equal(1, deadChild.Kills);
        Assert.Equal(0, liveChild.Kills);
        var entries = JsonNode.Parse(File.ReadAllText(Store))!.AsArray();
        Assert.Single(entries);
        Assert.Equal(456, entries[0]!["Pid"]!.GetValue<int>());
        Assert.Equal(orchLive.Pid, entries[0]!["OrchestratorPid"]!.GetValue<int>());
    }

    [Fact]
    public void CleanupOrphans_TreatsReusedOrchestratorPidWithDifferentStartTimeAsDead()
    {
        var self = ChildProcessTracker.CurrentOrchestratorProcess();
        var staleIdentity = new ChildProcessTracker.OrchestratorProcessIdentity(
            self.Pid, self.StartedUtcTicks - TimeSpan.FromMinutes(10).Ticks);
        using var staleTracker = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, _factory, null, staleIdentity,
            isOrchestratorAlive: null);
        staleTracker.Register(123, "reused-pid-orphan.etlsql");

        using var starter = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, _factory, null, self,
            isOrchestratorAlive: null);
        starter.CleanupOrphans();

        Assert.Equal(1, _factory.Process.Kills);
        Assert.Equal("[]", File.ReadAllText(Store));
    }

    [Fact]
    public async Task TwoOrchestratorsInSameFolder_DoNotOverwriteEachOthersEntries()
    {
        var orchA = new ChildProcessTracker.OrchestratorProcessIdentity(3001, 100L);
        var orchB = new ChildProcessTracker.OrchestratorProcessIdentity(3002, 200L);
        var factory = new MultiFactory();
        for (int pid = 1000; pid < 1040; pid++)
            factory.Add(pid);

        using var trackerA = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, factory, sweepCoalesceInterval: TimeSpan.FromMinutes(1),
            orchA, isOrchestratorAlive: (_, _) => true);
        using var trackerB = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, factory, sweepCoalesceInterval: TimeSpan.FromMinutes(1),
            orchB, isOrchestratorAlive: (_, _) => true);

        await Task.WhenAll(
            Task.Run(() =>
            {
                for (int pid = 1000; pid < 1020; pid++)
                    trackerA.Register(pid, $"a-{pid}.etlsql");
            }),
            Task.Run(() =>
            {
                for (int pid = 1020; pid < 1040; pid++)
                    trackerB.Register(pid, $"b-{pid}.etlsql");
            }));

        var afterRegister = JsonNode.Parse(File.ReadAllText(Store))!.AsArray();
        Assert.Equal(40, afterRegister.Count);

        await Task.WhenAll(
            Task.Run(() =>
            {
                for (int pid = 1000; pid < 1020; pid++)
                    trackerA.Unregister(pid);
            }),
            Task.Run(() =>
            {
                for (int pid = 1020; pid < 1040; pid++)
                    trackerB.Unregister(pid);
            }));

        Assert.Equal("[]", File.ReadAllText(Store));
    }

    [Fact]
    public void Persist_RetriesTransientReadLock_AndPreservesSiblingEntries()
    {
        var orchA = new ChildProcessTracker.OrchestratorProcessIdentity(4001, 100L);
        var orchB = new ChildProcessTracker.OrchestratorProcessIdentity(4002, 200L);
        var factory = new MultiFactory();
        factory.Add(1001);
        factory.Add(2002);

        using var trackerA = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, factory, sweepCoalesceInterval: TimeSpan.FromMinutes(1),
            orchA, isOrchestratorAlive: (_, _) => true);
        using var trackerB = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, factory, sweepCoalesceInterval: TimeSpan.FromMinutes(1),
            orchB, isOrchestratorAlive: (_, _) => true);

        trackerA.Register(1001, "orch-a.etlsql");

        var attempts = 0;
        if (OperatingSystem.IsWindows())
        {
            FileStream? handle = new(Store, FileMode.Open, FileAccess.Read, FileShare.Delete);
            trackerB.ReadFileOverride = path =>
            {
                attempts++;
                try
                {
                    return File.ReadAllText(path);
                }
                catch (IOException)
                {
                    handle?.Dispose();
                    handle = null;
                    throw;
                }
            };
            try
            {
                trackerB.Register(2002, "orch-b.etlsql");
            }
            finally
            {
                handle?.Dispose();
            }
        }
        else
        {
            trackerB.ReadFileOverride = path =>
            {
                attempts++;
                if (attempts == 1) throw new IOException("simulated transient lock");
                return File.ReadAllText(path);
            };
            trackerB.Register(2002, "orch-b.etlsql");
        }

        Assert.True(attempts >= 2);
        var entries = JsonNode.Parse(File.ReadAllText(Store))!.AsArray();
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e!["Pid"]!.GetValue<int>() == 1001);
        Assert.Contains(entries, e => e!["Pid"]!.GetValue<int>() == 2002);
    }

    [Fact]
    public void Persist_AbortsWriteWhenStoreRemainsUnreadable_PreservingSiblingEntries()
    {
        var orchA = new ChildProcessTracker.OrchestratorProcessIdentity(4101, 100L);
        var orchB = new ChildProcessTracker.OrchestratorProcessIdentity(4102, 200L);
        var factory = new MultiFactory();
        factory.Add(1001);
        factory.Add(2002);

        using var trackerA = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, factory, sweepCoalesceInterval: TimeSpan.FromMinutes(1),
            orchA, isOrchestratorAlive: (_, _) => true);
        using var trackerB = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, factory, sweepCoalesceInterval: TimeSpan.FromMinutes(1),
            orchB, isOrchestratorAlive: (_, _) => true)
        {
            StoreReadRetryTimeout = TimeSpan.FromMilliseconds(150)
        };

        trackerA.Register(1001, "orch-a.etlsql");

        if (OperatingSystem.IsWindows())
        {
            using var handle = new FileStream(Store, FileMode.Open, FileAccess.Read, FileShare.Delete);
            trackerB.Register(2002, "orch-b.etlsql");
        }
        else
        {
            trackerB.ReadFileOverride = _ => throw new IOException("simulated lock");
            trackerB.Register(2002, "orch-b.etlsql");
        }

        var entries = JsonNode.Parse(File.ReadAllText(Store))!.AsArray();
        Assert.Single(entries);
        Assert.Equal(1001, entries[0]!["Pid"]!.GetValue<int>());
    }

    [Fact]
    public void Persist_ReplacesCorruptJsonStore_WithActiveEntries()
    {
        var orchB = new ChildProcessTracker.OrchestratorProcessIdentity(4202, 200L);
        var factory = new MultiFactory();
        factory.Add(2002);

        Directory.CreateDirectory(_directory);
        File.WriteAllText(Store, "{invalid-json");

        using var trackerB = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance, Store, factory, sweepCoalesceInterval: TimeSpan.FromMinutes(1),
            orchB, isOrchestratorAlive: (_, _) => true);

        trackerB.Register(2002, "orch-b.etlsql");

        var entries = JsonNode.Parse(File.ReadAllText(Store))!.AsArray();
        Assert.Single(entries);
        Assert.Equal(2002, entries[0]!["Pid"]!.GetValue<int>());
    }

    [Fact]
    public void Unregister_CoalescesSpillSweepsAcrossBurstWorkerExits()
    {
        var spillRootParent = Path.Combine(_directory, "spill-parent");
        Directory.CreateDirectory(spillRootParent);
        // On Unix only a folder that others can't write to is swept by its markers. The default depends on the account.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(spillRootParent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var deadMarkerDir1 = Path.Combine(spillRootParent, "dead-worker-1");
        Directory.CreateDirectory(deadMarkerDir1);
        File.WriteAllText(
            ETL_SQL.Core.Spill.SpillRootOwnership.MarkerPath(deadMarkerDir1),
            $"{Environment.MachineName}\n{int.MaxValue}\n0");

        using var tracker = new ChildProcessTracker(
            NullLogger<ChildProcessTracker>.Instance,
            Store,
            _factory,
            sweepCoalesceInterval: TimeSpan.FromSeconds(30))
        {
            SpillParentOverride = spillRootParent
        };

        // First Unregister runs an immediate sweep.
        tracker.Register(123, "job-1.etlsql");
        tracker.Unregister(123);
        Assert.Equal(1, tracker.SweepExecutionCount);
        Assert.False(Directory.Exists(deadMarkerDir1));

        // Additional exits inside the coalesce window mark one deferred sweep instead of scanning N times.
        var deadMarkerDir2 = Path.Combine(spillRootParent, "dead-worker-2");
        Directory.CreateDirectory(deadMarkerDir2);
        File.WriteAllText(
            ETL_SQL.Core.Spill.SpillRootOwnership.MarkerPath(deadMarkerDir2),
            $"{Environment.MachineName}\n{int.MaxValue}\n0");

        for (int i = 0; i < 5; i++)
        {
            tracker.Register(123, $"job-burst-{i}.etlsql");
            tracker.Unregister(123);
        }

        Assert.Equal(1, tracker.SweepExecutionCount);
        Assert.True(Directory.Exists(deadMarkerDir2));

        // Flushing the coalesced sweep performs a single follow-up scan for the entire burst.
        tracker.FlushCoalescedSweep();
        Assert.Equal(2, tracker.SweepExecutionCount);
        Assert.False(Directory.Exists(deadMarkerDir2));
    }

    [Fact]
    public void WorkerMemoryTracking_SeparatesAggregateFromUnaccountedExcess()
    {
        const long mb = 1024L * 1024L;
        var factory = new WeightedFactory();
        using var tracker = new ChildProcessTracker(NullLogger<ChildProcessTracker>.Instance, Store, factory);

        // PID 201 is backed by a 30 MB BufferManager reservation and currently uses 18 MB working set.
        factory.Add(201, workingSetBytes: 18 * mb);
        tracker.Register(201, "backed-within.etlsql", reservedMemoryBytes: 30 * mb, backedByBufferManager: true);

        // PID 202 is backed by 20 MB in BufferManager, with 26 MB working set (6 MB excess over grant).
        factory.Add(202, workingSetBytes: 26 * mb);
        tracker.Register(202, "backed-over.etlsql", reservedMemoryBytes: 20 * mb, backedByBufferManager: true);

        // PID 203 is unbacked with 15 MB working set.
        factory.Add(203, workingSetBytes: 15 * mb);
        tracker.Register(203, "unbacked.etlsql", reservedMemoryBytes: 0, backedByBufferManager: false);

        Assert.Equal((30 + 26 + 15) * mb, tracker.GetAggregateWorkerMemoryBytes());
        Assert.Equal((0 + 6 + 15) * mb, tracker.GetUnaccountedWorkerMemoryBytes());
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private sealed class WeightedFactory : ITrackedChildProcessFactory
    {
        private readonly Dictionary<int, WeightedProcess> _map = new();
        public void Add(int pid, long workingSetBytes) => _map[pid] = new WeightedProcess(pid, workingSetBytes);
        public ITrackedChildProcess Open(int pid) => _map[pid];

        private sealed class WeightedProcess(int pid, long workingSetBytes) : ITrackedChildProcess
        {
            public bool HasExited => false;
            public ChildProcessIdentity Identity { get; } = new(pid * 10L, $"worker-{pid}.exe");
            public long WorkingSetBytes => workingSetBytes;
            public void Kill() { }
            public void Dispose() { }
        }
    }

    private sealed class MultiFactory : ITrackedChildProcessFactory
    {
        private readonly Dictionary<int, FakeProcess> _map = new();
        public FakeProcess Add(int pid)
        {
            var process = new FakeProcess { Identity = new(pid, $"worker-{pid}.exe") };
            _map[pid] = process;
            return process;
        }
        public ITrackedChildProcess Open(int pid) => _map[pid];
    }

    private sealed class FakeFactory : ITrackedChildProcessFactory
    {
        public FakeProcess Process { get; } = new();
        public ITrackedChildProcess Open(int pid)
        {
            Assert.Equal(123, pid);
            return Process;
        }
    }

    private sealed class FakeProcess : ITrackedChildProcess
    {
        public ChildProcessIdentity Identity { get; set; } = new(123, "worker");
        public bool HasExited => false;
        public bool FailKill { get; set; }
        public int Kills { get; private set; }
        public void Kill()
        {
            if (FailKill) throw new UnauthorizedAccessException("Synthetic termination failure");
            Kills++;
        }
        public void Dispose() { }
    }
}
