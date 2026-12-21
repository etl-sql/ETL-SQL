using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Tests.Orchestration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Security;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WorkerIsolationSerialCollection
{
    public const string Name = "Worker isolation (process environment and console)";
}

/// <summary>
/// Orchestrator worker launch: run inputs never in argv or the environment, service secrets not
/// inherited, warm runners never shared across tenants or reused, tenant session storage
/// partitioned. All values are synthetic markers.
/// </summary>
[Collection(WorkerIsolationSerialCollection.Name)]
public sealed class WorkerIsolationRegressionTests : IDisposable
{
    private const string SyntheticValue = "synthetic-worker-input-7f3c";
    private const string SyntheticKey = "synthetic-identity-key-91ab";
    private const string SyntheticPassword = "synthetic-master-password-4d2e";

    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), "etlsql-worker-iso-" + Guid.NewGuid().ToString("N"));

    public WorkerIsolationRegressionTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // ── A: run inputs travel on stdin, never in argv ─────────────────────────────────────────

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData(null)]
    [InlineData("run {ScriptFile} --json --session {SessionId}")]
    public void Arguments_NeverCarryAVariableValueOrIdentityKey(string? template)
    {
        var inputs = ProcessJobExecutor.BuildRunInputs(
            new Dictionary<string, string> { ["@region"] = SyntheticValue }, SyntheticKey);
        var args = ProcessJobExecutor.BuildArguments("job.etlsql", "session-1", template, inputsOnStdin: true, resume: true);

        Assert.DoesNotContain(args, a => a.Contains(SyntheticValue, StringComparison.Ordinal));
        Assert.DoesNotContain(args, a => a.Contains(SyntheticKey, StringComparison.Ordinal));
        Assert.DoesNotContain("--var", args);
        Assert.Contains(WorkerRunInputs.CommandLineFlag, args);
        Assert.Contains(SyntheticValue, inputs.Serialize());
    }

    [Fact]
    public async Task RunInputs_RoundTripThroughTheStdinPayload()
    {
        var sent = ProcessJobExecutor.BuildRunInputs(
            new Dictionary<string, string> { ["region"] = SyntheticValue, ["@empty"] = "" }, SyntheticKey);

        var received = await WorkerRunInputs.ReadAsync(new StringReader(sent.Serialize()));

        Assert.Equal(SyntheticValue, received.Variables["@region"]);
        Assert.Equal("", received.Variables["@empty"]);
        Assert.Equal(SyntheticKey, received.IdentityKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json " + SyntheticValue)]
    [InlineData("{\"v\":2,\"variables\":{}}")]
    [InlineData("{\"variables\":{\"@a\":\"" + SyntheticValue + "\"}}")]
    [InlineData("{\"v\":1,\"variables\":{\"@a b\":\"" + SyntheticValue + "\"}}")]
    [InlineData("{\"v\":1,\"variables\":{\"@a\":1}}")]
    [InlineData("{\"v\":1,\"variables\":{\"a\":\"x\",\"@a\":\"" + SyntheticValue + "\"}}")]
    [InlineData("{\"v\":1,\"variables\":{},\"identityKey\":\"\"}")]
    [InlineData("{\"v\":1,\"variables\":{},\"extra\":\"" + SyntheticValue + "\"}")]
    public async Task MalformedPayload_FailsClosed_WithoutEchoingIt(string payload)
    {
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => WorkerRunInputs.ReadAsync(new StringReader(payload)));
        Assert.Equal(WorkerRunInputs.InvalidPayloadMessage, ex.Message);
        Assert.DoesNotContain(SyntheticValue, ex.Message);
    }

    [Fact]
    public async Task OversizedPayload_IsRejected()
    {
        var payload = "{\"v\":1,\"variables\":{\"@a\":\"" + new string('x', WorkerRunInputs.MaximumChars) + "\"}}";
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerRunInputs.ReadAsync(new StringReader(payload)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("@")]
    [InlineData("bad name")]
    [InlineData("a=b")]
    public void InvalidOverrideName_IsRejectedBeforeLaunch(string name)
    {
        Assert.Throws<ArgumentException>(() => ProcessJobExecutor.BuildRunInputs(
            new Dictionary<string, string> { [name] = SyntheticValue }, null));
    }

    [Fact]
    public async Task OneShotWorker_ReceivesVariableValuesWithoutArgv()
    {
        var executor = NewExecutor(useWarmRunner: false);
        var result = await executor.ExecuteTextAsync(
            "DECLARE @region VARCHAR(100) INPUT = 'default';\n" +
            $"IF @region <> '{SyntheticValue}' THROW 'run input did not arrive';\n" +
            "SELECT 1 AS ok;",
            Guid.NewGuid().ToString("N"), default, "WorkerInputs", 0, null,
            new Dictionary<string, string> { ["@region"] = SyntheticValue });

        Assert.True(result.Success, result.ErrorMessage);
    }

    // ── B: service secrets are not inherited by workers ──────────────────────────────────────

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public void InheritedEnvironment_LosesServiceSecrets_AndKeepsRequiredSettings()
    {
        var psi = new ProcessStartInfo("child");
        psi.Environment["ETL_SQL_MASTER_PASSWORD"] = SyntheticPassword;
        psi.Environment[ProcessCallerIdentityEnvelope.EnvKey] = SyntheticKey;
        psi.Environment["ETLSQL_VIEWER_CONTEXT_HMAC_KEY"] = SyntheticKey;
        psi.Environment["ETLSQL_TENANT_RECIPIENT_PASSPHRASE"] = SyntheticPassword;
        psi.Environment["Portal__Jwt__Secret"] = SyntheticKey;
        psi.Environment["Portal:Jwt:PreviousSecrets:0"] = SyntheticKey;
        psi.Environment["PORTAL__FIRSTRUN__ADMINPASSWORD"] = SyntheticPassword;
        psi.Environment["Orchestrator__ApiKey"] = SyntheticKey;
        psi.Environment["Orchestrator__PreviousApiKeys__1"] = SyntheticKey;
        psi.Environment["Portal__Orchestrator__ApiKey"] = SyntheticKey;
        psi.Environment["Orchestrator__IdentitySigningSecret"] = SyntheticKey;
        psi.Environment["Governance__Secrets__VaultBearerToken"] = "kept-for-secret-references";
        psi.Environment["ETLSQL_MACHINE_KEY_FILE"] = "kept-path";
        psi.Environment["Session__Root"] = "kept-root";

        ProcessJobExecutor.RemoveInheritedParentSecrets(psi);

        Assert.DoesNotContain(psi.Environment.Values, v => v == SyntheticPassword || v == SyntheticKey);
        Assert.False(psi.Environment.ContainsKey("Governance__Secrets__VaultBearerToken"));
        Assert.Equal("kept-path", psi.Environment["ETLSQL_MACHINE_KEY_FILE"]);
        Assert.False(psi.Environment.ContainsKey("Session__Root"));
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task OneShotWorker_DoesNotOpenAPasswordSealedValue_AndSaysWhatToDoInstead()
    {
        var sealedValue = ETL_SQL.Common.CryptoUtils.Encrypt("synthetic-sealed-secret", SyntheticPassword);
        var previous = Environment.GetEnvironmentVariable("ETL_SQL_MASTER_PASSWORD");
        Environment.SetEnvironmentVariable("ETL_SQL_MASTER_PASSWORD", SyntheticPassword);
        try
        {
            var result = await NewExecutor(useWarmRunner: false).ExecuteTextAsync(
                $"DECLARE @k ENCRYPTED = '{sealedValue}';\nSELECT 1 AS ok;",
                Guid.NewGuid().ToString("N"), jobName: "SealedValueWorker");

            Assert.False(result.Success);
            Assert.Contains("no longer receive ETL_SQL_MASTER_PASSWORD", result.ErrorMessage);
            Assert.DoesNotContain(SyntheticPassword, result.ErrorMessage);
            Assert.DoesNotContain("synthetic-sealed-secret", result.ErrorMessage);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ETL_SQL_MASTER_PASSWORD", previous);
        }
    }

    [Fact]
    public void WorkerPasswordGuidance_OnlyAppliesWithoutAPassword()
    {
        var sealedValue = ETL_SQL.Common.CryptoUtils.Encrypt("synthetic-sealed-secret", SyntheticPassword);
        // A script password still opens the value in a worker (USE PASSWORD / explicit delegation).
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.IsOrchestratorWorker = true;
        evaluator.ScriptPassword = SyntheticPassword;
        Assert.Equal("synthetic-sealed-secret", evaluator.DecryptValue(sealedValue));

        evaluator.ScriptPassword = null;
        var ex = Assert.Throws<ScriptPasswordUnavailableException>(() => evaluator.DecryptValue(sealedValue));
        Assert.Equal(Evaluator.OrchestratorWorkerPasswordGuidance, ex.Message);
    }

    // ── B (R1): installed service secrets never enter a worker's configuration ───────────────

    private static readonly string[] PrivilegedSamples =
    [
        "Portal:Jwt:Secret", "Portal:Jwt:PreviousSecrets:0", "Portal:Dataset:AtRestKey",
        "Portal:Dataset:PreviousAtRestKeys:v1", "Portal:FirstRun:AdminPassword", "Orchestrator:ApiKey",
        "Orchestrator:PreviousApiKeys:0", "Orchestrator:IdentitySigningSecret", "Portal:Orchestrator:ApiKey",
        "Portal:Orchestrator:IdentitySigningSecret", "Orchestrator:ScheduledToolIdentity:Password",
        // Independent QA findings (R1 supplemental):
        "Portal:Identity:Oidc:ClientSecret", "Portal:Database:ConnectionString", "Portal:Dataset:PreviousAtRestKeys:v1",
        // The same rule covers the rest of the service inventory:
        "Portal:Identity:Ldap:ServicePassword", "Portal:Storage:SecretKey", "Portal:Storage:AzureConnectionString",
        "Portal:Audit:TransportBearerToken", "Portal:Fleet:Environments:0:BearerToken", "Portal:Gateway:ViewerContextHmacKey",
    ];

    private string WriteInstalledFolder()
    {
        var install = Path.Combine(_tempDir, "install");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, "appsettings.json"),
            """{"Portal":{"Jwt":{"Secret":"synthetic-appsettings-jwt-1c9e"},"Dataset":{"AtRestKeyVersion":"v2"}},"Orchestrator":{"DatabasePath":"kept-db.db"},"Governance":{"Secrets":{"Provider":"Environment"}}}""");
        File.WriteAllText(Path.Combine(install, ETL_SQL.Common.ConfigurationExtensions.InstalledSecretsFileName),
            """
            {"Portal":{"Jwt":{"Secret":"synthetic-installed-jwt-5a01","PreviousSecrets":["synthetic-installed-prev-5a02"]},
              "Dataset":{"AtRestKey":"synthetic-installed-atrest-5a03","PreviousAtRestKeys":{"v1":"synthetic-installed-prevatrest-5a04"}},
              "FirstRun":{"AdminPassword":"synthetic-installed-admin-5a05"},
              "Orchestrator":{"ApiKey":"synthetic-installed-portalapi-5a06","IdentitySigningSecret":"synthetic-installed-portalsign-5a07"}},
             "Orchestrator":{"ApiKey":"synthetic-installed-api-5a08","PreviousApiKeys":["synthetic-installed-prevapi-5a09"],
              "IdentitySigningSecret":"synthetic-installed-sign-5a10","ScheduledToolIdentity":{"Password":"synthetic-installed-tool-5a11"},
              "Database":{"ConnectionString":"authorized-orchestrator-store","Provider":"Sqlite"}},
             "Connectors":{"Sftp":{"Password":"authorized-connector-default"}},
             "Governance":{"Secrets":{"VaultBearerToken":"authorized-secret-reference-token"}}}
            """);
        return install;
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public void WorkerConfiguration_NeverHoldsInstalledServiceSecrets_FromAnySource()
    {
        var install = WriteInstalledFolder();
        var overrides = new Dictionary<string, string?>
        {
            ["Orchestrator:ApiKey"] = "synthetic-override-api-5a12",
            ["Portal:Identity:Oidc:ClientSecret"] = "synthetic-override-oidc-5a15",
            ["Portal:Database:ConnectionString"] = "synthetic-override-portaldb-5a16",
            ["Portal:Identity:Ldap:ServicePassword"] = "synthetic-override-ldap-5a17",
            ["Portal:Storage:SecretKey"] = "synthetic-override-storage-5a18",
            ["Portal:Storage:AzureConnectionString"] = "synthetic-override-azure-5a19",
            ["Portal:Audit:TransportBearerToken"] = "synthetic-override-audit-5a20",
            ["Portal:Fleet:Environments:0:BearerToken"] = "synthetic-override-fleet-5a21",
            ["Portal:Gateway:ViewerContextHmacKey"] = "synthetic-override-hmac-5a22",
        };
        var previous = Environment.GetEnvironmentVariable("Portal__Orchestrator__ApiKey");
        Environment.SetEnvironmentVariable("Portal__Orchestrator__ApiKey", "synthetic-env-portalapi-5a13");
        try
        {
            using var config = (IDisposable)DependencyInjectionSetup.BuildConfiguration(install, overrides, orchestratorWorker: true);
            var root = (IConfigurationRoot)config;

            foreach (var key in PrivilegedSamples)
            {
                Assert.Null(root[key]);
                Assert.Null(root[key.ToUpperInvariant()]);
            }
            Assert.DoesNotContain(root.AsEnumerable(), kv => kv.Value?.StartsWith("synthetic-", StringComparison.Ordinal) == true);
            Assert.Empty(root.GetSection("Portal:Jwt").GetChildren());
            Assert.Empty(root.GetSection("Orchestrator:PreviousApiKeys").GetChildren());
            Assert.DoesNotContain(root.GetSection("Orchestrator").GetChildren(), c => c.Key is "ApiKey" or "IdentitySigningSecret" or "ScheduledToolIdentity");

            // Settings a worker legitimately reads stay, including ones whose names start like a secret.
            Assert.Equal("v2", root["Portal:Dataset:AtRestKeyVersion"]);
            Assert.Equal("kept-db.db", root["Orchestrator:DatabasePath"]);
            Assert.Equal("Environment", root["Governance:Secrets:Provider"]);
            Assert.Contains(root.GetSection("Orchestrator").GetChildren(), c => c.Key == "DatabasePath");
            Assert.Equal("authorized-orchestrator-store", root["Orchestrator:Database:ConnectionString"]);
            Assert.Equal("Sqlite", root["Orchestrator:Database:Provider"]);
            Assert.Equal("authorized-connector-default", root["Connectors:Sftp:Password"]);
            Assert.Equal("authorized-secret-reference-token", root["Governance:Secrets:VaultBearerToken"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("Portal__Orchestrator__ApiKey", previous);
        }
    }

    [Theory]
    [InlineData("Portal:Identity:Oidc:ClientSecret", true)]
    [InlineData("Portal__Database__ConnectionString", true)]
    [InlineData("PORTAL:DATASET:PREVIOUSATRESTKEYS:V1", true)]
    [InlineData("Portal:Identity:Ldap:ServicePassword", true)]
    [InlineData("Portal:Storage:SecretKey", true)]
    [InlineData("Portal:Gateway:ViewerContextHmacKey", true)]
    [InlineData("SaaS:Onboarding:ClientSecretReference", true)]
    [InlineData("Orchestrator:PreviousApiKeys:3", true)]
    [InlineData("Orchestrator:Database:ConnectionString", false)]
    [InlineData("Orchestrator__Database__ConnectionString", false)]
    [InlineData("Orchestrator:DatabasePath", false)]
    [InlineData("Portal:Dataset:AtRestKeyVersion", false)]
    [InlineData("Portal:SubscriptionRetryDelaySeconds", false)]
    [InlineData("Portal:Jwt", false)]
    [InlineData("Connectors:Sftp:Password", false)]
    [InlineData("Connectors:AzureBlob:ConnectionString", false)]
    [InlineData("Governance:Secrets:VaultBearerToken", false)]
    [InlineData("Session:Root", false)]
    public void ServiceSecretRule_ClassifiesTheInventory(string key, bool privileged)
    {
        Assert.Equal(privileged, ETL_SQL.Common.WorkerConfigurationBoundary.IsPrivileged(key));
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public void InheritedEnvironment_LosesEveryServiceSecretQaFound_AndStripsAmbientSettings()
    {
        var psi = new ProcessStartInfo("child");
        psi.Environment["Portal__Identity__Oidc__ClientSecret"] = SyntheticKey;
        psi.Environment["Portal__Database__ConnectionString"] = SyntheticKey;
        psi.Environment["Portal__Dataset__PreviousAtRestKeys__v1"] = SyntheticKey;
        psi.Environment["Portal:Storage:SecretKey"] = SyntheticKey;
        psi.Environment["Portal__Gateway__ViewerContextHmacKey"] = SyntheticKey;
        psi.Environment["Orchestrator__Database__ConnectionString"] = "kept-store";
        psi.Environment["Connectors__Sftp__Password"] = "kept-connector";
        psi.Environment["Portal__SubscriptionRetryDelaySeconds"] = "5";

        ProcessJobExecutor.RemoveInheritedParentSecrets(psi);

        Assert.DoesNotContain(psi.Environment.Values, v => v == SyntheticKey);
        Assert.False(psi.Environment.ContainsKey("Orchestrator__Database__ConnectionString"));
        Assert.False(psi.Environment.ContainsKey("Connectors__Sftp__Password"));
        Assert.False(psi.Environment.ContainsKey("Portal__SubscriptionRetryDelaySeconds"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("CompatBreak", "0.24")]
    public async Task SpawnedWorker_CannotReadServiceSecretsFromItsEnvironment_OrConnectorDefaults(bool warm)
    {
        var names = new[]
        {
            "Portal__Identity__Oidc__ClientSecret", "Portal__Database__ConnectionString",
            "Portal__Dataset__PreviousAtRestKeys__v1", "Connectors__Sftp__Password",
            "Security__AllowedEnvVars__0", "Security__AllowedEnvVars__1", "Security__AllowedEnvVars__2",
            "Security__AllowedEnvVars__3",
        };
        var previous = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("Portal__Identity__Oidc__ClientSecret", "synthetic-env-oidc-6b01");
            Environment.SetEnvironmentVariable("Portal__Database__ConnectionString", "synthetic-env-portaldb-6b02");
            Environment.SetEnvironmentVariable("Portal__Dataset__PreviousAtRestKeys__v1", "synthetic-env-prevatrest-6b03");
            Environment.SetEnvironmentVariable("Connectors__Sftp__Password", "authorized-connector-6b04");
            Environment.SetEnvironmentVariable("Security__AllowedEnvVars__0", "Portal__Identity__Oidc__ClientSecret");
            Environment.SetEnvironmentVariable("Security__AllowedEnvVars__1", "Portal__Database__ConnectionString");
            Environment.SetEnvironmentVariable("Security__AllowedEnvVars__2", "Portal__Dataset__PreviousAtRestKeys__v1");
            Environment.SetEnvironmentVariable("Security__AllowedEnvVars__3", "Connectors__Sftp__Password");

            var result = await NewExecutor(useWarmRunner: warm).ExecuteTextAsync(
                "IF ENV('Portal__Identity__Oidc__ClientSecret') IS NOT NULL THROW 'oidc secret inherited';\n" +
                "IF ENV('Portal__Database__ConnectionString') IS NOT NULL THROW 'portal store inherited';\n" +
                "IF ENV('Portal__Dataset__PreviousAtRestKeys__v1') IS NOT NULL THROW 'previous at-rest key inherited';\n" +
                "IF ENV('Connectors__Sftp__Password') IS NOT NULL THROW 'connector setting inherited';\n" +
                "SELECT 1 AS ok;",
                Guid.NewGuid().ToString("N"), jobName: "ServiceSecretProbe");

            Assert.True(result.Success, result.ErrorMessage);
        }
        finally
        {
            foreach (var (name, value) in previous)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public void NonWorkerHosts_StillReadTheInstalledSecretsFile()
    {
        var install = WriteInstalledFolder();
        using var config = (IDisposable)DependencyInjectionSetup.BuildConfiguration(
            install, new Dictionary<string, string?>(), orchestratorWorker: false);
        var root = (IConfigurationRoot)config;

        Assert.Equal("synthetic-installed-jwt-5a01", root["Portal:Jwt:Secret"]);
        Assert.Equal("synthetic-installed-api-5a08", root["Orchestrator:ApiKey"]);
        Assert.Equal("synthetic-installed-prevapi-5a09", root["Orchestrator:PreviousApiKeys:0"]);
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public void WorkerEntryPoint_HidesServiceSecrets_OnlyWhenTheOrchestratorMarksIt()
    {
        var previousMarker = Environment.GetEnvironmentVariable(ETL_SQL.Common.WorkerConfigurationBoundary.WorkerMarkerEnvironmentName);
        var previousSecret = Environment.GetEnvironmentVariable("Orchestrator__IdentitySigningSecret");
        Environment.SetEnvironmentVariable("Orchestrator__IdentitySigningSecret", "synthetic-env-sign-5a14");
        try
        {
            Environment.SetEnvironmentVariable(ETL_SQL.Common.WorkerConfigurationBoundary.WorkerMarkerEnvironmentName, "1");
            using (var worker = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider())
                Assert.Null(worker.GetRequiredService<IConfiguration>()["Orchestrator:IdentitySigningSecret"]);

            Environment.SetEnvironmentVariable(ETL_SQL.Common.WorkerConfigurationBoundary.WorkerMarkerEnvironmentName, null);
            using (var cli = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider())
                Assert.Equal("synthetic-env-sign-5a14", cli.GetRequiredService<IConfiguration>()["Orchestrator:IdentitySigningSecret"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ETL_SQL.Common.WorkerConfigurationBoundary.WorkerMarkerEnvironmentName, previousMarker);
            Environment.SetEnvironmentVariable("Orchestrator__IdentitySigningSecret", previousSecret);
        }
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    [InlineData(null, false)]
    public void WorkerMarker_IsSetForEverySpawnedWorker_AndReadStrictly(string? value, bool expected)
    {
        Assert.Equal(expected, ETL_SQL.Common.WorkerConfigurationBoundary.IsOrchestratorWorker(_ => value));
        Assert.Equal("1", NewExecutor(useWarmRunner: false).BuildChildHostEnvironment()[
            ETL_SQL.Common.WorkerConfigurationBoundary.WorkerMarkerEnvironmentName]);
    }

    // ── C: warm runners never cross tenants and are never reused ─────────────────────────────

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public void WarmRunnerPoolKey_SeparatesTenantsAndUnscopedRuns()
    {
        var executor = NewExecutor(useWarmRunner: true);
        string Key(string partition) => ProcessJobExecutor.BuildWarmRunnerPoolKey(
            partition, "ETL-SQL.exe", 2, 10, executor.BuildChildHostEnvironment(partition));

        var a = Key("tenant-a");
        var b = Key("tenant-b");
        var none = Key(ProcessJobExecutor.UnscopedTenantPartition);

        Assert.Equal(3, new HashSet<string>(StringComparer.Ordinal) { a, b, none }.Count);
        Assert.Equal(a, Key("tenant-a"));
    }

    [Theory]
    [InlineData("Tenant-A")]
    [InlineData("../tenant-a")]
    [InlineData("tenant_a")]
    [InlineData("a")]
    public async Task MalformedTenant_NeverReachesAWorker(string tenant)
    {
        Assert.False(ProcessJobExecutor.TryResolveTenantPartition(
            Identity(tenant), out _));

        var result = await NewExecutor(useWarmRunner: true).ExecuteTextAsync(
            "SELECT 1;", null, executionIdentity: Identity(tenant));
        Assert.False(result.Success);
        Assert.Equal("Caller identity tenant is not valid.", result.ErrorMessage);
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task WarmRunnerProcess_ServesOneJobAndIsRetired()
    {
        var exePath = ProcessJobExecutorChaosTests.FindAppHost();
        Assert.True(File.Exists(exePath), $"Expected ETL-SQL apphost at {exePath}");
        var tracker = new ChildProcessTracker(
            new Mock<ILogger<ChildProcessTracker>>().Object, Path.Combine(_tempDir, "child-pids.json"));
        using var pool = new WarmRunnerPool(
            exePath, 1, TimeSpan.FromSeconds(20), tracker, new Mock<ILogger>().Object,
            new Dictionary<string, string> { ["Session__Root"] = Path.Combine(_tempDir, "sessions") });

        var first = await RunAsync("SELECT 1 AS ok;");
        var firstPid = pool.LastServedProcessId;
        var second = await RunAsync("SELECT 2 AS ok;");
        var secondPid = pool.LastServedProcessId;

        Assert.True(first.Success, first.ErrorMessage);
        Assert.True(second.Success, second.ErrorMessage);
        Assert.NotEqual(firstPid, secondPid);
        Assert.True(HasExited(firstPid), "The first runner process must be gone before another job runs.");

        async Task<ETL_SQL.Core.ScriptExecutionResult> RunAsync(string script)
        {
            var file = Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + ".etlsql");
            await File.WriteAllTextAsync(file, script);
            return await pool.ExecuteAsync(
                new ETL_SQL.Orchestrator.Execution.WarmRunnerRequest(
                    Guid.NewGuid().ToString("N"), file, Guid.NewGuid().ToString("N"), "WarmSingleUse", 0, 1000),
                default);
        }
    }

    [Fact]
    public async Task RunnerProcess_AnswersOneRequestAndExits()
    {
        var missing = Path.Combine(_tempDir, "missing.etlsql");
        var request = System.Text.Json.JsonSerializer.Serialize(
            new ETL_SQL.App.WarmRunnerRequest("req-1", missing, null, null, 0, 0));
        var previousIn = Console.In;
        var previousOut = Console.Out;
        var output = new StringWriter();
        try
        {
            Console.SetIn(new StringReader(request + "\n" + request.Replace("req-1", "req-2") + "\n"));
            Console.SetOut(output);
            var exit = await WarmJobRunner.RunAsync(new ServiceCollection().BuildServiceProvider());
            Assert.Equal(0, exit);
        }
        finally
        {
            Console.SetIn(previousIn);
            Console.SetOut(previousOut);
        }

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(lines, l => l.Contains("\"ready\"", StringComparison.Ordinal));
        Assert.Single(lines, l => l.Contains("\"result\"", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(lines, l => l.Contains("req-2", StringComparison.Ordinal));
    }

    // ── D: tenant session storage is partitioned ─────────────────────────────────────────────

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public void TenantSessionRoots_AreDistinct_AndOutsideTheSharedRoot()
    {
        var executor = NewExecutor(useWarmRunner: false);
        var legacy = executor.ResolveLegacySessionRoot();
        var a = executor.ResolveTenantSessionRoot("tenant-a")!;
        var b = executor.ResolveTenantSessionRoot("tenant-b")!;

        Assert.NotEqual(a, b);
        Assert.False(a.StartsWith(legacy + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.Null(executor.ResolveTenantSessionRoot(ProcessJobExecutor.UnscopedTenantPartition));
        Assert.Equal(a, executor.BuildChildHostEnvironment("tenant-a")["Session__Root"]);
        Assert.Equal(legacy, Path.GetFullPath(executor.BuildChildHostEnvironment()["Session__Root"]));
    }

    [Theory]
    [InlineData("sessions")]
    [InlineData("sessions/inner")]
    [InlineData(".")]
    public void TenantRootInsideOrAboveTheSharedRoot_IsRefused(string relative)
    {
        var executor = NewExecutor(useWarmRunner: false,
            ("Session:TenantRoot", Path.Combine(_tempDir, relative)));
        Assert.Throws<InvalidOperationException>(() => executor.ResolveTenantSessionRoot("tenant-a"));
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task TenantResume_RefusesASharedLegacySession_AndLeavesItUntouched()
    {
        var executor = NewExecutor(useWarmRunner: false);
        var sessionId = "legacy-" + Guid.NewGuid().ToString("N");
        var legacyDir = Path.Combine(executor.ResolveLegacySessionRoot(), sessionId);
        Directory.CreateDirectory(legacyDir);
        var db = Path.Combine(legacyDir, "metadata.db");
        await File.WriteAllTextAsync(db, "synthetic legacy session evidence");

        var result = await executor.ResumeTextAsync(
            "SELECT 1;", sessionId,
            executionIdentity: Identity("tenant-a"));

        Assert.False(result.Success);
        Assert.Equal(ProcessJobExecutor.LegacySessionResumeRefusedMessage, result.ErrorMessage);
        Assert.Equal("synthetic legacy session evidence", await File.ReadAllTextAsync(db));
        Assert.False(Directory.Exists(Path.Combine(executor.ResolveTenantSessionRoot("tenant-a")!, sessionId)));
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParentOutputsReachBothGenerations(bool warm)
    {
        const string retry = "Portal__SubscriptionRetryDelaySeconds";
        const string allowed = "Security:AllowedEnvVars:7";
        var saved = Environment.GetEnvironmentVariable(retry);
        var previous = Environment.GetEnvironmentVariable(allowed);
        try
        {
            Environment.SetEnvironmentVariable(retry, "5");
            Environment.SetEnvironmentVariable(allowed, "PROBE_OK");
            var executor = NewExecutor(warm, ("Orchestrator:Database:ConnectionString", "fixture"),
                ("Governance:Tools:RequireUseGrants", "true"));
            var start = new ProcessStartInfo("node") { UseShellExecute = false, RedirectStandardOutput = true };
            start.Environment["Session__Root"] = "ambient";
            start.Environment["Orchestrator__Database__ConnectionString"] = "ambient";
            start.Environment["ETLSQL_QUEUE_WAIT_MS"] = "ambient";
            start.Environment["Governance__Secrets__VaultBearerToken"] = "ambient";
            start.Environment["Connectors__Sftp__Password"] = "ambient";
            if (warm)
                ProcessJobExecutor.ApplyWorkerEnvironment(start, executor.BuildChildHostEnvironment("tenant-a"));
            else
                executor.ApplyChildHostEnvironment(start, "tenant-a");
            start.Environment["EXPECTED_ROOT"] = executor.ResolveTenantSessionRoot("tenant-a");
            start.Environment["EXPECTED_GRANT"] = executor.ResolveWorkerMemoryGrantMB().ToString();
            const string check = """
                const e = process.env;
                console.log(e.Session__Root === e.EXPECTED_ROOT && e.Engine__TotalMemoryGrantMB === e.EXPECTED_GRANT
                    && e.Governance__Tools__RequireUseGrants === 'true' && e.Portal__SubscriptionRetryDelaySeconds === '5'
                    && e.Security__AllowedEnvVars__7 === 'PROBE_OK' && e.Orchestrator__Database__ConnectionString === 'fixture'
                    && !e.ETLSQL_QUEUE_WAIT_MS && !e.Governance__Secrets__VaultBearerToken && !e.Connectors__Sftp__Password);
                """;
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add(check + "\nprocess.stdout.write(require('child_process').execFileSync(process.execPath, ['-e', "
                + System.Text.Json.JsonSerializer.Serialize(check) + "]));");
            using var child = Process.Start(start)!;
            var output = await child.StandardOutput.ReadToEndAsync();
            await child.WaitForExitAsync();
            Assert.Equal(0, child.ExitCode);
            Assert.Equal("true\ntrue", output.Trim().ReplaceLineEndings("\n"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(retry, saved);
            Environment.SetEnvironmentVariable(allowed, previous);
        }
    }

    private ProcessJobExecutor NewExecutor(bool useWarmRunner, params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Session:Root"] = Path.Combine(_tempDir, "sessions"),
            ["Orchestrator:DatabasePath"] = Path.Combine(_tempDir, "orch.db"),
        };
        foreach (var (key, value) in extra) settings[key] = value;
        return new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions
            {
                ExecutablePath = ProcessJobExecutorChaosTests.FindAppHost(),
                TimeoutSeconds = 60,
                UseWarmRunner = useWarmRunner,
                WarmRunnerPoolSize = 1,
            }),
            new ChildProcessTracker(
                new Mock<ILogger<ChildProcessTracker>>().Object, Path.Combine(_tempDir, "child-pids.json")),
            new Mock<ILogger<ProcessJobExecutor>>().Object,
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    private static ExecutionIdentity Identity(string tenant) => new()
    {
        EffectiveUser = "user:synthetic",
        RealUser = "user:synthetic",
        IsAdmin = false,
        TenantId = tenant,
    };

    private static bool HasExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit(5000);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }
}
