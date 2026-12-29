using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>A job start that ends in a hosted worker: one admission, one known identity, one launch, and everything accounted for.</summary>
public partial class ColdJobDispatcherTests : IDisposable
{
    private const string Harmless = "SELECT SET_JOB_STATE('watermark', 'next');";
    private static readonly ExecutionIdentity Root = new() { EffectiveUser = "user:root", RealUser = "user:root", IsAdmin = true, Roles = ["Admin"] };

    private readonly string _root = Directory.CreateTempSubdirectory("etlsql_cjd_").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Rig : IAsyncDisposable
    {
        public required DispatchTestEnvironment Env { get; init; }
        public required DispatchAuthorityStore Store { get; init; }
        public required ColdJobDispatcher Dispatcher { get; init; }
        public required string RunRoot { get; init; }
        public ValueTask DisposeAsync() => Env.DisposeAsync();

        public Task<string?> AttemptAsync(string column, string? attempt) =>
            Env.TextAsync($"SELECT {column} FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attempt));
        public Task<string?> LeaseOwnerAsync(string job) => Env.TextAsync("SELECT lease_owner FROM jobs WHERE id = @j;", ("@j", job));
        public Task<string?> ProducerAsync(string column, string? attempt) =>
            Env.TextAsync($"SELECT {column} FROM producers WHERE attempt_id = @a;", ("@a", attempt));
    }

    /// <param name="executable">Null selects the worker of this build.</param>
    private async Task<Rig> StartAsync(Func<WorkerExecutableSelection>? executable = null, Func<DispatchTestEnvironment, Task>? afterRead = null,
        Func<string, string?, ResolvedInclude?>? resolve = null)
    {
        var env = await DispatchTestBackend.NewEnvironmentAsync();
        Assert.Equal(DispatchOutcomeKind.Acknowledged,
            (await env.Store.ActivateAsync(ActivationLevels.As2, "test-operator", "cold dispatch", new[] { env.NodeAuthority })).Kind);
        var runRoot = Path.Combine(_root, "runs");
        var store = new DispatchAuthorityStore(env.Provider, new FixedStepSchedule(), env.Hooks.Build(), coldRunRoot: runRoot, coldNodeId: env.Node.NodeId)
        { ActivityPolicy = DispatchTestEnvironment.Policy };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Session:Root"] = Path.Combine(_root, "sessions") }).Build();
        var context = new WorkerIssuanceContext
        {
            Policy = EffectiveEnterprisePolicy.Standalone,
            ServiceRequiresToolUseGrants = true,
            ParentConfiguration = configuration,
            Layers = []
        };
        var host = new ColdHost
        {
            RunRoot = runRoot,
            NodeIncarnation = "node-a#1",
            LeaseOwner = "node-a#cold",
            LeaseUs = DispatchTestEnvironment.LeaseUs,
            Executable = executable ?? (() => WorkerExecutableSelection.Resolve(AppContext.BaseDirectory)),
            ExpectedBuild = null,
            Policies = new PolicyGate(EffectiveEnterprisePolicy.Standalone, new PolicyChange(DateTimeOffset.UtcNow, true, false, false), TimeProvider.System),
            Issuance = () => context,
            RetryDelay = _ => TimeSpan.Zero,
        };
        return new Rig
        {
            Env = env,
            Store = store,
            RunRoot = runRoot,
            Dispatcher = new ColdJobDispatcher(store, env.Node, new HostedAdmission(store, env.Node, _ => null, resolve),
                new HostedServices(env.Legacy, null, null, null, configuration), host)
            { AfterScriptRead = afterRead is null ? null : () => afterRead(env) }
        };
    }

    private static async Task<string> JobAsync(Rig rig, string name, string script = Harmless, string? owner = "user:alice", string? options = null)
    {
        await rig.Env.Legacy.SaveJobAsync(new JobDefinition(name, script, 1, "HOUR", null, null, null, true, MaxRetries: 1, CreatedBy: owner, Options: options));
        return (await rig.Env.Legacy.GetJobAsync((string?)null, name))!.Id.Value;
    }

    private static WorkerExecutableSelection NoWorker() => throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.Missing);

    private static async Task RefusedBeforeLaunchAsync(Rig rig, string job, ColdJobResult result, string code, bool retryable)
    {
        Assert.Equal((DispatchTriggerStatus.Refused, code), (result.Status, result.Code));
        Assert.Equal(AttemptPhases.ClosedUndelivered, await rig.AttemptAsync("phase", result.AttemptId));
        Assert.Equal(retryable ? "1" : "0", await rig.AttemptAsync("CAST(retryable AS TEXT)", result.AttemptId));
        Assert.Equal(0, await rig.Env.CountAsync("SELECT COUNT(*) FROM producers;"));
        Assert.Null(await rig.LeaseOwnerAsync(job));
        Assert.False(Directory.Exists(rig.RunRoot) && Directory.EnumerateFiles(rig.RunRoot, "*", SearchOption.AllDirectories).Any());
    }

    /// <summary>The refusal uses up the start, so a schedule does not offer the same start again at once.</summary>
    [Fact]
    public async Task AJobWithoutAnOwner_IsRefusedWhoeverStartsIt()
    {
        await using var rig = await StartAsync(NoWorker);
        var job = await JobAsync(rig, "ownerless", owner: null);

        await RefusedBeforeLaunchAsync(rig, job, await rig.Dispatcher.TriggerAsync(new(job, "user:root", Root)), HostedJobIdentity.Reasons.OwnerRequired, retryable: false);
    }

    // No such file exists, and the worker's file policy allows the place.
    private static readonly string IncludePath = Path.GetFullPath(OperatingSystem.IsWindows() ? @"C:\etlsql-synthetic\included.etlsql" : "/etlsql-synthetic/included.etlsql");
    private const string IncludedText = "SELECT SET_JOB_STATE('watermark', 'included');";

    /// <summary>There is no file to read: the run uses the text that admission captured.</summary>
    [Fact]
    public async Task AnIncludedScript_RunsAsItWasAdmitted()
    {
        await using var rig = await StartAsync(resolve: (target, _) => new ResolvedInclude(target, IncludedText));
        var script = $"RUN SCRIPT '{IncludePath}';";
        var job = await JobAsync(rig, "includes", script);

        var result = await rig.Dispatcher.TriggerAsync(new(job, "user:alice"));

        Assert.True(result.Status == DispatchTriggerStatus.Ran, $"{result.Code} {result.Worker?.Reason}");
        Assert.True(result.Worker!.ResultExitCode == 0, result.Worker.ResultEnvelopeJson + result.Worker.StandardError);
        Assert.Equal(AttemptPhases.Succeeded, await rig.AttemptAsync("phase", result.AttemptId));
        Assert.Equal(1, await rig.Env.CountAsync("SELECT COUNT(*) FROM job_state WHERE job_id = @j AND state_value = 'included';", ("@j", job)));
        // The attempt records what was authorized: the script together with the text it includes.
        Assert.Equal(ArtifactBinding.ComposeDigest(System.Text.Encoding.UTF8.GetBytes(script),
            new ArtifactBinding([new BoundArtifact(IncludePath, ArtifactBinding.DigestOf(IncludedText), IncludedText)])), await rig.AttemptAsync("script_sha256", result.AttemptId));
    }

    /// <summary>The run asks for a file that admission did not bind. The file is there and may be read, but it does not run.</summary>
    [Fact]
    public async Task AScriptThatWasNotAdmitted_DoesNotRunInTheWorker()
    {
        // The file policy refuses the temporary folder.
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"etlsql-cold-include-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "present.etlsql");
            File.WriteAllText(path, IncludedText);
            await using var rig = await StartAsync(resolve: (_, _) => new ResolvedInclude(IncludePath, IncludedText));
            var job = await JobAsync(rig, "not-admitted", $"RUN SCRIPT '{path}';");

            var result = await rig.Dispatcher.TriggerAsync(new(job, "user:alice"));

            Assert.Equal(DispatchTriggerStatus.Ran, result.Status);
            Assert.NotEqual(0, result.Worker!.ResultExitCode);
            Assert.Contains("not bound to this hosted run", result.Worker.StandardError);
            // What an included script may do counts as an effect of the run.
            Assert.Equal(AttemptPhases.Ambiguous, await rig.AttemptAsync("phase", result.AttemptId));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task AnIncludedScriptThatCannotBeRead_IsRefused()
    {
        await using var rig = await StartAsync(NoWorker);
        var job = await JobAsync(rig, "includes", "RUN SCRIPT 'x.etlsql';");

        await RefusedBeforeLaunchAsync(rig, job, await rig.Dispatcher.TriggerAsync(new(job, "user:alice")), HostedAdmission.UnsupportedRouteReason, retryable: false);
    }

    [Fact]
    public async Task WithoutAUsableWorker_NothingRunsAndTheStartMayBeRetried()
    {
        await using var rig = await StartAsync(NoWorker);
        var job = await JobAsync(rig, "no-worker");

        await RefusedBeforeLaunchAsync(rig, job, await rig.Dispatcher.TriggerAsync(new(job, "user:alice")), ColdJobDispatcher.NotPreparedReason, retryable: true);
        Assert.Equal(2, await rig.Env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
        Assert.Equal(0, await rig.Env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE state = 'Open';"));
    }

    /// <summary>Only a start that reached no worker is tried again, and never more often than the job allows.</summary>
    [Fact]
    public async Task AStartThatReachedNoWorker_IsTriedAgain()
    {
        var calls = 0;
        await using var rig = await StartAsync(() => ++calls == 1 ? NoWorker() : WorkerExecutableSelection.Resolve(AppContext.BaseDirectory));
        var job = await JobAsync(rig, "second-try");

        var result = await rig.Dispatcher.TriggerAsync(new(job, "user:alice"));

        Assert.True(result.Status == DispatchTriggerStatus.Ran, $"{result.Code} {result.Worker?.Reason}");
        Assert.Equal(("2", AttemptPhases.Succeeded), (await rig.AttemptAsync("CAST(attempt_seq AS TEXT)", result.AttemptId), await rig.AttemptAsync("phase", result.AttemptId)));
        Assert.Equal(1, await rig.Env.CountAsync("SELECT COUNT(*) FROM occurrences;"));
    }

    /// <summary>
    /// The host stopped before its start reached a worker. A due start is continued. The inputs of a manual start are gone,
    /// so it is closed and the new one runs. Otherwise the job could never start again.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStartThatAHostLeftBehind_DoesNotBlockTheJob(bool scheduled)
    {
        await using var rig = await StartAsync();
        var job = await JobAsync(rig, "left-behind");
        var fence = await rig.Env.LeaseAsync(job);
        var binding = new ScriptBinding(new string('a', 64), 1, ColdJobDispatcher.ExecutorKind);
        var left = scheduled
            ? await rig.Store.ClaimScheduledAsync(new ScheduledClaimRequest(job, "owner-a", fence, binding), rig.Env.Node)
            : await rig.Store.AdmitAsync(new AdmitRequest("left", "user:bob", "run-now", binding, job, "owner-a", fence, await rig.Env.GenerationAsync(job)), rig.Env.Node);
        Assert.Equal(DispatchOutcomeKind.Acknowledged, (await rig.Store.CloseUndeliveredAsync(left.Value!.AttemptId, "LEASE_EXPIRED_SWEPT", retryable: true)).Kind);
        await rig.Env.Store.ReleaseJobLeaseAsync(job, "owner-a", fence);

        var result = scheduled ? await rig.Dispatcher.RunScheduledAsync(job) : await rig.Dispatcher.TriggerAsync(new(job, "user:alice"));

        Assert.True(result.Status == DispatchTriggerStatus.Ran, $"{result.Code} {result.Worker?.Reason}");
        Assert.Equal(scheduled ? 1 : 2, await rig.Env.CountAsync("SELECT COUNT(*) FROM occurrences;"));
        Assert.Equal(scheduled ? "2" : "1", await rig.AttemptAsync("CAST(attempt_seq AS TEXT)", result.AttemptId));
        Assert.Equal(0, await rig.Env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE state = 'Open';"));
    }

    /// <summary>A manual start does not take over a due one.</summary>
    [Fact]
    public async Task AManualStart_LeavesAnInterruptedDueStartAlone()
    {
        await using var rig = await StartAsync(NoWorker);
        var job = await JobAsync(rig, "due-waits");
        var fence = await rig.Env.LeaseAsync(job);
        var due = await rig.Store.ClaimScheduledAsync(new ScheduledClaimRequest(job, "owner-a", fence, new ScriptBinding(new string('a', 64), 1, "cold")), rig.Env.Node);
        await rig.Store.CloseUndeliveredAsync(due.Value!.AttemptId, "LEASE_EXPIRED_SWEPT", retryable: true);
        await rig.Env.Store.ReleaseJobLeaseAsync(job, "owner-a", fence);

        Assert.Equal(DispatchCodes.AttemptInProgress, (await rig.Dispatcher.TriggerAsync(new(job, "user:alice"))).Code);
        Assert.Equal("Open", await rig.Env.TextAsync("SELECT state FROM occurrences WHERE occurrence_id = @o;", ("@o", due.Value.OccurrenceId)));
    }

    /// <summary>An attempt that is not closed may still have a worker, so a new start neither closes nor continues it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAttemptThatMayStillRun_IsLeftAlone(bool scheduled)
    {
        await using var rig = await StartAsync(NoWorker);
        var job = await JobAsync(rig, "still-running");
        var fence = await rig.Env.LeaseAsync(job);
        var binding = new ScriptBinding(new string('a', 64), 1, ColdJobDispatcher.ExecutorKind);
        var running = scheduled
            ? await rig.Store.ClaimScheduledAsync(new ScheduledClaimRequest(job, "owner-a", fence, binding), rig.Env.Node)
            : await rig.Store.AdmitAsync(new AdmitRequest("running", "user:bob", "run-now", binding, job, "owner-a", fence, await rig.Env.GenerationAsync(job)), rig.Env.Node);
        Assert.Equal(DispatchOutcomeKind.Acknowledged, running.Kind);
        var before = await rig.AttemptAsync("phase", running.Value!.AttemptId);
        Assert.Equal(InterruptedStart.None, (await rig.Store.TakeInterruptedStartAsync(job, "owner-a", fence, scheduled)).Value);
        await rig.Env.Store.ReleaseJobLeaseAsync(job, "owner-a", fence);

        var result = scheduled ? await rig.Dispatcher.RunScheduledAsync(job) : await rig.Dispatcher.TriggerAsync(new(job, "user:alice"));

        Assert.Equal((DispatchTriggerStatus.Refused, DispatchCodes.RecoveryRequired), (result.Status, result.Code));
        Assert.Equal(before, await rig.AttemptAsync("phase", running.Value.AttemptId));
        Assert.Equal("Open", await rig.Env.TextAsync("SELECT state FROM occurrences WHERE occurrence_id = @o;", ("@o", running.Value.OccurrenceId)));
        Assert.Equal(1, await rig.Env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
    }

    [Fact]
    public async Task AnInterruptedStart_IsTakenOnlyByTheLeaseHolder()
    {
        await using var rig = await StartAsync(NoWorker);
        var job = await JobAsync(rig, "not-yours");
        var fence = await rig.Env.LeaseAsync(job);
        var left = await rig.Store.AdmitAsync(new AdmitRequest("left", "user:bob", "run-now", new ScriptBinding(new string('a', 64), 1, "cold"),
            job, "owner-a", fence, await rig.Env.GenerationAsync(job)), rig.Env.Node);
        await rig.Store.CloseUndeliveredAsync(left.Value!.AttemptId, "LEASE_EXPIRED_SWEPT", retryable: true);

        Assert.Equal(DispatchCodes.LeaseNotHeld, (await rig.Store.TakeInterruptedStartAsync(job, "owner-b", fence, due: false)).Code);
        Assert.Equal(DispatchCodes.LeaseNotHeld, (await rig.Store.TakeInterruptedStartAsync(job, "owner-a", fence - 1, due: false)).Code);
        Assert.Equal(1, await rig.Env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE state = 'Open';"));
    }

    [Fact]
    public async Task AnAssignmentThatCannotBeIssued_IsRefused()
    {
        await using var rig = await StartAsync();
        var job = await JobAsync(rig, "bad-variable");

        await RefusedBeforeLaunchAsync(rig, job, await rig.Dispatcher.TriggerAsync(
            new(job, "user:alice", Variables: new Dictionary<string, string> { ["not a name"] = "1" })), WorkerAssignmentRefusals.VariableInvalid, retryable: false);
    }

    [Fact]
    public async Task AJobEditedWhileItStarts_IsNotRun()
    {
        string? job = null;
        await using var rig = await StartAsync(NoWorker, env => env.ExecAsync("UPDATE jobs SET script = 'SELECT 2;', version = version + 1 WHERE id = @j;", ("@j", job)));
        job = await JobAsync(rig, "edited");

        await RefusedBeforeLaunchAsync(rig, job, await rig.Dispatcher.TriggerAsync(new(job, "user:alice")), DispatchCodes.RevisionChanged, retryable: true);
    }

    [Fact]
    public async Task ASuspendedHost_AdmitsNothing()
    {
        await using var rig = await StartAsync(NoWorker);
        var job = await JobAsync(rig, "suspended");
        Assert.Equal(DispatchOutcomeKind.Acknowledged, (await rig.Env.Store.SuspendAsync("investigation")).Kind);

        var result = await rig.Dispatcher.TriggerAsync(new(job, "user:alice"));

        Assert.Equal((DispatchTriggerStatus.Refused, null), (result.Status, result.AttemptId));
        Assert.NotEqual("NOT_BUILT", result.Code);
        Assert.Equal(0, await rig.Env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
        Assert.Null(await rig.LeaseOwnerAsync(job));
    }

    [Fact]
    public async Task AJobThatAlreadyRuns_IsNotStartedAgain()
    {
        await using var rig = await StartAsync(NoWorker);
        var job = await JobAsync(rig, "busy");
        await rig.Env.LeaseAsync(job, owner: "node-b#1");

        Assert.Equal(DispatchTriggerStatus.AlreadyRunning, (await rig.Dispatcher.TriggerAsync(new(job, "user:alice"))).Status);
        Assert.Equal("node-b#1", await rig.LeaseOwnerAsync(job));
    }

    /// <summary>The worker changes a job through its parent, as the owner of the job it runs, and reports its state once.</summary>
    [Fact]
    public async Task AJob_RunsInAWorkerAsItsOwner()
    {
        await using var rig = await StartAsync();
        await JobAsync(rig, "hers");
        var job = await JobAsync(rig, "real", "DISABLE JOB hers;\n" + Harmless);

        var result = await rig.Dispatcher.TriggerAsync(new(job, "user:root", Root));

        Assert.True(result.Status == DispatchTriggerStatus.Ran, $"{result.Code} {result.Worker?.Observation} {result.Worker?.Reason} {result.Worker?.RejectionCode}");
        Assert.True(result.Worker!.ResultExitCode == 0, result.Worker.ResultEnvelopeJson + result.Worker.StandardError);
        Assert.Equal(AttemptPhases.Succeeded, await rig.AttemptAsync("phase", result.AttemptId));
        Assert.Equal("next", await rig.Env.TextAsync("SELECT state_value FROM job_state WHERE job_id = @j AND state_key = 'watermark';", ("@j", job)));
        Assert.False((await rig.Env.Legacy.GetJobAsync((string?)null, "hers"))!.IsEnabled);
        Assert.Null(await rig.LeaseOwnerAsync(job));
        // Only the audit remains: the script can hold values its author did not mean to leave behind.
        var files = Directory.GetFiles(Path.Combine(rig.RunRoot, result.AttemptId!), "*", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        Assert.All(files, f => Assert.Equal("audit", Path.GetFileName(Path.GetDirectoryName(f))));
        // The worker is gone, but nobody knows what it left running elsewhere.
        Assert.Equal(("Retired", "Unknown"), (await rig.ProducerAsync("local_state", result.AttemptId), await rig.ProducerAsync("remote_continuation", result.AttemptId)));
        Assert.Equal(0, await rig.Env.CountAsync("SELECT COUNT(*) FROM holds WHERE released_at_us IS NULL;"));
    }

    /// <summary>
    /// An ordinary script job with an empty script cannot run as a worker assignment, so it is refused by name and not tried
    /// again, and it never counts as a success. Authorized report jobs use <see cref="JobTargetKind.Report"/> instead.
    /// </summary>
    [Fact]
    public async Task AJobWithAnEmptyScript_IsRefusedWhenNotAReportJob()
    {
        await using var rig = await StartAsync();
        var job = await JobAsync(rig, "empty-script", "");

        var result = await rig.Dispatcher.TriggerAsync(new(job, "user:alice"));

        await RefusedBeforeLaunchAsync(rig, job, result, HostedAdmission.UnsupportedRouteReason, retryable: false);
        Assert.Equal(1, await rig.Env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
    }

    [Fact]
    public async Task AnAuthorizedReportJob_RunsAndSucceedsWithEmptyScript()
    {
        await using var rig = await StartAsync();
        var job = await JobAsync(rig, "monthly-report", "");
        await rig.Env.ExecAsync("UPDATE jobs SET job_type = 'Report' WHERE id = @j;", ("@j", job));

        var result = await rig.Dispatcher.TriggerAsync(new(job, "user:alice"));

        Assert.True(result.Status == DispatchTriggerStatus.Ran, $"{result.Code} {result.Worker?.Observation} {result.Worker?.Reason} {result.Worker?.RejectionCode}");
        Assert.NotNull(result.Worker);
        Assert.True(result.Worker!.ResultExitCode == 0, result.Worker.ResultEnvelopeJson + result.Worker.StandardError);
        Assert.Equal(0, await rig.Env.CountAsync("SELECT COUNT(*) FROM holds WHERE released_at_us IS NULL;"));
    }

    /// <summary>The starter is an administrator, but the job is Alice's, and she may not change Bob's job.</summary>
    [Fact]
    public async Task AJob_DoesNotGetTheRightsOfWhoStartsIt()
    {
        await using var rig = await StartAsync();
        await JobAsync(rig, "his", owner: "user:bob");
        var job = await JobAsync(rig, "reaches", "DISABLE JOB his;");

        var result = await rig.Dispatcher.TriggerAsync(new(job, "user:root", Root));

        Assert.Equal(DispatchTriggerStatus.Ran, result.Status);
        Assert.NotEqual(0, result.Worker!.ResultExitCode);
        Assert.True((await rig.Env.Legacy.GetJobAsync((string?)null, "his"))!.IsEnabled);
    }

    /// <summary>A failure that cannot have changed anything needs nobody's attention before the job may run again.</summary>
    [Theory]
    [InlineData("SELECT 1/0 AS x;", false)]
    [InlineData("SELECT SET_JOB_STATE('watermark', 'next'); SELECT 1/0 AS x;", true)]
    public async Task AFailedRun_HoldsTheJobUnlessItHadNoEffect(string script, bool held)
    {
        await using var rig = await StartAsync();
        var job = await JobAsync(rig, "fails", script);

        var result = await rig.Dispatcher.TriggerAsync(new(job, "user:alice"));

        Assert.Equal(DispatchTriggerStatus.Ran, result.Status);
        Assert.NotEqual(0, result.Worker!.ResultExitCode);
        Assert.Equal(held ? AttemptPhases.Ambiguous : AttemptPhases.Failed, await rig.AttemptAsync("phase", result.AttemptId));
        Assert.Equal(held ? 1 : 0, await rig.Env.CountAsync("SELECT COUNT(*) FROM holds WHERE released_at_us IS NULL;"));
        Assert.Equal(0, await rig.Env.CountAsync("SELECT COUNT(*) FROM job_state WHERE job_id = @j AND state_value = 'next';", ("@j", job)));
    }

    [Fact]
    public async Task ADueJob_RunsOnItsSchedule()
    {
        await using var rig = await StartAsync();
        var job = await JobAsync(rig, "due");

        var result = await rig.Dispatcher.RunScheduledAsync(job);
        Assert.Equal(DispatchTriggerStatus.Ran, result.Status);
        Assert.Equal(AttemptPhases.Succeeded, await rig.AttemptAsync("phase", result.AttemptId));

        Assert.Equal((DispatchTriggerStatus.Refused, null), ((await rig.Dispatcher.RunScheduledAsync(job)) is var again ? again.Status : default, again.AttemptId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunningJob_StopsWhenAnOperatorCancelsItOrItsTimeEnds(bool cancel)
    {
        await using var rig = await StartAsync();
        var job = await JobAsync(rig, "slow", "WAITFOR DELAY '00:02:00';", options: cancel ? null : "{\"TimeoutSeconds\": 3}");

        var run = rig.Dispatcher.TriggerAsync(new(job, "user:alice"));
        if (cancel)
        {
            string? attempt = null;
            for (var i = 0; i < 600 && attempt is null; i++)
            {
                await Task.Delay(50);
                attempt = await rig.Env.TextAsync("SELECT attempt_id FROM dispatch_attempts WHERE phase = 'DeliveryPossible';");
            }
            Assert.True((await rig.Dispatcher.CancelAsync(attempt!, "user:root", "cancel-one")).Value);
        }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(90));

        Assert.Equal(cancel, result.Worker!.Cancelled);
        Assert.Equal(AttemptPhases.Ambiguous, await rig.AttemptAsync("phase", result.AttemptId));
        Assert.Equal("Retired", await rig.ProducerAsync("local_state", result.AttemptId));
        Assert.Null(await rig.LeaseOwnerAsync(job));
    }
}
