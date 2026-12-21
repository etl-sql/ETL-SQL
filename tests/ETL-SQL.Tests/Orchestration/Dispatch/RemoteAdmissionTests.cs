using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Remote admission: a remote executor admits a jobless occurrence, takes a
/// single-use grant bound to one invocation, and reports the register it sealed; the outcome is settled by E-5.
/// </summary>
public abstract class RemoteAdmissionTests
{
    private const string Client = "portal-a#1";
    private const string Tenant = "tenant-a";
    private const string Script = "SELECT 1 AS x;";

    private protected abstract Task<DispatchTestEnvironment> NewEnvironmentAsync();

    private static RemoteAdmissionService Service(DispatchTestEnvironment env) =>
        new(env.Store, env.Node, _ => null, DispatchTestEnvironment.LeaseUs);

    private static EffectRegisterSummary Sealed(bool overflowed = false) =>
        new(Sealed: true, Overflowed: overflowed, Begun: 0, Completed: 1, Uncertain: 0, RolledBack: 0, BegunAfterSeal: 0,
            RemoteContinuationOpen: 0, HandoffsAcknowledged: 0);

    private static async Task<AdmitResult> AdmitAsync(
        DispatchTestEnvironment env, RemoteScriptSnapshot? script = null, string kind = RemoteAdhocKinds.PortalReport)
    {
        var admitted = await Service(env).AdmitAsync(new RemoteAdmitRequest(
            Guid.NewGuid().ToString("N"), "user:alice", "tenant-a", kind, Client, script ?? RemoteScriptSnapshot.Inline(Script)));
        Assert.True(admitted.Kind == DispatchOutcomeKind.Acknowledged, admitted + " " + admitted.Error);
        return admitted.Value!;
    }

    private static Task<RemoteGrant> GrantAsync(
        DispatchTestEnvironment env, string attemptId, string invocation = "inv-1", string client = Client, RemoteScriptSnapshot? script = null) =>
        Service(env).GrantAsync(new RemoteGrantRequest(attemptId, Tenant, client, invocation, script ?? RemoteScriptSnapshot.Inline(Script)));

    private static RemoteReport Report(string attemptId, string producerId, string invocation, bool success, EffectRegisterSummary? summary,
        string client = Client, string tenant = Tenant) =>
        new(attemptId, tenant, client, producerId, invocation, success, summary);

    private static Task<string?> PhaseAsync(DispatchTestEnvironment env, string attemptId) =>
        env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attemptId));

    private static RemoteScriptSnapshot WithInclude(string includedText) => new(
        "RUN SCRIPT 'lib.etlsql';",
        [new RemoteIncludedScript("/scripts/lib.etlsql", includedText)],
        [new RemoteResolution(null, "lib.etlsql", "/scripts/lib.etlsql")]);

    [Fact]
    public async Task AGrantedInvocationThatReportsASealedRegisterSucceeds()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);

        var grant = await GrantAsync(env, admit.AttemptId);
        Assert.True(grant.Granted);
        Assert.Equal("inv-1", await env.TextAsync("SELECT handle FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        Assert.Equal("remote:portal-report", await env.TextAsync("SELECT producer_kind FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));

        var report = await Service(env).ReportAsync(Report(admit.AttemptId, grant.ProducerId!, "inv-1", true, Sealed()));

        Assert.Equal(DispatchOutcomeKind.Acknowledged, report.Kind);
        Assert.Equal(EffectAmbiguity.None, report.Value!.Ambiguity);
        Assert.Equal("Succeeded", await PhaseAsync(env, admit.AttemptId));
        Assert.Equal("Retired", await env.TextAsync("SELECT local_state FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        Assert.Equal("1", await env.TextAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }

    // 42b AST-DD2-08 #6: single-use, bound to one invocation.
    [Fact]
    public async Task TheGrantIsSingleUse()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);
        Assert.True((await GrantAsync(env, admit.AttemptId, "inv-1")).Granted);

        var second = await GrantAsync(env, admit.AttemptId, "inv-2");

        Assert.False(second.Granted);
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM producers WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }

    [Fact]
    public async Task AGrantNeedsAnInvocationId()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);
        Assert.False((await GrantAsync(env, admit.AttemptId, invocation: " ")).Granted);
        Assert.Equal("Created", await PhaseAsync(env, admit.AttemptId));
    }

    [Fact]
    public async Task OnlyTheLeaseOwnerMayTakeTheGrant()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);

        var grant = await GrantAsync(env, admit.AttemptId, client: "portal-b#1");

        Assert.False(grant.Granted);
        Assert.Equal(DispatchCodes.LeaseNotHeld, grant.Code);
        Assert.Equal("Created", await PhaseAsync(env, admit.AttemptId));
    }

    [Fact]
    public async Task AGrantForADifferentScriptIsRefusedBeforeAuth()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);

        var grant = await GrantAsync(env, admit.AttemptId, script: RemoteScriptSnapshot.Inline("SELECT 2 AS x;"));

        Assert.Equal(HostedAdmissionStatus.ScriptMismatch, grant.Status);
        Assert.Equal("Created", await PhaseAsync(env, admit.AttemptId));
    }

    // The included text the client sent is what is bound and returned for the executor to run.
    [Fact]
    public async Task AnIncludeIsBoundFromTheTextTheClientSent()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env, WithInclude("SELECT 'lib' AS v;"));

        var changed = await GrantAsync(env, admit.AttemptId, script: WithInclude("SELECT 'changed' AS v;"));
        Assert.Equal(HostedAdmissionStatus.ScriptMismatch, changed.Status);

        var grant = await GrantAsync(env, admit.AttemptId, script: WithInclude("SELECT 'lib' AS v;"));
        Assert.True(grant.Granted);
        var artifact = Assert.Single(grant.Manifest!);
        Assert.Equal("/scripts/lib.etlsql", artifact.CanonicalName);
        Assert.Equal("SELECT 'lib' AS v;", artifact.Text);
    }

    // Only what the binding reached is handed back: a script the client sent but nothing includes is not run.
    [Fact]
    public async Task OnlyReachedIncludesAreHandedBack()
    {
        await using var env = await NewEnvironmentAsync();
        var extra = WithInclude("SELECT 'lib' AS v;") is var s
            ? s with { Includes = [.. s.Includes, new RemoteIncludedScript("/scripts/unused.etlsql", "SELECT 'unused' AS v;")] }
            : null!;
        var admit = await AdmitAsync(env, extra);

        var grant = await GrantAsync(env, admit.AttemptId, script: extra);

        Assert.Equal("/scripts/lib.etlsql", Assert.Single(grant.Manifest!).CanonicalName);
    }

    // A jobless attempt admitted for an executor in this process is not the remote executor's to take.
    [Fact]
    public async Task AnAttemptAdmittedForAnotherExecutorIsNotGrantedRemotely()
    {
        await using var env = await NewEnvironmentAsync();
        var admitted = await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "adhoc",
            DispatchTestEnvironment.Script, TenantKey: "tenant-a", AdhocKind: RemoteAdhocKinds.PortalReport,
            OccurrenceLeaseOwner: Client, OccurrenceLeaseUs: DispatchTestEnvironment.LeaseUs), env.Node);
        Assert.Equal(DispatchOutcomeKind.Acknowledged, admitted.Kind);

        var grant = await GrantAsync(env, admitted.Value!.AttemptId);

        Assert.False(grant.Granted);
        Assert.Equal(DispatchCodes.WrongTarget, grant.Code);
        Assert.Equal("Created", await PhaseAsync(env, admitted.Value.AttemptId));
    }

    [Fact]
    public async Task AnIncludeWhoseTextWasNotSentIsRefused()
    {
        await using var env = await NewEnvironmentAsync();
        var missing = new RemoteScriptSnapshot("RUN SCRIPT 'lib.etlsql';", [], []);
        var admit = await AdmitAsync(env, missing);

        var grant = await GrantAsync(env, admit.AttemptId, script: missing);

        Assert.Equal(HostedAdmissionStatus.UnsupportedRoute, grant.Status);
        Assert.Contains(grant.Refusals, r => r.Route == UnsupportedRoute.UnresolvedDependency);
        Assert.Equal("ClosedUndelivered", await PhaseAsync(env, admit.AttemptId));
    }

    [Fact]
    public async Task AReportForAnotherInvocationIsRefused()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);
        var grant = await GrantAsync(env, admit.AttemptId);

        var report = await Service(env).ReportAsync(Report(admit.AttemptId, grant.ProducerId!, "inv-other", true, Sealed()));

        Assert.Equal(DispatchOutcomeKind.Refused, report.Kind);
        Assert.Equal(DispatchCodes.WrongTarget, report.Code);
        Assert.Equal("DeliveryPossible", await PhaseAsync(env, admit.AttemptId));
    }

    [Fact]
    public async Task AReportFromAnotherClientInstanceIsRefused()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);
        var grant = await GrantAsync(env, admit.AttemptId);

        var report = await Service(env).ReportAsync(Report(admit.AttemptId, grant.ProducerId!, "inv-1", true, Sealed(), client: "portal-b#1"));

        Assert.Equal(DispatchCodes.WrongTarget, report.Code);
        Assert.Equal("DeliveryPossible", await PhaseAsync(env, admit.AttemptId));
    }

    // The tenant comes from the verified caller: another tenant can neither take the grant, renew, nor report.
    [Fact]
    public async Task AnotherTenantCannotGrantRenewOrReport()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);

        var foreign = await Service(env).GrantAsync(new RemoteGrantRequest(admit.AttemptId, "tenant-b", Client, "inv-1", RemoteScriptSnapshot.Inline(Script)));
        Assert.False(foreign.Granted);
        Assert.Equal(DispatchCodes.LeaseNotHeld, (await Service(env).RenewAsync(admit.OccurrenceId, "tenant-b", Client)).Code);

        var grant = await GrantAsync(env, admit.AttemptId);
        var report = await Service(env).ReportAsync(Report(admit.AttemptId, grant.ProducerId!, "inv-1", true, Sealed(), tenant: "tenant-b"));
        Assert.Equal(DispatchOutcomeKind.Refused, report.Kind);
        Assert.Equal("DeliveryPossible", await PhaseAsync(env, admit.AttemptId));
    }

    // Two entries the executing host could fold into one name could make it run a text other than the one classified.
    [Theory]
    [InlineData("/scripts/lib.etlsql")]
    [InlineData("/SCRIPTS/LIB.etlsql")]
    [InlineData("\\scripts\\lib.etlsql")]
    public async Task ASnapshotNamingAnIncludeTwiceIsRefused(string duplicate)
    {
        await using var env = await NewEnvironmentAsync();
        var good = WithInclude("SELECT 'lib' AS v;");
        var twice = good with { Includes = [.. good.Includes, new RemoteIncludedScript(duplicate, "SELECT 'other' AS v;")] };

        var admitted = await Service(env).AdmitAsync(new RemoteAdmitRequest(
            Guid.NewGuid().ToString("N"), "user:alice", Tenant, RemoteAdhocKinds.PortalReport, Client, twice));
        Assert.Equal(DispatchCodes.SnapshotInvalid, admitted.Code);

        var admit = await AdmitAsync(env, good);
        var grant = await GrantAsync(env, admit.AttemptId, script: twice);
        Assert.False(grant.Granted);
        Assert.Equal(DispatchCodes.SnapshotInvalid, grant.Code);
        Assert.Equal("Created", await PhaseAsync(env, admit.AttemptId));
    }

    [Fact]
    public async Task AReportWithoutARegisterHoldsTheAttempt()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);
        var grant = await GrantAsync(env, admit.AttemptId);

        var report = await Service(env).ReportAsync(Report(admit.AttemptId, grant.ProducerId!, "inv-1", false, summary: null));

        Assert.Equal(EffectAmbiguity.Absent, report.Value!.Ambiguity);
        Assert.Equal("Ambiguous", await PhaseAsync(env, admit.AttemptId));
        Assert.Equal(HostedRecordedRun.UnsettledReason,
            await env.TextAsync("SELECT reason_code FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }

    [Fact]
    public async Task AnOverflowedReportIsHeldAsOverflowed()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);
        var grant = await GrantAsync(env, admit.AttemptId);

        await Service(env).ReportAsync(Report(admit.AttemptId, grant.ProducerId!, "inv-1", false, Sealed(overflowed: true)));

        Assert.Equal(HostedRecordedRun.OverflowReason,
            await env.TextAsync("SELECT reason_code FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }

    [Fact]
    public async Task AnUnknownKindIsNotAdmitted()
    {
        await using var env = await NewEnvironmentAsync();
        var admitted = await Service(env).AdmitAsync(new RemoteAdmitRequest(
            Guid.NewGuid().ToString("N"), "user:alice", "tenant-a", "shell", Client, RemoteScriptSnapshot.Inline(Script)));
        Assert.Equal(DispatchOutcomeKind.Refused, admitted.Kind);
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM occurrences;"));
    }

    [Fact]
    public async Task TheGrantIsRefusedWhileDispatchIsSuspended()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);
        Assert.Equal(DispatchOutcomeKind.Acknowledged, (await env.Store.SuspendAsync("investigation")).Kind);

        var grant = await GrantAsync(env, admit.AttemptId);

        Assert.False(grant.Granted);
        Assert.Equal(DispatchCodes.Suspended, grant.Code);
    }

    [Fact]
    public async Task OnlyTheOwnerRenewsALiveLease()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);

        Assert.Equal(DispatchOutcomeKind.Acknowledged, (await Service(env).RenewAsync(admit.OccurrenceId, Tenant, Client)).Kind);
        Assert.Equal(DispatchCodes.LeaseNotHeld, (await Service(env).RenewAsync(admit.OccurrenceId, Tenant, "portal-b#1")).Code);
        await env.ExecAsync("UPDATE occurrences SET lease_expires_us = 1 WHERE occurrence_id = @o;", ("@o", admit.OccurrenceId));
        Assert.Equal(DispatchCodes.LeaseNotHeld, (await Service(env).RenewAsync(admit.OccurrenceId, Tenant, Client)).Code);
    }

    // A client that dies after its grant never reports: its lease lapses and the sweeper holds the attempt.
    [Fact]
    public async Task AnUnreportedInvocationIsHeldByTheSweeper()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await AdmitAsync(env);
        Assert.True((await GrantAsync(env, admit.AttemptId)).Granted);
        await env.ExecAsync("UPDATE occurrences SET lease_expires_us = 1 WHERE occurrence_id = @o;", ("@o", admit.OccurrenceId));

        await new DispatchRecoverySweeper(env.Store, env.Legacy, "node-a", NullLogger.Instance).SweepOnceAsync();

        Assert.Equal("Ambiguous", await PhaseAsync(env, admit.AttemptId));
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }
}

/// <summary>Remote admission on a real SQLite file (default lane; no Docker).</summary>
public sealed class SqliteRemoteAdmissionTests : RemoteAdmissionTests
{
    private protected override async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
            DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path));
    }
}

/// <summary>Remote admission on a real PostgreSQL server (Integration lane; Docker).</summary>
[Trait("Category", "Integration")]
public sealed class PostgresRemoteAdmissionTests(PostgresDispatchFixture fixture)
    : RemoteAdmissionTests, IClassFixture<PostgresDispatchFixture>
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
