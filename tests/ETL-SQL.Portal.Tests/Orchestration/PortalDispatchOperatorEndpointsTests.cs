using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using ETL_SQL.Portal.Controllers;
using ETL_SQL.Portal.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Portal.Tests.Orchestration;

public sealed class PortalDispatchOperatorEndpointsTests
{
    [Fact]
    public void PortalRemoteAdmissionBridge_IsInactiveByDefault_AndFailsClosedWhenEnabledWithoutConfig()
    {
        var disabledCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        var portalCfg = new PortalConfig { DatabasePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "portal-bridge-test.db") };
        var protector = new OrchestratorApiKeyProtector(
            Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("bridge-test"));
        var emptySettings = new OrchestratorSettingsService(portalCfg, protector);
        var disabledBridge = new PortalRemoteAdmissionBridge(disabledCfg, emptySettings, channel: null);

        Assert.False(disabledBridge.IsEnabled);
        Assert.Null(disabledBridge.ActiveChannel);
        Assert.Null(disabledBridge.GetChannelOrThrowIfMisconfigured());
        Assert.Equal((false, PortalRemoteAdmissionBridge.DisabledCode), disabledBridge.CheckReadiness());

        var enabledCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PortalRemoteAdmissionBridge.DisabledSectionKey] = "true",
            })
            .Build();
        var enabledBridge = new PortalRemoteAdmissionBridge(enabledCfg, emptySettings, channel: null);

        Assert.True(enabledBridge.IsEnabled);
        Assert.Equal((false, PortalRemoteAdmissionBridge.MisconfiguredCode), enabledBridge.CheckReadiness());
        var ex = Assert.Throws<InvalidOperationException>(() => enabledBridge.GetChannelOrThrowIfMisconfigured());
        Assert.Equal(PortalRemoteAdmissionBridge.MisconfiguredCode, ex.Message);
    }

    [Fact]
    public void OrchestratorController_MapsDispatchRoutes_WithAdminAuthorizationOnMutations()
    {
        var mutatingActions = new[]
        {
            nameof(OrchestratorController.SettleDispatchHold),
            nameof(OrchestratorController.AttestDispatchHold),
            nameof(OrchestratorController.ReleaseDispatchHolds),
            nameof(OrchestratorController.SettleHeldDispatchDelivery),
            nameof(OrchestratorController.AttestDispatchDeliverySenderLost),
            nameof(OrchestratorController.ListDispatchLiveness),
            nameof(OrchestratorController.ClearDispatchLiveness),
            nameof(OrchestratorController.GetDispatchRecovery),
            nameof(OrchestratorController.ReleaseDispatchQuarantine),
        };

        foreach (var name in mutatingActions)
        {
            var method = typeof(OrchestratorController).GetMethod(name, BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(method);
            var auth = method!.GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(auth);
            Assert.Equal("Admin", auth!.Roles);
        }

        var readActions = new[]
        {
            nameof(OrchestratorController.GetDispatchHealth),
            nameof(OrchestratorController.ListDispatchHolds),
            nameof(OrchestratorController.GetDispatchHold),
            nameof(OrchestratorController.ListHeldDispatchDeliveries),
        };
        foreach (var name in readActions)
        {
            var method = typeof(OrchestratorController).GetMethod(name, BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(method);
            Assert.NotNull(method!.GetCustomAttribute<HttpGetAttribute>());
        }
    }

    [Fact]
    public async Task PortalDispatchEndpoints_RequireAuthentication()
    {
        await using var factory = new PortalWebFactory();
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var routes = new[]
        {
            "/api/orchestrator/dispatch/health",
            "/api/orchestrator/dispatch/holds",
            "/api/orchestrator/dispatch/deliveries/held",
            "/api/orchestrator/dispatch/admin/liveness",
            "/api/orchestrator/dispatch/admin/recovery",
        };
        foreach (var route in routes)
        {
            using var resp = await client.GetAsync(route);
            Assert.True(
                resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Redirect,
                $"GET {route} unauthenticated returned {(int)resp.StatusCode}.");
        }
    }
}
