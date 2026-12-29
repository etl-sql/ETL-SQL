using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Portal.Tests.Orchestration;

public sealed class DispatchCutoverEndpointsTests
{
    private const string ApiKey = "test-orch-key-12345";

    private static readonly (string Method, string Path)[] AllDispatchRoutes =
    [
        ("GET", "/api/dispatch/health"),
        ("GET", "/api/dispatch/completions"),
        ("GET", "/api/dispatch/holds"),
        ("GET", "/api/dispatch/holds/h-1"),
        ("POST", "/api/dispatch/holds/h-1/settle"),
        ("POST", "/api/dispatch/holds/h-1/attest"),
        ("POST", "/api/dispatch/holds/release"),
        ("GET", "/api/dispatch/deliveries/held"),
        ("POST", "/api/dispatch/deliveries/held/settle"),
        ("POST", "/api/dispatch/deliveries/held/attest-sender-lost"),
        ("GET", "/api/dispatch/admin/liveness"),
        ("POST", "/api/dispatch/admin/liveness/clear"),
        ("GET", "/api/dispatch/admin/recovery"),
        ("POST", "/api/dispatch/admin/quarantine/release"),
        ("POST", "/" + RemoteAdmissionRoutes.Admit),
        ("POST", "/" + RemoteAdmissionRoutes.Renew),
        ("POST", "/" + RemoteAdmissionRoutes.Grant),
        ("POST", "/" + RemoteAdmissionRoutes.Report),
    ];

    private sealed class EnabledFlagFactory : OrchestratorWebFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Orchestration:DurableDispatch:Enabled"] = "true",
                });
            });
        }
    }

    private static HttpRequestMessage BuildRequest(string method, string path, bool authenticated)
    {
        var req = new HttpRequestMessage(new HttpMethod(method), path);
        if (authenticated)
            req.Headers.Add("X-Orchestrator-Key", ApiKey);
        if (method == "POST")
            req.Content = JsonContent.Create(new { });
        return req;
    }

    [Fact]
    public async Task AllDispatchRoutes_RequireAuthentication_AndFailClosedWhenDisabledByDefault()
    {
        await using var factory = new OrchestratorWebFactory();
        using var client = factory.CreateClient();

        foreach (var (method, path) in AllDispatchRoutes)
        {
            using var unauthResp = await client.SendAsync(BuildRequest(method, path, authenticated: false));
            Assert.True(
                unauthResp.StatusCode == HttpStatusCode.Unauthorized,
                $"{method} {path} unauthenticated returned {(int)unauthResp.StatusCode}, expected 401.");

            using var authResp = await client.SendAsync(BuildRequest(method, path, authenticated: true));
            var body = await authResp.Content.ReadAsStringAsync();
            Assert.True(
                authResp.StatusCode == HttpStatusCode.ServiceUnavailable,
                $"{method} {path} default-off returned {(int)authResp.StatusCode} ({body}), expected 503.");
            Assert.Contains("DURABLE_DISPATCH_DISABLED", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AllDispatchRoutes_WhenEnabledWithoutStartupBarrier_FailClosedWithBarrierPending()
    {
        await using var factory = new EnabledFlagFactory();
        using var client = factory.CreateClient();

        foreach (var (method, path) in AllDispatchRoutes)
        {
            using var resp = await client.SendAsync(BuildRequest(method, path, authenticated: true));
            var body = await resp.Content.ReadAsStringAsync();
            Assert.True(
                resp.StatusCode == HttpStatusCode.ServiceUnavailable,
                $"{method} {path} pre-barrier returned {(int)resp.StatusCode} ({body}), expected 503.");
            Assert.Contains("STARTUP_BARRIER_PENDING", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PostJobs_WhenEnabled_RequiresIdempotencyKey_AndBlocksBeforeStartupBarrier()
    {
        await using var factory = new EnabledFlagFactory();
        using var client = factory.CreateClient();

        // Missing Idempotency-Key MUST return 400 and never fall back to legacy execution.
        using var missingKey = BuildRequest("POST", "/jobs", authenticated: true);
        missingKey.Content = JsonContent.Create(new { scriptText = "PRINT 'hi';", label = "test" });
        using var missingResp = await client.SendAsync(missingKey);
        var missingBody = await missingResp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, missingResp.StatusCode);
        Assert.Contains("IDEMPOTENCY_KEY_REQUIRED", missingBody, StringComparison.Ordinal);

        // With Idempotency-Key before startup barrier, MUST fail closed with 503.
        using var withKey = BuildRequest("POST", "/jobs", authenticated: true);
        withKey.Headers.Add("Idempotency-Key", "idem-test-1");
        withKey.Content = JsonContent.Create(new { scriptText = "PRINT 'hi';", label = "test" });
        using var barrierResp = await client.SendAsync(withKey);
        var barrierBody = await barrierResp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, barrierResp.StatusCode);
        Assert.Contains("STARTUP_BARRIER_PENDING", barrierBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RoutingHelpers_WhenDisabledByDefault_ReturnNullLeavingLegacyPathUnchanged()
    {
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var identity = new ETL_SQL.Core.Governance.ExecutionIdentity
        {
            EffectiveUser = "user:a",
            RealUser = "user:a",
            IsAdmin = false,
            Roles = []
        };
        Assert.Null(await ETL_SQL.Orchestrator.Service.DispatchCutoverEndpoints.TryRouteAdHocAsync(ctx, "PRINT 'x';", "lbl", identity, default));
        Assert.Null(await ETL_SQL.Orchestrator.Service.DispatchCutoverEndpoints.TryRouteTriggerAsync(ctx, "job-1", identity, default));
        Assert.Null(await ETL_SQL.Orchestrator.Service.DispatchCutoverEndpoints.TryRouteCancelAsync(ctx, "job-1", identity, default));
    }

    [Fact]
    public void MapOutcome_Returns503ForStoreErrorAndUnknown_Never404Or409()
    {
        var storeResult = ETL_SQL.Orchestrator.Service.DispatchCutoverEndpoints.MapOutcomeByName("RolledBack", "STORE_ERROR") as Microsoft.AspNetCore.Http.IStatusCodeHttpResult;
        Assert.NotNull(storeResult);
        Assert.Equal(503, storeResult!.StatusCode);

        var unknownResult = ETL_SQL.Orchestrator.Service.DispatchCutoverEndpoints.MapOutcomeByName("Unknown", "COMMIT_UNKNOWN") as Microsoft.AspNetCore.Http.IStatusCodeHttpResult;
        Assert.NotNull(unknownResult);
        Assert.Equal(503, unknownResult!.StatusCode);

        var notFoundResult = ETL_SQL.Orchestrator.Service.DispatchCutoverEndpoints.MapOutcomeByName("Refused", "NOT_FOUND") as Microsoft.AspNetCore.Http.IStatusCodeHttpResult;
        Assert.NotNull(notFoundResult);
        Assert.Equal(404, notFoundResult!.StatusCode);
    }
}
