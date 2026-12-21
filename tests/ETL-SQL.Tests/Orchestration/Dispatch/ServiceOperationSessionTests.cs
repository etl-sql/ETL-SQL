using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// The channel a running worker uses to ask its parent for named operations. The real worker client talks to
/// the real parent session over in-memory streams, against a real store.
/// </summary>
public class ServiceOperationSessionTests
{
    internal sealed class Operation(string name, Func<ServiceOperationContext, JsonElement, CancellationToken, Task<ServiceOperationAnswer>> run,
        bool keepsResult = true) : IServiceOperation
    {
        public int Runs;
        public ServiceOperationContext? Seen;
        public string Name => name;
        public bool KeepsResult => keepsResult;

        public Task<ServiceOperationAnswer> RunAsync(ServiceOperationContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Runs);
            Seen = context;
            return run(context, arguments, cancellationToken);
        }
    }

    private static Operation Echo(string name = "test.echo", bool keepsResult = true) =>
        new(name, (_, arguments, _) => Task.FromResult(ServiceOperationAnswer.Succeeded(arguments.GetRawText())), keepsResult);

    internal sealed class Rig : IAsyncDisposable
    {
        private readonly Pipe _toParent = new();
        private readonly Pipe _toWorker = new();
        private readonly CancellationTokenSource _stop = new();

        public required DispatchTestEnvironment Env { get; init; }
        public required AdmitResult Admit { get; init; }
        public Stream WorkerReads => _toWorker.Reader.AsStream();
        public Stream WorkerWrites { get; private set; } = Stream.Null;
        public Task<ServiceSessionEnd> Session { get; private set; } = Task.FromResult(ServiceSessionEnd.WorkerClosed);
        public WorkerServiceClient Client { get; private set; } = null!;

        public static Task<Rig> StartAsync(ServiceSessionLimits? limits, params IServiceOperation[] operations) =>
            StartAsync(limits, null, _ => operations);

        public static async Task<Rig> StartAsync(
            ServiceSessionLimits? limits, string? tenant, Func<DispatchTestEnvironment, IEnumerable<IServiceOperation>> operations)
        {
            var env = await DispatchTestBackend.NewEnvironmentAsync();
            var job = await env.CreateJobAsync("so-session");
            if (tenant is not null) await env.ExecAsync("UPDATE jobs SET tenant_id = @t WHERE id = @j;", ("@t", tenant), ("@j", job));
            var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
            await env.AuthorizeAsync(admit.AttemptId);
            var rig = new Rig { Env = env, Admit = admit };
            rig.WorkerWrites = rig._toParent.Writer.AsStream();
            var session = new ServiceOperationSession(env.Store, env.Node, new ServiceOperationRegistry(operations(env)),
                Guid.ParseExact(admit.AttemptId, "N"), Guid.ParseExact(admit.AssignmentId, "N"), limits ?? new ServiceSessionLimits());
            rig.Session = session.RunAsync(rig._toParent.Reader.AsStream(), rig._toWorker.Writer.AsStream(), rig._stop.Token);
            rig.Client = rig.NewClient(TimeSpan.FromSeconds(30));
            return rig;
        }

        public WorkerServiceClient NewClient(TimeSpan timeout) =>
            new(WorkerReads, WorkerWrites, Guid.ParseExact(Admit.AttemptId, "N"), Guid.ParseExact(Admit.AssignmentId, "N"), timeout);

        public Task StopAsync() => _stop.CancelAsync();

        public Task<WorkerServiceReply> CallAsync(string operation, string arguments = "{}") =>
            Client.CallAsync(operation, JsonDocument.Parse(arguments).RootElement);

        public Task SendRawAsync(string body) =>
            WorkerFrameCodec.WriteAsync(WorkerWrites, Encoding.UTF8.GetBytes(body), WorkerServiceConstants.RequestMaximumBytes);

        public Task<ServiceSessionEnd> EndAsync() => Session.WaitAsync(TimeSpan.FromSeconds(30));

        public Task<long> RowsAsync() => Env.CountAsync("SELECT COUNT(*) FROM dispatch_service_operations;");

        public Task<long> RefusalsAsync() =>
            Env.CountAsync("SELECT COUNT(*) FROM dispatch_evidence WHERE kind = 'SERVICE_OPERATION_REFUSED';");

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Session.WaitAsync(TimeSpan.FromSeconds(30));
            _stop.Dispose();
            await Env.DisposeAsync();
        }
    }

    [Fact]
    public async Task ACallRunsForTheAdmittedIdentityAndReturnsItsResult()
    {
        var echo = Echo();
        await using var rig = await Rig.StartAsync(null, echo);
        var reply = await rig.CallAsync("test.echo", """{"tenant":"other","value":"SYNTH_SEC_MARKER_001"}""");

        Assert.Equal(WorkerServiceStatus.Succeeded, reply.Status);
        Assert.Equal("SYNTH_SEC_MARKER_001", reply.Result!.Value.GetProperty("value").GetString());
        // A tenant named in the arguments is only an argument: the identity is the admission record's.
        Assert.Equal("~unscoped", echo.Seen!.TenantKey);
        Assert.Equal("user:alice", echo.Seen.PrincipalKey);
        Assert.Equal(rig.Admit.AttemptId, echo.Seen.AttemptId);
        Assert.Equal("Succeeded", await rig.Env.TextAsync("SELECT state FROM dispatch_service_operations;"));
    }

    [Fact]
    public async Task CallsFollowEachOtherOnOneChannel()
    {
        await using var rig = await Rig.StartAsync(null, Echo());
        for (var i = 0; i < 5; i++)
            Assert.Equal(i, (await rig.CallAsync("test.echo", $$"""{"i":{{i}}}""")).Result!.Value.GetProperty("i").GetInt32());
        Assert.Equal(5, await rig.RowsAsync());
    }

    [Fact]
    public async Task ConcurrentCallersShareTheChannelSafely()
    {
        await using var rig = await Rig.StartAsync(null, Echo());
        var calls = new List<Task<int>>();
        for (var i = 0; i < 8; i++)
        {
            var value = i;
            calls.Add(Task.Run(async () => (await rig.CallAsync("test.echo", $$"""{"i":{{value}}}""")).Result!.Value.GetProperty("i").GetInt32()));
        }
        var values = await Task.WhenAll(calls);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 7 }, values);
    }

    [Fact]
    public async Task AnOperationThatIsNotRegisteredIsRefusedAndRecorded()
    {
        await using var rig = await Rig.StartAsync(null, Echo());
        var reply = await rig.CallAsync("store.execute-sql", """{"sql":"SELECT 1"}""");
        Assert.Equal(WorkerServiceStatus.Refused, reply.Status);
        Assert.Equal("SERVICE_OPERATION_UNKNOWN", reply.Code);
        Assert.Equal(0, await rig.RowsAsync());
        Assert.Equal(1, await rig.RefusalsAsync());
        // The channel is still usable: an unknown name is a refusal, not a broken conversation.
        Assert.Equal(WorkerServiceStatus.Succeeded, (await rig.CallAsync("test.echo")).Status);
    }

    [Theory]
    [InlineData("fence", "POLICY_FENCED")]
    [InlineData("cancel", "CANCEL_RECORDED")]
    public async Task RightsAreCheckedAgainForEveryCall(string lost, string code)
    {
        var echo = Echo();
        await using var rig = await Rig.StartAsync(null, echo);
        Assert.Equal(WorkerServiceStatus.Succeeded, (await rig.CallAsync("test.echo")).Status);
        if (lost == "fence") await rig.Env.Store.FencePolicyAsync(rig.Admit.AttemptId);
        else await rig.Env.Store.CancelAsync(rig.Admit.AttemptId, "user:bob", "cancel-1");

        var reply = await rig.CallAsync("test.echo");

        Assert.Equal(WorkerServiceStatus.Refused, reply.Status);
        Assert.Equal(code, reply.Code);
        Assert.Equal(1, echo.Runs);
        Assert.Equal(1, await rig.RefusalsAsync());
    }

    [Fact]
    public async Task ADenialIsRecordedAsADenial()
    {
        await using var rig = await Rig.StartAsync(null,
            new Operation("test.denied", (_, _, _) => Task.FromResult(ServiceOperationAnswer.Denied("NOT_OWNED"))));
        var reply = await rig.CallAsync("test.denied");
        Assert.Equal(WorkerServiceStatus.Denied, reply.Status);
        Assert.Equal("NOT_OWNED", reply.Code);
        Assert.Equal("Denied", await rig.Env.TextAsync("SELECT state FROM dispatch_service_operations;"));
    }

    // An exception says nothing about whether the effect happened, so the outcome stays unresolved and its text stays here.
    [Fact]
    public async Task AFaultIsUnresolvedAndDoesNotLeakItsText()
    {
        await using var rig = await Rig.StartAsync(null,
            new Operation("test.fault", (_, _, _) => throw new InvalidOperationException("SYNTH_SEC_MARKER_002")), Echo());
        var reply = await rig.CallAsync("test.fault");
        Assert.Equal(WorkerServiceStatus.Unresolved, reply.Status);
        Assert.DoesNotContain("SYNTH_SEC_MARKER_002", reply.ToString(), StringComparison.Ordinal);
        Assert.Equal("Claimed", await rig.Env.TextAsync("SELECT state FROM dispatch_service_operations;"));
        Assert.Equal(WorkerServiceStatus.Succeeded, (await rig.CallAsync("test.echo")).Status);
    }

    // The handler ignores its token and may still be working, so nothing else may run beside it.
    [Fact]
    public async Task AnOperationThatOverrunsIsUnresolvedAndEndsTheSession()
    {
        var never = new TaskCompletionSource<ServiceOperationAnswer>();
        await using var rig = await Rig.StartAsync(new ServiceSessionLimits { OperationTimeout = TimeSpan.FromMilliseconds(200) },
            new Operation("test.slow", (_, _, _) => never.Task));
        Assert.Equal(WorkerServiceStatus.Unresolved, (await rig.CallAsync("test.slow")).Status);
        Assert.Equal(ServiceSessionEnd.OperationOverran, await rig.EndAsync());
        Assert.Equal("Claimed", await rig.Env.TextAsync("SELECT state FROM dispatch_service_operations;"));
    }

    [Fact]
    public async Task AResultThatMustNotBeKeptReachesTheWorkerButNotTheStore()
    {
        await using var rig = await Rig.StartAsync(null, Echo(keepsResult: false));
        var reply = await rig.CallAsync("test.echo", """{"value":"SYNTH_SEC_MARKER_003"}""");
        Assert.Equal("SYNTH_SEC_MARKER_003", reply.Result!.Value.GetProperty("value").GetString());
        Assert.Equal("Succeeded", await rig.Env.TextAsync("SELECT state FROM dispatch_service_operations;"));
        Assert.Null(await rig.Env.TextAsync("SELECT result FROM dispatch_service_operations;"));
        Assert.DoesNotContain("SYNTH_SEC_MARKER_003", reply.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("claim")]
    [InlineData("outcome")]
    public async Task AnUncertainCommitIsNeverReportedAsSuccess(string which)
    {
        var echo = Echo();
        await using var rig = await Rig.StartAsync(null, echo);
        rig.Env.Hooks.CommitFaultFor = t => t == (which == "claim" ? "T-SO" : "T-SO-R") ? CommitFault.LoseAcknowledgement : CommitFault.None;
        Assert.Equal(WorkerServiceStatus.Unresolved, (await rig.CallAsync("test.echo")).Status);
        rig.Env.Hooks.CommitFaultFor = null;
        Assert.Equal(which == "claim" ? 0 : 1, echo.Runs);
    }

    [Theory]
    [InlineData("""{"kind":"service-request"}""")]
    [InlineData("not json")]
    [InlineData("""{"kind":"service-request","attemptId":"$A","assignmentId":"$B","seq":1,"operationId":"op-1","operation":"test.echo","arguments":{},"tenant":"other"}""")]
    [InlineData("""{"kind":"service-request","attemptId":"$A","assignmentId":"$B","seq":2,"operationId":"op-1","operation":"test.echo","arguments":{}}""")]
    [InlineData("""{"kind":"service-request","attemptId":"11111111-1111-1111-1111-111111111111","assignmentId":"$B","seq":1,"operationId":"op-1","operation":"test.echo","arguments":{}}""")]
    [InlineData("""{"kind":"service-request","attemptId":"$A","assignmentId":"11111111-1111-1111-1111-111111111111","seq":1,"operationId":"op-1","operation":"test.echo","arguments":{}}""")]
    [InlineData("""{"kind":"service-request","attemptId":"$A","assignmentId":"$B","seq":1,"operationId":"op 1","operation":"test.echo","arguments":{}}""")]
    [InlineData("""{"kind":"service-request","attemptId":"$A","assignmentId":"$B","seq":1,"operationId":"op-1","operation":"test.echo","arguments":[]}""")]
    public async Task AFrameThatBreaksTheProtocolEndsTheSessionAndRunsNothing(string body)
    {
        var echo = Echo();
        await using var rig = await Rig.StartAsync(null, echo);
        await rig.SendRawAsync(body.Replace("$A", Guid.ParseExact(rig.Admit.AttemptId, "N").ToString("D"), StringComparison.Ordinal)
            .Replace("$B", Guid.ParseExact(rig.Admit.AssignmentId, "N").ToString("D"), StringComparison.Ordinal));
        Assert.Equal(ServiceSessionEnd.ProtocolViolation, await rig.EndAsync());
        Assert.Equal(0, echo.Runs);
        Assert.Equal(0, await rig.RowsAsync());
    }

    [Fact]
    public async Task AFrameLongerThanTheLimitEndsTheSession()
    {
        await using var rig = await Rig.StartAsync(null, Echo());
        await rig.WorkerWrites.WriteAsync(new byte[] { 0x7F, 0xFF, 0xFF, 0xFF });
        await rig.WorkerWrites.FlushAsync();
        Assert.Equal(ServiceSessionEnd.ProtocolViolation, await rig.EndAsync());
    }

    [Fact]
    public async Task TooManyRefusalsEndTheSession()
    {
        await using var rig = await Rig.StartAsync(new ServiceSessionLimits { MaximumRefusals = 3 }, Echo());
        for (var i = 0; i < 3; i++) Assert.Equal(WorkerServiceStatus.Refused, (await rig.CallAsync("no.such")).Status);
        Assert.Equal(ServiceSessionEnd.TooManyRefusals, await rig.EndAsync());
        await Assert.ThrowsAsync<WorkerServiceChannelException>(() => rig.CallAsync("test.echo"));
    }

    [Fact]
    public async Task ClosingTheWorkersEndEndsTheSessionCleanly()
    {
        await using var rig = await Rig.StartAsync(null, Echo());
        await rig.CallAsync("test.echo");
        await rig.WorkerWrites.DisposeAsync();
        Assert.Equal(ServiceSessionEnd.WorkerClosed, await rig.EndAsync());
    }

    [Fact]
    public async Task StoppingTheSessionEndsItWhileTheWorkerIsSilent()
    {
        await using var rig = await Rig.StartAsync(null, Echo());
        await rig.StopAsync();
        Assert.Equal(ServiceSessionEnd.Stopped, await rig.EndAsync());
    }

    // After a lost reply the worker cannot know what happened, and a late reply must never answer a later call.
    [Fact]
    public async Task AClientThatLostAReplyNeverUsesTheChannelAgain()
    {
        var release = new TaskCompletionSource<ServiceOperationAnswer>();
        await using var rig = await Rig.StartAsync(null, new Operation("test.slow", (_, _, _) => release.Task), Echo());
        var client = rig.NewClient(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<WorkerServiceChannelException>(() => client.CallAsync("test.slow", JsonDocument.Parse("{}").RootElement));
        release.SetResult(ServiceOperationAnswer.Succeeded("{}"));
        await Assert.ThrowsAsync<WorkerServiceChannelException>(() => client.CallAsync("test.echo", JsonDocument.Parse("{}").RootElement));
    }

    [Fact]
    public async Task ARequestTooLargeToSendIsRefusedLocallyAndLeavesTheChannelUsable()
    {
        await using var rig = await Rig.StartAsync(null, Echo());
        var big = $$"""{"v":"{{new string('x', WorkerServiceConstants.RequestMaximumBytes)}}"}""";
        await Assert.ThrowsAsync<ArgumentException>(() => rig.CallAsync("test.echo", big));
        Assert.Equal(WorkerServiceStatus.Succeeded, (await rig.CallAsync("test.echo")).Status);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("big")]
    public async Task AResultThatCannotBeSentIsUnresolvedNotSuccess(string result)
    {
        var text = result == "big" ? $$"""{"v":"{{new string('x', WorkerServiceConstants.ReplyMaximumBytes)}}"}""" : result;
        await using var rig = await Rig.StartAsync(null,
            new Operation("test.bad", (_, _, _) => Task.FromResult(ServiceOperationAnswer.Succeeded(text))), Echo());
        Assert.Equal(WorkerServiceStatus.Unresolved, (await rig.CallAsync("test.bad")).Status);
        Assert.Equal(WorkerServiceStatus.Succeeded, (await rig.CallAsync("test.echo")).Status);
    }

    [Fact]
    public async Task AClaimRollbackReturnsUnresolvedWithoutRecordingARefusal()
    {
        await using var rig = await Rig.StartAsync(null, Echo());
        rig.Env.Hooks.OnPoint = (t, _, _) =>
        {
            if (t == "READ") throw new InvalidOperationException("simulated claim lookup rollback");
            return Task.CompletedTask;
        };
        try
        {
            var reply = await rig.CallAsync("test.echo");
            Assert.Equal(WorkerServiceStatus.Unresolved, reply.Status);
            Assert.Equal(DispatchCodes.ServiceOperationUnresolved, reply.Code);
        }
        finally
        {
            rig.Env.Hooks.OnPoint = null;
        }

        Assert.Equal(0, await rig.RefusalsAsync());
        await rig.StopAsync();
        Assert.Equal(ServiceSessionEnd.Stopped, await rig.EndAsync());
    }

    [Fact]
    public void ARegistryTakesOnlyDistinctValidNames()
    {
        Assert.Throws<ArgumentException>(() => new ServiceOperationRegistry([Echo(), Echo()]));
        Assert.Throws<ArgumentException>(() => new ServiceOperationRegistry([Echo("bad name")]));
    }
}
