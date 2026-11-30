using System.Text;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Services;
using ETL_SQL.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// SA05: sandbox metering producer isolation and replay evidence. The real scheduler runs two
/// tenants' jobs at once in real Standard-tier sandboxes; the ledger acknowledgement is lost so every
/// event is both written and outboxed; the Orchestrator then restarts over the same store, ledger and
/// outbox, replays the duplicates, and reconciles an attempt a crash left behind.
/// </summary>
/// <remarks>
/// Standard (runc) evidence: it proves metering partitioning, idempotent replay and payload hygiene
/// on a real runtime. It is not a hostile-tenant boundary result.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class DockerSandboxMeteringEvidenceTests : IAsyncLifetime
{
    private const string PoolId = "sandbox-pool";
    private const string Canary = "sa05-canary-7f3c9e1d";

    // Both scripts wait long enough to overlap, carry a value that must never reach metering, and
    // insert a different number of rows so a count that crossed tenants would show.
    private static string Script(int rows)
    {
        var values = string.Join(", ", Enumerable.Range(1, rows).Select(i => $"({i}, '{Canary}')"));
        return $"""
            DECLARE @Sa05Token VARCHAR(64);
            SET @Sa05Token = '{Canary}';
            CREATE TABLE #Sa05Probe (Id INT, Note VARCHAR(64));
            INSERT INTO #Sa05Probe VALUES {values};
            WAITFOR DELAY '00:00:03';
            PRINT 'sa05-done';
            """;
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql-sa05-{Guid.NewGuid():N}");

    public Task InitializeAsync() => Task.CompletedTask;

    [DockerStandardSandboxFact]
    public async Task InterleavedTenantsDuplicateDeliveriesAndARestartMeterEachAttemptOnceToItsOwnTenant()
    {
        var storePath = Path.Combine(_root, "orchestrator.db");
        var ledgerPath = Path.Combine(_root, "ledger.db");
        var outboxPath = Path.Combine(_root, "metering-outbox.db");
        Directory.CreateDirectory(_root);
        var store = new SQLiteJobHistoryStore(storePath);
        await store.InitializeAsync();
        var ledger = new RelationalTenantMeteringLedger(new SqliteOrchestratorDialect($"Data Source={ledgerPath}"));

        var jobA = await SaveJobAsync(store, "tenant-a", "sa05-a", Script(2));
        var jobB = await SaveJobAsync(store, "tenant-b", "sa05-b", Script(7));

        // Phase 1: every append is written, then its acknowledgement is lost, so the scheduler also
        // keeps the event in the outbox. The outbox is not drained before the restart.
        var lossy = new AcknowledgementLosingLedger(ledger);
        var first = Scheduler(store, lossy, new SqliteMeteringOutbox(outboxPath), pollSeconds: 3600);
        first.Start();
        Assert.True(await first.TriggerJobAsync(jobA.Id));
        Assert.True(await first.TriggerJobAsync(jobB.Id));
        await LoadAwareWait.UntilAsync(
            "both tenant attempts to finish",
            async _ => (await store.GetHistoryAsync(JobId.None, 100)).Count(row => row.Status != "RUNNING"),
            finished => finished >= 2,
            TimeSpan.FromMinutes(3));
        await first.StopAsync();

        var history = (await store.GetHistoryAsync(JobId.None, 100)).ToList();
        var runA = Assert.Single(history, row => row.JobName == "sa05-a");
        var runB = Assert.Single(history, row => row.JobName == "sa05-b");
        Assert.Equal("SUCCESS", runA.Status);
        Assert.Equal("SUCCESS", runB.Status);
        // Interleaved: each tenant's sandbox was running while the other's was.
        Assert.True(runA.StartTime < runB.EndTime && runB.StartTime < runA.EndTime,
            $"The two tenant attempts did not overlap: A {runA.StartTime:O}–{runA.EndTime:O}, B {runB.StartTime:O}–{runB.EndTime:O}.");
        Assert.Equal(2, await new SqliteMeteringOutbox(outboxPath).CountAsync());

        // A third attempt whose Orchestrator died mid-run: RUNNING, never completed, past the
        // maximum runtime by the time the restarted Orchestrator looks at it.
        var crashed = await store.LogJobStartAsync(jobA.Id);
        await AgeRunAsync(storePath, crashed, TimeSpan.FromHours(2));

        // Phase 2: the restarted Orchestrator. Healthy ledger, same files, prompt drain.
        var secondOutbox = new SqliteMeteringOutbox(outboxPath);
        var counting = new CountingLedger(ledger);
        var second = Scheduler(store, counting, secondOutbox, pollSeconds: 1);
        second.Start();
        await LoadAwareWait.UntilAsync(
            "the restarted Orchestrator to replay the outbox and meter the lost attempt",
            async _ => (Pending: await secondOutbox.CountAsync(),
                Lost: (await ledger.ListAsync(Tenant("tenant-a"))).Any(r => r.Event.SourceEventId == $"history-{crashed}")),
            state => state.Pending == 0 && state.Lost,
            TimeSpan.FromMinutes(1));
        await second.StopAsync();

        // Both completed attempts were delivered twice: written in phase 1, then replayed after the
        // restart. The ledger nonetheless holds one row per attempt.
        Assert.Equal(
            new[] { $"history-{runA.Id}", $"history-{runB.Id}" }.Order(),
            lossy.Appends.Order());
        Assert.Equal(
            new[] { $"history-{runA.Id}", $"history-{runB.Id}", $"history-{crashed}" }.Order(),
            counting.Appends.Order());

        var aRows = await ledger.ListAsync(Tenant("tenant-a"));
        var bRows = await ledger.ListAsync(Tenant("tenant-b"));
        Assert.Equal(
            new[] { $"history-{runA.Id}", $"history-{crashed}" }.Order(),
            aRows.Select(r => r.Event.SourceEventId).Order());
        Assert.Equal([$"history-{runB.Id}"], bRows.Select(r => r.Event.SourceEventId));
        Assert.All(aRows, r => Assert.Equal("tenant-a", r.TenantId));
        Assert.All(bRows, r => Assert.Equal("tenant-b", r.TenantId));

        // Partitioned counts: each tenant's metered rows are its own run's rows, nobody else's.
        var meteredA = aRows.Single(r => r.Event.SourceEventId == $"history-{runA.Id}").Event;
        var meteredB = bRows.Single().Event;
        Assert.Equal(TenantMeteringStatus.Succeeded, meteredA.Status);
        Assert.Equal(TenantMeteringStatus.Succeeded, meteredB.Status);
        Assert.Equal(runA.RowsProcessed, meteredA.Rows);
        Assert.Equal(runB.RowsProcessed, meteredB.Rows);
        Assert.NotEqual(meteredA.Rows, meteredB.Rows);
        Assert.Equal(1, meteredA.ConcurrencyUnits);
        Assert.Equal(1, meteredB.ConcurrencyUnits);
        Assert.True(meteredA.SandboxCpuMilliseconds > 0, "A completed sandbox attempt reports its CPU.");
        Assert.True(meteredB.SandboxCpuMilliseconds > 0, "A completed sandbox attempt reports its CPU.");
        // SA31: both are host-sampled cgroup values, so a multi-second run has a measured peak.
        Assert.True(meteredA.SandboxPeakMemoryBytes > 0, "The host measured tenant A's sandbox memory.");
        Assert.True(meteredB.SandboxPeakMemoryBytes > 0, "The host measured tenant B's sandbox memory.");

        // The lost attempt is recorded, invents nothing, and is not charged to anyone else.
        var lost = aRows.Single(r => r.Event.SourceEventId == $"history-{crashed}").Event;
        Assert.Equal(TenantMeteringStatus.Ambiguous, lost.Status);
        Assert.Equal(0, lost.Rows);
        Assert.Equal(0, lost.ConcurrencyUnits);
        Assert.Equal(0, lost.SandboxCpuMilliseconds);

        // No secret or script data anywhere metering persisted: not in the ledger, not in the outbox.
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { ledgerPath, outboxPath }
                     .SelectMany(path => new[] { path, path + "-wal" })
                     .Where(File.Exists))
        {
            var text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file));
            foreach (var forbidden in new[] { Canary, "Sa05Token", "Sa05Probe", "WAITFOR", "sa05-done", "sa05-a", "sa05-b" })
                Assert.False(text.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                    $"Metering storage '{Path.GetFileName(file)}' contains '{forbidden}'.");
        }
    }

    private static TenantContext Tenant(string tenant) => TenantContext.FromVerifiedCredential(tenant);

    private static async Task<JobDefinition> SaveJobAsync(SQLiteJobHistoryStore store, string tenant, string name, string script)
    {
        await store.SaveJobAsync(new JobDefinition(
            name, script, 1, "HOUR", null, null, SchedulerService.ManualOnlyNextRun,
            MaxRetries: 0, Options: "{\"SandboxProfile\":\"standard\"}", TenantId: tenant));
        return (await store.GetJobAsync(tenant, name))!;
    }

    private static async Task AgeRunAsync(string storePath, long historyId, TimeSpan age)
    {
        await using var connection = new SqliteConnection($"Data Source={storePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE job_history SET start_time = $start WHERE id = $id";
        command.Parameters.AddWithValue("$start", DateTime.Now.Subtract(age).ToString("O"));
        command.Parameters.AddWithValue("$id", historyId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private SchedulerService Scheduler(
        SQLiteJobHistoryStore store, ITenantMeteringLedger ledger, SqliteMeteringOutbox outbox, int pollSeconds)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orchestrator:DatabasePath"] = Path.Combine(_root, $"throttle-{Guid.NewGuid():N}.db"),
            ["Orchestrator:MaxJobRuntimeHours"] = "1"
        }).Build();
        var unsandboxed = new Mock<IScriptExecutor>(MockBehavior.Strict);
        var services = new ServiceCollection()
            .AddSingleton<ISandboxScheduledJobExecutor>(SandboxExecutor())
            .AddSingleton(unsandboxed.Object)
            .BuildServiceProvider();
        var delivery = new TenantMeteringDelivery(
            ledger, hostTenant: null, NullLogger.Instance, outbox,
            new MeteringOutboxOptions { PollIntervalSeconds = pollSeconds }, clock: null, jitter: () => 0);
        return new SchedulerService(
            services,
            store,
            NullLogger<SchedulerService>.Instance,
            new JobThrottle(Options.Create(new JobThrottleOptions { MaxConcurrentJobs = 4 }),
                NullLogger<JobThrottle>.Instance, configuration),
            configuration,
            new Mock<ISessionStateManager>().Object,
            new IdleCapacityMonitor(),
            ledger,
            meteringDelivery: delivery);
    }

    private SandboxScheduledJobExecutor SandboxExecutor()
    {
        var keys = Path.Combine(_root, "keys");
        Directory.CreateDirectory(keys);
        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            var key = Path.Combine(keys, $"{tenant}.key");
            if (!File.Exists(key))
                File.WriteAllBytes(key, System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));
        }

        var artifacts = new FileSystemImmutableSandboxArtifactStore(
            new ImmutableSandboxArtifactStoreOptions { RootPath = Path.Combine(_root, "artifacts") });
        var provider = new DockerSandboxExecutionProvider(new DockerSandboxExecutionOptions
        {
            Mode = DockerSandboxMode.Standard,
            Image = DockerSandboxEnvironment.Image,
            LocalImageId = DockerSandboxEnvironment.ImageId,
            Runtime = DockerSandboxEnvironment.StandardRuntime,
            HostPolicyVersion = "docker-runc-standard",
            SessionRoot = Path.Combine(_root, "sessions"),
            MachineKeyRoot = keys,
            Entrypoint = "/app/etl-sql"
        }, new ProcessSandboxCommandRunner(), artifacts);
        var tenantPolicy = new SandboxTenantAdmissionPolicy
        {
            DefaultProfile = "standard",
            AllowedProfiles = ["standard"],
            Weight = 1,
            MaxConcurrentAttempts = 2,
            MaxQueuedAttempts = 2
        };
        var policies = new SandboxWorkloadPolicyResolver(new SandboxWorkloadPolicyCatalog
        {
            Profiles = new Dictionary<string, SandboxExecutionProfile>
            {
                ["standard"] = new()
                {
                    PoolId = PoolId,
                    IsolationTier = SandboxIsolationTier.Standard,
                    Limits = new SandboxResourceLimits
                    {
                        MaxDuration = TimeSpan.FromMinutes(5),
                        MaxMemoryBytes = 512 * 1024 * 1024,
                        MaxScratchBytes = 32 * 1024 * 1024,
                        MaxProcesses = 64,
                        MaxCpuCores = 2,
                        MaxConnectorConcurrency = 8
                    }
                }
            },
            Tenants = new Dictionary<string, SandboxTenantAdmissionPolicy>
            {
                ["tenant-a"] = tenantPolicy,
                ["tenant-b"] = tenantPolicy
            }
        });
        return new SandboxScheduledJobExecutor(
            new SandboxScheduledJobExecutorOptions { PolicyVersion = "policy-v1", BindingVersion = "binding-v1" },
            new SandboxTenantContextResolver(null),
            policies,
            artifacts,
            new SandboxExecutionCoordinator(
                new FileSystemSandboxWorkspaceProvider(
                    new FileSystemSandboxWorkspaceOptions { RootPath = Path.Combine(_root, "workspaces") }),
                new FairShareSandboxAdmissionController(new SandboxAdmissionControllerOptions
                {
                    PoolCapacities = new Dictionary<string, int>(StringComparer.Ordinal) { [PoolId] = 4 }
                })),
            provider);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (!Directory.Exists(_root)) return Task.CompletedTask;
        // Sandboxes share this account's group, so everything they wrote here is removable; a
        // failure is a real leak.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    /// <summary>Writes every event, then reports failure, as if the acknowledgement was lost.</summary>
    private sealed class AcknowledgementLosingLedger(ITenantMeteringLedger inner) : ITenantMeteringLedger
    {
        private readonly List<string> _appends = [];

        public IReadOnlyList<string> Appends
        {
            get { lock (_appends) return _appends.ToArray(); }
        }

        public async Task AppendAsync(TenantContext tenant, TenantMeteringEvent usage, CancellationToken cancellationToken = default)
        {
            await inner.AppendAsync(tenant, usage, cancellationToken);
            lock (_appends) _appends.Add(usage.SourceEventId);
            throw new IOException("The ledger write committed, but its acknowledgement was lost.");
        }

        public Task<IReadOnlyList<TenantMeteringRecord>> ListAsync(TenantContext tenant, DateTimeOffset? fromUtc = null,
            int limit = 1000, CancellationToken cancellationToken = default) =>
            inner.ListAsync(tenant, fromUtc, limit, cancellationToken);
    }

    /// <summary>Records every event the restarted Orchestrator delivers.</summary>
    private sealed class CountingLedger(ITenantMeteringLedger inner) : ITenantMeteringLedger
    {
        private readonly List<string> _appends = [];

        public IReadOnlyList<string> Appends
        {
            get { lock (_appends) return _appends.ToArray(); }
        }

        public async Task AppendAsync(TenantContext tenant, TenantMeteringEvent usage, CancellationToken cancellationToken = default)
        {
            await inner.AppendAsync(tenant, usage, cancellationToken);
            lock (_appends) _appends.Add(usage.SourceEventId);
        }

        public Task<IReadOnlyList<TenantMeteringRecord>> ListAsync(TenantContext tenant, DateTimeOffset? fromUtc = null,
            int limit = 1000, CancellationToken cancellationToken = default) =>
            inner.ListAsync(tenant, fromUtc, limit, cancellationToken);
    }

    /// <summary>A loaded test host must not refuse the manual triggers this lane depends on.</summary>
    private sealed class IdleCapacityMonitor : INodeCapacityMonitor
    {
        public NodeCapacitySnapshot Capture() => new(
            WorkingSetBytes: 128 * 1024 * 1024,
            GcHeapBytes: 64 * 1024 * 1024,
            TotalAvailableMemoryBytes: 1024L * 1024 * 1024,
            MemoryLoadPercent: 10,
            ProcessCpuPercent: 1,
            ProcessorCount: Environment.ProcessorCount,
            IsOverloaded: false,
            CapturedAtUtc: DateTime.UtcNow);
    }
}
