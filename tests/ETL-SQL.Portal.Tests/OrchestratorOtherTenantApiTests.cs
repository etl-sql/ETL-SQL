using System.Net;
using System.Net.Http.Json;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Portal.Tests;

/// <summary>
/// An Orchestrator that belongs to one tenant refuses callers of another one. They must not end up among the
/// objects without a tenant, which that Orchestrator can still have from before it got its tenant.
/// </summary>
[Trait("Category", "Portal")]
public class OrchestratorOtherTenantApiTests : IDisposable
{
    private readonly OrchestratorWebFactory _shared = new(requireFederatedIdentity: true);
    private readonly WebApplicationFactory<ETL_SQL.Orchestrator.Service.OrchestratorMarker> _factory;

    public OrchestratorOtherTenantApiTests() =>
        _factory = _shared.WithWebHostBuilder(host => host.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Orchestrator:TenantId"] = "tenant-a" })));

    public void Dispose()
    {
        _factory.Dispose();
        _shared.Dispose();
    }

    private static OrchestratorCaller Admin(string? tenant) => new("user", "root", "Root", ["Admin"], [], tenant);

    [Theory]
    [InlineData("GET", "/api/authorization/unowned")]
    [InlineData("GET", "/api/authorization/BUNDLE/nightly")]
    [InlineData("PUT", "/api/authorization/BUNDLE/nightly/owner")]
    [InlineData("PUT", "/api/authorization/JOB/old-job/owner")]
    [InlineData("POST", "/api/authorization/adopt")]
    [InlineData("GET", "/api/scheduled-jobs")]
    [InlineData("GET", "/api/bundles")]
    public async Task AnAdministratorOfAnotherTenant_IsRefused(string method, string path)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IBundleStore>().PublishBundleAsync(new BundlePublishRequest(
            "nightly", "main.etlsql", [new BundlePublishFile("main.etlsql", "SELECT 1;", "h", 9, "application/etlsql")],
            [], "h", "MACHINE", null, "somebody", null), BundlePublishAuthority.Unchecked);
        await scope.ServiceProvider.GetRequiredService<IJobHistoryStore>()
            .SaveJobAsync(new JobDefinition("old-job", "SELECT 1;", 1, "HOUR", null, null, null, true));

        var response = await SendAsync(Admin("tenant-b"), method, path);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var unowned = await scope.ServiceProvider.GetRequiredService<IOrchestratorAuthorizationStore>().GetUnownedObjectsAsync(null);
        Assert.Equal(["nightly", "old-job"], unowned.Select(o => o.Name).Order());
    }

    [Theory]
    [InlineData("tenant-a")]
    [InlineData(null)]
    public async Task ItsOwnAdministrator_IsNot(string? tenant) =>
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(Admin(tenant), "GET", "/api/authorization/unowned")).StatusCode);

    private Task<HttpResponseMessage> SendAsync(OrchestratorCaller caller, string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method != "GET")
            request.Content = JsonContent.Create(new { principalKind = "USER", principalId = "mallory" });
        request.Headers.Add("X-Orchestrator-Key", "test-orch-key-12345");
        request.Headers.Add(OrchestratorIdentityAssertion.HeaderName,
            OrchestratorIdentityAssertion.Create(caller, OrchestratorWebFactory.IdentitySecret));
        return _factory.CreateClient().SendAsync(request);
    }
}
