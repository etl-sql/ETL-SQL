using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ETL_SQL.Core.Governance;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Portal.Tests;

[Trait("Category", "Portal")]
public class OrchestratorConnectionCatalogApiTests : IDisposable
{
    private const string ValidKey = "test-orch-key-12345";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly OrchestratorWebFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Endpoints_RejectAnonymousCallers()
    {
        var client = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/connections")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PutAsJsonAsync("/api/admin/connections/x", new { connectorType = "MSSQL" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.DeleteAsync("/api/admin/connections/x")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/connections/export")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/api/admin/connections/import", Array.Empty<object>())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/connections/x/impact")).StatusCode);
    }

    [Fact]
    public async Task ListAndExport_FlagAnEntryWhoseDefinitionCannotBeRead()
    {
        var client = _factory.CreateClient();
        foreach (var alias in new[] { "good_smtp", "broken_smtp" })
        {
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Put, $"/api/admin/connections/{alias}", new
            {
                connectorType = "SMTP",
                options = new Dictionary<string, string> { ["HOST"] = "smtp.example.test" }
            })).StatusCode);
        }
        // A corrupt entry, as after restoring a catalog protected under another node's key.
        await File.WriteAllTextAsync(Path.Combine(_factory.TempDir, "connections", "broken_smtp.connection"), "not a protected payload");

        foreach (var path in new[] { "/api/admin/connections", "/api/admin/connections/export" })
        {
            var response = await SendAsync(client, HttpMethod.Get, path, null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var entries = (await response.Content.ReadFromJsonAsync<JsonArray>(Json))!;

            var good = Assert.Single(entries, e => e!["alias"]!.GetValue<string>() == "good_smtp")!;
            Assert.Equal("SMTP", good["connectorType"]!.GetValue<string>());
            Assert.Null(good["readError"]);

            // Listed, but never as an empty healthy connection.
            var broken = Assert.Single(entries, e => e!["alias"]!.GetValue<string>() == "broken_smtp")!;
            Assert.False(string.IsNullOrEmpty(broken["readError"]?.GetValue<string>()));
            Assert.DoesNotContain("not a protected payload", broken.ToJsonString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Lifecycle_SetVerifyDisableEnableDelete_UsesLocalCatalog()
    {
        var client = _factory.CreateClient();
        var securityEvents = new RecordingSecurityEventSink();
        using var securityEventScope = new SecurityEventSinkScope(securityEvents);

        var raw = await SendAsync(client, HttpMethod.Put, "/api/admin/connections/raw_smtp", new
        {
            connectorType = "SMTP",
            options = new Dictionary<string, string>
            {
                ["HOST"] = "smtp.example.test",
                ["PASSWORD"] = "plain-text"
            }
        });
        Assert.Equal(HttpStatusCode.BadRequest, raw.StatusCode);

        var set = await SendAsync(client, HttpMethod.Put, "/api/admin/connections/notify_smtp", new
        {
            connectorType = "SMTP",
            options = new Dictionary<string, string>
            {
                ["HOST"] = "smtp.example.test",
                ["USER"] = "etl",
                ["PASSWORD"] = "SECRET:smtp_password"
            }
        });
        Assert.Equal(HttpStatusCode.NoContent, set.StatusCode);

        var list = await SendAsync(client, HttpMethod.Get, "/api/admin/connections", null);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listed = await list.Content.ReadFromJsonAsync<JsonArray>(Json);
        var entry = Assert.Single(listed!);
        Assert.Equal("notify_smtp", entry!["alias"]!.GetValue<string>());
        Assert.Equal("SMTP", entry["connectorType"]!.GetValue<string>());
        Assert.Equal("active", entry["status"]!.GetValue<string>());
        Assert.Contains("SECRET:smtp_password", entry.ToJsonString());

        var provider = _factory.Services.GetRequiredService<IConnectionCatalogProvider>();
        var definition = await provider.ResolveAsync("notify_smtp");
        Assert.Equal("smtp.example.test", definition.Options["HOST"]);
        Assert.Equal("SECRET:smtp_password", definition.Options["PASSWORD"]);

        var job = await SendAsync(client, HttpMethod.Post, "/api/scheduled-jobs", new
        {
            name = "notify-impact-job",
            scriptText = "CREATE CONNECTION smtp AS SMTP('SHARED:notify_smtp');",
            interval = 1,
            unit = "HOUR"
        });
        Assert.Equal(HttpStatusCode.Created, job.StatusCode);

        var impact = await SendAsync(client, HttpMethod.Get, "/api/admin/connections/notify_smtp/impact", null);
        Assert.Equal(HttpStatusCode.OK, impact.StatusCode);
        var impactBody = await impact.Content.ReadFromJsonAsync<JsonObject>(Json);
        Assert.Equal("SHARED:notify_smtp", impactBody!["reference"]!.GetValue<string>());
        Assert.Equal(1, impactBody["consumerCount"]!.GetValue<int>());
        Assert.Equal("notify-impact-job",
            impactBody["consumers"]!.AsArray()[0]!["name"]!.GetValue<string>());

        var mockSet = await SendAsync(client, HttpMethod.Put, "/api/admin/connections/mock_conn", new
        {
            connectorType = "MOCKDB",
            options = new Dictionary<string, string>()
        });
        Assert.Equal(HttpStatusCode.NoContent, mockSet.StatusCode);
        var test = await SendAsync(client, HttpMethod.Post, "/api/admin/connections/mock_conn/test", null);
        Assert.Equal(HttpStatusCode.OK, test.StatusCode);
        var testBody = await test.Content.ReadFromJsonAsync<JsonObject>(Json);
        Assert.Equal("mock_conn", testBody!["alias"]!.GetValue<string>());
        Assert.NotEmpty(testBody["steps"]!.AsArray());

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(client, HttpMethod.Post, "/api/admin/connections/notify_smtp/disable", null)).StatusCode);
        var disabled = await SendAsync(client, HttpMethod.Get, "/api/admin/connections/notify_smtp", null);
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        var disabledBody = await disabled.Content.ReadFromJsonAsync<JsonObject>(Json);
        Assert.Equal("disabled", disabledBody!["status"]!.GetValue<string>());
        Assert.Equal("SMTP", disabledBody["connectorType"]!.GetValue<string>());
        Assert.Equal("SECRET:smtp_password",
            disabledBody["options"]!["PASSWORD"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Conflict,
            (await SendAsync(client, HttpMethod.Post, "/api/admin/connections/notify_smtp/test", null)).StatusCode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ResolveAsync("notify_smtp"));

        var disabledExport = await SendAsync(client, HttpMethod.Get, "/api/admin/connections/export", null);
        Assert.Equal(HttpStatusCode.OK, disabledExport.StatusCode);
        var disabledExported = await disabledExport.Content.ReadFromJsonAsync<JsonArray>(Json);
        var disabledEntry = Assert.Single(disabledExported!, e => e!["alias"]!.GetValue<string>() == "notify_smtp");
        Assert.Equal("disabled", disabledEntry!["status"]!.GetValue<string>());
        Assert.Equal("SECRET:smtp_password", disabledEntry["options"]!["PASSWORD"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(client, HttpMethod.Post, "/api/admin/connections/notify_smtp/enable", null)).StatusCode);
        Assert.Equal("SECRET:smtp_password", (await provider.ResolveAsync("notify_smtp")).Options["PASSWORD"]);

        var export = await SendAsync(client, HttpMethod.Get, "/api/admin/connections/export", null);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var exported = await export.Content.ReadFromJsonAsync<JsonArray>(Json);
        Assert.Contains(exported!, e => e!["alias"]!.GetValue<string>() == "notify_smtp");

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(client, HttpMethod.Delete, "/api/admin/connections/notify_smtp", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(client, HttpMethod.Delete, "/api/admin/connections/mock_conn", null)).StatusCode);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => provider.ResolveAsync("notify_smtp"));

        var import = await SendAsync(client, HttpMethod.Post, "/api/admin/connections/import", exported);
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.Equal("SECRET:smtp_password", (await provider.ResolveAsync("notify_smtp")).Options["PASSWORD"]);

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(client, HttpMethod.Delete, "/api/admin/connections/notify_smtp", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(client, HttpMethod.Post, "/api/admin/connections/import", disabledExported)).StatusCode);
        Assert.Equal(SecretLifecycleStatus.Disabled,
            await ((IWritableConnectionCatalogProvider)provider).GetStatusAsync("notify_smtp"));
        var reimportedDisabled = await SendAsync(client, HttpMethod.Get, "/api/admin/connections/notify_smtp", null);
        var reimportedDisabledBody = await reimportedDisabled.Content.ReadFromJsonAsync<JsonObject>(Json);
        Assert.Equal("SECRET:smtp_password",
            reimportedDisabledBody!["options"]!["PASSWORD"]!.GetValue<string>());

        AssertConnectionEvent(securityEvents, SecurityEventType.OperationDenied, "SHARED_CONNECTION_WRITE_DENIED", "SHARED_CONNECTION:raw_smtp");
        AssertConnectionEvent(securityEvents, SecurityEventType.CatalogMutation, "SHARED_CONNECTION_CREATE", "SHARED_CONNECTION:notify_smtp");
        AssertConnectionEvent(securityEvents, SecurityEventType.CatalogMutation, "SHARED_CONNECTION_CREATE", "SHARED_CONNECTION:mock_conn");
        AssertConnectionEvent(securityEvents, SecurityEventType.CatalogMutation, "SHARED_CONNECTION_TEST", "SHARED_CONNECTION:mock_conn");
        AssertConnectionEvent(securityEvents, SecurityEventType.CatalogMutation, "SHARED_CONNECTION_IMPACT", "SHARED_CONNECTION:notify_smtp");
        AssertConnectionEvent(securityEvents, SecurityEventType.CatalogMutation, "SHARED_CONNECTION_DISABLE", "SHARED_CONNECTION:notify_smtp");
        AssertConnectionEvent(securityEvents, SecurityEventType.OperationDenied, "SHARED_CONNECTION_TEST_DENIED", "SHARED_CONNECTION:notify_smtp");
        AssertConnectionEvent(securityEvents, SecurityEventType.CatalogMutation, "SHARED_CONNECTION_EXPORT", "SHARED_CONNECTION:*");
        AssertConnectionEvent(securityEvents, SecurityEventType.CatalogMutation, "SHARED_CONNECTION_ENABLE", "SHARED_CONNECTION:notify_smtp");
        AssertConnectionEvent(securityEvents, SecurityEventType.CatalogMutation, "SHARED_CONNECTION_DELETE", "SHARED_CONNECTION:notify_smtp");
        AssertConnectionEvent(securityEvents, SecurityEventType.CatalogMutation, "SHARED_CONNECTION_IMPORT", "SHARED_CONNECTION:*");
        Assert.DoesNotContain(securityEvents.Events, e =>
            e.Reason.Contains("SECRET:smtp_password", StringComparison.OrdinalIgnoreCase)
            || e.Reason.Contains("plain-text", StringComparison.OrdinalIgnoreCase)
            || e.SanitizedTarget.Contains("SECRET:", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WebhookLifecycle_PreservesSecretUrlAndFailsClosedWhenSecretIsMissing()
    {
        var client = _factory.CreateClient();

        var set = await SendAsync(client, HttpMethod.Put, "/api/admin/connections/notify_webhook", new
        {
            connectorType = "WEBHOOK",
            options = new Dictionary<string, string>
            {
                ["URL"] = "SECRET:webhook_url",
                ["FORMAT"] = "generic"
            }
        });
        Assert.Equal(HttpStatusCode.NoContent, set.StatusCode);

        var detail = await SendAsync(client, HttpMethod.Get, "/api/admin/connections/notify_webhook", null);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var detailBody = await detail.Content.ReadFromJsonAsync<JsonObject>(Json);
        Assert.Equal("WEBHOOK", detailBody!["connectorType"]!.GetValue<string>());
        Assert.Equal("SECRET:webhook_url", detailBody["options"]!["URL"]!.GetValue<string>());

        var test = await SendAsync(client, HttpMethod.Post, "/api/admin/connections/notify_webhook/test", null);
        Assert.Equal(HttpStatusCode.Conflict, test.StatusCode);
        var testBody = await test.Content.ReadAsStringAsync();
        Assert.Contains("unresolvable", testBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", testBody, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(client, HttpMethod.Post, "/api/admin/connections/notify_webhook/disable", null)).StatusCode);

        var disabledExport = await SendAsync(client, HttpMethod.Get, "/api/admin/connections/export", null);
        Assert.Equal(HttpStatusCode.OK, disabledExport.StatusCode);
        var exported = await disabledExport.Content.ReadFromJsonAsync<JsonArray>(Json);
        var exportedWebhook = Assert.Single(exported!, e => e!["alias"]!.GetValue<string>() == "notify_webhook");
        Assert.Equal("disabled", exportedWebhook!["status"]!.GetValue<string>());
        Assert.Equal("SECRET:webhook_url", exportedWebhook["options"]!["URL"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(client, HttpMethod.Delete, "/api/admin/connections/notify_webhook", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(client, HttpMethod.Post, "/api/admin/connections/import", exported)).StatusCode);

        var provider = (IWritableConnectionCatalogProvider)_factory.Services.GetRequiredService<IConnectionCatalogProvider>();
        Assert.Equal(SecretLifecycleStatus.Disabled, await provider.GetStatusAsync("notify_webhook"));
        var definition = await provider.GetDefinitionAsync("notify_webhook");
        Assert.True(definition.Disabled);
        Assert.Equal("SECRET:webhook_url", definition.Options["URL"]);
    }

    [Fact]
    public async Task FederatedMode_ConnectionAdministrationRequiresAnAdministrator()
    {
        // The catalog holds every tenant's connection definitions and secret references. A signed
        // caller without administrator authority — a Viewer, or a read-scoped automation — was
        // accepted on every one of these routes.
        using var factory = new OrchestratorWebFactory(requireFederatedIdentity: true);
        using var client = factory.CreateClient();
        var viewer = new OrchestratorCaller("user", "viewer-1", "Vera Viewer", ["Viewer"], []);
        var readScopedAdmin = new OrchestratorCaller(
            "service", "svc-1", "Read automation", ["Admin"], [], null, ["orchestrator.read"]);
        var admin = new OrchestratorCaller("user", "admin-1", "Ada Admin", ["Admin"], []);
        var smtp = new
        {
            connectorType = "SMTP",
            options = new Dictionary<string, string> { ["HOST"] = "smtp.example.test", ["PASSWORD"] = "SECRET:pw" }
        };

        foreach (var caller in new[] { viewer, readScopedAdmin })
        {
            Assert.Equal(HttpStatusCode.Forbidden,
                (await SendAsAsync(client, caller, HttpMethod.Get, "/api/admin/connections", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await SendAsAsync(client, caller, HttpMethod.Get, "/api/admin/connections/export", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await SendAsAsync(client, caller, HttpMethod.Put, "/api/admin/connections/probe", smtp)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await SendAsAsync(client, caller, HttpMethod.Delete, "/api/admin/connections/probe", null)).StatusCode);
        }

        var provider = (IWritableConnectionCatalogProvider)factory.Services.GetRequiredService<IConnectionCatalogProvider>();
        Assert.Equal(SecretLifecycleStatus.NotFound, await provider.GetStatusAsync("probe"));

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsAsync(client, admin, HttpMethod.Put, "/api/admin/connections/probe", smtp)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsAsync(client, admin, HttpMethod.Get, "/api/admin/connections", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsAsync(client, admin, HttpMethod.Delete, "/api/admin/connections/probe", null)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("CompatBreak", "0.24")]
    public async Task TenantAdmin_ConnectionCatalogAdministration_RequiresDedicatedOrchestrator(bool dedicated)
    {
        using var factory = new OrchestratorWebFactory(requireFederatedIdentity: true);
        using var dedicatedFactory = dedicated
            ? factory.WithWebHostBuilder(host => host.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Orchestrator:TenantId"] = "tenant-a" })))
            : null;
        var activeFactory = dedicatedFactory ?? factory;
        using var client = activeFactory.CreateClient();
        var alice = new OrchestratorCaller(
            "user", "alice", "Alice", ["Admin"], ["g1"], "tenant-a",
            ["orchestrator.admin"], ["Finance"]);
        var bob = new OrchestratorCaller(
            "user", "bob", "Bob", ["Viewer"], [], "tenant-a",
            ["orchestrator.execute"], []);

        var put = await SendAsAsync(client, alice, HttpMethod.Put, "/api/admin/connections/tenant_a_conn", new
        {
            connectorType = "MOCKDB",
            options = new Dictionary<string, string>(),
            allowedGroups = new[] { "Engineering" }
        });
        if (!dedicated)
        {
            Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await SendAsAsync(client, alice, HttpMethod.Get, "/api/admin/secrets", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await SendAsAsync(client, alice, HttpMethod.Get, "/api/admin/connections/tenant_a_conn/impact", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await SendAsAsync(client, alice, HttpMethod.Post, "/management/stop", null)).StatusCode);
            return;
        }
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);

        var detail = await SendAsAsync(client, alice, HttpMethod.Get, "/api/admin/connections/tenant_a_conn", null);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var body = await detail.Content.ReadFromJsonAsync<JsonObject>(Json);
        Assert.Equal("user:alice", body!["ownerPrincipal"]!.GetValue<string>());
        Assert.Equal("tenant-a", body["tenantId"]!.GetValue<string>());
        Assert.True(body["requireAcl"]!.GetValue<bool>());

        var provider = activeFactory.Services.GetRequiredService<IConnectionCatalogProvider>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            provider.ResolveAsync("tenant_a_conn", identity: null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            provider.ResolveAsync("tenant_a_conn", new ExecutionIdentity
            {
                EffectiveUser = bob.PrincipalKey,
                RealUser = bob.AuditActor,
                TenantId = "tenant-a",
                IsAdmin = false
            }));

        var ownerResolved = await provider.ResolveAsync("tenant_a_conn", new ExecutionIdentity
        {
            EffectiveUser = alice.PrincipalKey,
            RealUser = alice.AuditActor,
            TenantId = "tenant-a",
            IsAdmin = false
        });
        Assert.Equal("MOCKDB", ownerResolved.ConnectorType);

        var groupResolved = await provider.ResolveAsync("tenant_a_conn", new ExecutionIdentity
        {
            EffectiveUser = "user:eng",
            RealUser = "user:eng",
            TenantId = "tenant-a",
            IsAdmin = false,
            Groups = ["Engineering"]
        });
        Assert.Equal("MOCKDB", groupResolved.ConnectorType);
    }

    private static Task<HttpResponseMessage> SendAsAsync(
        HttpClient client, OrchestratorCaller caller, HttpMethod method, string uri, object? body)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("X-Orchestrator-Key", ValidKey);
        request.Headers.Add(
            OrchestratorIdentityAssertion.HeaderName,
            OrchestratorIdentityAssertion.Create(caller, OrchestratorWebFactory.IdentitySecret));
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string uri,
        object? body)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("X-Orchestrator-Key", ValidKey);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return client.SendAsync(request);
    }

    private static void AssertConnectionEvent(
        RecordingSecurityEventSink sink,
        SecurityEventType type,
        string action,
        string target)
    {
        Assert.Contains(sink.Events, e =>
            e.Type == type
            && e.SanitizedTarget == target
            && e.Reason.Contains(action, StringComparison.Ordinal));
    }

    private sealed class SecurityEventSinkScope : IDisposable
    {
        private readonly ISecurityEventSink _previous;

        public SecurityEventSinkScope(ISecurityEventSink sink)
        {
            _previous = SecurityEventRuntime.Sink;
            SecurityEventRuntime.Sink = sink;
        }

        public void Dispose() => SecurityEventRuntime.Sink = _previous;
    }

    private sealed class RecordingSecurityEventSink : ISecurityEventSink
    {
        public List<SecurityEvent> Events { get; } = [];

        public void Emit(SecurityEvent securityEvent) => Events.Add(securityEvent);
    }
}
