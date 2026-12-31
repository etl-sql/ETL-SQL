using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Engine.Jobs;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>Everything one hosted run may ask its parent, put together from the parent's own services.</summary>
public class HostedServiceOperationTests : IDisposable
{
    private const string Mine = "tenant-one";

    private readonly string _dir = Directory.CreateTempSubdirectory("etlsql_hso_").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Sink : ISecurityEventSink
    {
        public List<SecurityEvent> Events { get; } = [];
        public void Emit(SecurityEvent securityEvent)
        {
            lock (Events) Events.Add(securityEvent);
        }
    }

    private sealed class Secrets : ISecretProvider
    {
        public string ProviderName => "Test";
        public Task<SecretResolutionResult> ResolveAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SecretResolutionResult(name, "SYNTH_SEC_MARKER_001", ProviderName));
    }

    private static readonly ExecutionIdentity Alice = new() { EffectiveUser = "user:alice", RealUser = "user:alice", IsAdmin = false, TenantId = Mine, Roles = ["Admin"] };

    private Task<ServiceOperationSessionTests.Rig> StartAsync(IConfiguration? configuration = null) =>
        ServiceOperationSessionTests.Rig.StartAsync(null, Mine, env => HostedServiceOperations.For(
            new HostedServices(env.Legacy, null, new LocalConnectionCatalogProvider(_dir, LocalVaultProtectionScope.CurrentUser), new Secrets(), configuration),
            Alice, new ServedRun("so-session", "main.etlsql"), "attempt-1").All);

    /// <summary>A worker's client cannot ask for something that no parent answers.</summary>
    [Fact]
    public async Task EveryOperationInTheContracts_IsAnswered()
    {
        await using var rig = await StartAsync();
        var names = new[] { typeof(JobServiceContract), typeof(BundleServiceContract), typeof(LineageServiceContract), typeof(RunRecordServiceContract), typeof(ConnectionServiceContract) }
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static)).Where(f => f is { IsLiteral: true } && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!).Where(v => v.Contains('.')).Order().ToList();
        Assert.True(names.Count > 30);
        var registry = HostedServiceOperations.For(new HostedServices(rig.Env.Legacy, null, null, null, null), Alice, new ServedRun("j", "s"), "attempt-1");
        Assert.Equal(names, registry.All.Select(o => o.Name).Order());
    }

    [Fact]
    public async Task AJobCreatedByARun_IsPinnedToItsTenantsBundleAndAudited()
    {
        var sink = new Sink();
        using var events = SecurityEventRuntime.UseSinkForScope(sink);
        await using var rig = await StartAsync();
        foreach (var (tenant, versions) in new[] { (Mine, 2), ("tenant-two", 3) })
            for (var i = 0; i < versions; i++)
                await rig.Env.Legacy.PublishBundleAsync(TenantContext.FromVerifiedCredential(tenant), new BundlePublishRequest("load", "main.etlsql",
                    [new BundlePublishFile("main.etlsql", $"SELECT {i};", "sha256:" + i, 9, "application/etlsql")], [], "sha256:" + i, "MACHINE", null, "alice", null), BundlePublishAuthority.Unchecked);

        var jobs = new WorkerJobLifecycle(new WorkerParentChannel { Client = rig.Client });
        var outcome = await jobs.CreateAsync(new JobCreateRequest("made", ObjectCreationMode.Create, JobTargetKind.Script,
            "orch://load/main.etlsql", null, null, null, null, null, "Warn", WhatIf: false), default);

        Assert.Equal("orch://load@2/main.etlsql", outcome.TargetPath);
        Assert.Equal("user:alice", (await rig.Env.Legacy.GetJobAsync(Mine, "made"))!.CreatedBy);
        var change = Assert.Single(sink.Events, e => e.Type == SecurityEventType.CatalogMutation);
        Assert.Equal(("user:alice", Mine, "JOB:made", "attempt-1"), (change.EffectiveIdentity, change.TenantId, change.SanitizedTarget, change.CorrelationId));
    }

    /// <summary>The parent decides it from its own configuration, for every request: the declaration can lapse during a run.</summary>
    [Fact]
    public async Task EntriesWithoutAnAccessList_FollowTheParentsCurrentConfiguration()
    {
        var catalog = new LocalConnectionCatalogProvider(_dir, LocalVaultProtectionScope.CurrentUser);
        await catalog.StoreAsync(new SharedConnectionDefinition("open", "MSSQL", "Server=x;Password=SECRET:pw", new Dictionary<string, string>(), false));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [LegacyCatalogAdmissionPolicy.ModePath] = "Listed",
            [LegacyCatalogAdmissionPolicy.GrantsPath + ":0:Alias"] = "open",
            [LegacyCatalogAdmissionPolicy.GrantsPath + ":0:Scope"] = Mine,
        }).Build();
        var sink = new Sink();
        using var events = SecurityEventRuntime.UseSinkForScope(sink);
        await using var rig = await StartAsync(configuration);
        var channel = new WorkerParentChannel { Client = rig.Client };
        await new WorkerConnectionCatalog(channel).ResolveAsync("open");
        await new WorkerSecretProvider(channel).ResolveAsync("pw");

        configuration[LegacyCatalogAdmissionPolicy.ModePath] = "Deny";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new WorkerSecretProvider(channel).ResolveAsync("pw"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new WorkerConnectionCatalog(channel).ResolveAsync("open"));
        var denied = sink.Events.Where(e => e.Decision == SecurityEventDecision.Denied).OrderBy(e => e.SanitizedTarget).ToList();
        Assert.Equal(["SECRET_REFERENCE", "SHARED_CONNECTION:open"], denied.Select(e => e.SanitizedTarget));
        Assert.EndsWith("Name=pw", denied[0].Reason);
    }
}
