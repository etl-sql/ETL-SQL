using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Profiling;
using ETL_SQL.Core.Quality;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Jobs;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>Job and run records read and written by a hosted worker, over the real channel to the real parent operations and store.</summary>
public class RunRecordServiceOperationTests
{
    private const string Mine = "tenant-one";
    private const string Theirs = "tenant-two";
    private const string Own = "so-session";

    private static ExecutionIdentity Identity(string? tenant) =>
        new() { EffectiveUser = "user:alice", RealUser = "user:alice", TenantId = tenant, IsAdmin = false };

    private static Task<ServiceOperationSessionTests.Rig> StartAsync(ExecutionIdentity? identity, string? tenant = Mine) =>
        ServiceOperationSessionTests.Rig.StartAsync(null, tenant,
            env => RunRecordServiceOperations.For(env.Legacy, identity, new ServedRun(Own, "jobs/own.etlsql")));

    private static IJobHistoryStore Records(ServiceOperationSessionTests.Rig rig) => WorkerJobRecords.Create(new WorkerParentChannel { Client = rig.Client });
    private static WorkerJobMetrics Metrics(ServiceOperationSessionTests.Rig rig) => new(new WorkerParentChannel { Client = rig.Client });

    /// <summary>A job with one finished run that has every kind of record.</summary>
    private static async Task<JobId> AddAsync(ServiceOperationSessionTests.Rig rig, string? tenant, string name, string mark)
    {
        var store = rig.Env.Legacy;
        await store.SaveJobAsync(new JobDefinition(name, $"jobs/{mark}.etlsql", 1, "HOUR", null, null, null,
            Options: "SYNTH_SEC_MARKER_OPTIONS", CreatedBy: "user:bob", TenantId: tenant));
        var id = (await store.GetJobAsync(tenant, name))!.Id;
        await AddRunAsync(rig, id, mark, 10);
        await store.SetJobStateAsync(id, "watermark", mark);
        return id;
    }

    private static async Task AddRunAsync(ServiceOperationSessionTests.Rig rig, JobId id, string mark, long rows)
    {
        var store = rig.Env.Legacy;
        var run = await store.LogJobStartAsync(id);
        await store.SaveJobStatementMetricsAsync(run, [new StatementMetricsPayload { Statement = mark, DurationMs = 3, RowsProcessed = rows }]);
        await store.SaveJobDataQualityFailuresAsync(run, [new DataQualityRuleFailureMetric("dbo.t", mark, "NOT NULL", "WARN", 2)]);
        await store.SaveJobColumnMetricsAsync(run, [new DataQualityColumnMetric("dbo.t", "c", rows, 1, null)]);
        await store.LogJobEndAsync(run, "SUCCESS", mark, rows, rowsWarned: 2);
    }

    private static string Text<T>(IEnumerable<T> rows) => JsonSerializer.Serialize(rows);

    // ── reads ───────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(Mine, Theirs)]
    [InlineData(null, Theirs)]
    [InlineData(Mine, null)]
    public async Task EveryRead_IsOfTheRunsOwnTenant(string? tenant, string? other)
    {
        await using var rig = await StartAsync(Identity(tenant), tenant);
        await AddAsync(rig, tenant, "load", "mine");
        var theirs = await AddAsync(rig, other, "load", "theirs");
        await AddAsync(rig, other, "only-theirs", "theirs");
        var records = Records(rig);

        Assert.Equal(["load", Own], (await records.GetAllJobsAsync()).Select(j => j.Name).Order());
        Assert.Equal("jobs/mine.etlsql", (await records.GetJobAsync(other, "load"))!.Script);
        Assert.Null(await records.GetJobAsync(other, "only-theirs"));
        // The run itself has a history row too.
        Assert.Equal([null, "mine"], (await records.GetHistoryAsync()).Select(h => h.ErrorMessage).Order());
        Assert.Equal("mine", Assert.Single(await records.GetHistoryForNameAsync(other, "load")).ErrorMessage);
        Assert.Empty(await records.GetHistoryForNameAsync(other, "only-theirs"));
        Assert.Equal("mine", Assert.Single(await records.GetStatementMetricsAsync()).Statement.Statement);
        Assert.Equal([null, "mine"], (await records.GetDataQualityStatusesAsync()).Select(h => h.ErrorSummary).Order());
        Assert.Equal("mine", Assert.Single(await records.GetDataQualityFailuresAsync()).ColumnName);
        Assert.Equal("mine", Assert.Single(await records.GetJobStatesAsync()).StateValue);
        Assert.Empty(await records.GetJobStatesAsync(theirs));
    }

    [Fact]
    public async Task EveryAnswer_IsWhatTheStoreHolds()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var id = await AddAsync(rig, Mine, "load", "mine");
        await AddRunAsync(rig, id, "later", 20);
        var (held, records) = ((IJobHistoryStore)rig.Env.Legacy, Records(rig));
        Assert.Equal(Text(await held.GetHistoryAsync()), Text(await records.GetHistoryAsync()));
        Assert.Equal(Text(await held.GetStatementMetricsAsync()), Text(await records.GetStatementMetricsAsync()));
        Assert.Equal(Text(await held.GetDataQualityStatusesAsync()), Text(await records.GetDataQualityStatusesAsync()));
        Assert.Equal(Text(await held.GetDataQualityFailuresAsync()), Text(await records.GetDataQualityFailuresAsync()));
        Assert.Equal(Text(await held.GetJobStatesAsync(id)), Text(await records.GetJobStatesAsync(id)));
        var (job, read) = ((await held.GetJobAsync(Mine, "load"))!, (await records.GetJobAsync(Mine, "load"))!);
        Assert.Equal((job.Id, job.ScheduleLabel, job.DisplayNextRun, job.LastRun, job.IsEnabled), (read.Id, read.ScheduleLabel, read.DisplayNextRun, read.LastRun, read.IsEnabled));
    }

    /// <summary>A job's options and people are not part of what statements show, so they do not leave the parent.</summary>
    [Fact]
    public async Task AJobsOptionsAndPeople_StayWithTheParent()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await AddAsync(rig, Mine, "load", "mine");
        var reply = await rig.CallAsync(RunRecordServiceContract.Jobs, """{"job":null,"limit":1,"skip":0}""");
        var text = reply.Result!.Value.GetRawText();
        Assert.Contains("mine", text);
        Assert.DoesNotContain("SYNTH_SEC_MARKER_OPTIONS", text);
        Assert.DoesNotContain("user:bob", text);
    }

    [Fact]
    public async Task EveryJob_IsListedHoweverManyThereAre()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await rig.Env.ExecAsync("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 2500)
            INSERT INTO jobs (id, name, script, interval, unit, is_enabled, tenant_id) SELECT 'id' || i, 'many' || i, 's', 1, 'HOUR', 1, 'tenant-one' FROM n;
            """);
        Assert.Equal(2501, (await Records(rig).GetAllJobsAsync()).Select(j => j.Name).Distinct().Count());
    }

    [Fact]
    public async Task Statements_ShowTheParentsRecords()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await AddAsync(rig, Mine, "load", "mine");
        await AddAsync(rig, Theirs, "load", "theirs");
        var projection = WorkerConfigurationProjector.Project([], new WorkerAssignmentInput
        {
            Kind = WorkerAssignmentKind.HostJob,
            ParentValues = new Dictionary<string, string?> { ["Governance:Tools:RequireUseGrants"] = "false" },
            Restrictions = new Dictionary<string, WorkerSettingRestriction>(),
        }).GetProjectionOrThrow();
        var services = DependencyInjectionSetup.BuildWorkerServiceProvider(WorkerContractConfiguration.Build(projection));
        services.GetRequiredService<WorkerParentChannel>().Client = rig.Client;
        var worker = services.GetRequiredService<Evaluator>();
        worker.ExecutionIdentity = Identity(Theirs);
        foreach (var sql in new[]
        {
            "SELECT * FROM eng.jobs;",
            "SELECT * FROM eng.job_history;", "SELECT * FROM eng.job_statement_metrics;", "SELECT * FROM eng.job_state;",
            "SELECT * FROM eng.data_quality_failures;",
        })
        {
            worker.LastResult = null;
            await worker.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
            var shown = string.Join("|", worker.LastResult!.Rows.SelectMany(r => worker.LastResult.ColumnNames.Select(c => r[c]?.ToString())));
            Assert.True(shown.Contains("mine") && !shown.Contains("theirs"), $"{sql} showed {shown}");
        }
    }

    // ── metrics, alert memory and quarantine ────────────────────────────────────────────────────

    [Fact]
    public async Task EarlierRuns_AreOfTheNamedJobInTheRunsTenant()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var id = await AddAsync(rig, Mine, "load", "mine");
        await AddRunAsync(rig, id, "mine", 20);
        await AddAsync(rig, Theirs, "only-theirs", "theirs");
        var metrics = Metrics(rig);
        Assert.Equal([10L, 20L], (await metrics.GetRecentRunMetricsAsync(Theirs, "load", 5)).Select(m => m.RowsProcessed).Order());
        Assert.Single(await metrics.GetRecentRunMetricsAsync(Theirs, "load", 1));
        Assert.Equal(2, (await metrics.GetRecentColumnMetricsAsync(Theirs, "load", "dbo.t", "c", 5)).Count);
        Assert.Empty(await metrics.GetRecentRunMetricsAsync(Theirs, "only-theirs", 5));
        Assert.Empty(await metrics.GetRecentColumnMetricsAsync(Theirs, "only-theirs", null, "c", 5));
    }

    [Fact]
    public async Task AlertMemory_IsKeptForTheRunsOwnJobOnly()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await AddAsync(rig, Mine, "load", "mine");
        var metrics = Metrics(rig);
        var state = new AssertJobAlertState(true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        await metrics.SaveAssertJobAlertStateAsync(null, Own, "k", state);
        await metrics.SaveAssertJobAlertStateAsync(null, "load", "k", state);
        Assert.Equal(state, await metrics.GetAssertJobAlertStateAsync(null, Own, "k"));
        Assert.Null(await metrics.GetAssertJobAlertStateAsync(null, "load", "k"));
    }

    private static QuarantineReplayManifest Manifest(string job) =>
        new(job, "elsewhere.etlsql", "section", "src", "dbo.bad", true, null, ["a"], "f", DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task AQuarantineRecord_IsFiledUnderTheRunsOwnJobAndScript()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var other = await AddAsync(rig, Mine, "load", "mine");
        await Metrics(rig).SaveQuarantineReplayManifestAsync(Theirs, Manifest("load"));
        var found = await Metrics(rig).GetQuarantineReplayManifestAsync(Theirs, "load", "dbo.bad");
        Assert.Equal((Own, "jobs/own.etlsql", "section"), (found!.JobName, found.ScriptPath, found.SectionLabel));
        Assert.Equal("watermark", Assert.Single(await rig.Env.Legacy.GetJobStatesAsync(other)).StateKey);
        Assert.Null(await Metrics(rig).GetQuarantineReplayManifestAsync(null, Own, "dbo.other"));
    }

    [Fact]
    public async Task AReplayLease_IsHeldByOneReplayAtATime()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var metrics = Metrics(rig);
        Assert.True(await metrics.TryAcquireQuarantineReplayLeaseAsync(null, Own, "dbo.bad", "a", TimeSpan.Zero));
        Assert.False(await metrics.TryAcquireQuarantineReplayLeaseAsync(null, Own, "dbo.bad", "b", TimeSpan.Zero));
        await metrics.ReleaseQuarantineReplayLeaseAsync(null, Own, "dbo.bad", "b");
        Assert.False(await metrics.TryAcquireQuarantineReplayLeaseAsync(null, Own, "dbo.bad", "b", TimeSpan.Zero));
        await metrics.ReleaseQuarantineReplayLeaseAsync(null, Own, "dbo.bad", "a");
        Assert.True(await metrics.TryAcquireQuarantineReplayLeaseAsync(null, Own, "dbo.bad", "b", TimeSpan.Zero));
    }

    /// <summary>Another run's lease cannot be released by naming its owner.</summary>
    [Fact]
    public async Task AReplayLease_BelongsToTheRunThatTookIt()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var other = new JobHistoryMetricsProvider(rig.Env.Legacy, rig.Env.Legacy);
        Assert.True(await other.TryAcquireQuarantineReplayLeaseAsync(Mine, Own, "dbo.bad", "a", TimeSpan.FromMinutes(5)));
        await Metrics(rig).ReleaseQuarantineReplayLeaseAsync(null, Own, "dbo.bad", "a");
        Assert.False(await Metrics(rig).TryAcquireQuarantineReplayLeaseAsync(null, Own, "dbo.bad", "a", TimeSpan.Zero));
    }

    /// <summary>A refusal, not an operation whose outcome nobody knows.</summary>
    [Fact]
    public async Task WhenTheRunsJobIsGone_QuarantineRecordsAreRefused()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await rig.Env.ExecAsync("UPDATE jobs SET name = 'renamed' WHERE name = 'so-session';");
        Assert.Contains(RunRecordServiceContract.OwnJobMissing, (await Assert.ThrowsAnyAsync<ExecutionException>(() =>
            Metrics(rig).SaveQuarantineReplayManifestAsync(null, Manifest(Own)))).Message);
        Assert.Contains(RunRecordServiceContract.OwnJobMissing, (await Assert.ThrowsAnyAsync<ExecutionException>(() =>
            Metrics(rig).TryAcquireQuarantineReplayLeaseAsync(null, Own, "t", "a", TimeSpan.Zero))).Message);
    }

    /// <summary>A script that belongs to no job reads the tenant's records, but has no job whose records it may write.</summary>
    [Fact]
    public async Task ARunWithoutAJob_WritesNoJobRecords()
    {
        await using var rig = await ServiceOperationSessionTests.Rig.StartAsync(null, Mine,
            env => RunRecordServiceOperations.For(env.Legacy, Identity(Mine), new ServedRun(null, "main.etlsql")));
        await AddAsync(rig, Mine, "load", "theirs");
        async Task MissingAsync(Func<Task> change) =>
            Assert.Contains(RunRecordServiceContract.OwnJobMissing, (await Assert.ThrowsAnyAsync<ExecutionException>(change)).Message);

        await MissingAsync(() => Metrics(rig).SaveQuarantineReplayManifestAsync(null, Manifest("load")));
        await MissingAsync(() => Metrics(rig).TryAcquireQuarantineReplayLeaseAsync(null, "load", "t", "a", TimeSpan.Zero));
        await MissingAsync(() => Metrics(rig).ReleaseQuarantineReplayLeaseAsync(null, "load", "t", "a"));
        Assert.Null(await Metrics(rig).GetQuarantineReplayManifestAsync(null, "load", "t"));
        await Metrics(rig).SaveAssertJobAlertStateAsync(null, "load", "a1", new AssertJobAlertState(true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        Assert.Null(await Metrics(rig).GetAssertJobAlertStateAsync(null, "load", "a1"));
        Assert.NotNull(await Records(rig).GetJobAsync("load"));
    }

    // ── refusals ────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false, "SERVICE_IDENTITY_REQUIRED")]
    [InlineData(true, "SERVICE_IDENTITY_MISMATCH")]
    public async Task ARunWithoutAnIdentityOfItsOwnTenant_GetsNothing(bool hasIdentity, string code)
    {
        await using var rig = await StartAsync(hasIdentity ? Identity(Theirs) : null);
        foreach (var name in RunRecordServiceOperations.For(rig.Env.Legacy, null, new ServedRun(Own, "s")).Select(o => o.Name))
            Assert.Equal((WorkerServiceStatus.Denied, code), ((await rig.CallAsync(name)).Status, (await rig.CallAsync(name)).Code));
        Assert.Contains(code, (await Assert.ThrowsAnyAsync<ExecutionException>(() => Records(rig).GetAllJobsAsync())).Message);
    }

    [Theory]
    [InlineData(RunRecordServiceContract.Jobs, """{"job":null,"limit":1,"skip":0,"tenant":"tenant-two"}""")]
    [InlineData(RunRecordServiceContract.Jobs, """{"job":"x","limit":1,"skip":0}""")]
    [InlineData(RunRecordServiceContract.Job, """{"job":null,"limit":1,"skip":0}""")]
    [InlineData(RunRecordServiceContract.History, """{"job":" ","limit":1,"skip":0}""")]
    [InlineData(RunRecordServiceContract.History, """{"job":null,"limit":0,"skip":0}""")]
    [InlineData(RunRecordServiceContract.History, """{"job":null,"limit":10001,"skip":0}""")]
    [InlineData(RunRecordServiceContract.History, """{"job":null,"limit":1,"skip":1}""")]
    [InlineData(RunRecordServiceContract.RunMetrics, """{"job":"x","limit":1001}""")]
    [InlineData(RunRecordServiceContract.SaveAlertState, """{"job":"so-session","assertion":"","state":{"lastFailed":true,"lastFailureAlertedAtUtc":null,"updatedAtUtc":"2026-01-01T00:00:00Z"}}""")]
    [InlineData(RunRecordServiceContract.AcquireReplay, """{"target":"t","owner":"a","job":"load"}""")]
    public async Task ARequestThatIsNotExactlyOne_IsRefused(string operation, string arguments)
    {
        await using var rig = await StartAsync(Identity(Mine));
        var reply = await rig.CallAsync(operation, arguments);
        Assert.Equal((WorkerServiceStatus.Failed, RunRecordServiceContract.RequestInvalid), (reply.Status, reply.Code));
    }

    /// <summary>The worker's job records change nothing: those members still refuse.</summary>
    [Fact]
    public async Task OtherUsesOfTheJobStore_StillRefuse()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var records = Records(rig);
        await Assert.ThrowsAsync<WorkerStoreUnavailableException>(() => records.SaveJobAsync(new JobDefinition("a", "s", 1, "HOUR", null, null, null)));
        await Assert.ThrowsAsync<WorkerStoreUnavailableException>(() => records.SetJobStateAsync(JobId.From("a"), "k", "v"));
        await Assert.ThrowsAsync<WorkerStoreUnavailableException>(() => records.GetHistoryEntryAsync(1));
        await Assert.ThrowsAsync<WorkerStoreUnavailableException>(() => records.GetJobByIdAsync(JobId.From("a")));
        Assert.Equal(0, await rig.RowsAsync());
    }
}
