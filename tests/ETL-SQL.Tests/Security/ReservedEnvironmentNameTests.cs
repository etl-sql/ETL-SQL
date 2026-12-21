using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using ETL_SQL.Services;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// The dataset at-rest key is reserved: no script-controlled environment read may resolve it, whatever
/// the allow-list, wildcard, caller role or catalog authorization says. ENCRYPT = PORTAL keeps its
/// internal read and never reveals the key.
/// </summary>
public sealed class ReservedEnvironmentNameTests : IDisposable
{
    private const string Reserved = EncryptionOptions.PortalAtRestKeyEnvVar;
    // Synthetic test material only.
    private const string SyntheticKey = "c3ludGhldGljLXJlc2VydmVkLWtleS1tYXRlcmlhbA==";

    private readonly string? _previous = Environment.GetEnvironmentVariable(Reserved);
    private readonly RecordingSink _sink = new();
    private readonly IDisposable _sinkScope;

    public ReservedEnvironmentNameTests()
    {
        Environment.SetEnvironmentVariable(Reserved, SyntheticKey);
        _sinkScope = SecurityEventRuntime.UseSinkForScope(_sink);
    }

    public void Dispose()
    {
        _sinkScope.Dispose();
        Environment.SetEnvironmentVariable(Reserved, _previous);
    }

    public static TheoryData<string, string> AllowListShapes() => new()
    {
        // name used by the script, allow-list entry
        { "ETLSQL_DATASET_ATREST_KEY", "*" },
        { "etlsql_dataset_atrest_key", "*" },
        { "EtlSql_Dataset_AtRest_Key", "*" },
        { "ETLSQL_DATASET_ATREST_KEY", "ETLSQL_DATASET_ATREST_KEY" },
        { "etlsql_dataset_atrest_key", "etlsql_dataset_atrest_key" },
    };

    [Theory]
    [MemberData(nameof(AllowListShapes))]
    public void ValidateEnvVar_DeniesReservedName_BeforeWildcardAndExplicitAllow(string name, string allowEntry)
    {
        var security = new SecurityService(NullLogger.Instance);
        security.AllowedEnvVars.Add(allowEntry);

        var ex = Assert.Throws<ReservedEnvironmentNameDeniedException>(() => security.ValidateEnvVar(name));

        AssertNoDisclosure(ex.Message);
        AssertSingleDenialEvent("ENV");
    }

    [Fact]
    public void ValidateEnvVar_OtherNamesKeepAllowListBehavior()
    {
        var security = new SecurityService(NullLogger.Instance);
        Assert.Throws<SecurityException>(() => security.ValidateEnvVar("ETLSQL_SOME_OTHER_NAME"));

        security.AllowedEnvVars.Add("*");
        security.ValidateEnvVar("ETLSQL_SOME_OTHER_NAME");
        Assert.Empty(_sink.Events);
    }

    [Theory]
    [MemberData(nameof(AllowListShapes))]
    public async Task EnvFunction_DeniesReservedName(string name, string allowEntry)
    {
        var sp = DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();
        evaluator.SecurityService.AllowedEnvVars.Add(allowEntry);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            TestHelpers.Execute(evaluator, $"SELECT ENV('{name}') AS v;"));

        AssertDeniedChain(ex);
        AssertSingleDenialEvent("ENV");
    }

    [Theory]
    [MemberData(nameof(AllowListShapes))]
    public async Task CreateConnectionInterpolation_DeniesReservedName(string name, string allowEntry)
    {
        var sp = DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();
        evaluator.SecurityService.AllowedEnvVars.Add(allowEntry);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            TestHelpers.Execute(evaluator, $"CREATE CONNECTION leak AS JSON('${{{name}}}');"));

        AssertDeniedChain(ex);
        Assert.False(evaluator.Connections.TryGetValue("leak", out var ds)
            && ds.Path.Contains(SyntheticKey, StringComparison.Ordinal));
        AssertSingleDenialEvent("ENV");
    }

    [Theory]
    [MemberData(nameof(AllowListShapes))]
    public async Task AlterConnectionInterpolation_DeniesReservedName(string name, string allowEntry)
    {
        var csv = Path.Combine(Path.GetTempPath(), $"etlsql_reserved_{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(csv, "a\n1\n");
        try
        {
            var sp = DependencyInjectionSetup.BuildServiceProvider();
            var evaluator = sp.GetRequiredService<Evaluator>();
            await TestHelpers.Execute(evaluator,
                $"CREATE CONNECTION ac AS FLATFILE('{csv.Replace("\\", "\\\\")}');");
            evaluator.SecurityService.AllowedEnvVars.Add(allowEntry);

            var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
                TestHelpers.Execute(evaluator, $"ALTER CONNECTION ac WITH (ENCODING = '${{{name}}}');"));

            AssertDeniedChain(ex);
            AssertSingleDenialEvent("ENV");
        }
        finally
        {
            File.Delete(csv);
        }
    }

    [Theory]
    [InlineData(null, "ETLSQL_DATASET_ATREST_KEY")]
    [InlineData(null, "etlsql_dataset_atrest_key")]
    [InlineData(null, "etlsql-dataset-atrest-key")]
    [InlineData(null, "ETLSQL.DATASET.ATREST.KEY")]
    [InlineData(null, "etlsql.dataset-atrest_key")]
    [InlineData("ETLSQL_", "dataset_atrest_key")]
    [InlineData("ETLSQL_", "dataset-atrest-key")]
    [InlineData("ETLSQL_", "Dataset.AtRest.Key")]
    [InlineData("ETLSQL_DATASET_", "atrest-key")]
    public async Task EnvironmentSecretProvider_DeniesReservedFinalName(string? prefix, string secretName)
    {
        var reads = new List<string>();
        var provider = new EnvironmentSecretProvider(prefix, key =>
        {
            reads.Add(key);
            return SyntheticKey;
        });

        var ex = await Assert.ThrowsAsync<ReservedEnvironmentNameDeniedException>(() =>
            provider.ResolveAsync(secretName));

        Assert.Empty(reads);
        AssertNoDisclosure(ex.Message);
        AssertSingleDenialEvent("SECRET");
    }

    [Fact]
    public async Task EnvironmentSecretProvider_OtherNamesStillResolve()
    {
        var provider = new EnvironmentSecretProvider("ETLSQL_",
            key => key == "ETLSQL_SALES_DB_PASSWORD" ? "synthetic-env-secret" : null);

        var result = await provider.ResolveAsync("sales-db-password");

        Assert.Equal("synthetic-env-secret", result.Value);
        Assert.Empty(_sink.Events);
    }

    [Fact]
    public async Task SecretReference_DeniedForAdministrator()
    {
        var resolver = new ConnectionSecretResolver(new EnvironmentSecretProvider(null, _ => SyntheticKey));
        var admin = new ExecutionIdentity { EffectiveUser = "admin", RealUser = "admin", IsAdmin = true };

        var ex = await Assert.ThrowsAsync<ReservedEnvironmentNameDeniedException>(() =>
            resolver.ResolveTargetAsync("SECRET:etlsql-dataset-atrest-key", CancellationToken.None, identity: admin));

        AssertNoDisclosure(ex.Message);
        AssertSingleDenialEvent("SECRET");
    }

    [Fact]
    public async Task SecretReference_DeniedOnCatalogAuthorizedPath()
    {
        var resolver = new ConnectionSecretResolver(new EnvironmentSecretProvider("ETLSQL_", _ => SyntheticKey));
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PASSWORD"] = "SECRET:dataset.atrest.key"
        };

        var ex = await Assert.ThrowsAsync<ReservedEnvironmentNameDeniedException>(() =>
            resolver.ResolveOptionsAsync(options, CancellationToken.None, allowCatalogAuthorizedSecrets: true));

        AssertNoDisclosure(ex.Message);
        AssertSingleDenialEvent("SECRET");
    }

    [Fact]
    public async Task SecretReference_DeniedInConnectionStringField()
    {
        var resolver = new ConnectionSecretResolver(new EnvironmentSecretProvider(null, _ => SyntheticKey));

        var ex = await Assert.ThrowsAsync<ReservedEnvironmentNameDeniedException>(() =>
            resolver.ResolveTargetAsync(
                "Server=db;User Id=u;Password=SECRET:ETLSQL_DATASET_ATREST_KEY",
                CancellationToken.None,
                connectorType: "SQLSERVER",
                allowCatalogAuthorizedSecrets: true));

        AssertNoDisclosure(ex.Message);
        AssertSingleDenialEvent("SECRET");
    }

    [Fact]
    public async Task EncryptPortal_StillUsesKey_WithoutDisclosure()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"etlsql_reserved_portal_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var plain = Path.Combine(dir, "plain.bin");
            var encrypted = Path.Combine(dir, "enc.bin");
            var decrypted = Path.Combine(dir, "dec.bin");
            await File.WriteAllTextAsync(plain, "synthetic dataset payload");

            var options = new EncryptionOptions(new Dictionary<string, string> { ["ENCRYPT"] = "PORTAL" });
            await options.EncryptFileAsync(plain, encrypted);
            await new EncryptionOptions(new Dictionary<string, string>
            {
                ["ENCRYPT"] = "PASSWORD",
                ["PASSWORD"] = SyntheticKey
            }).DecryptFileAsync(encrypted, decrypted);

            Assert.Equal(await File.ReadAllTextAsync(plain), await File.ReadAllTextAsync(decrypted));
            Assert.DoesNotContain(SyntheticKey, options.ToString() ?? string.Empty, StringComparison.Ordinal);
            Assert.Empty(_sink.Events);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task EncryptPortalConnection_DoesNotExposeKeyInConnectionConfig()
    {
        var csv = Path.Combine(Path.GetTempPath(), $"etlsql_reserved_conn_{Guid.NewGuid():N}.csv");
        try
        {
            var sp = DependencyInjectionSetup.BuildServiceProvider();
            var evaluator = sp.GetRequiredService<Evaluator>();
            await TestHelpers.Execute(evaluator,
                $"CREATE CONNECTION enc AS FLATFILE('{csv.Replace("\\", "\\\\")}', ENCRYPT = 'PORTAL');" +
                "SELECT * FROM eng.connection_config WHERE connection_name = 'enc';");

            var rendered = string.Join("|", evaluator.LastResult!.Rows.SelectMany(row =>
                row.Columns.Values.Select(value => value?.ToString() ?? string.Empty)));
            Assert.DoesNotContain(SyntheticKey, rendered, StringComparison.Ordinal);
            Assert.DoesNotContain(_sink.Events, e => e.Reason.StartsWith("RESERVED_ENVIRONMENT_NAME_DENIED", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(csv);
        }
    }

    /// <summary>
    /// Non-constant host environment reads in script-reachable assemblies must go through
    /// <c>SecurityService.ValidateEnvVar</c> or the environment secret provider. A new call site fails
    /// this test until it is reviewed and listed here.
    /// </summary>
    [Fact]
    public void NonConstantEnvironmentReads_AreReviewedCallSites()
    {
        var reviewed = new HashSet<string>(StringComparer.Ordinal)
        {
            // Constant names (internal use only, never returned to a script).
            "ETL-SQL.Core/Common/EncryptionOptions.cs|(PortalAtRestKeyEnvVar)",
            "ETL-SQL.Core/Governance/CapabilityReference.cs|(EnvironmentVariable)",
            "ETL-SQL.Core/Governance/EnterprisePolicyRuntime.cs|(StandaloneOverrideEnvironmentVariable)",
            // Set only by the Orchestrator in a sandbox child's server-owned environment; it can only make retries stricter.
            "ETL-SQL.Core/Execution/Effects/HostedExecution.cs|(HostedRunEnvironmentName)",
            "ETL-SQL.Core/Governance/LegacyWorkerRetirementGate.cs|(EnvironmentVariableName)",
            // Method groups behind a constant name or host-owned bindings.
            "ETL-SQL.Core/Common/WorkerConfigurationBoundary.cs|",
            "ETL-SQL.Core/Security/KeyMaterialContract.cs|",
            // Script-controlled names, each preceded by the reserved-name check.
            "ETL-SQL.Core/Governance/SecretProviders.cs|",
            "ETL-SQL.Engine/Functions/StandardFunctions.System.cs|(name)",
            "ETL-SQL.Engine/Handlers/AlterConnectionStatementHandler.cs|(varName)",
            "ETL-SQL.Engine/Handlers/CreateConnectionStatementHandler.cs|(varName)",
        };

        var src = Path.Combine(ConnectionCredentialSaveCaseTests.FindRepoRoot(), "src");
        var roots = new[] { "ETL-SQL.Core", "ETL-SQL.Engine" }
            .Concat(Directory.GetDirectories(src, "ETL-SQL.Connectors*").Select(Path.GetFileName)!)
            .Select(name => Path.Combine(src, name!));
        var pattern = new Regex(@"Environment\.GetEnvironmentVariable\b(?!s)(\(\s*[^""\s)][^)]*\)|(?!\s*\())");

        var found = new List<string>();
        foreach (var file in roots.SelectMany(root => Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)))
        {
            var relative = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal))
                continue;
            foreach (Match match in pattern.Matches(File.ReadAllText(file)))
                found.Add($"{relative}|{Regex.Replace(match.Groups[1].Value, @"\s+", string.Empty)}");
        }

        Assert.NotEmpty(found);
        Assert.DoesNotContain(found, entry => !reviewed.Contains(entry));
        Assert.Contains("ETL-SQL.Engine/Functions/StandardFunctions.System.cs|(name)", found);
    }

    private static void AssertDeniedChain(Exception ex)
    {
        var chain = new List<Exception>();
        for (var current = ex; current is not null; current = current.InnerException)
            chain.Add(current);
        Assert.True(
            chain.Any(e => e is ReservedEnvironmentNameDeniedException)
                || chain.Any(e => e.Message.Contains("reserved for internal use", StringComparison.Ordinal)),
            "Expected the reserved-name denial; got: " + string.Join(" -> ", chain.Select(e => $"{e.GetType().Name}: {e.Message}")));
        foreach (var e in chain) AssertNoDisclosure(e.Message);
    }

    private static void AssertNoDisclosure(string text) =>
        Assert.DoesNotContain(SyntheticKey, text, StringComparison.Ordinal);

    private void AssertSingleDenialEvent(string path)
    {
        var denial = Assert.Single(_sink.Events, e => e.Decision == SecurityEventDecision.Denied);
        Assert.Equal(SecurityEventType.OperationDenied, denial.Type);
        Assert.Equal("ENVIRONMENT_VARIABLE", denial.SanitizedTarget);
        Assert.Equal($"RESERVED_ENVIRONMENT_NAME_DENIED: Path={path}", denial.Reason);
        Assert.DoesNotContain(SyntheticKey, denial.Reason, StringComparison.Ordinal);
    }

    private sealed class RecordingSink : ISecurityEventSink
    {
        public List<SecurityEvent> Events { get; } = [];
        public void Emit(SecurityEvent securityEvent) => Events.Add(securityEvent);
    }
}
