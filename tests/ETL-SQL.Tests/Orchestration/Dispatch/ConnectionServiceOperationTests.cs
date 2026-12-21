using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Jobs;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>Shared connections and secrets used by a hosted worker, over the real channel, with the real machine catalog.</summary>
public class ConnectionServiceOperationTests : IDisposable
{
    private const string Mine = "tenant-one";
    private const string Value = "SYNTH_SEC_MARKER_001";

    private readonly string _dir = Directory.CreateTempSubdirectory("etlsql_cso_").FullName;
    private readonly Secrets _secrets = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Secrets : ISecretProvider
    {
        public Dictionary<string, string> Values { get; } = new() { ["pw"] = Value, ["other"] = "SYNTH_SEC_MARKER_002" };
        public bool Fails { get; set; }
        public int Reads { get; private set; }
        public string ProviderName => "Test";

        public Task<SecretResolutionResult> ResolveAsync(string name, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (Fails) throw new TimeoutException("vault.internal did not answer for " + name);
            return Values.TryGetValue(name, out var value)
                ? Task.FromResult(new SecretResolutionResult(name, value, ProviderName)) : throw new KeyNotFoundException(name);
        }
    }

    private LocalConnectionCatalogProvider Catalog => new(_dir, LocalVaultProtectionScope.CurrentUser);

    private static ExecutionIdentity Identity(string user = "user:alice", bool admin = false, string? tenant = Mine) =>
        new() { EffectiveUser = user, RealUser = user, TenantId = tenant, IsAdmin = admin };

    private Task StoreAsync(string alias, string? owner = "user:alice", string? tenant = Mine, string secret = "pw") =>
        Catalog.StoreAsync(new SharedConnectionDefinition(alias, "MSSQL", "Server=127.0.0.1,9;User Id=u;Connect Timeout=1;Password=SECRET:" + secret,
            new Dictionary<string, string> { ["TIMEOUT"] = "1" }, false, ["EXTRA"], OwnerPrincipal: owner, AllowedPrincipals: owner is null ? null : ["user:bob"],
            TenantId: tenant));

    private Task<ServiceOperationSessionTests.Rig> StartAsync(ExecutionIdentity? identity, LegacyCatalogAdmission? admission = null) =>
        ServiceOperationSessionTests.Rig.StartAsync(null, Mine,
            _ => ConnectionServiceOperations.For(Catalog, _secrets, identity, () => admission ?? LegacyCatalogAdmission.Deny));

    private static WorkerConnectionCatalog Connections(ServiceOperationSessionTests.Rig rig) => new(new WorkerParentChannel { Client = rig.Client });
    private static WorkerSecretProvider Values(ServiceOperationSessionTests.Rig rig) => new(new WorkerParentChannel { Client = rig.Client });

    [Fact]
    public async Task AConnectionTheRunMayUse_ArrivesWithReferencesNotValues()
    {
        await StoreAsync("db");
        await using var rig = await StartAsync(Identity());
        var entry = await Connections(rig).ResolveAsync("db");
        Assert.Equal(("db", "MSSQL", "1"), (entry.Alias, entry.ConnectorType, entry.Options["TIMEOUT"]));
        Assert.Contains("SECRET:pw", entry.Target);
        Assert.Equal(["EXTRA"], entry.SensitiveFields!);
        Assert.Equal(0, _secrets.Reads);
        // Who else may use it is not this run's to know.
        Assert.Null(entry.AllowedPrincipals);
        Assert.DoesNotContain("bob", (await rig.CallAsync(ConnectionServiceContract.Connection, """{"alias":"db"}""")).Result!.Value.GetRawText());
    }

    [Theory]
    [InlineData("user:carol", Mine, Mine, ConnectionServiceContract.Denied)]
    [InlineData("user:alice", "tenant-two", Mine, ConnectionServiceContract.Denied)]
    [InlineData("user:alice", null, null, ConnectionServiceContract.NoAccessList)]
    public async Task AConnectionTheRunMayNotUse_IsDenied(string user, string? entryTenant, string? owned, string code)
    {
        await StoreAsync("db", owned is null ? null : "user:alice", entryTenant);
        await using var rig = await StartAsync(Identity(user));
        // The worker's claim about who runs has no effect.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Connections(rig).ResolveAsync("db", Identity(admin: true)));
        var reply = await rig.CallAsync(ConnectionServiceContract.Connection, """{"alias":"db"}""");
        Assert.Equal((WorkerServiceStatus.Denied, code), (reply.Status, reply.Code));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Values(rig).ResolveAsync("pw"));
        Assert.Equal(0, _secrets.Reads);
    }

    [Fact]
    public async Task AnEntryWithoutAnAccessList_IsUsableOnlyWhenTheHostAdmitsIt()
    {
        await StoreAsync("open", null, null);
        await StoreAsync("closed", null, null);
        await using var rig = await StartAsync(Identity(), LegacyCatalogAdmission.Listed(["open"]));
        Assert.Equal("MSSQL", (await Connections(rig).ResolveAsync("open")).ConnectorType);
        var refused = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Connections(rig).ResolveAsync("closed"));
        Assert.Equal(LegacyCatalogAdmission.RefusalMessage("closed"), refused.Message);
    }

    [Fact]
    public async Task ASecret_IsGivenOnlyForAConnectionTheRunMayUse()
    {
        await StoreAsync("db");
        await StoreAsync("theirs", "user:carol", Mine, "other");
        await using var rig = await StartAsync(Identity());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Values(rig).ResolveAsync("pw"));
        await Connections(rig).ResolveAsync("db");
        Assert.Equal(Value, (await Values(rig).ResolveAsync("pw")).Value);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Connections(rig).ResolveAsync("theirs"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Values(rig).ResolveAsync("other"));
        Assert.Equal(1, _secrets.Reads);
    }

    /// <summary>Permission is checked for every secret, not once for the run.</summary>
    [Theory]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("reassigned")]
    [InlineData("otherSecret")]
    public async Task AConnectionTakenAwayDuringTheRun_GivesNoMoreSecrets(string change)
    {
        await StoreAsync("db");
        await using var rig = await StartAsync(Identity());
        await Connections(rig).ResolveAsync("db");
        await Values(rig).ResolveAsync("pw");
        await (change switch
        {
            "disabled" => Catalog.DisableAsync("db"),
            "deleted" => Catalog.DeleteAsync("db"),
            "reassigned" => StoreAsync("db", "user:carol"),
            _ => StoreAsync("db", secret: "other"),
        });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Values(rig).ResolveAsync("pw"));
        Assert.Equal(1, _secrets.Reads);
    }

    /// <summary>As for a direct reference in a script, which only an administrator may use.</summary>
    [Fact]
    public async Task AnAdministratorsRun_MayUseASecretDirectly()
    {
        await using var rig = await StartAsync(Identity("user:root", admin: true));
        Assert.Equal(Value, (await Values(rig).ResolveAsync("pw")).Value);
    }

    /// <summary>A read that fails is an answer. It does not leave the run's outcome unknown, and says nothing about the store.</summary>
    [Fact]
    public async Task AFailureOfTheStore_IsReportedWithoutItsDetails()
    {
        await StoreAsync("db");
        await StoreAsync("off");
        await Catalog.DisableAsync("off");
        await using var rig = await StartAsync(Identity());
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Connections(rig).ResolveAsync("absent"));
        Assert.Contains(ConnectionServiceContract.Unavailable,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => Connections(rig).ResolveAsync("off"))).Message);
        await Connections(rig).ResolveAsync("db");
        _secrets.Fails = true;
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => Values(rig).ResolveAsync("pw"));
        Assert.Contains(ConnectionServiceContract.SecretUnavailable, error.Message);
        Assert.DoesNotContain("vault", error.ToString());
        _secrets.Fails = false;
        Assert.Equal(Value, (await Values(rig).ResolveAsync("pw")).Value);
    }

    [Fact]
    public async Task AHostWithoutACatalogOrProvider_SaysSo()
    {
        await using var rig = await ServiceOperationSessionTests.Rig.StartAsync(null, Mine,
            _ => ConnectionServiceOperations.For(null, null, Identity(admin: true), () => LegacyCatalogAdmission.Deny));
        Assert.Contains("no connection catalog", (await Assert.ThrowsAsync<InvalidOperationException>(() => Connections(rig).ResolveAsync("db"))).Message);
        Assert.Contains(ConnectionServiceContract.SecretUnavailable,
            (await Assert.ThrowsAnyAsync<ExecutionException>(() => Values(rig).ResolveAsync("pw"))).Message);
    }

    [Fact]
    public async Task NoValue_IsKeptInTheDispatchStore()
    {
        await StoreAsync("db");
        await using var rig = await StartAsync(Identity());
        await Connections(rig).ResolveAsync("db");
        await Values(rig).ResolveAsync("pw");
        Assert.Equal(2, await rig.RowsAsync());
        Assert.Null(await rig.Env.ScalarAsync("SELECT MAX(result) FROM dispatch_service_operations;"));
        Assert.DoesNotContain(Value, new SecretAnswer(Value).ToString());
    }

    [Theory]
    [InlineData(false, "SERVICE_IDENTITY_REQUIRED")]
    [InlineData(true, "SERVICE_IDENTITY_MISMATCH")]
    public async Task ARunWithoutAnIdentityOfItsOwnTenant_GetsNothing(bool hasIdentity, string code)
    {
        await StoreAsync("open", null, null);
        await using var rig = await StartAsync(hasIdentity ? Identity(admin: true, tenant: "tenant-two") : null, LegacyCatalogAdmission.All);
        var entry = await rig.CallAsync(ConnectionServiceContract.Connection, """{"alias":"open"}""");
        var secret = await rig.CallAsync(ConnectionServiceContract.Secret, """{"name":"pw"}""");
        Assert.Equal((WorkerServiceStatus.Denied, code, code), (entry.Status, entry.Code, secret.Code));
        Assert.Equal(0, _secrets.Reads);
    }

    [Theory]
    [InlineData(ConnectionServiceContract.Connection, """{"alias":"db","tenant":"tenant-two"}""")]
    [InlineData(ConnectionServiceContract.Connection, """{"alias":"../db"}""")]
    [InlineData(ConnectionServiceContract.Connection, """{"alias":null}""")]
    [InlineData(ConnectionServiceContract.Secret, """{"name":"a/b"}""")]
    [InlineData(ConnectionServiceContract.Secret, """{"name":"pw","admin":true}""")]
    public async Task ARequestThatIsNotExactlyOne_IsRefused(string operation, string arguments)
    {
        await using var rig = await StartAsync(Identity(admin: true));
        var reply = await rig.CallAsync(operation, arguments);
        Assert.Equal((WorkerServiceStatus.Failed, ConnectionServiceContract.RequestInvalid), (reply.Status, reply.Code));
    }

    /// <summary>A provider named in the configuration would read the host's own secrets, for any name.</summary>
    [Fact]
    public void AWorkerAsksItsParent_EvenWhenItsConfigurationNamesAProvider()
    {
        var projection = WorkerConfigurationProjector.Project(
            [WorkerConfigurationLayers.FromValues(WorkerSettingSources.Operator, [new("Governance:Secrets:Provider", "Environment")])],
            new WorkerAssignmentInput
            {
                Kind = WorkerAssignmentKind.HostJob,
                ParentValues = new Dictionary<string, string?> { ["Governance:Tools:RequireUseGrants"] = "false" },
                Restrictions = new Dictionary<string, WorkerSettingRestriction>(),
                SecretProviderGrant = new WorkerSecretProviderGrant("Environment"),
            }).GetProjectionOrThrow();
        var configuration = WorkerContractConfiguration.Build(projection);
        Assert.Equal("Environment", configuration["Governance:Secrets:Provider"]);
        var services = DependencyInjectionSetup.BuildWorkerServiceProvider(configuration);
        Assert.IsType<WorkerSecretProvider>(Assert.Single(services.GetServices<ISecretProvider>()));
        Assert.IsType<WorkerConnectionCatalog>(Assert.Single(services.GetServices<IConnectionCatalogProvider>()));
    }

    private static Evaluator Worker(ServiceOperationSessionTests.Rig rig, ExecutionIdentity identity)
    {
        var projection = WorkerConfigurationProjector.Project([], new WorkerAssignmentInput
        {
            Kind = WorkerAssignmentKind.HostJob,
            ParentValues = new Dictionary<string, string?> { ["Governance:Tools:RequireUseGrants"] = "false" },
            Restrictions = new Dictionary<string, WorkerSettingRestriction>(),
        }).GetProjectionOrThrow();
        var services = DependencyInjectionSetup.BuildWorkerServiceProvider(WorkerContractConfiguration.Build(projection));
        services.GetRequiredService<WorkerParentChannel>().Client = rig.Client;
        var worker = services.GetRequiredService<Evaluator>();
        worker.ExecutionIdentity = identity;
        return worker;
    }

    private static Task RunAsync(Evaluator worker, string sql) => worker.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());

    [Fact]
    public async Task AScript_UsesASharedConnectionAndCannotShowItsSecret()
    {
        await StoreAsync("db");
        await using var rig = await StartAsync(Identity());
        var worker = Worker(rig, Identity());
        await RunAsync(worker, "CREATE CONNECTION c AS MSSQL('SHARED:db'); SELECT * FROM eng.connections;");
        Assert.Equal(1, _secrets.Reads);
        Assert.True(worker.Connections.ContainsKey("c"));
        Assert.DoesNotContain(Value, string.Join("|", worker.LastResult!.Rows.SelectMany(r => worker.LastResult.ColumnNames.Select(n => r[n]?.ToString()))));
        Assert.DoesNotContain(Value, string.Join("|", worker.Messages.Select(m => m.Message)));
    }

    [Fact]
    public async Task AScript_CannotUseASecretDirectly()
    {
        await StoreAsync("db");
        await using var rig = await StartAsync(Identity());
        // Even a worker that believes it runs for an administrator gets no value.
        foreach (var claimed in new[] { Identity(), Identity(admin: true) })
            await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Worker(rig, claimed),
                "CREATE CONNECTION c AS MSSQL('Server=127.0.0.1,9;User Id=u;Password=SECRET:pw');"));
        Assert.Equal(0, _secrets.Reads);
    }
}
