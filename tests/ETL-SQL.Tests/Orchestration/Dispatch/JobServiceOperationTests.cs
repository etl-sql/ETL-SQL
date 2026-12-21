using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Engine.Jobs;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Job statements in a hosted worker. The real statement handlers, without a store, talk through the real channel to the
/// real parent operations and store. The worker's own idea of who it is differs from the parent's in every case.
/// </summary>
public class JobServiceOperationTests
{
    private const string Owner = "user:alice";
    private const string Other = "user:bob";

    private sealed class Scheduler : IJobManager
    {
        public List<JobId> Triggered { get; } = [];
        public bool KillJob(long historyId) => false;
        public Task<bool> TriggerJobAsync(JobId jobId) { Triggered.Add(jobId); return Task.FromResult(true); }
    }

    private static ExecutionIdentity Identity(string user, string? tenant, params string[] roles) =>
        new() { EffectiveUser = user, RealUser = user, TenantId = tenant, IsAdmin = false, Roles = roles };

    private sealed class Fixture : IAsyncDisposable
    {
        public required ServiceOperationSessionTests.Rig Rig { get; init; }
        public required Scheduler Scheduler { get; init; }
        public required List<string> Audited { get; init; }
        public RelationalJobHistoryStore Jobs => Rig.Env.Legacy;
        public IExecutionContext Context { get; } = NewContext();

        public static async Task<Fixture> StartAsync(ExecutionIdentity? identity, string? tenant = "tenant-one", IJobHistoryStore? failing = null)
        {
            var scheduler = new Scheduler();
            var audited = new List<string>();
            var rig = await ServiceOperationSessionTests.Rig.StartAsync(null, tenant, env => JobServiceOperations.For(
                new JobLifecycleServices(failing ?? env.Legacy, env.Legacy, new OrchestratorObjectAuthorizer(env.Legacy), env.Legacy, scheduler)
                {
                    Audit = (action, target, reason) => audited.Add($"{action} {target} {reason}")
                }, identity));
            return new Fixture { Rig = rig, Scheduler = scheduler, Audited = audited };
        }

        private static IExecutionContext NewContext()
        {
            var evaluator = ETL_SQL.App.DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            evaluator.ExecutionIdentity = Identity("user:mallory", "tenant-elsewhere", "Admin");
            return evaluator;
        }

        public async Task<string> AddJobAsync(string name, string? tenant, string? owner)
        {
            await Jobs.SaveJobAsync(new JobDefinition(name, "RUN SCRIPT 'old.etlsql';", 1, "HOUR", null, null, null,
                TargetPath: "old.etlsql", TenantId: tenant, CreatedBy: owner));
            return (await Jobs.GetJobAsync(tenant, name))!.Id.Value;
        }

        /// <summary>Runs the statements as the worker would.</summary>
        public async Task RunAsync(string sql)
        {
            var store = (IJobHistoryStore)WorkerStoreRefusal.Create(typeof(IJobHistoryStore));
            var parent = new WorkerJobLifecycle(new WorkerParentChannel { Client = Rig.Client });
            foreach (var statement in new Parser(new Lexer(sql).Tokenize(), sql).Parse().Statements)
            {
                IStatementHandler handler = statement switch
                {
                    CreateJobStatement => new CreateJobStatementHandler(store, null, parent),
                    AlterJobStatement => new AlterJobStatementHandler(store, parent),
                    DropJobStatement => new DropJobStatementHandler(store, parent),
                    EnableJobStatement => new EnableJobStatementHandler(store, parent),
                    DisableJobStatement => new DisableJobStatementHandler(store, parent),
                    TriggerJobStatement => new TriggerJobStatementHandler(store, null, parent),
                    _ => throw new InvalidOperationException(statement.GetType().Name)
                };
                await handler.Execute(statement, Context);
            }
        }

        public async Task<string> ErrorAsync(string sql) => (await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(sql))).Message;

        public ValueTask DisposeAsync() => Rig.DisposeAsync();
    }

    private const string Change = "ALTER JOB Nightly SET TARGET = 'new.etlsql';";

    [Fact]
    public async Task AJobAWorkerCreates_BelongsToWhomeverTheParentSaysTheRunIs()
    {
        await using var run = await Fixture.StartAsync(Identity(Owner, "tenant-one", "OrchestratorManager"));
        await run.RunAsync("CREATE JOB Nightly FOR SCRIPT 'jobs/n.etlsql' WITH (MAX_RETRIES = 4, DISPLAY_NAME = 'Nightly load');");

        var job = await run.Jobs.GetJobAsync("tenant-one", "Nightly");
        Assert.NotNull(job);
        Assert.Equal((Owner, Owner, "tenant-one"), (job.CreatedBy, job.ModifiedBy, job.TenantId));
        Assert.Equal(("jobs/n.etlsql", 4, "Nightly load"), (job.TargetPath, job.MaxRetries, job.DisplayName));
        Assert.Null(await run.Jobs.GetJobAsync("tenant-elsewhere", "Nightly"));
        Assert.Contains(run.Audited, a => a.StartsWith("CREATE_JOB JOB:Nightly", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheOwner_CanChangeTriggerAndDropTheJob()
    {
        await using var run = await Fixture.StartAsync(Identity(Owner, "tenant-one"));
        var id = await run.AddJobAsync("Nightly", "tenant-one", Owner);

        await run.RunAsync(Change);
        Assert.Equal("new.etlsql", (await run.Jobs.GetJobAsync("tenant-one", "Nightly"))!.TargetPath);
        await run.RunAsync("DISABLE JOB Nightly;");
        Assert.False((await run.Jobs.GetJobAsync("tenant-one", "Nightly"))!.IsEnabled);
        await run.RunAsync("ENABLE JOB Nightly; TRIGGER JOB Nightly;");
        Assert.True((await run.Jobs.GetJobAsync("tenant-one", "Nightly"))!.IsEnabled);
        Assert.Equal(id, Assert.Single(run.Scheduler.Triggered).Value);
        await run.RunAsync("DROP JOB Nightly; DROP JOB IF EXISTS Nightly;");
        Assert.Null(await run.Jobs.GetJobAsync("tenant-one", "Nightly"));
        Assert.Equal(5, run.Audited.Count);
    }

    private static readonly string[] AllChanges =
    [
        Change, "DROP JOB Nightly;", "DROP JOB IF EXISTS Nightly;", "ENABLE JOB Nightly;", "DISABLE JOB Nightly;", "TRIGGER JOB Nightly;",
        "CREATE OR ALTER JOB Nightly FOR SCRIPT 'new.etlsql';", "CREATE OR REPLACE JOB Nightly FOR SCRIPT 'new.etlsql';",
    ];

    public static TheoryData<string> Changes => new(AllChanges);

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task SomeoneElsesJob_IsNotChanged(string sql)
    {
        await using var run = await Fixture.StartAsync(Identity(Other, "tenant-one", "OrchestratorManager"));
        await run.AddJobAsync("Nightly", "tenant-one", Owner);
        var before = await run.Jobs.GetJobAsync("tenant-one", "Nightly");

        Assert.Contains("authority on JOB 'Nightly'", await run.ErrorAsync(sql));
        Assert.Equal(before, await run.Jobs.GetJobAsync("tenant-one", "Nightly"));
        Assert.Empty(run.Scheduler.Triggered);
        Assert.Empty(run.Audited);
    }

    [Theory]
    [InlineData(Change)]
    [InlineData("DROP JOB Nightly;")]
    [InlineData("DISABLE JOB Nightly;")]
    [InlineData("TRIGGER JOB Nightly;")]
    public async Task AnotherTenantsJob_DoesNotExist_EvenForAnAdministrator(string sql)
    {
        await using var run = await Fixture.StartAsync(Identity(Owner, "tenant-one", "Admin"));
        await run.AddJobAsync("Nightly", "tenant-two", Owner);
        var before = await run.Jobs.GetJobAsync("tenant-two", "Nightly");

        Assert.Contains("not found", await run.ErrorAsync(sql));
        Assert.Equal(before, await run.Jobs.GetJobAsync("tenant-two", "Nightly"));
        Assert.Empty(run.Scheduler.Triggered);
    }

    [Fact]
    public async Task WithoutTheRole_NoJobIsCreated()
    {
        await using var run = await Fixture.StartAsync(Identity(Owner, "tenant-one"));
        Assert.Contains("may not create JOB", await run.ErrorAsync("CREATE JOB Nightly FOR SCRIPT 'n.etlsql';"));
        Assert.Null(await run.Jobs.GetJobAsync("tenant-one", "Nightly"));
    }

    /// <summary>A run without an identity is nobody, not an administrator; a run whose identity is of another tenant is a mistake.</summary>
    [Theory]
    [InlineData(null, "SERVICE_IDENTITY_REQUIRED")]
    [InlineData("tenant-two", "SERVICE_IDENTITY_MISMATCH")]
    public async Task ARunWithoutAnIdentityOfItsOwnTenant_ChangesNothing(string? identityTenant, string code)
    {
        await using var run = await Fixture.StartAsync(identityTenant is null ? null : Identity(Owner, identityTenant, "Admin"));
        await run.AddJobAsync("Nightly", "tenant-one", null);
        var before = await run.Jobs.GetJobAsync("tenant-one", "Nightly");
        foreach (var sql in AllChanges.Append("CREATE JOB Second FOR SCRIPT 'n.etlsql';"))
            Assert.Contains(code, await run.ErrorAsync(sql));
        Assert.Equal(before, await run.Jobs.GetJobAsync("tenant-one", "Nightly"));
        Assert.Null(await run.Jobs.GetJobAsync("tenant-one", "Second"));
        Assert.Null(await run.Jobs.GetJobAsync("tenant-two", "Second"));
        Assert.Empty(run.Scheduler.Triggered);
    }

    [Fact]
    public async Task WhatIf_ChecksPermissionAndChangesNothing()
    {
        await using var run = await Fixture.StartAsync(Identity(Owner, "tenant-one", "OrchestratorManager"));
        await run.AddJobAsync("Nightly", "tenant-one", Owner);
        await run.AddJobAsync("Theirs", "tenant-one", Other);
        var before = await run.Jobs.GetJobAsync("tenant-one", "Nightly");
        run.Context.IsWhatIf = true;

        await run.RunAsync($"{Change} DROP JOB Nightly; TRIGGER JOB Nightly; CREATE JOB Second FOR SCRIPT 'n.etlsql';");
        Assert.Contains("MANAGE", await run.ErrorAsync("DROP JOB Theirs;"));
        Assert.Equal(before, await run.Jobs.GetJobAsync("tenant-one", "Nightly"));
        Assert.Null(await run.Jobs.GetJobAsync("tenant-one", "Second"));
        Assert.Empty(run.Scheduler.Triggered);
        Assert.Empty(run.Audited);
    }

    /// <summary>A worker that does not use the real handlers gets no further than one that does.</summary>
    [Theory]
    [InlineData(JobServiceContract.Create, """{"name":"N","mode":"Create","targetKind":"Script","targetPath":"n.etlsql","maxRetries":null,"retryDelaySeconds":null,"displayName":null,"description":null,"options":null,"hashPolicy":"Warn","whatIf":false,"tenantId":"tenant-two"}""")]
    [InlineData(JobServiceContract.Create, """{"name":"N","mode":"Create","targetKind":"Script","targetPath":"n.etlsql","maxRetries":null,"retryDelaySeconds":null,"displayName":null,"description":null,"options":null,"hashPolicy":"Off","whatIf":false}""")]
    [InlineData(JobServiceContract.Create, """{"name":"N","mode":"Alter","targetKind":"Script","targetPath":"n.etlsql","maxRetries":null,"retryDelaySeconds":null,"displayName":null,"description":null,"options":null,"hashPolicy":"Warn","whatIf":false}""")]
    [InlineData(JobServiceContract.Create, """{"name":"N","mode":"Create","targetKind":"Script","targetPath":"n.etlsql","maxRetries":-1,"retryDelaySeconds":null,"displayName":null,"description":null,"options":null,"hashPolicy":"Warn","whatIf":false}""")]
    [InlineData(JobServiceContract.Create, """{"name":" ","mode":"Create","targetKind":"Script","targetPath":"n.etlsql","maxRetries":null,"retryDelaySeconds":null,"displayName":null,"description":null,"options":null,"hashPolicy":"Warn","whatIf":false}""")]
    [InlineData(JobServiceContract.Create, """{"name":"N","mode":"Create","targetKind":"Script","targetPath":"","maxRetries":null,"retryDelaySeconds":null,"displayName":null,"description":null,"options":null,"hashPolicy":"Warn","whatIf":false}""")]
    [InlineData(JobServiceContract.Create, """{"name":"N","mode":0,"targetKind":0,"targetPath":"n.etlsql","maxRetries":null,"retryDelaySeconds":null,"displayName":null,"description":null,"options":null,"hashPolicy":"Warn","whatIf":false}""")]
    [InlineData(JobServiceContract.Alter, """{"name":"Nightly","targetPath":null,"maxRetries":null,"retryDelaySeconds":-5,"displayName":null,"description":null,"options":null,"hashPolicy":"Warn","whatIf":false}""")]
    [InlineData(JobServiceContract.Alter, """{"name":"Nightly","targetPath":"","maxRetries":null,"retryDelaySeconds":null,"displayName":null,"description":null,"options":null,"hashPolicy":"Warn","whatIf":false}""")]
    [InlineData(JobServiceContract.Drop, """{"name":"Nightly"}""")]
    [InlineData(JobServiceContract.Drop, """{"name":null,"whatIf":false}""")]
    [InlineData(JobServiceContract.SetEnabled, """{"name":"Nightly","enabled":false,"owner":"user:alice"}""")]
    [InlineData(JobServiceContract.Trigger, "{}")]
    public async Task ARequestThatIsNotExactlyOne_ChangesNothing(string operation, string arguments)
    {
        await using var run = await Fixture.StartAsync(Identity(Owner, "tenant-one", "Admin"));
        await run.AddJobAsync("Nightly", "tenant-one", Owner);
        var before = await run.Jobs.GetJobAsync("tenant-one", "Nightly");
        var count = (await run.Jobs.GetAllJobsAsync()).Count();

        var reply = await run.Rig.CallAsync(operation, arguments);
        Assert.Equal((WorkerServiceStatus.Failed, JobLifecycleCodes.RequestInvalid), (reply.Status, reply.Code));
        Assert.Equal(before, await run.Jobs.GetJobAsync("tenant-one", "Nightly"));
        Assert.Equal(count, (await run.Jobs.GetAllJobsAsync()).Count());
        Assert.Empty(run.Scheduler.Triggered);
    }

    [Fact]
    public async Task AStoreThatFailsMidway_IsReportedAsUncertain_NotAsARefusal()
    {
        var store = (IJobHistoryStore)WorkerStoreRefusal.Create(typeof(IJobHistoryStore));
        await using var run = await Fixture.StartAsync(Identity(Owner, "tenant-one", "Admin"), failing: store);
        Assert.Contains("may or may not have taken effect", await run.ErrorAsync("DROP JOB IF EXISTS Nightly;"));
    }

    [Fact]
    public async Task WithoutAChannel_JobStatementsRefuse()
    {
        var parent = new WorkerJobLifecycle(new WorkerParentChannel());
        await Assert.ThrowsAsync<WorkerStoreUnavailableException>(() =>
            parent.DropAsync(new JobNameRequest("Nightly", false), default));
    }
}
