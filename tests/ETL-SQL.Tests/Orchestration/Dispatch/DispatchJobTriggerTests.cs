using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Record 46 §3 ORCHESTRATOR row, item 4: a manual trigger under dispatch authority runs the target job only through
/// its own admission and AUTH, never while dispatch is suspended, and never alongside another run of the job.
/// </summary>
public sealed class DispatchJobTriggerTests : IAsyncDisposable
{
    private const string Owner = "node-a#trigger";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql-dd-trigger-{Guid.NewGuid():N}");

    public DispatchJobTriggerTests() => Directory.CreateDirectory(_root);

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        return ValueTask.CompletedTask;
    }

    private string Script => $"CREATE DIRECTORY '{_root.Replace('\\', '/')}/made';";

    private bool Ran => Directory.Exists(Path.Combine(_root, "made"));

    /// <summary>A job whose stored script is <see cref="Script"/>: the text every start runs.</summary>
    private async Task<string> JobAsync(DispatchTestEnvironment env, string name, bool enabled = true)
    {
        var job = await env.CreateJobAsync(name, enabled: enabled);
        await env.ExecAsync("UPDATE jobs SET script = @s WHERE id = @j;", ("@s", Script), ("@j", job));
        return job;
    }

    private static async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
            DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path));
    }

    private ServiceProvider Services() => (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(
        ETL_SQL.TestSupport.TrustedLocalHost.Declared(new Dictionary<string, string?>
        {
            ["Orchestrator:DatabasePath"] = Path.Combine(_root, "orch.db"),
            ["Session:Root"] = Path.Combine(_root, "sessions"),
            ["Session:PersistenceDefault"] = "false",
        }));

    private static DispatchJobTrigger Trigger(DispatchTestEnvironment env)
    {
        var admission = new HostedAdmission(env.Store, env.Node, _ => null);
        return new(env.Store, env.Node, admission, new HostedRecordedRun(env.Store, admission, "node-a#1"), Owner, DispatchTestEnvironment.LeaseUs);
    }

    private Task<DispatchTriggerResult> TriggerAsync(DispatchTestEnvironment env, ServiceProvider services, string jobId) =>
        Trigger(env).TriggerAsync(jobId, "user:alice", new HostedRunRequest("trigger", null, null),
            () => Assert.IsType<ScriptExecutorAdapter>(services.GetRequiredService<ETL_SQL.Core.IScriptExecutor>()));

    [Fact]
    public async Task ATriggerRunsTheJobThroughItsOwnAdmissionAndReleasesTheLease()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var job = await JobAsync(env, "trigger-ok");

        var result = await TriggerAsync(env, services, job);

        Assert.Equal(DispatchTriggerStatus.Ran, result.Status);
        Assert.True(Ran);
        Assert.Equal(EffectAmbiguity.None, result.Run!.Ambiguity);
        Assert.Equal("Succeeded", await env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", result.AttemptId)));
        Assert.Equal(DispatchJobTrigger.TriggerKind,
            await env.TextAsync("SELECT o.trigger_kind FROM occurrences o JOIN dispatch_attempts a ON a.occurrence_id = o.occurrence_id WHERE a.attempt_id = @a;",
                ("@a", result.AttemptId)));
        Assert.Null(await env.TextAsync("SELECT lease_owner FROM jobs WHERE id = @j;", ("@j", job)));
    }

    // 42c D-8, D-9: suspension stops admission; nothing runs and nothing is admitted.
    [Fact]
    public async Task ATriggerWhileDispatchIsSuspendedRunsNothing()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var job = await JobAsync(env, "trigger-suspended");
        var suspended = await env.Store.SuspendAsync("investigation");
        Assert.Equal(DispatchOutcomeKind.Acknowledged, suspended.Kind);

        var result = await TriggerAsync(env, services, job);

        Assert.Equal(DispatchTriggerStatus.Refused, result.Status);
        Assert.False(Ran);
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
        Assert.Null(await env.TextAsync("SELECT lease_owner FROM jobs WHERE id = @j;", ("@j", job)));
    }

    [Fact]
    public async Task ATriggerWhileAnotherOwnerRunsTheJobCoalesces()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var job = await JobAsync(env, "trigger-busy");
        await env.LeaseAsync(job, owner: "node-b#1");

        var result = await TriggerAsync(env, services, job);

        Assert.Equal(DispatchTriggerStatus.AlreadyRunning, result.Status);
        Assert.False(Ran);
        Assert.Equal("node-b#1", await env.TextAsync("SELECT lease_owner FROM jobs WHERE id = @j;", ("@j", job)));
    }

    [Fact]
    public async Task ATriggerOnAHeldJobRunsNothing()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var job = await JobAsync(env, "trigger-held");
        var (admit, _, _) = await env.HeldAttemptAsync(job, await env.LeaseAsync(job));
        Assert.NotNull(admit);
        var fence = Convert.ToInt64(await env.TextAsync("SELECT lease_fence_token FROM jobs WHERE id = @j;", ("@j", job)));
        await env.Store.ReleaseJobLeaseAsync(job, "owner-a", fence);

        var result = await TriggerAsync(env, services, job);

        Assert.Equal(DispatchTriggerStatus.Refused, result.Status);
        Assert.Equal(DispatchCodes.Held, result.Code);
        Assert.False(Ran);
    }

    private Task<DispatchTriggerResult> RunScheduledAsync(DispatchTestEnvironment env, ServiceProvider services, string jobId) =>
        Trigger(env).RunScheduledAsync(jobId, new HostedRunRequest("scheduled", null, null),
            () => Assert.IsType<ScriptExecutorAdapter>(services.GetRequiredService<ETL_SQL.Core.IScriptExecutor>()));

    private static Task MakeDueAsync(DispatchTestEnvironment env, string jobId) =>
        env.ExecAsync("UPDATE jobs SET next_run = '2000-01-01T00:00:00.0000000Z' WHERE id = @j;", ("@j", jobId));

    // Record 42 §2.A: a scheduled start claims the due occurrence (T1-S), runs it, and advances the schedule.
    [Fact]
    public async Task ADueScheduledStartRunsOnceThroughItsClaim()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var job = await JobAsync(env, "scheduled-due");
        await MakeDueAsync(env, job);

        var first = await RunScheduledAsync(env, services, job);
        var second = await RunScheduledAsync(env, services, job);

        Assert.Equal(DispatchTriggerStatus.Ran, first.Status);
        Assert.True(Ran);
        Assert.Equal("Succeeded", await env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", first.AttemptId)));
        Assert.Equal(DispatchTriggerStatus.Refused, second.Status);
        Assert.Equal(DispatchCodes.NotDue, second.Code);
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
    }

    [Fact]
    public async Task AScheduledStartWhileDispatchIsSuspendedRunsNothing()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var job = await JobAsync(env, "scheduled-suspended");
        await MakeDueAsync(env, job);
        Assert.Equal(DispatchOutcomeKind.Acknowledged, (await env.Store.SuspendAsync("investigation")).Kind);

        var result = await RunScheduledAsync(env, services, job);

        Assert.Equal(DispatchTriggerStatus.Refused, result.Status);
        Assert.False(Ran);
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
        Assert.Equal("2000-01-01T00:00:00.0000000Z", await env.TextAsync("SELECT next_run FROM jobs WHERE id = @j;", ("@j", job)));
    }

    // The start runs the job's stored script, never a caller's text: what it ran is the stored script's binding.
    [Fact]
    public async Task AStartRunsTheJobsStoredScript()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var job = await JobAsync(env, "trigger-stored");
        var expected = ArtifactBinding.ComposeDigest(System.Text.Encoding.UTF8.GetBytes(Script), new ArtifactBinding([]));

        var result = await TriggerAsync(env, services, job);

        Assert.Equal(expected, await env.TextAsync("SELECT script_sha256 FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", result.AttemptId)));
    }

    // An edit between the read and admission must not run the earlier text: the attempt is closed undelivered.
    [Fact]
    public async Task AJobEditedBetweenTheReadAndAdmissionRunsNothing()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var job = await JobAsync(env, "trigger-edited");
        var admission = new HostedAdmission(env.Store, env.Node, _ => null);
        var trigger = new DispatchJobTrigger(env.Store, env.Node, admission, new HostedRecordedRun(env.Store, admission, "node-a#1"), Owner,
            DispatchTestEnvironment.LeaseUs)
        {
            AfterScriptRead = () => env.ExecAsync("UPDATE jobs SET script = 'SELECT 2 AS y;', version = version + 1 WHERE id = @j;", ("@j", job)),
        };

        var result = await trigger.TriggerAsync(job, "user:alice", new HostedRunRequest("trigger", null, null),
            () => Assert.IsType<ScriptExecutorAdapter>(services.GetRequiredService<ETL_SQL.Core.IScriptExecutor>()));

        Assert.Equal(DispatchTriggerStatus.Refused, result.Status);
        Assert.Equal(DispatchCodes.RevisionChanged, result.Code);
        Assert.False(Ran);
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts WHERE phase <> 'ClosedUndelivered';"));
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM producers;"));
    }

    [Fact]
    public async Task ADisabledJobIsNotTriggered()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var job = await JobAsync(env, "trigger-disabled", enabled: false);

        var result = await TriggerAsync(env, services, job);

        Assert.Equal(DispatchTriggerStatus.Refused, result.Status);
        Assert.False(Ran);
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
    }
}
