using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// #605: a scheduled run reads and saves the state of its own job on every way the Orchestrator runs a job. Without
/// the job's identity each run started from the beginning and loaded all rows again.
/// </summary>
public sealed class ScheduledJobStateTests : IDisposable
{
    private const string Script = """
        CREATE TABLE #s (id INT, ts INT); INSERT INTO #s VALUES (1, 10), (2, 20), (3, 30);
        SELECT id, ts INTO #o FROM #s WITH (WATERMARK = 'ts', KEY = 'k');
        DECLARE @n INT = (SELECT COUNT(*) FROM #o);
        SELECT SET_JOB_STATE('loaded', CAST(@n AS VARCHAR(9)));
        SELECT SET_JOB_STATE('runs', CAST(CAST(COALESCE(GET_JOB_STATE('runs'), '0') AS INT) + 1 AS VARCHAR(9)));
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etl-scheduled-state-{Guid.NewGuid():N}");

    public ScheduledJobStateTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        ProcessJobExecutor.ClearWarmRunnerPoolsForTests();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    public enum Route { InProcess, OneShot, Warm }

    private sealed class HealthyCapacity : INodeCapacityMonitor
    {
        public NodeCapacitySnapshot Capture() => new(1, 1, 1000, 1, 1, 1, false, DateTime.UtcNow);
    }

    private sealed class Host(ServiceProvider engine, ServiceProvider executors, IJobHistoryStore store, SchedulerService scheduler) : IAsyncDisposable
    {
        public async Task<JobId> SaveAsync(string name, string script)
        {
            await store.SaveJobAsync(new JobDefinition(name, script, 1, "DAY", null, null, DateTime.UtcNow.AddDays(1), true, MaxRetries: 0));
            return (await store.GetJobAsync(null, name))!.Id;
        }

        public Task<JobHistoryEntry> TriggerAsync(JobId job, string name, int expectedRuns) => FinishAsync(
            name, expectedRuns, async () => await scheduler.TriggerJobWithOverridesAsync(job, null) == ManualTriggerResult.Accepted);

        public Task<JobHistoryEntry> SubmitAsync(JobId job, string name, string script, int expectedRuns, bool managesJob = true) => FinishAsync(
            name, expectedRuns, async () => (await scheduler.RunRevisionAsync(job, script, null, null, managesJob)).Status == RevisionRunStatus.Accepted);

        private async Task<JobHistoryEntry> FinishAsync(string name, int expectedRuns, Func<Task<bool>> start)
        {
            // A run records its end before it gives up its place, so a start in between is refused.
            await LoadAwareWait.UntilAsync($"run {expectedRuns} to start", async _ => await start(), started => started, TimeSpan.FromSeconds(60));
            var runs = await LoadAwareWait.UntilAsync(
                $"run {expectedRuns} to finish",
                async _ => (await store.GetHistoryForNameAsync(null, name, 50)).ToList(),
                all => all.Count == expectedRuns && all.All(run => run.EndTime != null),
                TimeSpan.FromSeconds(90));
            return runs.MaxBy(run => run.Id)!;
        }

        public Task<string?> StateAsync(JobId job, string key) => store.GetJobStateAsync(job, key);

        public async ValueTask DisposeAsync()
        {
            await scheduler.StopAsync();
            await executors.DisposeAsync();
            await engine.DisposeAsync();
        }
    }

    private async Task<Host> StartAsync(Route route)
    {
        var engine = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(TrustedLocalHost.Declared(new Dictionary<string, string?>
        {
            ["Orchestrator:DatabasePath"] = Path.Combine(_root, "orch.db"),
            ["Session:Root"] = Path.Combine(_root, "sessions"),
            ["Session:PersistenceDefault"] = "false",
        }));
        var configuration = engine.GetRequiredService<IConfiguration>();
        var store = engine.GetRequiredService<IJobHistoryStore>();
        await store.InitializeAsync();

        var executors = new ServiceCollection().AddTransient(_ => route == Route.InProcess
            ? engine.GetRequiredService<IScriptExecutor>()
            : new ProcessJobExecutor(
                Options.Create(new ProcessJobExecutorOptions
                {
                    ExecutablePath = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ETL-SQL.exe" : "ETL-SQL"),
                    TimeoutSeconds = 60,
                    UseWarmRunner = route == Route.Warm,
                    WarmRunnerPoolSize = 1
                }),
                new ChildProcessTracker(NullLogger<ChildProcessTracker>.Instance, Path.Combine(_root, "child-pids.json")),
                NullLogger<ProcessJobExecutor>.Instance, configuration)).BuildServiceProvider();
        var scheduler = new SchedulerService(
            executors, store, NullLogger<SchedulerService>.Instance, engine.GetRequiredService<JobThrottle>(), configuration,
            engine.GetRequiredService<ISessionStateManager>(), new HealthyCapacity());
        return new Host(engine, executors, store, scheduler);
    }

    [Theory]
    [InlineData(Route.InProcess)]
    [InlineData(Route.OneShot)]
    [InlineData(Route.Warm)]
    public async Task AScheduledJobContinuesFromItsOwnLastRun(Route route)
    {
        await using var host = await StartAsync(route);
        var job = await host.SaveAsync("Load", Script);
        var other = await host.SaveAsync("Other", Script);

        var first = await host.TriggerAsync(job, "Load", 1);
        Assert.True(first.Status == "SUCCESS", first.ErrorMessage);
        Assert.Equal(("30", "3", "1"), (await host.StateAsync(job, "k"), await host.StateAsync(job, "loaded"), await host.StateAsync(job, "runs")));

        var second = await host.TriggerAsync(job, "Load", 2);
        Assert.True(second.Status == "SUCCESS", second.ErrorMessage);
        Assert.Equal(("30", "0", "2"), (await host.StateAsync(job, "k"), await host.StateAsync(job, "loaded"), await host.StateAsync(job, "runs")));

        // Another job with the same key has its own state.
        Assert.Null(await host.StateAsync(other, "k"));
        await host.TriggerAsync(other, "Other", 1);
        Assert.Equal("3", await host.StateAsync(other, "loaded"));
    }

    [Theory]
    [InlineData(Route.InProcess)]
    [InlineData(Route.OneShot)]
    [InlineData(Route.Warm)]
    public async Task AFailedScheduledRunSavesNothing(Route route)
    {
        await using var host = await StartAsync(route);
        var job = await host.SaveAsync("Load", Script + " SELECT 1/0;");

        Assert.Equal("FAILURE", (await host.TriggerAsync(job, "Load", 1)).Status);

        Assert.Null(await host.StateAsync(job, "k"));
        Assert.Null(await host.StateAsync(job, "runs"));
    }

    /// <summary>A pipeline that is run from the Portal loads real rows, so it continues from the pipeline's own state.</summary>
    [Fact]
    public async Task ASubmittedPipelineRunUsesTheStateOfThePipeline()
    {
        await using var host = await StartAsync(Route.InProcess);
        var job = await host.SaveAsync("PIPELINE:1", Script);

        await host.TriggerAsync(job, "PIPELINE:1", 1);
        var run = await host.SubmitAsync(job, "PIPELINE:1", Script, 2);

        Assert.True(run.Status == "SUCCESS", run.ErrorMessage);
        Assert.Equal(("0", "2"), (await host.StateAsync(job, "loaded"), await host.StateAsync(job, "runs")));
    }

    /// <summary>
    /// Own text without MANAGE does not reach the state on any way a job runs, and neither the refusal nor the values
    /// of that failed run stay in a warm process for the next job.
    /// </summary>
    [Theory]
    [InlineData(Route.InProcess)]
    [InlineData(Route.OneShot)]
    [InlineData(Route.Warm)]
    public async Task OwnTextWithoutManageDoesNotReachTheState(Route route)
    {
        await using var host = await StartAsync(route);
        var job = await host.SaveAsync("PIPELINE:1", Script);
        var other = await host.SaveAsync("Other", Script);
        await host.TriggerAsync(job, "PIPELINE:1", 1);

        string[] refused =
        [
            "CREATE TABLE #s (id INT, ts INT); INSERT INTO #s VALUES (9, 99); SELECT id, ts INTO #o FROM #s WITH (WATERMARK = 'ts', KEY = 'k');",
            "PARALLEL BEGIN SELECT SET_JOB_STATE('k', '99'); SELECT 1; END",
            "SELECT GET_JOB_STATE('k') AS v;",
        ];
        var runs = 1;
        foreach (var script in refused)
        {
            var run = await host.SubmitAsync(job, "PIPELINE:1", script, ++runs, managesJob: false);
            Assert.Equal("FAILURE", run.Status);
            Assert.Contains("without MANAGE permission", run.ErrorMessage);
            Assert.Contains("job 'PIPELINE:1'", run.ErrorMessage);
            Assert.Equal("30", await host.StateAsync(job, "k"));
        }

        await host.TriggerAsync(other, "Other", 1);
        Assert.Equal(("30", "3", "1"), (await host.StateAsync(other, "k"), await host.StateAsync(other, "loaded"), await host.StateAsync(other, "runs")));

        // The text that the job stores was approved by a caller with MANAGE.
        var approved = await host.SubmitAsync(job, "PIPELINE:1", Script, ++runs, managesJob: false);
        Assert.True(approved.Status == "SUCCESS", approved.ErrorMessage);
        Assert.Equal(("0", "2"), (await host.StateAsync(job, "loaded"), await host.StateAsync(job, "runs")));
    }

    /// <summary>A warm process runs one job after another. What a failed run had set must not reach the next job.</summary>
    [Fact]
    public async Task AFailedRunLeavesNothingInAWarmProcessForTheNextJob()
    {
        await using var host = await StartAsync(Route.Warm);
        var failing = await host.SaveAsync("Failing", Script + " SELECT 1/0;");
        var next = await host.SaveAsync("Next", Script);

        Assert.Equal("FAILURE", (await host.TriggerAsync(failing, "Failing", 1)).Status);
        var run = await host.TriggerAsync(next, "Next", 1);

        Assert.True(run.Status == "SUCCESS", run.ErrorMessage);
        Assert.Equal(("30", "3", "1"), (await host.StateAsync(next, "k"), await host.StateAsync(next, "loaded"), await host.StateAsync(next, "runs")));
        Assert.Null(await host.StateAsync(failing, "k"));
    }

    [Fact]
    public async Task ARunThatIsNotAJobHasNoJobState()
    {
        await using var engine = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(TrustedLocalHost.Declared(new Dictionary<string, string?>
        {
            ["Orchestrator:DatabasePath"] = Path.Combine(_root, "orch.db"),
            ["Session:Root"] = Path.Combine(_root, "sessions"),
        }));
        var store = engine.GetRequiredService<IJobHistoryStore>();
        await store.InitializeAsync();
        await store.SaveJobAsync(new JobDefinition("Load", Script, 1, "DAY", null, null, DateTime.UtcNow.AddDays(1), true));

        var result = await engine.GetRequiredService<IScriptExecutor>().ExecuteTextAsync(Script, Guid.NewGuid().ToString("N"), jobName: "Load");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(await store.GetJobStatesAsync());
    }
}
