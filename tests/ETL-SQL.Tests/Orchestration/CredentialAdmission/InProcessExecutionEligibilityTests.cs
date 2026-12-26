using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using ETL_SQL.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.CredentialAdmission;

/// <summary>
/// A job runs inside the service process only on a host declared one trusted domain, verified for
/// the run's own partition when it starts. Every in-process run goes through the adapter, so the
/// refusal covers every registration and fallback that selects it.
/// </summary>
public sealed class InProcessExecutionEligibilityTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etl-in-process-{Guid.NewGuid():N}");

    public InProcessExecutionEligibilityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static (string, string?)[] Declaration(string expires = "2027-01-31T00:00:00Z") =>
    [
        (TrustDomain.ModePath, "SingleTrusted"),
        (TrustDomain.CustodianPath, "ops-custodian"),
        (TrustDomain.ScopePath, "_unscoped"),
        (TrustDomain.ExpiresPath, expires),
        ("Orchestrator:RequireFederatedIdentity", "false"),
    ];

    private static ExecutionIdentity Tenant(string tenant) => new()
    {
        EffectiveUser = "synthetic",
        RealUser = "synthetic",
        IsAdmin = false,
        TenantId = tenant,
    };

    [Fact]
    public void AnUndeclaredHostIsNotEligible()
    {
        var decision = InProcessExecutionEligibility.Evaluate(Config(), null, Now);
        Assert.False(decision.IsEligible);
        Assert.Equal(TrustDomain.Reasons.Shared, decision.Reason);
        Assert.False(InProcessExecutionEligibility.Evaluate(null, null, Now).IsEligible);
    }

    [Fact]
    public void ADeclaredHostIsEligibleForItsOwnPartitionOnly()
    {
        var config = Config(Declaration());
        Assert.True(InProcessExecutionEligibility.Evaluate(config, null, Now).IsEligible);

        // Tenant count alone never makes a run eligible: another partition is refused.
        var tenant = InProcessExecutionEligibility.Evaluate(config, Tenant("tenant-a"), Now);
        Assert.False(tenant.IsEligible);
        Assert.Equal(TrustDomain.Reasons.RunOutsideScope, tenant.Reason);
    }

    [Fact]
    public void AnInvalidTenantIsNeverEligible()
    {
        var decision = InProcessExecutionEligibility.Evaluate(Config(Declaration()), Tenant("Not A Tenant"), Now);
        Assert.False(decision.IsEligible);
        Assert.Equal(InProcessExecutionEligibility.TenantInvalid, decision.Reason);
    }

    [Fact]
    public void AnExpiredDeclarationStopsTheNextRunWithoutARestart()
    {
        var services = new ServiceCollection().AddSingleton(Config(Declaration("2026-12-14T13:00:00Z"))).BuildServiceProvider();
        var adapter = new ScriptExecutorAdapter(services, new ETL_SQL.Core.CliContext(),
            new Moq.Mock<ETL_SQL.Common.ILogger>().Object, new Moq.Mock<ILineageCatalogStore>().Object);

        adapter.EnsureInProcessEligible(null, Now);
        var error = Assert.Throws<InvalidOperationException>(() => adapter.EnsureInProcessEligible(null, Now.AddHours(2)));
        Assert.Contains(TrustDomain.Reasons.Expired, error.Message);
        Assert.Contains("Jobs:UseProcessSpawning=true", error.Message);
    }

    private ServiceProvider Service(bool declared)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Orchestrator:DatabasePath"] = Path.Combine(_root, "orch.db"),
            ["Session:Root"] = Path.Combine(_root, "sessions"),
            ["Session:PersistenceDefault"] = "false",
        };
        return (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(declared ? TrustedLocalHost.Declared(settings) : settings);
    }

    [Fact]
    public async Task AJobOnAnUndeclaredHostNeverStartsInsideTheService()
    {
        await using var provider = Service(declared: false);
        var adapter = Assert.IsType<ScriptExecutorAdapter>(provider.GetRequiredService<IScriptExecutor>());
        try
        {
            var result = await adapter.ExecuteTextAsync("SELECT 1 AS ok;", Guid.NewGuid().ToString("N"), jobName: "Undeclared");
            Assert.False(result.Success);
            Assert.Contains("inside the service process", result.ErrorMessage);
            Assert.Contains(TrustDomain.Reasons.Shared, result.ErrorMessage);
            // Refused before any session or evaluator existed.
            Assert.Null(adapter.LastEvaluator);
        }
        finally
        {
            await adapter.DisposeAsync();
        }
    }

    private sealed class HealthyCapacity : ETL_SQL.Orchestrator.Scheduling.INodeCapacityMonitor
    {
        public ETL_SQL.Orchestrator.Scheduling.NodeCapacitySnapshot Capture() => new(1, 1, 1000, 1, 1, 1, false, DateTime.UtcNow);
    }

    /// <summary>#250: the scheduler, the real executor and the stored history agree on what a percentage divides by.</summary>
    [Fact]
    public async Task RepeatedIdenticalJobRunsStayWithinTheirOwnHistory()
    {
        await using var provider = Service(declared: true);
        var store = provider.GetRequiredService<IJobHistoryStore>();
        await store.InitializeAsync();
        var scheduler = new ETL_SQL.Orchestrator.Scheduling.SchedulerService(
            provider, store, Microsoft.Extensions.Logging.Abstractions.NullLogger<ETL_SQL.Orchestrator.Scheduling.SchedulerService>.Instance,
            provider.GetRequiredService<JobThrottle>(), provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<ETL_SQL.Core.Execution.ISessionStateManager>(), new HealthyCapacity());

        // 1 of 4 validated rows fails its rule, among far more rows that are only processed.
        static string Script(string rows) => $"""
            CREATE TABLE #other (Id INT);
            INSERT INTO #other (Id) VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12);
            SELECT Id INTO #copy FROM #other;
            CREATE TABLE #src (Id INT);
            INSERT INTO #src (Id) VALUES {rows};
            SELECT Id EXPECT NOT NULL ON FAILURE WARN INTO #clean FROM #src;
            ASSERT JOB Repeat (WARN_PERCENT WITHIN 0.05 OF HISTORICAL) ON FAILURE THROW;
            """;

        async Task<JobHistoryEntry> RunAsync(string rows, int expectedRuns)
        {
            var definition = new JobDefinition("Repeat", Script(rows), 1, "DAY", null, null, DateTime.UtcNow.AddDays(1), true, MaxRetries: 0);
            await store.SaveJobAsync(definition);
            var id = Assert.Single(await store.GetAllJobsAsync()).Id;
            // A run records its end before it gives up its place, and a trigger in between joins that run.
            await LoadAwareWait.UntilAsync(
                $"run {expectedRuns} to be accepted",
                async _ => await scheduler.TriggerJobWithOverridesAsync(id, null),
                result => result == ETL_SQL.Orchestrator.Scheduling.ManualTriggerResult.Accepted,
                TimeSpan.FromSeconds(60));
            var runs = await LoadAwareWait.UntilAsync(
                $"run {expectedRuns} to finish",
                async _ => (await store.GetHistoryForNameAsync(null, "Repeat", 50)).ToList(),
                all => all.Count == expectedRuns && all.All(r => r.EndTime != null),
                TimeSpan.FromSeconds(60));
            return runs.MaxBy(r => r.Id)!;
        }

        for (var run = 1; run <= 5; run++)
        {
            var entry = await RunAsync("(NULL), (2), (3), (4)", run);
            Assert.True(entry.Status == "SUCCESS", $"run {run}: {entry.ErrorMessage}");
            Assert.Equal((4L, 1L), (entry.RowsValidated, entry.RowsWarned));
            Assert.True(entry.RowsProcessed >= 20, $"processed {entry.RowsProcessed}");
        }

        // The assertion still catches a real change.
        var worse = await RunAsync("(NULL), (NULL), (3), (4)", 6);
        Assert.Equal("FAILURE", worse.Status);
        Assert.Contains("WARN_PERCENT", worse.ErrorMessage);

        // A run records its end before it is finished with the database, which Dispose deletes.
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task AJobWhoseHostSetsNoBatchSizeRunsWithTheConfiguredDefault()
    {
        await using var provider = Service(declared: true);
        var adapter = Assert.IsType<ScriptExecutorAdapter>(provider.GetRequiredService<IScriptExecutor>());
        try
        {
            var result = await adapter.ExecuteTextAsync(
                "CREATE TABLE #src (Id INT); INSERT INTO #src (Id) VALUES (1), (2);",
                Guid.NewGuid().ToString("N"), jobName: "BatchSize");

            Assert.True(result.Success, result.ErrorMessage);
            Assert.True(adapter.LastEvaluator!.BatchSize > 0);
        }
        finally
        {
            await adapter.DisposeAsync();
        }
    }

    [Fact]
    public async Task AJobReportsItsValidatedRowsApartFromTheRowsItProcessed()
    {
        await using var provider = Service(declared: true);
        var adapter = Assert.IsType<ScriptExecutorAdapter>(provider.GetRequiredService<IScriptExecutor>());
        try
        {
            var result = await adapter.ExecuteTextAsync("""
                CREATE TABLE #src (Id INT);
                INSERT INTO #src (Id) VALUES (NULL), (2), (3), (4);
                SELECT Id EXPECT NOT NULL ON FAILURE WARN INTO #clean FROM #src;
                """, Guid.NewGuid().ToString("N"), jobName: "Validated");

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(4, result.RowsValidated);
            Assert.Equal(1, result.RowsWarned);
            Assert.True(result.RowsProcessed > 4, $"processed {result.RowsProcessed}");
        }
        finally
        {
            await adapter.DisposeAsync();
        }
    }

    [Fact]
    public async Task AJobOnADeclaredHostRunsInsideTheService()
    {
        await using var provider = Service(declared: true);
        var adapter = Assert.IsType<ScriptExecutorAdapter>(provider.GetRequiredService<IScriptExecutor>());
        try
        {
            var result = await adapter.ExecuteTextAsync("SELECT 1 AS ok;", Guid.NewGuid().ToString("N"), jobName: "Declared");
            Assert.True(result.Success, result.ErrorMessage);

            // A tenant's run on the same host is still refused: the declaration covers one partition.
            var tenant = await adapter.ExecuteTextAsync("SELECT 1 AS ok;", Guid.NewGuid().ToString("N"),
                jobName: "Tenant", executionIdentity: Tenant("tenant-a"));
            Assert.False(tenant.Success);
            Assert.Contains(TrustDomain.Reasons.RunOutsideScope, tenant.ErrorMessage);
        }
        finally
        {
            await adapter.DisposeAsync();
        }
    }
}
