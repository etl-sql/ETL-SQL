using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Orchestrator.Channels;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// The HTTP transport of remote admission: every message survives JSON both ways, including the sealed register, so
/// a run over HTTP settles the attempt exactly as it does in memory; and a refused request runs nothing.
/// </summary>
public sealed class HttpRemoteAdmissionChannelTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly RemoteAdmissionCaller Caller = new("user:alice", "tenant-a");

    /// <summary>Serves the four routes from the endpoint, through JSON, the way the Orchestrator service would.</summary>
    private sealed class EndpointHandler(RemoteAdmissionEndpoint endpoint, HttpStatusCode? refuseWith = null) : HttpMessageHandler
    {
        public int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            if (refuseWith is { } status)
                return new HttpResponseMessage(status);
            var route = request.RequestUri!.AbsolutePath.TrimStart('/');
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            object answer = route switch
            {
                RemoteAdmissionRoutes.Admit => await endpoint.AdmitAsync(Caller, Read<RemoteAdmitMessage>(body), cancellationToken),
                RemoteAdmissionRoutes.Renew => await endpoint.RenewAsync(Caller, Read<RemoteRenewMessage>(body), cancellationToken),
                RemoteAdmissionRoutes.Grant => await endpoint.GrantAsync(Caller, Read<RemoteGrantMessage>(body), cancellationToken),
                RemoteAdmissionRoutes.Report => await endpoint.ReportAsync(Caller, Read<RemoteReportMessage>(body), cancellationToken),
                _ => throw new InvalidOperationException("Unknown route " + route),
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType(), options: Json) };
        }

        private static T Read<T>(string body) => JsonSerializer.Deserialize<T>(body, Json)!;
    }

    private static async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
            DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path));
    }

    private static RemoteAdmissionEndpoint Endpoint(DispatchTestEnvironment env) =>
        new(new RemoteAdmissionService(env.Store, env.Node, _ => null, DispatchTestEnvironment.LeaseUs));

    private static HttpRemoteAdmissionChannel Channel(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://orchestrator.test/") });

    [Fact]
    public async Task ARunOverHttpSeesTheGrantedTextAndSettlesTheAttempt()
    {
        await using var env = await NewEnvironmentAsync();
        var name = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "etlsql-remote", "lib.etlsql"));
        const string text = "SELECT 'lib' AS v;";
        var script = new RemoteScriptMessage("RUN SCRIPT 'lib.etlsql';",
            [new RemoteIncludeMessage(name, ArtifactBinding.DigestOf(text), text)],
            [new RemoteResolutionMessage(null, "lib.etlsql", name)]);
        string? seen = null;

        var result = await new RemoteAdmittedRun(Channel(new EndpointHandler(Endpoint(env))), "portal-a#1", TimeSpan.FromMinutes(5))
            .RunAsync(RemoteAdhocKinds.PortalDesigner, script, _ =>
            {
                seen = ArtifactBinding.AdmittedText(name);
                using (var send = MutationGuard.Begin(EffectKind.DatabaseStatement, "remote-target"))
                    send.Complete();
                return Task.FromResult(true);
            });

        Assert.Equal(text, seen);
        Assert.True(result.Report!.Accepted);
        Assert.Equal(nameof(EffectAmbiguity.None), result.Report.Ambiguity);
        Assert.Equal("Succeeded", await env.TextAsync("SELECT phase FROM dispatch_attempts;"));
        Assert.Equal("remote:portal-designer", await env.TextAsync("SELECT producer_kind FROM producers;"));
    }

    [Fact]
    public async Task ARefusedRequestRunsNothing()
    {
        await using var env = await NewEnvironmentAsync();
        var handler = new EndpointHandler(Endpoint(env), HttpStatusCode.Forbidden);
        var ran = false;

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new RemoteAdmittedRun(Channel(handler), "portal-a#1", TimeSpan.FromMinutes(5)).RunAsync(RemoteAdhocKinds.PortalReport,
                RemoteScriptMessage.Inline("SELECT 1 AS x;"), _ =>
                {
                    ran = true;
                    return Task.FromResult(true);
                }));

        Assert.False(ran);
        Assert.Equal(1, handler.Requests);
        Assert.Equal("0", await env.TextAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
    }
}
