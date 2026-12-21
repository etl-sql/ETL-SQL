using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.CredentialAdmission;

/// <summary>
/// A hosted run without an identity is unscoped, not local: like any other bound identity it may
/// use only catalog-authorized secrets, never a direct SECRET: reference. Local runs keep their
/// exception; administrators and catalog-authorized secrets are unaffected.
/// </summary>
public sealed class UnscopedHostedSecretTests
{
    private const string SyntheticValue = "synthetic-direct-secret-3c01";

    private static ConnectionSecretResolver Resolver() =>
        new(new EnvironmentSecretProvider(getEnvironmentVariable: _ => SyntheticValue));

    private static readonly ExecutionIdentity Admin = new()
    {
        EffectiveUser = "synthetic-admin",
        RealUser = "synthetic-admin",
        IsAdmin = true,
    };

    [Fact]
    public async Task ALocalRunWithoutAnIdentityKeepsItsException()
    {
        Assert.False(HostedRun.IsActive());
        Assert.Equal(SyntheticValue, await Resolver().ResolveTargetAsync("SECRET:syn_pw", CancellationToken.None));
    }

    [Fact]
    public async Task AHostedRunWithoutAnIdentityIsBound()
    {
        using (LegacyCatalogAdmission.EnterRunScope(LegacyCatalogAdmission.Deny))
        {
            Assert.True(HostedRun.IsActive());
            var error = await Assert.ThrowsAsync<ExecutionException>(() =>
                Resolver().ResolveTargetAsync("SECRET:syn_pw", CancellationToken.None));
            Assert.Contains("without an owner", error.Message);
            Assert.DoesNotContain(SyntheticValue, error.Message);

            // In a connection string field and in an option, too.
            await Assert.ThrowsAsync<ExecutionException>(() => Resolver().ResolveTargetAsync(
                "Server=db;Password=SECRET:syn_pw", CancellationToken.None, connectorType: "MSSQL"));
            await Assert.ThrowsAsync<ExecutionException>(() => Resolver().ResolveOptionsAsync(
                new Dictionary<string, string> { ["PASSWORD"] = "SECRET:syn_pw" }, CancellationToken.None));
        }

        Assert.False(HostedRun.IsActive());
    }

    [Fact]
    public async Task AnAdministratorOrACatalogAuthorizedSecretStillResolvesInAHostedRun()
    {
        using (LegacyCatalogAdmission.EnterRunScope(LegacyCatalogAdmission.Deny))
        {
            Assert.Equal(SyntheticValue, await Resolver().ResolveTargetAsync(
                "SECRET:syn_pw", CancellationToken.None, identity: Admin));
            Assert.Equal(SyntheticValue, await Resolver().ResolveTargetAsync(
                "SECRET:syn_pw", CancellationToken.None, allowCatalogAuthorizedSecrets: true));
        }
    }

    [Fact]
    public void AnOrchestratorWorkerProcessIsAHostedRun()
    {
        var name = WorkerConfigurationBoundary.WorkerMarkerEnvironmentName;
        Assert.True(HostedRun.IsActive(key => key == name ? "1" : null));
        Assert.False(HostedRun.IsActive(key => key == name ? "0" : null));
        Assert.False(HostedRun.IsActive(_ => null));
    }

    [Fact]
    public async Task AWorkerProcessWithoutAnIdentityIsBound()
    {
        var name = WorkerConfigurationBoundary.WorkerMarkerEnvironmentName;
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, "1");
            await Assert.ThrowsAsync<ExecutionException>(() =>
                Resolver().ResolveTargetAsync("SECRET:syn_pw", CancellationToken.None));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }

    [Fact]
    public async Task AnOwnerlessJobRunInsideTheServiceCannotUseADirectSecret()
    {
        var root = Path.Combine(Path.GetTempPath(), $"etl-unscoped-hosted-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var variable = "SYNP9C3_CSV_PATH";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            var csv = Path.Combine(root, "in.csv");
            File.WriteAllText(csv, "a\n1\n");
            Environment.SetEnvironmentVariable(variable, csv);
            await using var provider = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(ETL_SQL.TestSupport.TrustedLocalHost.Declared(new Dictionary<string, string?>
            {
                ["Orchestrator:DatabasePath"] = Path.Combine(root, "orch.db"),
                ["Session:Root"] = Path.Combine(root, "sessions"),
                ["Session:PersistenceDefault"] = "false",
                ["Governance:Secrets:Provider"] = "Environment",
                ["Governance:Secrets:EnvironmentPrefix"] = "SYNP9C3_",
            }));
            var executor = provider.GetRequiredService<IScriptExecutor>();
            try
            {
                var result = await executor.ExecuteTextAsync(
                    "CREATE CONNECTION c AS CSV('SECRET:CSV_PATH');\nSELECT 1 AS ok;", Guid.NewGuid().ToString("N"), jobName: "Ownerless");
                Assert.False(result.Success);
                Assert.Contains("without an owner", result.ErrorMessage);
            }
            finally
            {
                await ((IAsyncDisposable)executor).DisposeAsync();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            Directory.Delete(root, recursive: true);
        }
    }
}
