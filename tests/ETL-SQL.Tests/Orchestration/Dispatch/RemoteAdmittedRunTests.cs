using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// The remote executor's side of remote admission (<see cref="RemoteAdmittedRun"/>) against the Orchestrator's
/// (<see cref="RemoteAdmissionEndpoint"/>) over an in-memory channel: nothing runs without a grant, the run sees only
/// the granted texts and records every send, and what it reports settles the attempt.
/// </summary>
public abstract class RemoteAdmittedRunTests
{
    private const string Client = "portal-a#1";
    private static readonly RemoteAdmissionCaller Caller = new("user:alice", "tenant-a");

    private protected abstract Task<DispatchTestEnvironment> NewEnvironmentAsync();

    /// <summary>The channel an HTTP transport would be, without the transport.</summary>
    private sealed class InMemoryChannel(RemoteAdmissionEndpoint endpoint, RemoteAdmissionCaller caller) : IRemoteAdmissionChannel
    {
        public int Renewals;
        public bool RefuseRenewal;
        public bool FailRenewal;
        public readonly TaskCompletionSource SecondRenewal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<RemoteAdmittedMessage> AdmitAsync(RemoteAdmitMessage message, CancellationToken cancellationToken) =>
            endpoint.AdmitAsync(caller, message, cancellationToken);

        public async Task<RemoteRenewedMessage> RenewAsync(RemoteRenewMessage message, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref Renewals) == 2) SecondRenewal.TrySetResult();
            if (FailRenewal) throw new HttpRequestExceptionStandIn("the Orchestrator could not be reached");
            return RefuseRenewal ? new RemoteRenewedMessage(false, DispatchCodes.LeaseNotHeld) : await endpoint.RenewAsync(caller, message, cancellationToken);
        }

        public Task<RemoteGrantedMessage> GrantAsync(RemoteGrantMessage message, CancellationToken cancellationToken) =>
            endpoint.GrantAsync(caller, message, cancellationToken);

        public Task<RemoteReportedMessage> ReportAsync(RemoteReportMessage message, CancellationToken cancellationToken) =>
            endpoint.ReportAsync(caller, message, cancellationToken);
    }

    private sealed class HttpRequestExceptionStandIn(string message) : Exception(message);

    /// <summary>Waits until the run is cancelled; a run never cancelled fails the test after a bound rather than hanging.</summary>
    private static async Task<bool> UntilCancelledAsync(CancellationToken token)
    {
        try
        {
            await new TaskCompletionSource().Task.WaitAsync(TimeSpan.FromSeconds(30), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return true;
        }
        return false;
    }

    private static InMemoryChannel Channel(DispatchTestEnvironment env) =>
        new(new RemoteAdmissionEndpoint(new RemoteAdmissionService(env.Store, env.Node, _ => null, DispatchTestEnvironment.LeaseUs)), Caller);

    private static RemoteAdmittedRun Runner(IRemoteAdmissionChannel channel, TimeSpan? renewEvery = null) =>
        new(channel, Client, renewEvery ?? TimeSpan.FromMinutes(5));

    private static string LibName => Path.GetFullPath(Path.Combine(Path.GetTempPath(), "etlsql-remote", "lib.etlsql"));

    private static RemoteScriptMessage WithInclude(string text) => new(
        "RUN SCRIPT 'lib.etlsql';",
        [new RemoteIncludeMessage(LibName, ArtifactBinding.DigestOf(text), text)],
        [new RemoteResolutionMessage(null, "lib.etlsql", LibName)]);

    private static Task<string?> PhaseAsync(DispatchTestEnvironment env, string producerId) =>
        env.TextAsync("SELECT a.phase FROM dispatch_attempts a JOIN producers p ON p.attempt_id = a.attempt_id WHERE p.producer_id = @p;",
            ("@p", producerId));

    private static bool Send()
    {
        using var send = MutationGuard.Begin(EffectKind.DatabaseStatement, "remote-target");
        send.Complete();
        return true;
    }

    [Fact]
    public async Task TheRunSeesTheGrantedTextAndItsSendsSettleTheAttempt()
    {
        await using var env = await NewEnvironmentAsync();
        string? seen = null;

        var result = await Runner(Channel(env)).RunAsync(RemoteAdhocKinds.PortalReport, WithInclude("SELECT 'lib' AS v;"), _ =>
        {
            seen = ArtifactBinding.AdmittedText(LibName);
            Assert.NotNull(MutationGuard.Current);
            return Task.FromResult(Send());
        });

        Assert.True(result.Ran);
        Assert.Equal("SELECT 'lib' AS v;", seen);
        Assert.True(result.Report!.Accepted);
        Assert.Equal(nameof(EffectAmbiguity.None), result.Report.Ambiguity);
        Assert.Equal("Succeeded", await PhaseAsync(env, result.Grant!.ProducerId!));
        Assert.Null(MutationGuard.Current);
        Assert.Null(ArtifactBinding.Current);
    }

    [Fact]
    public async Task NothingRunsWithoutAGrant()
    {
        await using var env = await NewEnvironmentAsync();
        var ran = false;

        // The include the script reaches was not sent: the grant is refused, so the run never starts.
        var script = new RemoteScriptMessage("RUN SCRIPT 'lib.etlsql';", [], []);
        var result = await Runner(Channel(env)).RunAsync(RemoteAdhocKinds.PortalReport, script, _ =>
        {
            ran = true;
            return Task.FromResult(true);
        });

        Assert.False(result.Ran);
        Assert.False(ran);
        Assert.False(result.Grant!.Granted);
    }

    // A sent digest that does not match its text is dropped, so the include is unresolved and nothing is granted.
    [Fact]
    public async Task AnIncludeWhoseDigestDoesNotMatchItsTextIsNotGranted()
    {
        await using var env = await NewEnvironmentAsync();
        var forged = new RemoteScriptMessage("RUN SCRIPT 'lib.etlsql';",
            [new RemoteIncludeMessage(LibName, ArtifactBinding.DigestOf("SELECT 'classified' AS v;"), "SELECT 'other' AS v;")],
            [new RemoteResolutionMessage(null, "lib.etlsql", LibName)]);
        var ran = false;

        var result = await Runner(Channel(env)).RunAsync(RemoteAdhocKinds.PortalReport, forged, _ =>
        {
            ran = true;
            return Task.FromResult(true);
        });

        Assert.False(result.Ran);
        Assert.False(ran);
    }

    [Fact]
    public async Task ARunThatThrowsIsReportedWithoutARegisterAndHeld()
    {
        await using var env = await NewEnvironmentAsync();
        var channel = Channel(env);
        string? producer = null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner(channel).RunAsync(RemoteAdhocKinds.PortalReport,
            RemoteScriptMessage.Inline("SELECT 1 AS x;"), _ =>
            {
                Send();
                producer = MutationGuard.Current is not null ? "seen" : null;
                throw new InvalidOperationException("the run faulted");
            }));

        Assert.Equal("seen", producer);
        Assert.Equal("Ambiguous", await env.TextAsync("SELECT phase FROM dispatch_attempts;"));
        Assert.Equal(HostedRecordedRun.UnsettledReason, await env.TextAsync("SELECT reason_code FROM holds;"));
    }

    [Fact]
    public async Task AFailedRunWithASealedRegisterSettlesAsFailed()
    {
        await using var env = await NewEnvironmentAsync();

        var result = await Runner(Channel(env)).RunAsync(RemoteAdhocKinds.PortalReport, RemoteScriptMessage.Inline("SELECT 1 AS x;"),
            _ => Task.FromResult(false));

        Assert.True(result.Ran);
        Assert.False(result.Success);
        Assert.True(result.Report!.Accepted);
        Assert.Equal("Failed", await PhaseAsync(env, result.Grant!.ProducerId!));
    }

    // If the lease cannot be renewed, recovery may already have taken the attempt: the run is cancelled.
    [Fact]
    public async Task ALostLeaseCancelsTheRun()
    {
        await using var env = await NewEnvironmentAsync();
        var channel = Channel(env);
        channel.RefuseRenewal = true;
        var cancelled = false;

        var result = await Runner(channel, TimeSpan.FromMilliseconds(20)).RunAsync(RemoteAdhocKinds.PortalReport,
            RemoteScriptMessage.Inline("SELECT 1 AS x;"), async token =>
            {
                cancelled = await UntilCancelledAsync(token);
                return false;
            });

        Assert.True(cancelled);
        Assert.Equal(DispatchCodes.LeaseNotHeld, result.LeaseLost);
        Assert.True(result.Report!.Accepted);
    }

    // A renewal that cannot reach the Orchestrator is a lost lease: the run is cancelled and still reported.
    [Fact]
    public async Task ARenewalThatFailsCancelsTheRunAndItIsStillReported()
    {
        await using var env = await NewEnvironmentAsync();
        var channel = Channel(env);
        channel.FailRenewal = true;
        var cancelled = false;

        var result = await Runner(channel, TimeSpan.FromMilliseconds(20)).RunAsync(RemoteAdhocKinds.PortalReport,
            RemoteScriptMessage.Inline("SELECT 1 AS x;"), async token =>
            {
                cancelled = await UntilCancelledAsync(token);
                return false;
            });

        Assert.True(cancelled);
        Assert.StartsWith("LEASE_RENEWAL_FAILED", result.LeaseLost);
        Assert.True(result.Report!.Accepted);
        Assert.Equal("Failed", await PhaseAsync(env, result.Grant!.ProducerId!));
    }

    [Fact]
    public async Task TheLeaseIsRenewedWhileTheRunLasts()
    {
        await using var env = await NewEnvironmentAsync();
        var channel = Channel(env);

        var result = await Runner(channel, TimeSpan.FromMilliseconds(20)).RunAsync(RemoteAdhocKinds.PortalReport,
            RemoteScriptMessage.Inline("SELECT 1 AS x;"), async token =>
            {
                await channel.SecondRenewal.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                return true;
            });

        Assert.Null(result.LeaseLost);
        Assert.True(result.Report!.Accepted);
        Assert.Equal("Succeeded", await PhaseAsync(env, result.Grant!.ProducerId!));
    }
}

public sealed class SqliteRemoteAdmittedRunTests : RemoteAdmittedRunTests
{
    private protected override async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
            DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path));
    }
}

/// <summary>The remote run on a real PostgreSQL server (Integration lane; Docker).</summary>
[Trait("Category", "Integration")]
public sealed class PostgresRemoteAdmittedRunTests(PostgresDispatchFixture fixture)
    : RemoteAdmittedRunTests, IClassFixture<PostgresDispatchFixture>
{
    private protected override async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new NpgsqlOrchestratorDialect(connectionString),
            DispatchStoreProvider.Postgres(connectionString), () =>
            {
                using var pooled = new Npgsql.NpgsqlConnection(connectionString);
                Npgsql.NpgsqlConnection.ClearPool(pooled);
                return Task.CompletedTask;
            });
    }
}
