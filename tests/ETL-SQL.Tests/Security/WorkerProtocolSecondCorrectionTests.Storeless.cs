using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// a hosted worker has no orchestration store. Its services hold
/// refusals where the store-backed services were, nothing can construct a store once the worker denies them, and the
/// job's state is the assignment's snapshot plus the run's own changes.
/// </summary>
public sealed partial class WorkerProtocolSecondCorrectionTests
{
    private static readonly WorkerJobState StorelessState = WorkerJobState.Create(4, [new("watermark", "2026-12-16"), new("empty", "")]);

    [Fact]
    public async Task SandboxStateRoundTripBindsChangesToTheOriginalRun()
    {
        var parent = new SandboxWorkerState(StateJobId, Guid.NewGuid(), StorelessState);
        var input = Path.Combine(_dir, "state.json");
        var result = Path.Combine(_dir, "result.json");
        await parent.WriteSnapshotAsync(input, default);
        var worker = await SandboxWorkerState.ReadSnapshotAsync(input, default);
        var provider = WorkerProvider(worker.Snapshot);
        var evaluator = AssignedEvaluator(provider);
        Assert.Equal("2026-12-16", await ScalarAsync(evaluator, "GET_JOB_STATE('watermark')"));
        await evaluator.Evaluate(new Lexer("SELECT SET_JOB_STATE('watermark', '2026-12-17');").TokenizeToScript());
        await evaluator.Evaluate(new Lexer("""
            CREATE TABLE #source (id INT);
            INSERT INTO #source VALUES (1), (2);
            SELECT id INTO #loaded FROM #source WITH (WATERMARK = 'id', KEY = 'last_id');
            """).TokenizeToScript());
        var view = Assert.IsType<AssignmentJobStateView>(provider.GetRequiredService<IAssignedJobState>());
        await worker.WriteResultAsync(result, view, default);
        var change = await parent.ReadResultAsync(result, default);
        Assert.Equal(4, change.BaseRevision);
        Assert.Equal([new WorkerJobStateEntry("last_id", "2"), new WorkerJobStateEntry("watermark", "2026-12-17")], change.Set);
        var next = AssignedEvaluator(WorkerProvider(WorkerJobState.Create(5, change.Set)));
        await next.Evaluate(new Lexer("""
            CREATE TABLE #source (id INT);
            INSERT INTO #source VALUES (1), (2), (3);
            SELECT id INTO #loaded FROM #source WITH (WATERMARK = 'id', KEY = 'last_id');
            SELECT id FROM #loaded;
            """).TokenizeToScript());
        Assert.Equal(3m, Convert.ToDecimal(Assert.Single(next.LastResult!.Rows)["id"]));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            (parent with { Assignment = Guid.NewGuid() }).ReadResultAsync(result, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            (parent with { JobId = "different" }).ReadResultAsync(result, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            (parent with { Snapshot = WorkerJobState.Create(5, []) }).ReadResultAsync(result, default));
    }

    private IServiceProvider WorkerProvider(WorkerJobState? state)
    {
        var assignment = HostAssignment(Path.Combine(_dir, "c2-provider-" + Guid.NewGuid().ToString("N"), "run"));
        return DependencyInjectionSetup.BuildWorkerServiceProvider(WorkerContractConfiguration.Build(assignment.Configuration), state);
    }

    private Evaluator AssignedEvaluator(IServiceProvider provider)
    {
        var evaluator = provider.GetRequiredService<Evaluator>();
        evaluator.JobId = JobId.From(StateJobId);
        var script = Path.Combine(_dir, "c2-eval-" + Guid.NewGuid().ToString("N"), "job.etlsql");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "SELECT 1;");
        evaluator.CurrentScriptPath = script;
        return evaluator;
    }

    private static async Task<object?> ScalarAsync(Evaluator evaluator, string expression)
    {
        await evaluator.Evaluate(new Lexer($"SELECT {expression} AS Result;").TokenizeToScript());
        return evaluator.LastResult!.Rows.Single()["Result"];
    }

    // ── no store can be constructed once denied ──────────────────────────────────────────────────

    [Fact]
    public void C2_OnceDeniedNoOrchestrationStoreDialectOrFactoryCanBeConstructed()
    {
        var path = Path.Combine(_dir, "c2-guard", "orchestrator.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var configuration = new ConfigurationBuilder().Build();
        // Built before the denial, so the store's own constructor is what refuses.
        var dialect = new SqliteOrchestratorDialect($"Data Source={path}");
        var constructions = new (string Name, Func<object> Construct)[]
        {
            ("sqlite dialect", () => new SqliteOrchestratorDialect($"Data Source={path}")),
            ("postgres dialect", () => new NpgsqlOrchestratorDialect("Host=localhost;Database=none")),
            ("store", () => new SQLiteJobHistoryStore(path)),
            ("relational store", () => new RelationalJobHistoryStore(dialect)),
            ("factory", () => new OrchestratorStoreFactory(configuration)),
            ("sqlite dispatch provider", () => new SqliteDispatchStoreProvider($"Data Source={path}")),
            ("postgres dispatch provider", () => new PostgresDispatchStoreProvider("Host=localhost;Database=none")),
        };
        foreach (var (_, construct) in constructions)
            Assert.NotNull(construct());

        OrchestrationStoreGuard.DenyInThisProcess();
        try
        {
            foreach (var (name, construct) in constructions)
            {
                var denied = Assert.Throws<OrchestrationStoreDeniedException>(construct);
                Assert.True(denied.StoreType is not null, name);
            }
        }
        finally
        {
            OrchestrationStoreGuard.AllowForTests();
        }
    }

    // ── the worker's services ────────────────────────────────────────────────────────────────────

    [Fact]
    public void C2_TheWorkersServicesBuildTheEngineWithoutConstructingAStore()
    {
        OrchestrationStoreGuard.DenyInThisProcess();
        try
        {
            var provider = WorkerProvider(StorelessState);
            // Every statement handler is constructed with the engine: none may reach a store.
            Assert.NotNull(provider.GetRequiredService<Evaluator>());
            Assert.NotEmpty(provider.GetServices<IStatementHandler>());

            foreach (var type in WorkerStorelessServices.RefusedServices)
                Assert.IsAssignableFrom<WorkerStoreRefusal>(provider.GetRequiredService(type));
            foreach (var type in WorkerStorelessServices.RemovedServices)
                Assert.Null(provider.GetService(type));
            Assert.IsType<AssignmentJobStateView>(provider.GetRequiredService<IAssignedJobState>());
        }
        finally
        {
            OrchestrationStoreGuard.AllowForTests();
        }
    }

    [Fact]
    public async Task C2_EveryUseOfAStoreBackedServiceRefuses()
    {
        var provider = WorkerProvider(null);

        var jobs = provider.GetRequiredService<IJobHistoryStore>();
        var refused = await Assert.ThrowsAsync<WorkerStoreUnavailableException>(() => jobs.GetJobStateAsync(JobId.From(StateJobId), "k"));
        Assert.Equal(typeof(IJobHistoryStore), refused.Service);
        Assert.Throws<WorkerStoreUnavailableException>(() => provider.GetRequiredService<IJobManager>().KillJob(1));
        await Assert.ThrowsAsync<WorkerStoreUnavailableException>(() =>
            provider.GetRequiredService<IBundleStore>().GetLatestVersionAsync("bundle"));
        Assert.Null(provider.GetService<IAssignedJobState>());
    }

    [Fact]
    public void C2_TheAssertionRefusesAnyRegistrationThatCouldProduceAStore()
    {
        var path = Path.Combine(_dir, "c2-assert", "orchestrator.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var withStore = Storeless();
        withStore.AddSingleton<object>(new SQLiteJobHistoryStore(path));
        Assert.Throws<InvalidOperationException>(() => WorkerStorelessServices.Assert(withStore));

        var withStoreType = Storeless();
        withStoreType.AddSingleton<object, SQLiteJobHistoryStore>();
        Assert.Throws<InvalidOperationException>(() => WorkerStorelessServices.Assert(withStoreType));

        var withDialect = Storeless();
        withDialect.AddSingleton<IOrchestratorStoreDialect>(new SqliteOrchestratorDialect($"Data Source={path}"));
        Assert.Throws<InvalidOperationException>(() => WorkerStorelessServices.Assert(withDialect));

        var withRemoved = Storeless();
        withRemoved.AddSingleton<IOrchestratorStoreFactory>(new OrchestratorStoreFactory(new ConfigurationBuilder().Build()));
        Assert.Throws<InvalidOperationException>(() => WorkerStorelessServices.Assert(withRemoved));

        var withSecondJobStore = Storeless();
        withSecondJobStore.AddSingleton<IJobHistoryStore>(new SQLiteJobHistoryStore(path));
        Assert.Throws<InvalidOperationException>(() => WorkerStorelessServices.Assert(withSecondJobStore));

        WorkerStorelessServices.Assert(Storeless());

        static ServiceCollection Storeless()
        {
            var services = new ServiceCollection();
            WorkerStorelessServices.Apply(services, null);
            return services;
        }
    }

    // ── the job's state is the assignment's ──────────────────────────────────────────────────────

    [Fact]
    public async Task C2_GetJobStateReadsTheSnapshotThenTheRunsOwnChanges()
    {
        var provider = WorkerProvider(StorelessState);
        var evaluator = AssignedEvaluator(provider);

        Assert.Equal("2026-12-16", await ScalarAsync(evaluator, "GET_JOB_STATE('watermark')"));
        Assert.Null(await ScalarAsync(evaluator, "GET_JOB_STATE('absent')"));

        await evaluator.Evaluate(new Lexer("SELECT SET_JOB_STATE('watermark', '2026-12-17');").TokenizeToScript());

        Assert.Equal("2026-12-17", await ScalarAsync(evaluator, "GET_JOB_STATE('watermark')"));
        var view = provider.GetRequiredService<IAssignedJobState>();
        Assert.Equal([new KeyValuePair<string, string?>("watermark", "2026-12-17")], view.Changes);
        Assert.Equal(4, view.BaseRevision);
        // The state never went to a local state file either.
        Assert.False(File.Exists(Path.ChangeExtension(evaluator.CurrentScriptPath!, ".etlstate")));
        Assert.False(File.Exists(evaluator.CurrentScriptPath + ".etlstate.json"));
    }

    [Fact]
    public async Task C2_AFailedRunRecordsNoChange()
    {
        var provider = WorkerProvider(StorelessState);
        var evaluator = AssignedEvaluator(provider);

        await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(new Lexer(
            "SELECT SET_JOB_STATE('watermark', '2026-12-17');\nSELECT 1/0;").TokenizeToScript()));

        Assert.Empty(provider.GetRequiredService<IAssignedJobState>().Changes);
        Assert.Equal("2026-12-16", await ScalarAsync(evaluator, "GET_JOB_STATE('watermark')"));
    }

    [Fact]
    public async Task C2_WatermarksReadPendingThenSessionThenSnapshotThenInitial()
    {
        var evaluator = AssignedEvaluator(WorkerProvider(StorelessState));
        WatermarkConfig Config(string key) => new("updated_at", key, "1900-01-01", Inclusive: false, StateKey: key);

        Assert.Equal("2026-12-16", await WatermarkManager.GetCurrentWatermarkAsync(Config("watermark"), evaluator));
        // An empty snapshot value is no watermark, as an empty stored value was.
        Assert.Equal("1900-01-01", await WatermarkManager.GetCurrentWatermarkAsync(Config("empty"), evaluator));
        Assert.Equal("1900-01-01", await WatermarkManager.GetCurrentWatermarkAsync(Config("absent"), evaluator));

        evaluator.SessionJobState["watermark"] = "session";
        Assert.Equal("session", await WatermarkManager.GetCurrentWatermarkAsync(Config("watermark"), evaluator));
        evaluator.PendingJobStateUpdates["watermark"] = "pending";
        Assert.Equal("pending", await WatermarkManager.GetCurrentWatermarkAsync(Config("watermark"), evaluator));
    }

    [Fact]
    public void C2_TheViewKeepsTheSnapshotAndRecordsChangesInOrder()
    {
        var view = new AssignmentJobStateView(StorelessState);

        view.Record("z", "1");
        view.Record("watermark", null);
        view.Record("z", "2");

        Assert.True(view.TryGet("watermark", out var changed));
        Assert.Null(changed);
        Assert.True(view.TryGet("empty", out var unchanged));
        Assert.Equal("", unchanged);
        Assert.False(view.TryGet("absent", out _));
        Assert.Equal([new KeyValuePair<string, string?>("z", "2"), new KeyValuePair<string, string?>("watermark", null)], view.Changes);
        Assert.Throws<ArgumentException>(() => view.Record("", "x"));
    }

    // ── end to end, in a worker process ──────────────────────────────────────────────────────────

    private async Task<int?> RunAssignedAsync(string name, string script, WorkerJobState? state) =>
        (await DriveAssignedAsync(name, script, state)).ExitCode;

    private async Task<(int? ExitCode, string Output)> DriveAssignedAsync(string name, string script, WorkerJobState? state,
        IReadOnlyList<WorkerConfigurationLayer>? layers = null)
    {
        var runDirectory = Path.Combine(_dir, name, "run");
        Directory.CreateDirectory(runDirectory);
        var path = Path.Combine(runDirectory, "job.etlsql");
        var bytes = System.Text.Encoding.UTF8.GetBytes(script);
        File.WriteAllBytes(path, bytes);
        var assignment = WorkerAssignmentFactory.Create(Route(path, bytes) with { JobId = state is null ? null : StateJobId, State = state },
            Context() with { Layers = layers ?? [] }, DateTimeOffset.UtcNow);
        var drive = await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment));
        Assert.Equal(["hello", "accepted", "result"], drive.Frames);
        var result = WorkerReportFrame.Parse(drive.Bodies![2]);
        return (result.ExitCode, drive.Stdout + "\n" + drive.Stderr + "\n" + result.EnvelopeJson);
    }

    [Fact]
    public async Task C2_AWorkerRunReadsItsAssignmentsSnapshot()
    {
        const string script = "ASSERT (SELECT GET_JOB_STATE('watermark')) = '2026-12-16', 'state-not-from-snapshot';\n";

        Assert.Equal(0, await RunAssignedAsync("c2-e2e-match", script, StorelessState));
        // The same script fails its assertion against another snapshot, so the assertion is what decided.
        var (exitCode, output) = await DriveAssignedAsync("c2-e2e-other", script, WorkerJobState.Create(4, [new("watermark", "2027-01-01")]));
        Assert.NotEqual(0, exitCode);
        Assert.Contains("state-not-from-snapshot", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task C2_AWorkerRecordsNoHistoryOfItsOwnEvenWhenAuditingIsConfigured()
    {
        // The parent records the attempt; a configured ad-hoc audit must not make the worker reach for a store.
        var (exitCode, output) = await DriveAssignedAsync("c2-e2e-audit", "SELECT 1 AS Val;\n", StorelessState,
            [Layer(WorkerSettingSources.Operator, ("Engine:AuditAdHocRuns", "true"))]);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("not available in a hosted job worker", output, StringComparison.Ordinal);
        Assert.DoesNotContain("[history catalog]", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task C2_AWorkerRunNeedingTheOrchestrationStoreRefuses()
    {
        var (exitCode, output) = await DriveAssignedAsync("c2-e2e-jobs", "SELECT * FROM eng.jobs;\n", StorelessState);
        Assert.NotEqual(0, exitCode);
        Assert.Contains("not available in a hosted job worker", output, StringComparison.Ordinal);
        Assert.Equal(0, await RunAssignedAsync("c2-e2e-plain", "SELECT 1 AS Val;\n", StorelessState));
    }
}
