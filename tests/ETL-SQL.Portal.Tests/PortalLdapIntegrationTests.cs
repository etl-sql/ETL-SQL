using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Models;
using ETL_SQL.Portal.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace ETL_SQL.Portal.Tests
{
    public class PortalLdapReadinessTests
    {
        [Fact]
        public void SetupBindCannotSignalReadiness()
        {
            const string setup = "Starting OpenLDAP...\nslapd starting";
            Assert.False(PortalLdapIntegrationTests.OpenLdapPortalWebFactory.IsReady(setup, () => true));
            const string final = setup + "\nRunning /container/run/process/slapd/run...";
            Assert.False(PortalLdapIntegrationTests.OpenLdapPortalWebFactory.IsReady(final, () => false));
            Assert.True(PortalLdapIntegrationTests.OpenLdapPortalWebFactory.IsReady(final, () => true));
        }


    }

    // Real Testcontainers/Docker LDAP integration — tagged Integration so the
    // non-Docker fast/portal/full lanes (and CI on windows-latest, which has no
    // Linux Docker daemon) skip it; it runs in the Docker-backed integration lane.
    [Trait("Category", "Integration")]
    [Trait("CertificationClass", "DockerRealIntegration")]
    public class PortalLdapIntegrationTests : IClassFixture<PortalLdapIntegrationTests.OpenLdapPortalWebFactory>
    {
        private readonly HttpClient _client;
        private readonly OpenLdapPortalWebFactory _factory;

        public PortalLdapIntegrationTests(OpenLdapPortalWebFactory factory)
        {
            _factory = factory;
            _client = factory.CreateClient();
        }

        public class OpenLdapPortalWebFactory : PortalWebFactory, IAsyncLifetime
        {
            private const string JohnDn = "cn=john,ou=users,dc=etl-sql,dc=org";
            private const string PublisherGroupDn = "cn=GG-Portal-Publishers,ou=groups,dc=etl-sql,dc=org";
            private IContainer? _ldapContainer;

            public int LdapPort { get; private set; }

            private System.DirectoryServices.Protocols.LdapConnection CreateLdapConnection()
            {
                var identifier = new System.DirectoryServices.Protocols.LdapDirectoryIdentifier("127.0.0.1", LdapPort);
                var connection = new System.DirectoryServices.Protocols.LdapConnection(identifier)
                {
                    Credential = new NetworkCredential("cn=admin,dc=etl-sql,dc=org", "adminpassword"),
                    AuthType = System.DirectoryServices.Protocols.AuthType.Basic
                };
                connection.SessionOptions.ProtocolVersion = 3;
                connection.Bind();
                return connection;
            }

            public void RemoveJohnFromPublisherGroup()
            {
                using var connection = CreateLdapConnection();
                connection.SendRequest(new System.DirectoryServices.Protocols.ModifyRequest(
                    PublisherGroupDn,
                    System.DirectoryServices.Protocols.DirectoryAttributeOperation.Delete,
                    "member",
                    JohnDn));
            }

            public void DeleteJohn()
            {
                using var connection = CreateLdapConnection();
                connection.SendRequest(new System.DirectoryServices.Protocols.DeleteRequest(JohnDn));
            }

            internal static bool IsReady(string logs, Func<bool> bind) =>
                logs.Contains("Running /container/run/process/slapd/run", StringComparison.Ordinal) && bind();

            private bool CanBind()
            {
                try
                {
                    using var probe = CreateLdapConnection();
                    probe.Bind();
                    return true;
                }
                catch (System.DirectoryServices.Protocols.LdapException)
                {
                    return false;
                }
            }

            public async Task InitializeAsync()
            {
                // 1. Start the container
                _ldapContainer = new ContainerBuilder("osixia/openldap:1.5.0")
                    .WithName($"etl-sql-ldap-portal-{Guid.NewGuid():N}")
                    .WithLabel("test-suite", "ETL-SQL.Integration")
                    .WithPortBinding(389, true)
                    .WithEnvironment("LDAP_ORGANISATION", "ETL-SQL")
                    .WithEnvironment("LDAP_DOMAIN", "etl-sql.org")
                    .WithEnvironment("LDAP_ADMIN_PASSWORD", "adminpassword")
                    .WithWaitStrategy(Wait.ForUnixContainer()
                        .UntilInternalTcpPortIsAvailable(389))
                    .Build();

                await _ldapContainer.StartAsync();
                LdapPort = _ldapContainer.GetMappedPublicPort(389);

                // Setup can accept binds before the image stops its temporary server.
                await ETL_SQL.TestSupport.LoadAwareWait.UntilAsync(
                    "LDAP container accepts an admin bind",
                    async ct =>
                    {
                        var (stdout, stderr) = await _ldapContainer.GetLogsAsync(ct: ct);
                        return IsReady(stdout + "\n" + stderr, CanBind);
                    },
                    ready => ready,
                    TimeSpan.FromSeconds(30),
                    TimeSpan.FromMilliseconds(250));

                // 2. Seed LDAP entries using standard System.DirectoryServices.Protocols
                using var conn = CreateLdapConnection();

                try
                {
                    // Create OU=users
                    conn.SendRequest(new System.DirectoryServices.Protocols.AddRequest(
                        "ou=users,dc=etl-sql,dc=org",
                        new System.DirectoryServices.Protocols.DirectoryAttribute[]
                        {
                            new("objectClass", "organizationalUnit"),
                            new("ou", "users")
                        }
                    ));

                    // Create OU=groups
                    conn.SendRequest(new System.DirectoryServices.Protocols.AddRequest(
                        "ou=groups,dc=etl-sql,dc=org",
                        new System.DirectoryServices.Protocols.DirectoryAttribute[]
                        {
                            new("objectClass", "organizationalUnit"),
                            new("ou", "groups")
                        }
                    ));

                    // Create test user 'john'
                    conn.SendRequest(new System.DirectoryServices.Protocols.AddRequest(
                        JohnDn,
                        new System.DirectoryServices.Protocols.DirectoryAttribute[]
                        {
                            new("objectClass", new[] { "inetOrgPerson", "organizationalPerson", "person" }),
                            new("cn", "john"),
                            new("sn", "Doe"),
                            new("givenName", "John"),
                            new("displayName", "John Doe"),
                            new("mail", "john@etl-sql.org"),
                            new("userPassword", "johnpassword")
                        }
                    ));

                    // Create group matching CN=GG-Portal-Publishers
                    conn.SendRequest(new System.DirectoryServices.Protocols.AddRequest(
                        PublisherGroupDn,
                        new System.DirectoryServices.Protocols.DirectoryAttribute[]
                        {
                            new("objectClass", "groupOfNames"),
                            new("cn", "GG-Portal-Publishers"),
                            new("member", new[] { JohnDn, "cn=admin,dc=etl-sql,dc=org" })
                        }
                    ));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[LDAP-SEED-WARN] Portal integration seed failed: {ex.Message}");
                    throw;
                }
            }

            protected override void ConfigureWebHost(IWebHostBuilder builder)
            {
                base.ConfigureWebHost(builder);

                builder.ConfigureServices(services =>
                {
                    // Re-register real LdapService pointing to our docker container
                    services.RemoveAll<ILdapService>();
                    services.AddScoped<ILdapService, LdapService>();

                    // Replace PortalConfig
                    services.RemoveAll<PortalConfig>();

                    var dbPath = System.IO.Path.Combine(TempDir, "portal.db");
                    var scriptRoot = System.IO.Path.Combine(TempDir, "scripts");
                    var snapshotDir = System.IO.Path.Combine(TempDir, "snapshots");
                    var mapRoot = System.IO.Path.Combine(TempDir, "maps");
                    var datasetRoot = System.IO.Path.Combine(TempDir, "datasets");
                    var orchDbPath = System.IO.Path.Combine(TempDir, "etlsql.db");
                    const string jwtSecret = "integration-test-secret-key-1234567890";

                    var cfg = new PortalConfig
                    {
                        DatabasePath = dbPath,
                        ScriptRootPath = scriptRoot,
                        SnapshotDirectory = snapshotDir,
                        MapRootPath = mapRoot,
                        DatasetRootPath = datasetRoot,
                        Jwt = new JwtConfig { Secret = jwtSecret, ExpiryMinutes = 60, RefreshExpiryDays = 7 },
                        FirstRun = new FirstRunConfig { AdminUsername = "admin", AdminPassword = "Admin@12345!" },
                        Orchestrator = new OrchestratorConfig { DatabasePath = orchDbPath },
                        Identity = new IdentityConfig
                        {
                            Provider = "Local",
                            Ldap = new LdapIdentityConfig
                            {
                                Enabled = true,
                                Server = "127.0.0.1",
                                Port = LdapPort,
                                UseSsl = false,
                                Domain = "etl-sql.org",
                                BaseDn = "dc=etl-sql,dc=org",
                                ServiceUser = "cn=admin,dc=etl-sql,dc=org",
                                ServicePassword = "adminpassword",
                                RoleMappings = new Dictionary<string, string>
                                {
                                    { "cn=GG-Portal-Publishers,ou=groups,dc=etl-sql,dc=org", "Publisher" }
                                }
                            }
                        }
                    };
                    services.AddSingleton(cfg);
                });
            }

            async Task IAsyncLifetime.DisposeAsync()
            {
                if (_ldapContainer != null)
                {
                    var container = _ldapContainer;
                    _ldapContainer = null;
                    await container.DisposeAsync();
                }
                await base.DisposeAsync();
            }
        }

        [Fact]
        public async Task RealOpenLdap_Lifecycle_ProvisionSyncRemoveAndLocalAdminRecovery()
        {
            async Task<HttpResponseMessage> AuthGet(string token, string url)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new("Bearer", token);
                return await _client.SendAsync(request);
            }

            async Task<HttpResponseMessage> AuthPut(string token, string url, object body, string? ifMatch = null)
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, url);
                request.Headers.Authorization = new("Bearer", token);
                if (ifMatch != null)
                {
                    request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
                }
                request.Content = JsonContent.Create(body);
                return await _client.SendAsync(request);
            }

            // Seed a portal group mapped to the LDAP group inside DB
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
                db.Groups.Add(new Group
                {
                    Name = "GG-Portal-Publishers",
                    Description = "Publishers Group",
                    Provider = "LDAP",
                    AdGroup = "cn=GG-Portal-Publishers,ou=groups,dc=etl-sql,dc=org"
                });
                await db.SaveChangesAsync();
            }

            // 1. Perform LDAP login against the docker container
            var res = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("john", "johnpassword"));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            var loginResp = await res.Content.ReadFromJsonAsync<LoginResponse>();
            Assert.NotNull(loginResp!.Token);

            // 2. Validate user created and roles/groups assigned
            int userId;
            int reportId;
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
                var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<PortalUser>>();

                var user = await db.Users
                    .Include(u => u.UserGroups).ThenInclude(ug => ug.Group)
                    .FirstOrDefaultAsync(u => u.UserName == "john");

                Assert.NotNull(user);
                Assert.Equal("LDAP", user.Provider);
                Assert.Equal("john@etl-sql.org", user.Email);
                Assert.Equal("John", user.FirstName);
                Assert.Equal("Doe", user.LastName);
                userId = user.Id;

                // Verify roles mapped: cn=GG-Portal-Publishers... -> Publisher
                var roles = await userManager.GetRolesAsync(user);
                Assert.Contains("Publisher", roles);

                // Verify group mapped
                var grpNames = user.UserGroups.Select(ug => ug.Group.Name).ToList();
                Assert.Contains("GG-Portal-Publishers", grpNames);

                var admin = await db.Users.SingleAsync(u => u.UserName == "admin");
                var groupId = user.UserGroups.Single(ug => ug.Group.Name == "GG-Portal-Publishers").GroupId;
                var folder = new Folder { Name = "LDAP Finance", Path = "/LDAP Finance", OwnerId = admin.Id };
                db.Folders.Add(folder);
                await db.SaveChangesAsync();
                db.FolderAcls.Add(new FolderAcl { FolderId = folder.Id, GroupId = groupId, Permission = FolderPermission.Read });
                var report = new Report
                {
                    FolderId = folder.Id,
                    Name = "LDAP Revenue",
                    ScriptPath = Path.Combine(_factory.TempDir, "scripts", "ldap-revenue.rptsql"),
                    CreatedBy = user.Id
                };
                db.Reports.Add(report);
                await db.SaveChangesAsync();
                reportId = report.Id;
            }

            Assert.Equal(HttpStatusCode.OK, (await AuthGet(loginResp.Token, $"/api/reports/{reportId}")).StatusCode);

            // 3. Directory group removal is synchronized on the next LDAP login.
            _factory.RemoveJohnFromPublisherGroup();
            var reloginRes = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("john", "johnpassword"));
            Assert.Equal(HttpStatusCode.OK, reloginRes.StatusCode);
            var relogin = await reloginRes.Content.ReadFromJsonAsync<LoginResponse>();

            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
                var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<PortalUser>>();
                var user = await db.Users
                    .Include(u => u.UserGroups).ThenInclude(ug => ug.Group)
                    .SingleAsync(u => u.Id == userId);
                Assert.DoesNotContain(user.UserGroups, ug => ug.Group.Name == "GG-Portal-Publishers");
                Assert.DoesNotContain("Publisher", await userManager.GetRolesAsync(user));
            }

            Assert.Equal(HttpStatusCode.Unauthorized, (await AuthGet(loginResp.Token, $"/api/reports/{reportId}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await AuthGet(relogin!.Token, $"/api/reports/{reportId}")).StatusCode);

            // 4. A removed directory user cannot establish a new session.
            _factory.DeleteJohn();
            var removedLoginRes = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("john", "johnpassword"));
            Assert.Equal(HttpStatusCode.Unauthorized, removedLoginRes.StatusCode);

            // 5. The local recovery admin remains usable and can terminate stale LDAP sessions.
            var adminLoginRes = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("admin", "Admin@12345!"));
            Assert.Equal(HttpStatusCode.OK, adminLoginRes.StatusCode);
            var adminLogin = await adminLoginRes.Content.ReadFromJsonAsync<LoginResponse>();
            using (var changePassword = new HttpRequestMessage(HttpMethod.Post, "/api/auth/change-password"))
            {
                changePassword.Headers.Authorization = new("Bearer", adminLogin!.Token);
                changePassword.Content = JsonContent.Create(new
                {
                    currentPassword = "Admin@12345!",
                    newPassword = "Admin@LdapTests99!"
                });
                Assert.Equal(HttpStatusCode.NoContent, (await _client.SendAsync(changePassword)).StatusCode);
            }

            long userVersion;
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
                var user = await db.Users.SingleAsync(u => u.Id == userId);
                userVersion = user.Version;
            }

            var adminReloginRes = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("admin", "Admin@LdapTests99!"));
            Assert.Equal(HttpStatusCode.OK, adminReloginRes.StatusCode);
            var adminRelogin = await adminReloginRes.Content.ReadFromJsonAsync<LoginResponse>();
            var deactivateRes = await AuthPut(adminRelogin!.Token, $"/api/admin/users/{userId}", new { isActive = false }, $"\"{userVersion}\"");
            Assert.Equal(HttpStatusCode.OK, deactivateRes.StatusCode);

            Assert.Equal(HttpStatusCode.Unauthorized, (await AuthGet(relogin.Token, "/api/folders")).StatusCode);
            var refreshRes = await _client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest(relogin.RefreshToken));
            Assert.Equal(HttpStatusCode.Unauthorized, refreshRes.StatusCode);
        }
    }
}
