using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;
using static ETL_SQL.Common.WorkerConfiguration.WorkerSettingSources;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// this subsystem, second correction (CF-R2, R3, R6, R7, R8 remaining findings) and the boundary sweep:
/// final consumer representation, same-layer identities, conflicting list structures, validation
/// before grant suppression, index exhaustion, Unicode identity and provider-specific metadata.
/// Also carries the independent reviewer's field/source, exclusion, omission, shape and
/// restriction-role sweeps. Synthetic values only.
/// </summary>
public sealed class WorkerConfigurationBoundaryTests : IDisposable
{
    private const string Flag = "Governance:Tools:RequireUseGrants";
    private const string ProviderPath = "Governance:Secrets:Provider";

    private static readonly WorkerSettingSources[] AllKinds =
        [Defaults, Registry, Operator, InstalledSecrets, WorkerSettingSources.Environment, Override, Policy];

    public void Dispose()
    {
        // SecurityService.UpdateFromConfiguration writes the process-wide egress fence lists.
        InfrastructureEgressFence.SetLocalExemptions(null);
        InfrastructureEgressFence.SetLocalDeniedRanges(null);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────

    private static WorkerConfigurationLayer Layer(WorkerSettingSources kind, params (string Key, string? Value)[] values) =>
        WorkerConfigurationLayers.FromValues(kind, values.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)));

    private static WorkerConfigurationLayer Json(string json) =>
        WorkerConfigurationLayers.FromJson(Operator, Encoding.UTF8.GetBytes(json));

    private static WorkerProjectionResult Run(
        IReadOnlyList<WorkerConfigurationLayer> layers,
        WorkerSecretProviderGrant? grant = null,
        IReadOnlyDictionary<string, WorkerSettingRestriction>? restrictions = null,
        IReadOnlyDictionary<string, string?>? parent = null) =>
        WorkerConfigurationProjector.Project(layers, new WorkerAssignmentInput
        {
            Kind = WorkerAssignmentKind.HostJob,
            ParentValues = parent ?? new Dictionary<string, string?> { [Flag] = "true" },
            Restrictions = restrictions ?? new Dictionary<string, WorkerSettingRestriction>(),
            SecretProviderGrant = grant,
        });

    private static IReadOnlyDictionary<string, WorkerSettingRestriction> Restrict(string path, params string[] values) =>
        new Dictionary<string, WorkerSettingRestriction> { [path] = new(Values: values) };

    private static IReadOnlyDictionary<string, WorkerSettingRestriction> RestrictScalar(string path, string value) =>
        new Dictionary<string, WorkerSettingRestriction> { [path] = new(Scalar: value) };

    private static void AssertRefused(WorkerProjectionResult result, string code, string path)
    {
        Assert.True(result.IsRefused, "Expected the assignment to be refused.");
        Assert.Contains(result.Refusals, refusal => refusal.Code == code
            && refusal.Path.StartsWith(path, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A value each field's domain accepts (the reviewer's sweep values, plus ports).</summary>
    private static string ValidValue(WorkerSettingContract entry) => entry.ValueType switch
    {
        WorkerValueType.Int or WorkerValueType.Long or WorkerValueType.Number =>
            Math.Max(entry.Minimum ?? 1, 2).ToString(CultureInfo.InvariantCulture),
        WorkerValueType.AbsolutePath or WorkerValueType.PathText => AppContext.BaseDirectory,
        WorkerValueType.Bool => "true",
        WorkerValueType.Enum => entry.Path == ProviderPath ? "Environment" : entry.AllowedValues.First(),
        WorkerValueType.Cidr => "192.0.2.0/24",
        WorkerValueType.HostPattern or WorkerValueType.ExactHost => "example.invalid",
        WorkerValueType.Extension => ".csv",
        WorkerValueType.AbsoluteUri => "https://example.invalid",
        WorkerValueType.Port => "443",
        _ => "SYNTHETIC",
    };

    // ── CF-R2: final consumer numeric representation ────────────────────────────────────────────

    /// <summary>
    /// The real argument builder, with the configuration a worker receives: an admitted CPU ceiling
    /// and a matching tool request. The emitted budget is positive, never above the ceiling, and
    /// invariant; one too small to enforce is refused rather than rounded to zero (unlimited).
    /// </summary>
    [Theory]
    [InlineData("1.2346", "1.234")]
    [InlineData("1.234", "1.234")]
    [InlineData("0.0004", null)]
    [InlineData("0.0099", null)]
    [InlineData("0.01", "0.01")]
    [InlineData("0.0105", "0.01")]
    [InlineData("2.9999", "2.999")]
    [InlineData("4", "4")]
    [InlineData("1.123456789", "1.123")]
    public void CpuBudget_EmittedArgumentStaysWithinTheAuthorizedCeiling(string requested, string? expected)
    {
        var projection = Run([], restrictions: RestrictScalar("Tools:Limits:MaxContainerCpus", requested)).GetProjectionOrThrow();
        var config = WorkerContractConfiguration.Build(projection);
        var handler = new ExecuteToolStatementHandler(NullLogger.Instance, config: config);
        var tool = new ToolDefinition("synthetic", "CONTAINER", new Dictionary<string, string> { ["CPUS"] = requested }, false);

        if (expected is null)
        {
            var ex = Assert.Throws<ExecutionException>(() => ResolveLimits(handler, tool));
            Assert.Contains("smallest limit", ex.Message, StringComparison.Ordinal);
            return;
        }
        var emitted = ResolveLimits(handler, tool).Cpus;
        Assert.Equal(expected, emitted);
        var value = decimal.Parse(emitted, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        Assert.True(value >= ExecuteToolStatementHandler.MinimumContainerCpus);
        Assert.True(value <= decimal.Parse(requested, CultureInfo.InvariantCulture));
    }

    private static (string Cpus, string MemoryArg, long PidsLimit, string? Runtime) ResolveLimits(
        ExecuteToolStatementHandler handler, ToolDefinition tool)
    {
        var method = typeof(ExecuteToolStatementHandler).GetMethod("ValidateAndResolveContainerLimits",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        try
        {
            return ((string, string, long, string?))method.Invoke(handler, [tool, true, new ExecuteToolStatement("synthetic")])!;
        }
        catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("ar-SA")]
    [InlineData("en-US")]
    public async Task CpuBudget_ReachesTheContainerCommandLineInvariantInEveryCulture(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            var catalog = new Mock<IToolCatalogProvider>();
            catalog.Setup(c => c.ResolveAsync("bounded", It.IsAny<ExecutionIdentity>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ToolDefinition("bounded", "CONTAINER", new Dictionary<string, string>
                {
                    ["COMMAND"] = "worker",
                    ["IMAGE"] = "approved.invalid/worker@sha256:" + new string('f', 64),
                    ["CPUS"] = "1.2346",
                }, false));
            var factory = new RecordingProcessFactory();
            var context = new Mock<IExecutionContext>();
            context.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
            context.SetupGet(c => c.Connections).Returns(new Dictionary<string, IDataSource>());
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Tools:Limits:MaxContainerCpus"] = "1.2346" })
                .Build();

            await new ExecuteToolStatementHandler(NullLogger.Instance, catalog.Object, config, processFactory: factory)
                .Execute(new ExecuteToolStatement("bounded"), context.Object);

            var args = factory.Started.Single().ArgumentList;
            Assert.Equal("1.234", args[args.IndexOf("--cpus") + 1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void CpuQuantization_NeverRoundsUpAndNeverEmitsZero()
    {
        foreach (var text in new[] { "0.0009999", "0.00999", "0.0100001", "1.0005", "1.9995", "3.99999999", "123456789.9999" })
        {
            var approved = decimal.Parse(text, CultureInfo.InvariantCulture);
            var emitted = ExecuteToolStatementHandler.QuantizeContainerCpus(approved);
            if (emitted is null)
            {
                Assert.True(approved < 0.011m, text);
                continue;
            }
            var value = decimal.Parse(emitted, CultureInfo.InvariantCulture);
            Assert.InRange(value, ExecuteToolStatementHandler.MinimumContainerCpus, approved);
            Assert.True(approved - value < 0.001m, text);
        }
    }

    [Fact]
    public void ContainerMemory_ThatCannotBeExpressedInBytes_IsRefused()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tools:Limits:MaxContainerMemoryMb"] = long.MaxValue.ToString(CultureInfo.InvariantCulture),
        }).Build();
        var handler = new ExecuteToolStatementHandler(NullLogger.Instance, config: config);
        var largest = long.MaxValue / (1024L * 1024L);

        var fits = new ToolDefinition("m", "CONTAINER", new Dictionary<string, string> { ["MEMORY_MB"] = largest.ToString(CultureInfo.InvariantCulture) }, false);
        Assert.Equal(largest.ToString(CultureInfo.InvariantCulture) + "m", ResolveLimits(handler, fits).MemoryArg);

        var overflow = new ToolDefinition("m", "CONTAINER", new Dictionary<string, string> { ["MEMORY_MB"] = (largest + 1).ToString(CultureInfo.InvariantCulture) }, false);
        Assert.Throws<ExecutionException>(() => ResolveLimits(handler, overflow));
    }

    [Theory]
    [InlineData("0.0000000001")]                    // finer than the 1e-9 the runtime accepts
    [InlineData("1.0000000000000000000000000001")]  // decimal would round it
    [InlineData("79228162514264337593543950335.5")] // decimal would round it up
    public void NumberValues_ThatAreNotExactlyRepresentable_AreMalformed(string value)
    {
        AssertRefused(Run([], restrictions: RestrictScalar("Tools:Limits:MaxContainerCpus", value)),
            WorkerProjectionCodes.RestrictionInvalid, "Tools:Limits:MaxContainerCpus");
        AssertRefused(Run([Layer(Operator, ("Tools:Limits:MaxContainerCpus", value))]),
            WorkerProjectionCodes.MalformedValue, "Tools:Limits:MaxContainerCpus");
    }

    [Theory]
    [InlineData("Engine:MaxMessages", "+0007", "7")]
    [InlineData("Engine:MaxConnectionsPerScript", "-0", "0")]
    [InlineData("Tools:Limits:MaxContainerCpus", "+01.50", "1.50")]
    [InlineData("Tools:Limits:MaxContainerCpus", "-0.0", "0")]
    public void NumericValues_ReachConsumersInOneInvariantSpelling(string path, string input, string expected)
    {
        var projection = Run([Layer(Operator, (path, input))]).GetProjectionOrThrow();
        Assert.Equal(expected, projection.Settings[path].Value);
        Assert.Equal(expected, WorkerContractConfiguration.Build(projection)[path]);
    }

    [Fact]
    public void EveryHostCeiling_KeepsItsDomainAtTheConsumerBoundary()
    {
        // Each ceiling's default, minimum and a restriction at its minimum project and bind unchanged.
        foreach (var entry in WorkerSettingCatalog.Entries.Values.Where(entry =>
                     entry.Role == WorkerSecurityRole.Ceiling && entry.Scope == WorkerSettingScope.Host))
        {
            var minimum = entry.Minimum!.Value.ToString(CultureInfo.InvariantCulture);
            var root = WorkerContractConfiguration.Build(Run([Layer(Operator, (entry.Path, minimum))]).GetProjectionOrThrow());
            Assert.Equal(minimum, root[entry.Path]);
            var below = (entry.Minimum!.Value - 1).ToString(CultureInfo.InvariantCulture);
            Assert.True(Run([Layer(Operator, (entry.Path, below))]).IsRefused, entry.Path);
            if (entry.ValueType is WorkerValueType.Int)
                Assert.True(Run([Layer(Operator, (entry.Path, "2147483648"))]).IsRefused, entry.Path);
            if (entry.ValueType is WorkerValueType.Long)
                Assert.True(Run([Layer(Operator, (entry.Path, "9223372036854775808"))]).IsRefused, entry.Path);
        }
    }

    // ── CF-R3: same-precedence identities ───────────────────────────────────────────────────────

    [Fact]
    public void InstallationEnvironment_TwoNamesForOneSecurityField_Refuse()
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Security__MaxInternalOperations"] = "4",
            ["security:MaxInternalOperations"] = "5",
        };
        var layers = WorkerConfigurationLayers.ForInstallation(AppContext.BaseDirectory, environment);
        var result = Run(layers);
        AssertRefused(result, WorkerProjectionCodes.CollidingKeys, "Security:MaxInternalOperations");
        Assert.DoesNotContain(result.Refusals, refusal => refusal.ToString().Contains('4') || refusal.ToString().Contains('5'));
    }

    [Theory]
    [InlineData("Security:AllowedEnvVars:0", "security:allowedenvvars:0")]
    [InlineData("Engine:NoSaveSensitive", "ENGINE:NOSAVESENSITIVE")]
    public void FlatLayer_CaseOnlyDuplicates_OfASecurityField_Refuse(string first, string second)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [first] = "true", [second] = "false" };
        foreach (var kind in new[] { Operator, Policy, Override, WorkerSettingSources.Environment })
        {
            var result = Run([WorkerConfigurationLayers.FromValues(kind, values)]);
            Assert.True(result.IsRefused, kind.ToString());
            Assert.Contains(result.Refusals, refusal =>
                refusal.Code is WorkerProjectionCodes.CollidingKeys or WorkerProjectionCodes.IneligibleSource);
        }
    }

    [Fact]
    public void Collisions_OnTuningFieldsAreDiagnosedAndOnUndeliveredKeysIgnored()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Engine:BatchSize"] = "10",
            ["engine:batchsize"] = "11",
            ["SaaS:SyntheticKey"] = "a",
            ["saas:synthetickey"] = "b",
        };
        var projection = Run([WorkerConfigurationLayers.FromValues(Operator, values)]).GetProjectionOrThrow();
        Assert.Contains(projection.Diagnostics, d => d.Code == WorkerProjectionCodes.CollidingKeys && d.Path == "Engine:BatchSize");
        Assert.DoesNotContain(projection.Diagnostics, d => d.Code == WorkerProjectionCodes.CollidingKeys && d.Path.StartsWith("SaaS", StringComparison.Ordinal));
    }

    [Fact]
    public void DistinctLayers_KeepTheirPrecedence()
    {
        var projection = Run(
        [
            Layer(Operator, ("Security:MaxInternalOperations", "50")),
            Layer(WorkerSettingSources.Environment, ("Security:MaxInternalOperations", "40")),
            Layer(Policy, ("Security:MaxInternalOperations", "30")),
        ]).GetProjectionOrThrow();
        Assert.Equal("30", projection.Settings["Security:MaxInternalOperations"].Value);
        Assert.DoesNotContain(projection.Diagnostics, d => d.Code == WorkerProjectionCodes.CollidingKeys);
    }

    [Theory]
    [InlineData("""{"Security":{"MaxInternalOperations":4,"maxinternaloperations":5}}""")]
    [InlineData("""{"Security":{"MaxInternalOperations":4},"Security:MaxInternalOperations":5}""")]
    public void JsonDocument_TwoNodesForOneKey_IsNotConfiguration(string json) =>
        Assert.Throws<WorkerConfigurationSourceException>(() => Json(json));

    // ── CF-R6: structure, encoding and validation order ─────────────────────────────────────────

    [Theory]
    [InlineData("""{"Security":{"AllowedEnvVars":[],"AllowedEnvVars:0":"SYNTHETIC"}}""")]
    [InlineData("""{"Security":{"AllowedEnvVars":["A"],"AllowedEnvVars:1":"SYNTHETIC"}}""")]
    [InlineData("""{"Security":{"AllowedEnvVars":[]},"Security:AllowedEnvVars:0":"SYNTHETIC"}""")]
    [InlineData("""{"Security":{"AllowedEnvVars":[]},"Security:AllowedEnvVars":["SYNTHETIC"]}""")]
    public void JsonList_WithTwoRepresentationsInOneDocument_Refuses(string json) =>
        AssertRefused(Run([Json(json)]), WorkerProjectionCodes.MalformedShape, "Security:AllowedEnvVars");

    [Theory]
    [InlineData("""{"Security":{"AllowedEnvVars":["A","B"]}}""", 2)]
    [InlineData("""{"Security":{"AllowedEnvVars:0":"A","AllowedEnvVars:7":"B"}}""", 2)]
    [InlineData("""{"Security:AllowedEnvVars":["A"]}""", 1)]
    [InlineData("""{"Security":{"AllowedEnvVars":{"3":"A"}}}""", 1)]
    public void JsonList_WithOneRepresentation_StillBinds(string json, int count) =>
        Assert.Equal(count, Run([Json(json)]).GetProjectionOrThrow().Settings["Security:AllowedEnvVars"].Elements.Count);

    [Fact]
    public void JsonList_EmptyOmittedNullAndObjectStayDistinct()
    {
        Assert.Equal(WorkerProjectedState.Empty,
            Run([Json("""{"Security":{"AllowedEnvVars":[]}}""")]).GetProjectionOrThrow().Settings["Security:AllowedEnvVars"].State);
        Assert.Equal(WorkerProjectedState.Absent,
            Run([Json("""{"Security":{}}""")]).GetProjectionOrThrow().Settings["Security:AllowedEnvVars"].State);
        AssertRefused(Run([Json("""{"Security":{"AllowedEnvVars":null}}""")]), WorkerProjectionCodes.MalformedShape, "Security:AllowedEnvVars");
        AssertRefused(Run([Json("""{"Security":{"AllowedEnvVars":{}}}""")]), WorkerProjectionCodes.MalformedShape, "Security:AllowedEnvVars");
        AssertRefused(Run([Json("""{"Security":{"AllowedEnvVars":""}}""")]), WorkerProjectionCodes.MalformedShape, "Security:AllowedEnvVars");
    }

    [Fact]
    public void JsonWithUtf8ByteOrderMark_ReadsAsTheConfigurationReaderReadsIt()
    {
        byte[] document = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("""{"Engine":{"BatchSize":32},"Security":{"AllowedEnvVars":[]}}""")];
        using (var stream = new MemoryStream(document))
            Assert.Equal("32", new ConfigurationBuilder().AddJsonStream(stream).Build()["Engine:BatchSize"]);

        var projection = Run([WorkerConfigurationLayers.FromJson(Operator, document)]).GetProjectionOrThrow();
        Assert.Equal("32", projection.Settings["Engine:BatchSize"].Value);
        Assert.Equal(WorkerProjectedState.Empty, projection.Settings["Security:AllowedEnvVars"].State);
    }

    [Fact]
    public void JsonWithInvalidUtf8_IsNotConfiguration()
    {
        byte[] document = [.. Encoding.UTF8.GetBytes("""{"Lineage":{"Namespace":"a"""), 0xC3, 0x28, .. Encoding.UTF8.GetBytes("\"}}")];
        Assert.Throws<WorkerConfigurationSourceException>(() => WorkerConfigurationLayers.FromJson(Operator, document));
    }

    [Theory]
    [InlineData(Override, "Environment")]
    [InlineData(InstalledSecrets, "Environment")]
    [InlineData(Override, "synthetic-invalid")]
    public void UngrantedProviderSetting_InAnIneligibleSource_Refuses(WorkerSettingSources kind, string value) =>
        AssertRefused(Run([Layer(kind, (ProviderPath, value))]), WorkerProjectionCodes.IneligibleSource, ProviderPath);

    [Theory]
    [InlineData(ProviderPath, "synthetic-invalid")]
    [InlineData("Governance:Secrets:OsStoreRoot", "relative")]
    [InlineData("Governance:Secrets:ProtectionScope", "synthetic-invalid")]
    [InlineData("Governance:Secrets:EnvironmentPrefix", "not an identifier")]
    public void UngrantedProviderSetting_WithAnInvalidValue_Refuses(string path, string value) =>
        AssertRefused(Run([Layer(Operator, (path, value))]), WorkerProjectionCodes.MalformedValue, path);

    [Fact]
    public void UngrantedValidProviderSetting_IsWithheldNotRefused()
    {
        var projection = Run([Layer(Operator, (ProviderPath, "Environment"), ("Governance:Secrets:EnvironmentPrefix", "SYNTHETIC_"))])
            .GetProjectionOrThrow();
        Assert.Equal(WorkerProjectedState.Absent, projection.Settings[ProviderPath].State);
        Assert.Equal(WorkerProjectedState.Absent, projection.Settings["Governance:Secrets:EnvironmentPrefix"].State);
        Assert.Contains(projection.Diagnostics, d => d.Code == WorkerProjectionCodes.SecretProviderNotGranted);
    }

    [Fact]
    public void ExcludedServiceCredential_InAnyLayer_DoesNotRefuseWithOrWithoutAGrant()
    {
        var layers = AllKinds.Select(kind => Layer(kind,
            ("Governance:Secrets:VaultBearerToken", "synthetic-token"), ("Secrets:VaultBearerToken", "synthetic-token"))).ToArray();
        Assert.False(Run(layers).IsRefused);
        Assert.False(Run(layers, grant: new WorkerSecretProviderGrant("Environment")).IsRefused);
    }

    // ── CF-R7: index exhaustion and Unicode identity ────────────────────────────────────────────

    [Fact]
    public void DenyRestriction_AfterTheLastIndex_RefusesInsteadOfOverflowing()
    {
        const string path = "Security:AdditionalBlockedExtensions";
        AssertRefused(Run([Layer(Operator, (path + ":2147483647", ".csv"))], restrictions: Restrict(path, ".json")),
            WorkerProjectionCodes.ListIndexExhausted, path);

        // Nothing to append, or room for exactly one: the existing indices and sources are kept.
        var same = Run([Layer(Operator, (path + ":2147483647", ".csv"))], restrictions: Restrict(path, ".csv")).GetProjectionOrThrow();
        Assert.Equal(int.MaxValue, Assert.Single(same.Settings[path].Elements).Index);
        var last = Run([Layer(Operator, (path + ":2147483646", ".csv"))], restrictions: Restrict(path, ".json")).GetProjectionOrThrow();
        Assert.Equal([(2147483646, "Operator"), (int.MaxValue, WorkerProjectionSources.Assignment)],
            last.Settings[path].Elements.Select(element => (element.Index, element.Source)).ToArray());
        Assert.All(last.Settings[path].Elements, element => Assert.InRange(element.Index, 0, int.MaxValue));
    }

    [Fact]
    public void AllowRestriction_AfterTheLastIndex_RefusesInsteadOfOverflowing()
    {
        const string path = "Security:AllowedHosts";
        AssertRefused(Run([Layer(Operator, (path + ":2147483647", "*.example.invalid"))], restrictions: Restrict(path, "a.example.invalid")),
            WorkerProjectionCodes.ListIndexExhausted, path);
    }

    [Fact]
    public void IllFormedUtf16_IsNeverAdmittedAndCannotShareADigest()
    {
        const string path = "Lineage:Namespace";
        var replacement = Run([Layer(Operator, (path, "synthetic\uFFFD"))]).GetProjectionOrThrow();
        Assert.Equal("synthetic\uFFFD", replacement.Settings[path].Value);

        var lone = Run([Layer(Operator, (path, "synthetic" + (char)0xD800))]);
        if (!lone.IsRefused)
        {
            Assert.Equal(WorkerProjectedState.Absent, lone.Projection!.Settings[path].State);
            Assert.NotEqual(replacement.Digest, lone.Projection.Digest);
        }

        // A security list element, a restriction value and a parent value refuse.
        AssertRefused(Run([Layer(Operator, ("Security:AllowedEnvVars:0", "A" + (char)0xDC00))]),
            WorkerProjectionCodes.MalformedValue, "Security:AllowedEnvVars");
        AssertRefused(Run([], restrictions: Restrict("Security:AdditionalBlockedPaths", "zone" + (char)0xD800)),
            WorkerProjectionCodes.RestrictionInvalid, "Security:AdditionalBlockedPaths");
        AssertRefused(WorkerConfigurationProjector.Project([], new WorkerAssignmentInput
        {
            Kind = WorkerAssignmentKind.TenantJob,
            ParentValues = new Dictionary<string, string?> { [Flag] = "true", ["Session:Root"] = AppContext.BaseDirectory + (char)0xD800 },
        }), WorkerProjectionCodes.MalformedValue, "Session:Root");
    }

    [Fact]
    public void WellFormedUnicode_IsAdmittedAndDistinct()
    {
        const string path = "Lineage:Namespace";
        var pair = Run([Layer(Operator, (path, "synthetic\U0001F600"))]).GetProjectionOrThrow();
        var replacement = Run([Layer(Operator, (path, "synthetic\uFFFD"))]).GetProjectionOrThrow();
        Assert.Equal("synthetic\U0001F600", WorkerContractConfiguration.Build(pair)[path]);
        Assert.NotEqual(pair.Digest, replacement.Digest);
        Assert.True(WorkerConfigurationProjector.IsWellFormedUtf16("\U0001F600\uFFFD"));
        Assert.False(WorkerConfigurationProjector.IsWellFormedUtf16("\uDE00\uD83D"));
        Assert.False(WorkerConfigurationProjector.IsWellFormedUtf16("\uD83D"));
    }

    [Fact]
    public void TuningListElement_WithIllFormedUtf16_RefusesBeforeEncoding()
    {
        // Tuning list elements are not value-checked during merge; the final text check still applies.
        var catalog = new Dictionary<string, WorkerSettingContract>(StringComparer.OrdinalIgnoreCase)
        {
            ["Test:Names"] = new()
            {
                Path = "Test:Names",
                Shape = WorkerSettingShape.List,
                ValueType = WorkerValueType.Text,
                Consumer = "test",
                Sources = WorkerSettingSources.Tuning,
            },
        };
        var assignment = new WorkerAssignmentInput { Kind = WorkerAssignmentKind.HostJob, ParentValues = new Dictionary<string, string?>() };
        var result = WorkerConfigurationProjector.Project([Layer(Operator, ("Test:Names:0", "a" + (char)0xD800))], assignment, catalog);
        AssertRefused(result, WorkerProjectionCodes.MalformedValue, "Test:Names");
        Assert.False(WorkerConfigurationProjector.Project([Layer(Operator, ("Test:Names:0", "a\uFFFD"))], assignment, catalog).IsRefused);
    }

    // ── CF-R8: provider-specific metadata ───────────────────────────────────────────────────────

    [Fact]
    public void Grant_WithoutADescriptor_DeliversNoProviderFields()
    {
        var projection = Run([Layer(Operator, ("Governance:Secrets:OsStoreRoot", AppContext.BaseDirectory),
                ("Governance:Secrets:EnvironmentPrefix", "SYNTHETIC_"), ("Governance:Secrets:ServiceIdentity", "synthetic"))],
            grant: new WorkerSecretProviderGrant("Environment")).GetProjectionOrThrow();
        var root = WorkerContractConfiguration.Build(projection);
        Assert.Null(root["Governance:Secrets:OsStoreRoot"]);
        Assert.Null(root["Governance:Secrets:EnvironmentPrefix"]);
        Assert.Null(root["Governance:Secrets:ServiceIdentity"]);
        Assert.Contains(projection.Diagnostics, d => d.Code == WorkerProjectionCodes.SecretProviderFieldWithheld
            && d.Path == "Governance:Secrets:OsStoreRoot");
    }

    [Theory]
    [InlineData("Environment", "Governance:Secrets:EnvironmentPrefix", "SYNTHETIC_")]
    [InlineData("OsSecretStore", "Governance:Secrets:OsStoreRoot", null)]
    public void Grant_DeliversOnlyTheEffectiveProvidersFields(string provider, string ownField, string? ownValue)
    {
        ownValue ??= AppContext.BaseDirectory;
        var projection = Run([Layer(Operator, (ProviderPath, provider),
                ("Governance:Secrets:EnvironmentPrefix", "SYNTHETIC_"),
                ("Governance:Secrets:OsStoreRoot", AppContext.BaseDirectory),
                ("Governance:Secrets:ProtectionScope", "CurrentUser"),
                ("Governance:Secrets:ServiceIdentity", "synthetic"))],
            grant: new WorkerSecretProviderGrant(provider)).GetProjectionOrThrow();
        var root = WorkerContractConfiguration.Build(projection);
        Assert.Equal(provider, root[ProviderPath]);
        Assert.Equal(ownValue, root[ownField]);
        foreach (var entry in WorkerSettingCatalog.Entries.Values.Where(entry => entry.SecretProvider is not null))
        {
            var delivered = root[entry.Path] is not null;
            Assert.Equal(string.Equals(entry.SecretProvider, provider, StringComparison.OrdinalIgnoreCase), delivered);
        }
    }

    [Fact]
    public void ProviderFieldOwnership_CoversEveryGrantedField()
    {
        foreach (var entry in WorkerSettingCatalog.Entries.Values.Where(entry => entry.RequiresSecretProviderGrant))
        {
            if (entry.Path == ProviderPath) Assert.Null(entry.SecretProvider);
            else Assert.Contains(entry.SecretProvider!, WorkerSettingCatalog.WorkerSecretProviders);
        }
        Assert.All(WorkerSettingCatalog.Entries.Values.Where(entry => entry.SecretProvider is not null),
            entry => Assert.True(entry.RequiresSecretProviderGrant, entry.Path));
    }

    [Theory]
    [InlineData("OsSecretStore", "Environment", WorkerProjectionCodes.SecretProviderGrantMismatch)]
    [InlineData("Environment", "OsSecretStore", WorkerProjectionCodes.SecretProviderGrantMismatch)]
    [InlineData("HttpsVault", "HttpsVault", WorkerProjectionCodes.SecretProviderUnsupported)]
    public void MismatchedOrUnsupportedGrant_Refuses(string grant, string descriptor, string code) =>
        AssertRefused(Run([Layer(Operator, (ProviderPath, descriptor))], grant: new WorkerSecretProviderGrant(grant)), code, ProviderPath);

    // ── CF-R2 (final): raw CPU text on the live path, and Docker's nano-CPU range ───────────────

    private static string? EmitLive(string? ceiling, string? request, string? defaultCpus = null)
    {
        var values = new Dictionary<string, string?>();
        if (ceiling is not null) values["Tools:Limits:MaxContainerCpus"] = ceiling;
        if (defaultCpus is not null) values["Tools:Limits:DefaultContainerCpus"] = defaultCpus;
        var handler = new ExecuteToolStatementHandler(NullLogger.Instance,
            config: new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        var options = new Dictionary<string, string>();
        if (request is not null) options["CPUS"] = request;
        try
        {
            return ResolveLimits(handler, new ToolDefinition("synthetic", "CONTAINER", options, false)).Cpus;
        }
        catch (ExecutionException)
        {
            return null;
        }
    }

    /// <summary>
    /// Today's configuration and tool options, not the projector: text that decimal parsing would
    /// round (upward here) is refused, and the argument never exceeds the written ceiling or request.
    /// </summary>
    [Theory]
    [InlineData("0.999999999999999999999999999999", "1", null)]           // ceiling would round up to 1
    [InlineData("4", "0.009999999999999999999999999999999", null)]        // request would round up to 0.01
    [InlineData("4", "0.0099999999", null)]                               // 10 fractional digits
    [InlineData("4", "0.009999999", null)]                                // exact, below the minimum
    [InlineData("0.999999999", "1", null)]                                // request above an exact ceiling
    [InlineData("0.999999999", "0.999999999", "0.999")]
    [InlineData("4", "0.010000000000", "0.01")]                           // trailing zeros are exact
    [InlineData("4", "0.01", "0.01")]
    [InlineData("4", "1.2346", "1.234")]
    [InlineData("4", " 2 ", "2")]
    [InlineData("4", "1e0", null)]
    [InlineData("4", "+1", null)]
    [InlineData("4", "-1", null)]
    [InlineData("4", "1,5", null)]
    [InlineData("4", "1.", null)]
    [InlineData("1e1", "2", null)]
    public void LiveCpuText_IsNeverRoundedUp(string ceiling, string request, string? expected)
    {
        var emitted = EmitLive(ceiling, request);
        Assert.Equal(expected, emitted);
        if (emitted is null) return;
        var value = decimal.Parse(emitted, CultureInfo.InvariantCulture);
        Assert.True(value >= ExecuteToolStatementHandler.MinimumContainerCpus);
        Assert.True(value <= decimal.Parse(request.Trim(), CultureInfo.InvariantCulture));
        Assert.True(value <= decimal.Parse(ceiling, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("0.999999999999999999999999999999", "4", null)]   // default would round up
    [InlineData("8", "4", null)]                                   // default above the ceiling
    [InlineData("0.5", "4", "0.5")]
    [InlineData("0.0004", "4", null)]                              // default below the minimum
    public void LiveCpuDefault_FollowsTheSameBounds(string defaultCpus, string ceiling, string? expected) =>
        Assert.Equal(expected, EmitLive(ceiling, request: null, defaultCpus: defaultCpus));

    [Fact]
    public void LiveCpu_StaysWithinDockersSignedNanoCpuRange()
    {
        const string maximum = "9223372036.854775807";
        var emitted = EmitLive(maximum, maximum);
        Assert.Equal("9223372036.854", emitted);
        Assert.True(decimal.Parse(emitted!, CultureInfo.InvariantCulture) * 1_000_000_000m <= long.MaxValue);

        Assert.Null(EmitLive("9223372036.854775808", "1"));   // ceiling just over the maximum
        Assert.Null(EmitLive(maximum, "9223372036.854775808")); // request just over the maximum
        Assert.Null(EmitLive("10000000000", "10000000000"));    // the reviewed ten-billion-core case
        Assert.Null(EmitLive("4", "10000000000"));
    }

    [Fact]
    public void ProjectedCpuValues_StayWithinDockersSignedNanoCpuRange()
    {
        foreach (var path in new[] { "Tools:Limits:MaxContainerCpus", "Tools:Limits:DefaultContainerCpus" })
        {
            var root = WorkerContractConfiguration.Build(Run([Layer(Operator, (path, "9223372036.854775807"))]).GetProjectionOrThrow());
            Assert.Equal("9223372036.854775807", root[path]);
        }
        AssertRefused(Run([Layer(Operator, ("Tools:Limits:MaxContainerCpus", "9223372036.854775808"))]),
            WorkerProjectionCodes.MalformedValue, "Tools:Limits:MaxContainerCpus");
        AssertRefused(Run([Layer(Operator, ("Tools:Limits:MaxContainerCpus", "10000000000"))]),
            WorkerProjectionCodes.MalformedValue, "Tools:Limits:MaxContainerCpus");
        AssertRefused(Run([], restrictions: RestrictScalar("Tools:Limits:MaxContainerCpus", "10000000000")),
            WorkerProjectionCodes.RestrictionInvalid, "Tools:Limits:MaxContainerCpus");
        Assert.Equal(WorkerProjectedState.Absent,
            Run([Layer(Operator, ("Tools:Limits:DefaultContainerCpus", "10000000000"))]).GetProjectionOrThrow()
                .Settings["Tools:Limits:DefaultContainerCpus"].State);
    }

    [Theory]
    [InlineData("0", true, "0")]
    [InlineData("007.50", true, "7.5")]
    [InlineData("1.000000000000000", true, "1")]
    [InlineData("0.000000001", true, "0.000000001")]
    [InlineData("0.0000000001", false, null)]
    [InlineData("9223372036.854775807", true, "9223372036.854775807")]
    [InlineData("9223372036.854775808", false, null)]
    [InlineData("99999999999", false, null)]
    [InlineData("", false, null)]
    [InlineData(".5", false, null)]
    [InlineData("1.2.3", false, null)]
    [InlineData("١", false, null)]
    public void CpuText_ParsesExactlyOrNotAtAll(string text, bool parses, string? exact)
    {
        Assert.Equal(parses, ExecuteToolStatementHandler.TryParseContainerCpus(text, out var value));
        if (parses) Assert.Equal(decimal.Parse(exact!, CultureInfo.InvariantCulture), value);
    }

    // ── CF-R6 (final): one flat layer, one list ─────────────────────────────────────────────────

    private static bool EnvVarAllowed(IReadOnlyList<WorkerConfigurationLayer> layers, string name)
    {
        var security = new SecurityService(NullLogger.Instance) { IsTestMode = false };
        security.UpdateFromConfiguration(WorkerContractConfiguration.Build(Run(layers).GetProjectionOrThrow()));
        try { security.ValidateEnvVar(name); return true; }
        catch (SecurityException) { return false; }
    }

    [Fact]
    public void FlatEnvironmentList_EmptyIndexedAndBoth_ThroughTheRealConsumer()
    {
        const string name = "CF_SYNTHETIC_REVIEW";
        IReadOnlyList<WorkerConfigurationLayer> Install(params (string Key, string? Value)[] environment) =>
            WorkerConfigurationLayers.ForInstallation(AppContext.BaseDirectory,
                environment.ToDictionary(pair => pair.Key, pair => pair.Value));

        Assert.False(EnvVarAllowed(Install(("Security__AllowedEnvVars", "")), name));

        var indexed = Install(("Security__AllowedEnvVars__4", name));
        Assert.True(EnvVarAllowed(indexed, name));
        // The sparse index and its source survive (the installation file's own entries merge by index).
        Assert.Contains(Run(indexed).GetProjectionOrThrow().Settings["Security:AllowedEnvVars"].Elements,
            element => element.Index == 4 && element.Value == name && element.Source == nameof(WorkerSettingSources.Environment));

        var both = Run(Install(("Security__AllowedEnvVars", ""), ("Security__AllowedEnvVars__4", name)));
        AssertRefused(both, WorkerProjectionCodes.MalformedShape, "Security:AllowedEnvVars");
        Assert.DoesNotContain(both.Refusals, refusal => refusal.ToString().Contains(name, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Operator, "")]
    [InlineData(Policy, "")]
    [InlineData(Override, null)]
    [InlineData(Registry, null)]
    public void FlatLayer_EmptyAndIndexedSecurityList_Refuses(WorkerSettingSources kind, string? empty)
    {
        foreach (var path in new[] { "Security:AllowedEnvVars", "Security:AllowedHosts", "Security:AdditionalBlockedExtensions" })
        {
            var value = path == "Security:AdditionalBlockedExtensions" ? ".csv" : "example.invalid";
            var result = Run([Layer(kind, (path, empty), (path + ":0", value))]);
            Assert.True(result.IsRefused, $"{kind} {path}");
            Assert.Contains(result.Refusals, refusal => refusal.Path.StartsWith(path, StringComparison.Ordinal)
                && refusal.Code is WorkerProjectionCodes.MalformedShape or WorkerProjectionCodes.IneligibleSource);
        }
    }

    [Fact]
    public void SeparateLayers_KeepAdministrativeReplacementAndPrecedence()
    {
        const string name = "CF_SYNTHETIC_REVIEW";
        // A higher explicit empty replaces a lower populated list (owner's administrative replacement).
        Assert.False(EnvVarAllowed([Layer(Operator, ("Security:AllowedEnvVars:4", name)),
            Layer(WorkerSettingSources.Environment, ("Security:AllowedEnvVars", ""))], name));
        // A higher populated list over a lower explicit empty is the higher list.
        Assert.True(EnvVarAllowed([Layer(Operator, ("Security:AllowedEnvVars", "")),
            Layer(WorkerSettingSources.Environment, ("Security:AllowedEnvVars:4", name))], name));
    }

    // ── Independent sweeps (reviewer's harness, ported) ─────────────────────────────────────────

    [Fact]
    public void EveryField_FromEverySource_FollowsItsScopeAndEligibility()
    {
        var checks = 0;
        foreach (var entry in WorkerSettingCatalog.Entries.Values)
        {
            foreach (var kind in AllKinds)
            {
                var key = entry.Path + (entry.Shape == WorkerSettingShape.List ? ":65535" : "");
                var value = ValidValue(entry);
                var layers = new List<WorkerConfigurationLayer>();
                var grantName = entry.SecretProvider ?? "Environment";
                if (entry.SecretProvider is not null) layers.Add(Layer(Operator, (ProviderPath, entry.SecretProvider)));
                layers.Add(Layer(kind, (key, value)));
                var result = Run(layers, grant: new WorkerSecretProviderGrant(grantName));

                if (entry.Scope != WorkerSettingScope.Host)
                {
                    var projection = result.GetProjectionOrThrow();
                    Assert.Equal(entry.Path == Flag ? WorkerProjectedState.Values : WorkerProjectedState.Absent, projection.Settings[entry.Path].State);
                    Assert.Contains(projection.Diagnostics, d => d.Code == WorkerProjectionCodes.ParentOwned && d.Path == entry.Path);
                }
                else if (entry.Sources.HasFlag(kind))
                {
                    Assert.Equal(value, WorkerContractConfiguration.Build(result.GetProjectionOrThrow())[key]);
                }
                else if (entry.IsSecurity)
                {
                    Assert.Contains(result.Refusals, r => r.Code == WorkerProjectionCodes.IneligibleSource && r.Path == entry.Path);
                }
                else
                {
                    Assert.Equal(WorkerProjectedState.Absent, result.GetProjectionOrThrow().Settings[entry.Path].State);
                }
                checks++;
            }
        }
        Assert.Equal(WorkerSettingCatalog.Entries.Count * AllKinds.Length, checks);
    }

    [Fact]
    public void EveryExcludedRootAndChild_IsAbsentFromEverySource()
    {
        foreach (var excluded in WorkerSettingCatalog.Excluded)
        {
            var layers = AllKinds.SelectMany(kind => new[]
            {
                Layer(kind, (excluded.Path, "SYNTHETIC")),
                Layer(kind, (excluded.Path + ":SyntheticField", "SYNTHETIC")),
            }).ToArray();
            var root = WorkerContractConfiguration.Build(Run(layers, grant: new WorkerSecretProviderGrant("Environment")).GetProjectionOrThrow());
            Assert.Null(root[excluded.Path]);
            Assert.Null(root[excluded.Path + ":SyntheticField"]);
        }
    }

    [Fact]
    public void EveryField_WhenOmitted_IsAbsent() =>
        Assert.All(Run([], grant: new WorkerSecretProviderGrant("Environment")).GetProjectionOrThrow().Settings.Values,
            setting => Assert.Equal(setting.Path == Flag ? WorkerProjectedState.Values : WorkerProjectedState.Absent, setting.State));

    [Fact]
    public void EveryHostSecurityField_WithAnObjectShape_Refuses()
    {
        foreach (var entry in WorkerSettingCatalog.Entries.Values.Where(entry => entry.IsSecurity && entry.Scope == WorkerSettingScope.Host))
        {
            var result = Run([Layer(Operator, (entry.Path + ":SyntheticObject", "SYNTHETIC"))], grant: new WorkerSecretProviderGrant("Environment"));
            Assert.Contains(result.Refusals, r => r.Code == WorkerProjectionCodes.MalformedShape && r.Path == entry.Path);
        }
    }

    [Fact]
    public void EveryField_AcceptsARestrictionOnlyInItsRole()
    {
        foreach (var entry in WorkerSettingCatalog.Entries.Values)
        {
            var value = ValidValue(entry);
            var isList = entry.Shape == WorkerSettingShape.List;
            var result = Run([Layer(Operator, (entry.Path + (isList ? ":3" : ""), value))],
                grant: new WorkerSecretProviderGrant("Environment"),
                restrictions: new Dictionary<string, WorkerSettingRestriction> { [entry.Path] = isList ? new(Values: [value]) : new(Scalar: value) });
            var allowed = entry.UnionGroup is null && entry.Scope == WorkerSettingScope.Host
                && entry.Role is not (WorkerSecurityRole.Fixed or WorkerSecurityRole.None);
            Assert.True(result.IsRefused != allowed, entry.Path);
        }
    }

    [Fact]
    public void Contract_HasTheReviewedEntryAndExclusionCounts()
    {
        Assert.Equal(148, WorkerSettingCatalog.Entries.Count);
        Assert.Equal(45, WorkerSettingCatalog.Excluded.Count);
        Assert.Equal(5, WorkerSettingCatalog.ContractVersion);
    }

    [Fact]
    public void TenantParent_NeedsAnAbsoluteRootAndAValidFlag()
    {
        WorkerProjectionResult Tenant(string flag, string? root) => WorkerConfigurationProjector.Project(
            [Layer(Policy, (Flag, "true"))],
            new WorkerAssignmentInput
            {
                Kind = WorkerAssignmentKind.TenantJob,
                ParentValues = root is null
                    ? new Dictionary<string, string?> { [Flag] = flag }
                    : new Dictionary<string, string?> { [Flag] = flag, ["Session:Root"] = root },
            });

        AssertRefused(Tenant("true", null), WorkerProjectionCodes.ParentValueRequired, "Session:Root");
        AssertRefused(Tenant("true", "relative"), WorkerProjectionCodes.MalformedValue, "Session:Root");
        AssertRefused(Tenant("synthetic-invalid", AppContext.BaseDirectory), WorkerProjectionCodes.MalformedValue, Flag);
        // The parent's value is authoritative over every layer, so dispatch must derive it from the
        // validated route and policy: its presence alone does not show that false is authorized.
        Assert.Equal("false", Tenant("false", AppContext.BaseDirectory).GetProjectionOrThrow().Settings[Flag].Value);
    }

    [Fact]
    public void RelativeBlockedSegment_IsEnforcedByTheRealConsumer()
    {
        var security = new SecurityService(NullLogger.Instance) { IsTestMode = false };
        security.UpdateFromConfiguration(WorkerContractConfiguration.Build(
            Run([Layer(Operator, ("Security:AdditionalBlockedPaths:0", "synthetic-blocked-zone"))]).GetProjectionOrThrow()));
        // A neutral location outside the built-in restricted directories (AppData, Program Files, ...).
        var basePath = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "synthetic-cf-probe");
        security.ValidatePath(Path.Combine(basePath, "ordinary", "file.csv"));
        Assert.Throws<SecurityException>(() => security.ValidatePath(Path.Combine(basePath, "synthetic-blocked-zone", "file.csv")));
    }

    [Fact]
    public void NestedPathRestriction_IntersectsConservatively()
    {
        const string path = "Security:ApprovedSafeZones";
        var projection = Run([Layer(Operator, (path + ":0", AppContext.BaseDirectory))],
            restrictions: Restrict(path, Path.Combine(AppContext.BaseDirectory, "child"))).GetProjectionOrThrow();
        Assert.Equal(WorkerProjectedState.Empty, projection.Settings[path].State);
    }

    [Fact]
    public void OverlappingDeniedRanges_BothSurviveTheUnion()
    {
        const string path = "Security:DeniedEgressRanges";
        var projection = Run([Layer(Operator, (path + ":3", "192.0.2.0/24"))], restrictions: Restrict(path, "192.0.2.0/25"))
            .GetProjectionOrThrow();
        Assert.Equal(["192.0.2.0/24", "192.0.2.0/25"], projection.Settings[path].Elements.Select(element => element.Value).ToArray());
    }

    private sealed class RecordingProcessFactory : IToolProcessFactory
    {
        public List<ProcessStartInfo> Started { get; } = [];

        public IToolProcess Create(ProcessStartInfo start)
        {
            if (start.ArgumentList.Count == 0 || start.ArgumentList[0] == "run")
                Started.Add(start);
            return new StubToolProcess();
        }
    }

    private sealed class StubToolProcess : IToolProcess
    {
        public int ExitCode => 0;
        public bool HasExited => true;
        public StreamWriter StandardInput { get; } = new(new MemoryStream(), Encoding.UTF8);
        public StreamReader StandardOutput { get; } = new(new MemoryStream());
        public StreamReader StandardError { get; } = new(new MemoryStream());
        public void Start() { }
        public void Kill() { }
        public Task WaitForExitAsync(CancellationToken token) => Task.CompletedTask;
        public void Dispose() { StandardInput.Dispose(); StandardOutput.Dispose(); StandardError.Dispose(); }
    }
}
