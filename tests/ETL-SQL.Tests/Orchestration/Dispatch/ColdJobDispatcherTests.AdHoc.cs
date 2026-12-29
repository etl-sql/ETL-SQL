using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>Scripts that belong to no job.</summary>
public partial class ColdJobDispatcherTests
{
    private static readonly ExecutionIdentity Alice = new() { EffectiveUser = "user:alice", RealUser = "user:alice", IsAdmin = false };

    private static ColdAdHocStart AdHoc(string script, string? operation = null) =>
        new("api", "user:alice", Alice, script, "from a test", OperationId: operation);

    [Fact]
    public async Task AnAdHocScript_RunsOnceAsItsCaller()
    {
        await using var rig = await StartAsync();
        await JobAsync(rig, "hers");
        await JobAsync(rig, "his", owner: "user:bob");

        var start = AdHoc("DISABLE JOB hers;", "one-request");
        var result = await rig.Dispatcher.RunAdHocAsync(start);

        Assert.True(result.Status == DispatchTriggerStatus.Ran, $"{result.Code} {result.Worker?.Observation} {result.Worker?.Reason} {result.Worker?.RejectionCode}");
        Assert.True(result.Worker!.ResultExitCode == 0, result.Worker.ResultEnvelopeJson + result.Worker.StandardError);
        Assert.Equal(AttemptPhases.Succeeded, await rig.AttemptAsync("phase", result.AttemptId));
        Assert.Null(await rig.AttemptAsync("job_id", result.AttemptId));
        Assert.False((await rig.Env.Legacy.GetJobAsync((string?)null, "hers"))!.IsEnabled);
        Assert.Equal("user:alice", await rig.Env.TextAsync("SELECT principal_key FROM occurrences;"));
        Assert.Equal("Retired", await rig.ProducerAsync("local_state", result.AttemptId));
        Assert.All(Directory.GetFiles(Path.Combine(rig.RunRoot, result.AttemptId!), "*", SearchOption.AllDirectories),
            f => Assert.Equal("audit", Path.GetFileName(Path.GetDirectoryName(f))));

        // The same request again, for example because its answer was lost.
        Assert.NotEqual(DispatchTriggerStatus.Ran, (await rig.Dispatcher.RunAdHocAsync(start)).Status);
        Assert.Equal(1, await rig.Env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));

        var other = await rig.Dispatcher.RunAdHocAsync(AdHoc("DISABLE JOB his;"));
        Assert.NotEqual(0, other.Worker!.ResultExitCode);
        Assert.True((await rig.Env.Legacy.GetJobAsync((string?)null, "his"))!.IsEnabled);
    }

    [Fact]
    public async Task AnAdHocFailure_HoldsOnlyItself()
    {
        await using var rig = await StartAsync();
        await JobAsync(rig, "hers");

        var failed = await rig.Dispatcher.RunAdHocAsync(AdHoc("DISABLE JOB hers; SELECT 1/0 AS x;"));
        var next = await rig.Dispatcher.RunAdHocAsync(AdHoc("ENABLE JOB hers;"));

        Assert.Equal(AttemptPhases.Ambiguous, await rig.AttemptAsync("phase", failed.AttemptId));
        Assert.Equal(1, await rig.Env.CountAsync("SELECT COUNT(*) FROM holds WHERE released_at_us IS NULL;"));
        Assert.Equal(AttemptPhases.Succeeded, await rig.AttemptAsync("phase", next.AttemptId));
    }

    /// <summary>Nothing says that a script without a job may be tried again, so one start is one attempt.</summary>
    [Fact]
    public async Task AnAdHocStartThatReachesNoWorker_IsClosed()
    {
        await using var rig = await StartAsync(NoWorker);

        var result = await rig.Dispatcher.RunAdHocAsync(AdHoc("SELECT 1 AS a;"));
        var include = await rig.Dispatcher.RunAdHocAsync(AdHoc("RUN SCRIPT 'x.etlsql';"));

        Assert.Equal((DispatchTriggerStatus.Refused, ColdJobDispatcher.NotPreparedReason), (result.Status, result.Code));
        Assert.Equal((DispatchTriggerStatus.Refused, HostedAdmission.UnsupportedRouteReason), (include.Status, include.Code));
        Assert.Equal(2, await rig.Env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts WHERE phase = 'ClosedUndelivered';"));
        Assert.Equal(0, await rig.Env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE state = 'Open';"));
        Assert.Equal(0, await rig.Env.CountAsync("SELECT COUNT(*) FROM producers;"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunningAdHocScript_StopsWhenItIsCancelledOrItsTimeEnds(bool cancel)
    {
        await using var rig = await StartAsync();

        var run = rig.Dispatcher.RunAdHocAsync(AdHoc("WAITFOR DELAY '00:02:00';") with { Limit = cancel ? null : TimeSpan.FromSeconds(3) });
        if (cancel)
        {
            string? attempt = null;
            for (var i = 0; i < 600 && attempt is null; i++)
            {
                await Task.Delay(50);
                attempt = await rig.Env.TextAsync("SELECT attempt_id FROM dispatch_attempts WHERE phase = 'DeliveryPossible';");
            }
            Assert.True((await rig.Dispatcher.CancelAsync(attempt!, "user:alice", "cancel-one")).Value);
        }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(90));

        Assert.Equal(cancel, result.Worker!.Cancelled);
        Assert.Equal(AttemptPhases.Ambiguous, await rig.AttemptAsync("phase", result.AttemptId));
        Assert.Equal("Retired", await rig.ProducerAsync("local_state", result.AttemptId));
    }

    /// <summary>Recovery takes a run whose lease ended, so the run must stop when it can't renew.</summary>
    [Fact]
    public async Task TheLeaseOfAnAdHocRun_IsRenewedUntilItIsLost()
    {
        const long leaseUs = 1_500_000;
        await using var rig = await StartAsync(NoWorker);
        var admitted = await rig.Store.AdmitAsync(new AdmitRequest("op", "user:alice", "adhoc", new ScriptBinding(new string('a', 64), 1, ColdJobDispatcher.ExecutorKind),
            TenantKey: DispatchAuthorityStore.TenantKeyOf(null), AdhocKind: "api", OccurrenceLeaseOwner: "owner-a", OccurrenceLeaseUs: leaseUs), rig.Env.Node);
        var occurrence = admitted.Value!.OccurrenceId;
        Task<string?> ExpiresAsync() => rig.Env.TextAsync("SELECT CAST(lease_expires_us AS TEXT) FROM occurrences WHERE occurrence_id = @o;", ("@o", occurrence));
        var first = long.Parse((await ExpiresAsync())!);

        await using var lease = HeldJobLease.OfOccurrence(rig.Store, occurrence, DispatchAuthorityStore.TenantKeyOf(null), "owner-a", leaseUs, CancellationToken.None);
        lease.KeepRenewed();
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.True(long.Parse((await ExpiresAsync())!) > first + 500_000);
        Assert.False(lease.Running.IsCancellationRequested);

        await rig.Env.ExecAsync("UPDATE occurrences SET lease_owner = 'owner-b';");
        await Task.Delay(Timeout.Infinite, lease.Running).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }, TaskScheduler.Default);
        Assert.True(lease.Running.IsCancellationRequested);
        Assert.Equal(DispatchCodes.LeaseNotHeld, await lease.StopAsync());
    }
}
