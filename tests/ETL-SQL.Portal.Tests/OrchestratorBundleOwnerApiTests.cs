using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Portal.Tests;

/// <summary>Who may publish a new version of a bundle (#770).</summary>
[Trait("Category", "Portal")]
public class OrchestratorBundleOwnerApiTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly PrincipalGroup Finance = new("key-finance", "Finance");
    private readonly OrchestratorWebFactory _factory = new(requireFederatedIdentity: true);

    public void Dispose() => _factory.Dispose();

    private static OrchestratorCaller Person(string id, params PrincipalGroup[] groups) =>
        new("user", id, id, ["OrchestratorManager"], [.. groups.Select(g => g.Key)], Groups: groups);

    private static readonly OrchestratorCaller Admin = new("user", "root", "Root", ["Admin"], []);

    [Fact]
    public async Task FirstPublisherOwnsTheBundle_AndOnlyTheyAndAdministratorsPublishAgain()
    {
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Person("ann"), "h1"));

        Assert.Equal("user:ann", (await OwnershipAsync())!.Owner);
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Person("ann"), "h2"));
        Assert.Equal(HttpStatusCode.Forbidden, await PublishAsync(Person("bob"), "h3"));
        Assert.Equal(HttpStatusCode.Forbidden, await PublishAsync(Person("bob"), "h2")); // unchanged content
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Admin, "h4"));
        Assert.Equal("user:ann", (await OwnershipAsync())!.Owner);
        Assert.Equal(3, await VersionsAsync());
    }

    [Theory]
    [InlineData("Finance")]
    [InlineData("finance")]
    [InlineData("key-finance")]
    public async Task GroupOwnsTheBundle_AndEveryMemberCanPublish(string ownerGroup)
    {
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Person("ann", Finance), "h1", ownerGroup));

        Assert.Equal("group:key-finance", (await OwnershipAsync())!.Owner);
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Person("bob", Finance), "h2", ownerGroup));
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Person("bob", Finance), "h3"));
        // Ann left the group.
        Assert.Equal(HttpStatusCode.Forbidden, await PublishAsync(Person("ann"), "h4"));
        // A new group with the old name is another group.
        Assert.Equal(HttpStatusCode.Forbidden, await PublishAsync(Person("eve", new PrincipalGroup("key-other", "Finance")), "h4"));
        // Being in the group doesn't replace the role that allows publishing.
        Assert.Equal(HttpStatusCode.Forbidden,
            await PublishAsync(Person("vic", Finance) with { Roles = ["OrchestratorViewer"] }, "h4"));
    }

    [Fact]
    public async Task NamingAGroupYouAreNotIn_PublishesNothing()
    {
        var response = await SendAsync(Person("ann"), "h1", "Finance");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Finance", await response.Content.ReadAsStringAsync());
        Assert.Null(await OwnershipAsync());
    }

    [Fact]
    public async Task NamingAnotherGroupForAnOwnedBundle_IsAnError()
    {
        var ann = Person("ann", Finance, new PrincipalGroup("key-ops", "Ops"));
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(ann, "h1", "Finance"));

        Assert.Equal(HttpStatusCode.Conflict, await PublishAsync(ann, "h2", "Ops"));
        Assert.Equal(("group:key-finance", 1), ((await OwnershipAsync())!.Owner, await VersionsAsync()));
    }

    [Fact]
    public async Task ManageRight_AllowsPublishing_AndLowerRightsDoNot()
    {
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Person("ann"), "h1"));
        var id = (await OwnershipAsync())!.ObjectId;

        await GrantAsync(id, OrchestratorPrincipalKind.User, "bob", OrchestratorObjectPermission.Override);
        await GrantAsync(id, OrchestratorPrincipalKind.Group, Finance.Key, OrchestratorObjectPermission.Manage);

        Assert.Equal(HttpStatusCode.Forbidden, await PublishAsync(Person("bob"), "h2"));
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Person("cid", Finance), "h2"));
    }

    [Fact]
    public async Task BundleWithoutAnOwner_TakesVersionsFromAdministratorsOnly()
    {
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IBundleStore>().PublishBundleAsync(Request("h1"), BundlePublishAuthority.Unchecked);

        var refused = await SendAsync(Person("ann"), "h2");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("no owner", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Admin, "h2"));
        Assert.Null((await OwnershipAsync())!.Owner);
    }

    [Fact]
    public async Task VersionRecordsTheSignedInPerson_NotTheNameInTheRequest()
    {
        var response = await SendAsync(Person("ann", Finance), "h1", "Finance");

        var version = await response.Content.ReadFromJsonAsync<BundleVersionInfo>(Json);
        Assert.StartsWith("user:ann", version!.Publisher);
    }

    [Fact]
    public async Task WithOnlyAnApiKey_PublishingWorksAndTheBundleHasNoOwner()
    {
        using var solo = new OrchestratorWebFactory();
        var client = solo.CreateClient();
        client.DefaultRequestHeaders.Add("X-Orchestrator-Key", "test-orch-key-12345");

        foreach (var hash in new[] { "h1", "h2" })
            Assert.Equal(HttpStatusCode.OK,
                (await client.PostAsJsonAsync("/api/bundles", new { bundle = Request(hash) })).StatusCode);

        using var scope = solo.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IOrchestratorAuthorizationStore>();
        Assert.Equal("nightly", Assert.Single(await store.GetUnownedObjectsAsync(null)).Name);
    }

    [Fact]
    public async Task AdministratorHandsABundleToAGroup_AndTheOwnerGivesRights()
    {
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Person("ann"), "h1"));
        var toFinance = new { principalKind = "GROUP", principalId = Finance.Key };

        Assert.Equal(HttpStatusCode.Forbidden, (await CallAsync(Person("ann"), HttpMethod.Put, "BUNDLE/nightly/owner", toFinance)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(Admin, HttpMethod.Put, "BUNDLE/nightly/owner", toFinance)).StatusCode);

        Assert.Equal("group:key-finance", (await OwnershipAsync())!.Owner);
        Assert.Equal(HttpStatusCode.Forbidden, await PublishAsync(Person("ann"), "h2"));
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(Person("bob", Finance), HttpMethod.Put, "bundle/Nightly/USER/ann",
            new { permission = "MANAGE" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await PublishAsync(Person("ann"), "h2"));
        Assert.Contains("ann", await (await CallAsync(Person("bob", Finance), HttpMethod.Get, "BUNDLE/nightly")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NoContent,
            (await CallAsync(Person("bob", Finance), HttpMethod.Delete, "BUNDLE/nightly/USER/ann")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await PublishAsync(Person("ann"), "h3"));
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(Admin, HttpMethod.Get, "BUNDLE/other")).StatusCode);
    }

    [Fact]
    public async Task GroupAdoptsBundlesOnly()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBundleStore>()
                .PublishBundleAsync(Request("h1"), BundlePublishAuthority.Unchecked);
            await scope.ServiceProvider.GetRequiredService<IJobHistoryStore>()
                .SaveJobAsync(new JobDefinition("old-job", "SELECT 1;", 1, "HOUR", null, null, null, true));
        }

        var all = await CallAsync(Admin, HttpMethod.Post, "adopt", new { principalKind = "GROUP", principalId = Finance.Key });
        Assert.Equal(HttpStatusCode.BadRequest, all.StatusCode);
        Assert.Contains("BUNDLE", await all.Content.ReadAsStringAsync());
        Assert.Null((await OwnershipAsync())!.Owner);

        var bundles = await CallAsync(Admin, HttpMethod.Post, "adopt",
            new { principalKind = "GROUP", principalId = Finance.Key, kind = "BUNDLE" });
        Assert.Equal(HttpStatusCode.OK, bundles.StatusCode);
        Assert.Equal("group:key-finance", (await OwnershipAsync())!.Owner);
        var left = await (await CallAsync(Admin, HttpMethod.Get, "unowned")).Content.ReadAsStringAsync();
        Assert.Contains("old-job", left);
        Assert.DoesNotContain("nightly", left);
    }

    private Task<HttpResponseMessage> CallAsync(OrchestratorCaller caller, HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, "/api/authorization/" + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Add("X-Orchestrator-Key", "test-orch-key-12345");
        request.Headers.Add(OrchestratorIdentityAssertion.HeaderName,
            OrchestratorIdentityAssertion.Create(caller, OrchestratorWebFactory.IdentitySecret));
        return _factory.CreateClient().SendAsync(request);
    }

    private static BundlePublishRequest Request(string hash) => new(
        "nightly", "main.etlsql", [new BundlePublishFile("main.etlsql", $"SELECT '{hash}';", hash, 12, "application/etlsql")],
        [], hash, "MACHINE", null, "somebody-else", null);

    private async Task<HttpStatusCode> PublishAsync(OrchestratorCaller caller, string hash, string? ownerGroup = null) =>
        (await SendAsync(caller, hash, ownerGroup)).StatusCode;

    private Task<HttpResponseMessage> SendAsync(OrchestratorCaller caller, string hash, string? ownerGroup = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/bundles")
        {
            Content = JsonContent.Create(new { bundle = Request(hash), ownerGroup })
        };
        request.Headers.Add("X-Orchestrator-Key", "test-orch-key-12345");
        request.Headers.Add(OrchestratorIdentityAssertion.HeaderName,
            OrchestratorIdentityAssertion.Create(caller, OrchestratorWebFactory.IdentitySecret));
        return _factory.CreateClient().SendAsync(request);
    }

    private async Task<OrchestratorObjectOwnership?> OwnershipAsync()
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IOrchestratorAuthorizationStore>()
            .GetObjectOwnershipAsync(null, OrchestratorObjectKind.Bundle, "nightly");
    }

    private async Task<int> VersionsAsync()
    {
        using var scope = _factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IBundleStore>().GetVersionsAsync("nightly")).Count();
    }

    private async Task GrantAsync(
        string id, OrchestratorPrincipalKind kind, string principal, OrchestratorObjectPermission permission)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IOrchestratorAuthorizationStore>().SaveObjectGrantAsync(
            new OrchestratorObjectGrant(id, OrchestratorObjectKind.Bundle, kind, principal, permission, "user:ann"));
    }
}
