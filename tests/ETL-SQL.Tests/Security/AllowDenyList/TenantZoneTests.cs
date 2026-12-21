using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security.AllowDenyList;

[Collection(WorkerProcessProtocolCollection.Name)]
public sealed class TenantZoneTests
{
    private sealed class Host(IServiceProvider inner, TenantStorageHostAuthority? authority)
        : IServiceProvider, ITenantStorageHostAuthorityProvider
    {
        public TenantStorageHostAuthority? GetAuthority(TenantContext? persistedContext = null) => authority;

        public Probe Observer { get; } = new();

        public object? GetService(Type type)
        {
            if (type == typeof(ITenantStorageHostAuthorityProvider)) return this;
            if (type == typeof(IEnumerable<IStatementHandler>))
                return inner.GetServices<IStatementHandler>().Append(Observer);
            return inner.GetService(type);
        }
    }

    private sealed class Probe : IStatementHandler
    {
        public Type SupportedStatementType => typeof(PrintStatement);
        public int Calls { get; private set; }

        public Task Execute(Statement statement, IExecutionContext context)
        {
            Calls++;
            var capability = Assert.IsType<TenantStorageCapability>(context.StorageCapability);
            Assert.Equal(PathProtectionMode.Defined, context.SecurityService.ProtectionMode);
            Assert.True(context.SecurityService.ApprovedSafeZones.SetEquals(
                capability.Grants.Select(grant => grant.CanonicalRoot)));
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("tenant-alpha", false, false)]
    [InlineData(null, false, true)]
    public async Task VerifiedWorkerDoesNotGrantScriptDirectory(string? tenant, bool allowed, bool unrestricted)
    {
        var original = global::ETL_SQL.Program.ServiceProvider;
        var directory = Directory.CreateTempSubdirectory("worker-zone-");
        try
        {
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            global::ETL_SQL.Program.ServiceProvider = provider;
            var security = provider.GetRequiredService<SecurityService>();
            if (unrestricted) security.ProtectionMode = PathProtectionMode.Unrestricted;
            var context = new CliContext
            {
                Command = "run",
                ScriptFile = new FileInfo(Path.Combine(directory.FullName, "job.etlsql")),
                IsSilentMode = true,
                SaasTenantId = tenant,
                VerifiedScriptBytes = System.Text.Encoding.UTF8.GetBytes("PRINT 'probe';")
            };
            var exit = await EngineRunner.Run(context);
            Assert.Equal(allowed, exit == 0);
            Assert.DoesNotContain(directory.FullName, security.ApprovedSafeZones);
        }
        finally
        {
            global::ETL_SQL.Program.ServiceProvider = original;
            directory.Delete();
        }
    }

    [Fact]
    public async Task SharedSessionRefusesUnrestrictedMode()
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider(new Dictionary<string, string?>
        {
            ["Execution:TrustDomain"] = "Shared"
        });
        provider.GetRequiredService<SecurityService>().ProtectionMode = PathProtectionMode.Unrestricted;
        await using var session = new ExecutionSession(provider, new CliContext(), provider.GetRequiredService<ILogger>());
        var result = await session.ExecuteAsync("PRINT 'probe';");
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("PathProtectionMode", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("tenant-alpha", null, null, false)]
    [InlineData(null, "tenant-alpha", null, false)]
    [InlineData("tenant-beta", null, "tenant-alpha", false)]
    [InlineData(null, "tenant-beta", "tenant-alpha", false)]
    [InlineData("tenant-alpha", "tenant-alpha", "tenant-alpha", true)]
    public async Task SessionRequiresMatchingAuthority(string? context, string? caller, string? host, bool allowed)
    {
        var root = Path.Combine(Path.GetTempPath(), "zones-" + Guid.NewGuid().ToString("N"));
        var inner = DependencyInjectionSetup.BuildServiceProvider();
        var authority = host is null ? null : TenantStorageHostAuthority.FromServerConfiguration(
            TenantContext.FromHostConfiguration(host), Path.Combine(root, "sessions"), Path.Combine(root, "scratch"), []);
        var provider = new Host(inner, authority);
        var security = inner.GetRequiredService<SecurityService>();
        var zones = new HashSet<string>(security.ApprovedSafeZones);
        var mode = security.ProtectionMode;
        var identity = caller is null ? null : new ExecutionIdentity
        {
            RealUser = "user",
            EffectiveUser = "user",
            IsAdmin = false,
            TenantId = caller
        };
        await using var session = new ExecutionSession(provider, new CliContext
        {
            SaasTenantId = context,
            SessionId = "test-run"
        }, inner.GetRequiredService<ILogger>());
        var result = await session.ExecuteAsync("PRINT 'first'; PRINT 'last';", executionIdentity: identity);
        Assert.Equal(allowed, result.Success);
        Assert.Equal(allowed ? 2 : 0, provider.Observer.Calls);
        if (!allowed) Assert.Contains(result.Diagnostics, d => d.Message.Contains("storage authority", StringComparison.Ordinal));
        Assert.True(zones.SetEquals(security.ApprovedSafeZones));
        Assert.Equal(mode, security.ProtectionMode);
    }
}
