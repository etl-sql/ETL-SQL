using System;
using System.Collections.Generic;
using System.IO;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Service;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Portal.Tests;

public class OrchestratorWebFactory : WebApplicationFactory<OrchestratorMarker>
{
    private sealed class TestStorageHost(string tenant, string root) : ITenantStorageHostAuthorityProvider
    {
        private readonly TenantStorageHostAuthority authority = TenantStorageHostAuthority.FromServerConfiguration(
            TenantContext.FromHostConfiguration(tenant),
            Path.Combine(root, "checkpoints", tenant),
            Path.Combine(root, "scratch", tenant),
            [("scripts", Path.Combine(root, "scripts"), TenantStorageAccess.Read)]);

        public TenantStorageHostAuthority GetAuthority(TenantContext? persistedContext = null) => authority;
    }

    protected virtual bool EnableApplicationFileLogging => false;
    public const string IdentitySecret = "test-only-federated-orchestrator-identity-secret";
    public string TempDir { get; }
    private readonly bool requireFederatedIdentity;
    private readonly string? inProcessTenant;
    private readonly bool ownsTempDir;
    private SchedulerService? scheduler;

    /// <param name="inProcessTenant">
    /// For a federated host: dedicate it to this tenant and declare it one trusted domain, so its jobs
    /// run in-process (as a production host may). Otherwise a federated host runs jobs in workers.
    /// </param>
    public OrchestratorWebFactory(string? tempDir = null, bool requireFederatedIdentity = false, string? inProcessTenant = null)
    {
        this.requireFederatedIdentity = requireFederatedIdentity;
        this.inProcessTenant = inProcessTenant;
        ownsTempDir = tempDir is null;
        TempDir = tempDir ?? Path.Combine(Path.GetTempPath(), $"orch_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(TempDir);
        Directory.CreateDirectory(Path.Combine(TempDir, "logs"));
        Directory.CreateDirectory(Path.Combine(TempDir, "scripts"));
        if (!File.Exists(Path.Combine(TempDir, "etlsql.db")))
        {
            File.WriteAllBytes(Path.Combine(TempDir, "etlsql.db"), []);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var orchDbPath = Path.Combine(TempDir, "etlsql.db");
        var scriptRoot = Path.Combine(TempDir, "scripts");

        builder.UseEnvironment("Testing");
        if (!EnableApplicationFileLogging)
            builder.ConfigureLogging(logging => logging.ClearProviders());

        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Orchestrator:DatabasePath"] = orchDbPath,
                ["Orchestrator:ScriptRoot"] = scriptRoot,
                ["Scheduler:MetricsIntervalSeconds"] = "5",
                ["Scheduler:SleepIntervalSeconds"] = "1",
                ["Scheduler:CancelPollSeconds"] = "1",
                ["Orchestrator:ApiKey"] = "test-orch-key-12345",
                ["Orchestrator:RequireFederatedIdentity"] = requireFederatedIdentity.ToString(),
                ["Orchestrator:IdentitySigningSecret"] = requireFederatedIdentity ? IdentitySecret : null,
                ["Logging:AppLog:Directory"] = Path.Combine(TempDir, "logs"),
                ["Jobs:UseProcessSpawning"] = "false",
                ["Governance:ConnectionCatalog:Provider"] = "Local",
                ["Governance:ConnectionCatalog:LocalRoot"] = Path.Combine(TempDir, "connections"),
            };
            if (requireFederatedIdentity && inProcessTenant is not null)
            {
                foreach (var (key, value) in ETL_SQL.TestSupport.TrustedLocalHost.DeclarationForTenant(inProcessTenant))
                    settings[key] = value;
            }
            else if (requireFederatedIdentity)
            {
                // Federated callers carry their own tenants, so more than one partition can reach the
                // host: it can never be a single trusted domain, and its jobs run in worker processes.
                settings["Jobs:UseProcessSpawning"] = "true";
            }
            else
            {
                // A keyless-tenant test host is declared one trusted domain, so jobs run in-process.
                ETL_SQL.TestSupport.TrustedLocalHost.Declared(settings);
            }

            cfg.AddInMemoryCollection(settings);
        });

        builder.ConfigureServices(services =>
        {
            if (requireFederatedIdentity && inProcessTenant is not null)
                services.AddSingleton<ITenantStorageHostAuthorityProvider>(new TestStorageHost(inProcessTenant, TempDir));

            // The default file is relative to the working directory, which all test processes share. A host that
            // starts ends every process in that file, so it would end the running jobs of another test process.
            services.RemoveAll<ETL_SQL.Orchestrator.Execution.ChildProcessTracker>();
            services.AddSingleton(provider => new ETL_SQL.Orchestrator.Execution.ChildProcessTracker(
                provider.GetRequiredService<ILogger<ETL_SQL.Orchestrator.Execution.ChildProcessTracker>>(),
                Path.Combine(TempDir, "child-pids.json")));

            if (!EnableApplicationFileLogging)
            {
                // ClearProviders only affects host logging. Engine jobs resolve LoggerService
                // directly, so the fixture must disable its file sink as well.
                services.RemoveAll<ETL_SQL.Common.LoggerService>();
                services.AddSingleton(_ => new ETL_SQL.Common.LoggerService { SuppressConsole = true });
            }
            services.RemoveAll<SQLiteJobHistoryStore>();
            services.RemoveAll<IJobHistoryStore>();
            services.RemoveAll<IJobCatalogStore>();
            services.RemoveAll<IOrchestratorAuthorizationStore>();
            services.RemoveAll<IHostMetricsStore>();
            services.RemoveAll<ISharedTenantLifecycleStore>();
            services.RemoveAll<IBundleStore>();
            services.RemoveAll<ITenantBundleStore>();
            services.RemoveAll<ILineageCatalogStore>();
            services.RemoveAll<ITenantLineageCatalogStore>();
            services.RemoveAll<IConnectionCatalogProvider>();

            var testStore = new SQLiteJobHistoryStore(orchDbPath);
            services.AddSingleton(testStore);
            services.AddSingleton<IJobHistoryStore>(testStore);
            services.AddSingleton<IJobCatalogStore>(testStore);
            services.AddSingleton<IOrchestratorAuthorizationStore>(testStore);
            services.AddSingleton<IHostMetricsStore>(testStore);
            services.AddSingleton<ISharedTenantLifecycleStore>(testStore);
            services.AddSingleton<IBundleStore>(testStore);
            services.AddSingleton<ITenantBundleStore>(testStore);
            services.AddSingleton<ILineageCatalogStore>(testStore);
            services.AddSingleton<ITenantLineageCatalogStore>(testStore);
            // The real monitor reads this machine's memory and this process's CPU. On a busy CI
            // runner it judged the node overloaded and the service, correctly, refused a manual
            // trigger with 503; a journey then reported "0 of 2 jobs triggered". A test host's
            // capacity must not depend on what else the machine is doing. Tests about overload
            // replace this registration with their own monitor.
            services.RemoveAll<INodeCapacityMonitor>();
            services.AddSingleton<INodeCapacityMonitor>(new PortalTestCapacityMonitor());
            services.AddSingleton<IConnectionCatalogProvider>(
                new LocalConnectionCatalogProvider(
                    Path.Combine(TempDir, "connections"),
                    ETL_SQL.Core.Governance.LocalVaultProtectionScope.CurrentUser));
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        scheduler = host.Services.GetService<SchedulerService>();
        return host;
    }

    public override async ValueTask DisposeAsync()
    {
        // A triggered run is a detached task. The hosted service waits for it at shutdown, but a
        // fixture that removes hosted services removes that wait, and the run would still be
        // writing to etlsql.db while the directory below is deleted.
        if (scheduler is not null) await scheduler.StopAsync();
        await base.DisposeAsync();
        using var connection = new SqliteConnection($"Data Source={Path.Combine(TempDir, "etlsql.db")}");
        SqliteConnection.ClearPool(connection);
        // A supplied directory belongs to the paired Portal factory, which is still running.
        if (!ownsTempDir || !Directory.Exists(TempDir)) return;
        // The worker of an ad hoc job (POST /jobs) can end now, and the service then writes its list of
        // child processes once more. Wait for that, but not for a handle that stays open.
        var giveUp = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                if (Directory.Exists(TempDir)) Directory.Delete(TempDir, recursive: true);
                return;
            }
            catch (IOException) when (DateTime.UtcNow < giveUp)
            {
                await Task.Delay(50);
            }
            catch (IOException ex)
            {
                throw StillInUse(ex);
            }
        }

        IOException StillInUse(IOException ex)
        {
            // A remaining handle is a fixture failure; say which run or file kept it.
            var active = scheduler?.GetMetrics().ActiveJobs ?? 0;
            var remaining = Directory.Exists(TempDir)
                ? string.Join(", ", Directory.EnumerateFileSystemEntries(TempDir, "*", SearchOption.AllDirectories))
                : string.Empty;
            return new IOException(
                $"Failed to clean up test directory '{TempDir}'. Runs still active: {active}. Remaining entries: [{remaining}].", ex);
        }
    }
}
