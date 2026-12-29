using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine;
using ETL_SQL.Services;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static ETL_SQL.Common.WorkerConfiguration.WorkerSettingSources;
using Env = ETL_SQL.Common.WorkerConfiguration.WorkerSettingSources;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// this subsystem and its correction CF-R1..R8: the worker configuration contract and projector
/// (records 09 §4, 10, 12 §1, correction authorization). Authorization cases are checked through
/// the real consumers (SecurityService, ProcessPolicyRules, the evaluator), not only the bound
/// value. Synthetic values only.
/// </summary>
public sealed class WorkerConfigurationProjectorTests : IDisposable
{
    private const string Marker = "synthetic-marker-7f3a";

    public void Dispose()
    {
        // SecurityService.UpdateFromConfiguration writes the process-wide egress fence lists.
        InfrastructureEgressFence.SetLocalExemptions(null);
        InfrastructureEgressFence.SetLocalDeniedRanges(null);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────

    private static readonly WorkerAssignmentInput HostJob = Assignment();
    private static readonly WorkerAssignmentInput NoParent = Assignment(parent: new Dictionary<string, string?>());

    private static WorkerAssignmentInput Assignment(
        WorkerAssignmentKind kind = WorkerAssignmentKind.HostJob,
        IReadOnlyDictionary<string, WorkerSettingRestriction>? restrictions = null,
        IReadOnlyDictionary<string, string?>? parent = null,
        WorkerSecretProviderGrant? grant = null) => new()
        {
            Kind = kind,
            Restrictions = restrictions ?? new Dictionary<string, WorkerSettingRestriction>(),
            ParentValues = parent ?? new Dictionary<string, string?> { ["Governance:Tools:RequireUseGrants"] = "true" },
            SecretProviderGrant = grant,
        };

    private static WorkerConfigurationLayer Layer(WorkerSettingSources kind, params (string Key, string? Value)[] values) =>
        WorkerConfigurationLayers.FromValues(kind, values.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)));

    private static WorkerConfigurationLayer Json(WorkerSettingSources kind, string json) =>
        WorkerConfigurationLayers.FromJson(kind, Encoding.UTF8.GetBytes(json));

    private static WorkerConfigurationProjection Project(params WorkerConfigurationLayer[] layers) =>
        WorkerConfigurationProjector.Project(layers, HostJob).GetProjectionOrThrow();

    private static WorkerProjectionResult Try(params WorkerConfigurationLayer[] layers) =>
        WorkerConfigurationProjector.Project(layers, HostJob);

    private static WorkerProjectionResult TryWith(WorkerAssignmentInput assignment, params WorkerConfigurationLayer[] layers) =>
        WorkerConfigurationProjector.Project(layers, assignment);

    private static WorkerAssignmentInput Restrict(string path, params string[] values) =>
        Assignment(restrictions: new Dictionary<string, WorkerSettingRestriction> { [path] = new(Values: values) });

    private static WorkerAssignmentInput RestrictScalar(string path, string value) =>
        Assignment(restrictions: new Dictionary<string, WorkerSettingRestriction> { [path] = new(Scalar: value) });

    private static IConfigurationRoot Root(WorkerConfigurationProjection projection) => WorkerContractConfiguration.Build(projection);

    private static SecurityService Consumer(WorkerConfigurationProjection projection)
    {
        var security = new SecurityService(NullLogger.Instance) { IsTestMode = false };
        security.UpdateFromConfiguration(Root(projection));
        return security;
    }

    private static bool Allowed(Action action)
    {
        try { action(); return true; }
        catch (SecurityException) { return false; }
    }

    private static bool HostAllowed(SecurityService security, string host) => Allowed(() => security.ValidateHost(host));
    private static bool EnvAllowed(SecurityService security, string name) => Allowed(() => security.ValidateEnvVar(name));
    private static bool FileTypeAllowed(SecurityService security, string file) => Allowed(() => security.ValidateFileType(file));

    private static void AssertRefused(WorkerProjectionResult result, string code, string path)
    {
        Assert.True(result.IsRefused, "Expected the assignment to be refused.");
        Assert.Contains(result.Refusals, refusal => refusal.Code == code
            && refusal.Path.StartsWith(path, StringComparison.OrdinalIgnoreCase));
        var text = string.Join("|", result.Refusals);
        Assert.DoesNotContain(Marker, text, StringComparison.Ordinal);
        var ex = Assert.Throws<WorkerProjectionRefusedException>(() => result.GetProjectionOrThrow());
        Assert.DoesNotContain(Marker, ex.Message, StringComparison.Ordinal);
    }

    private static ServiceProvider BuildEngine(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddSingleton<ETL_SQL.Common.ILogger>(NullLogger.Instance);
        services.AddLogging();
        ETL_SQL.Orchestrator.DependencyInjectionExtensions.AddEtlSqlEngine(services, configuration);
        return services.BuildServiceProvider();
    }

    // ── Q-CF1 / Q-CF2: source eligibility before precedence ─────────────────────────────────────

    [Theory]
    [InlineData(InstalledSecrets)]
    [InlineData(Override)]
    public void SecurityValueInIneligibleSource_RefusesAndNamesPathAndSource(WorkerSettingSources ineligible)
    {
        var result = Try(
            Layer(Operator, ("Security:AllowedHosts:0", "example.com")),
            Layer(ineligible, ("Security:AllowedHosts:0", Marker + ".example.com")));

        AssertRefused(result, WorkerProjectionCodes.IneligibleSource, "Security:AllowedHosts");
        Assert.Contains(result.Refusals, refusal => refusal.Source == ineligible.ToString());
    }

    [Fact]
    public void NonSecurityValueInIneligibleSource_IsIgnoredAndLowerEligibleValueWins()
    {
        var projection = Project(
            Layer(Operator, ("Engine:BatchSize", "500")),
            Layer(InstalledSecrets, ("Engine:BatchSize", "900")));

        Assert.Equal("500", projection.Settings["Engine:BatchSize"].Value);
        Assert.Contains(projection.Diagnostics, d => d.Code == WorkerProjectionCodes.IneligibleSource
            && d.Path == "Engine:BatchSize" && d.Source == nameof(InstalledSecrets));
    }

    [Fact]
    public void ExcludedServiceCredentialsInInstalledSecrets_DoNotRefuse()
    {
        var projection = Project(Layer(InstalledSecrets,
            ("Orchestrator:Database:Password", Marker), ("Portal:Jwt:Secret", Marker), ("Smtp:Password", Marker)));
        Assert.DoesNotContain(Root(projection).AsEnumerable(), pair => pair.Value == Marker);
    }

    [Fact]
    public void Precedence_MatchesTodaysLayerOrder()
    {
        var layers = new[]
        {
            Layer(Defaults, ("Engine:BatchSize", "1")),
            Layer(Registry, ("Engine:BatchSize", "2")),
            Layer(Operator, ("Engine:BatchSize", "3")),
            Layer(Env.Environment, ("Engine:BatchSize", "5")),
            Layer(Override, ("Engine:BatchSize", "6")),
            Layer(Policy, ("Engine:BatchSize", "7")),
        };
        var expected = new[] { "1", "2", "3", "5", "6", "7" };
        for (var top = layers.Length; top > 0; top--)
            Assert.Equal(expected[top - 1], Project(layers.Take(top).ToArray()).Settings["Engine:BatchSize"].Value);
    }

    // ── Q-CF3: sparse and absent lists ──────────────────────────────────────────────────────────

    [Fact]
    public void SparseAndGappedLists_KeepIndicesAndBindExactlyAsToday()
    {
        var install = OperatingSystem.IsWindows() ? @"C:\Install" : "/opt/install";
        var data = OperatingSystem.IsWindows() ? @"C:\Data" : "/data";
        var gap = OperatingSystem.IsWindows() ? @"C:\Gap" : "/gap";
        var worker = Root(Project(
            Layer(Registry, ("Security:ApprovedSafeZones:65535", install)),
            Layer(Operator, ("Security:ApprovedSafeZones:0", data), ("Security:ApprovedSafeZones:7", gap))));

        Assert.Equal(["0", "65535", "7"], worker.GetSection("Security:ApprovedSafeZones").GetChildren().Select(c => c.Key).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal([data, gap, install], worker.GetSection("Security:ApprovedSafeZones").Get<string[]>()!);
    }

    [Fact]
    public void AbsentList_IsAbsentForTheConsumerAsToday()
    {
        var projection = Project(Layer(Operator, ("Engine:BatchSize", "10")));
        Assert.Equal(WorkerProjectedState.Absent, projection.Settings["Security:AllowedHosts"].State);
        Assert.False(Root(projection).GetSection("Security:AllowedHosts").Exists());
    }

    // ── Q-CF4 / CF-R5 / CF-R6: malformed security input ─────────────────────────────────────────

    [Theory]
    [InlineData("Security:AllowedHosts:0", "bad host!")]
    [InlineData("Security:AllowedHosts:0", "")]
    [InlineData("Security:EgressFenceExemptions:0", "*.internal")]
    [InlineData("Security:DeniedEgressRanges:0", "10.0.0.0/33")]
    [InlineData("Security:AllowedEnvVars:0", "BAD-NAME")]
    [InlineData("Security:PathProtectionMode", "0")]
    [InlineData("Security:PathProtectionMode", "Defind")]
    [InlineData("Security:MaxParallelDegree", "lots")]
    [InlineData("Security:MaxParallelDegree", "0")]
    [InlineData("Security:MaxInternalOperations", "0")]
    [InlineData("Security:RegexMatchTimeoutMs", "-1")]
    [InlineData("Security:RequireSpillEncryption", "yes")]
    [InlineData("Lineage:OpenLineageEndpoint", "https://user:pw@collector.example")]
    [InlineData("Engine:MemoryGovernorPolicy", "KeepGoing")]
    [InlineData("Engine:ScriptHashPolicy", "Blok")]
    [InlineData("Tools:Limits:MaxRows", "3000000000")]
    [InlineData("Tools:Limits:MaxContainerCpus", "-1")]
    [InlineData("Governance:ConnectionCatalog:ProtectionScope", "synthetic-invalid")]
    [InlineData("Governance:ConnectionCatalog:Provider", "Portal")]
    [InlineData("Governance:Tools:OwnershipMode", "Shared")]
    [InlineData("Tools:Limits:RequiredIsolationProfile", "Hardend")]
    public void MalformedSecurityValue_Refuses(string key, string value)
    {
        var parts = key.Split(':');
        AssertRefused(Try(Layer(Operator, (key, value))), WorkerProjectionCodes.MalformedValue, parts[0] + ":" + parts[1]);
    }

    [Fact]
    public void MalformedLowerPrioritySecurityValue_RefusesEvenWhenItWouldNotWin()
    {
        AssertRefused(Try(
                Layer(Defaults, ("Security:PathProtectionMode", "synthetic-invalid")),
                Layer(Operator, ("Security:PathProtectionMode", "Restricted"))),
            WorkerProjectionCodes.MalformedValue, "Security:PathProtectionMode");
        AssertRefused(Try(
                Layer(Defaults, ("Security:AllowedEnvVars:3", "BAD-NAME")),
                Layer(Operator, ("Security:AllowedEnvVars:3", "GOOD_NAME"))),
            WorkerProjectionCodes.MalformedValue, "Security:AllowedEnvVars");
    }

    [Theory]
    [InlineData("Unrestricted")]
    [InlineData("restricted")]
    [InlineData("DEFINED")]
    public void PathProtectionMode_AcceptsOnlyTheThreeNames(string mode) =>
        Assert.Equal(mode, Project(Layer(Operator, ("Security:PathProtectionMode", mode))).Settings["Security:PathProtectionMode"].Value);

    [Fact]
    public void ListWithScalarOrObjectShape_Refuses()
    {
        AssertRefused(Try(Layer(Operator, ("Security:AllowedHosts", "example.com"))), WorkerProjectionCodes.MalformedShape, "Security:AllowedHosts");
        AssertRefused(Try(Layer(Operator, ("Security:AllowedHosts:first", "example.com"))), WorkerProjectionCodes.MalformedShape, "Security:AllowedHosts");
        AssertRefused(Try(Layer(Operator, ("Security:AllowedHosts:0:Host", "example.com"))), WorkerProjectionCodes.MalformedShape, "Security:AllowedHosts");
    }

    [Theory]
    [InlineData("""{ "Security": { "AllowedEnvVars": {} } }""")]
    [InlineData("""{ "Security": { "AllowedEnvVars": null } }""")]
    [InlineData("""{ "Security": { "AllowedEnvVars": "" } }""")]
    [InlineData("""{ "Security": { "AllowedEnvVars": "SYNTHETIC_A" } }""")]
    [InlineData("""{ "Security": { "AllowedEnvVars": [ {} ] } }""")]
    [InlineData("""{ "Security": { "AllowedEnvVars": [ null ] } }""")]
    [InlineData("""{ "Security": { "AllowedEnvVars": { "0": "SYNTHETIC_A", "00": "SYNTHETIC_B" } } }""")]
    [InlineData("""{ "Security": { "AllowedEnvVars": { "007": "SYNTHETIC_A" } } }""")]
    [InlineData("""{ "Security": { "PathProtectionMode": {} } }""")]
    [InlineData("""{ "Security": { "PathProtectionMode": [] } }""")]
    public void JsonShapesThatAreNotTheDeclaredShape_Refuse(string json) =>
        AssertRefused(Try(Json(Operator, json)), WorkerProjectionCodes.MalformedShape, "Security:");

    [Fact]
    public void JsonShapes_EmptyArrayIsEmptyAndNullScalarIsAbsent()
    {
        var projection = Project(Json(Operator, """{ "Security": { "AllowedEnvVars": [], "PathProtectionMode": null }, "Engine": { "BatchSize": 5 } }"""));
        Assert.Equal(WorkerProjectedState.Empty, projection.Settings["Security:AllowedEnvVars"].State);
        Assert.Equal(WorkerProjectedState.Absent, projection.Settings["Security:PathProtectionMode"].State);
        Assert.Equal("5", projection.Settings["Engine:BatchSize"].Value);
    }

    [Fact]
    public void AlternateSeparatorSpelling_OfASecuritySetting_Refuses() =>
        AssertRefused(Try(Layer(Operator, ("Security:AllowedHosts:0", "example.com"), ("Security__AllowedHosts:0", Marker + ".example.com"))),
            WorkerProjectionCodes.AlternateSeparator, "Security:AllowedHosts");

    [Fact]
    public void MalformedNonSecurityValue_FallsBackToTheConsumerDefault()
    {
        var projection = Project(Layer(Defaults, ("Engine:BatchSize", "100")), Layer(Operator, ("Engine:BatchSize", "many")));
        Assert.Equal(WorkerProjectedState.Absent, projection.Settings["Engine:BatchSize"].State);
        Assert.Contains(projection.Diagnostics, d => d.Code == WorkerProjectionCodes.MalformedValue && d.Path == "Engine:BatchSize");
    }

    // ── Q-CF6: unclassified fields never reach the worker ───────────────────────────────────────

    [Fact]
    public void UnclassifiedFields_InEveryLayer_AreAbsentFromTheWorker()
    {
        var unclassified = new[]
        {
            "Engine:NewFeature:ApiKey", "Logging:Sinks:Remote:Password", "Portal:Jwt:Secret",
            "Orchestrator:Database:ConnectionString", "Secrets:Provider", "Governance:Secrets:VaultBearerToken",
            "Connectors:Ftp:Password", "Security:UnreviewedList:0", "Security:RequireTransactionForMutations",
        };
        // The discovery scan is deliberately not consulted: the contract alone decides.
        var layers = new[] { Defaults, Registry, Operator, InstalledSecrets, Env.Environment, Override, Policy }
            .Select(kind => Layer(kind, unclassified.Select(key => (key, (string?)Marker)).ToArray()))
            .ToArray();

        var worker = Root(Project(layers));
        var everything = worker.AsEnumerable().ToArray();
        Assert.DoesNotContain(everything, pair => pair.Value == Marker);
        foreach (var key in unclassified) Assert.Null(worker[key]);
        Assert.All(everything.Where(pair => pair.Value is not null), pair => Assert.True(WorkerSettingCatalog.IsClassified(pair.Key), pair.Key));
    }

    // ── CF-E1..E4, Q-CF7, Q-CF8 and CF-R7: empty sets, replacement and restriction ──────────────

    [Fact]
    public void ExplicitEmptyAllowedHosts_OverLowerWildcard_Refuses() =>
        AssertRefused(Try(Layer(Defaults, ("Security:AllowedHosts:0", "*")), Layer(Operator, ("Security:AllowedHosts", null))),
            WorkerProjectionCodes.EmptyAuthorizationUnrepresentable, "Security:AllowedHosts");

    [Fact]
    public void ExplicitEmptyEnvironmentList_OverLowerWildcardAndPopulated_DeniesEverything()
    {
        var projection = Project(
            Layer(Defaults, ("Security:AllowedEnvVars:0", "*")),
            Layer(Registry, ("Security:AllowedEnvVars:1", "SYNTHETIC_ALLOWED")),
            Layer(Operator, ("Security:AllowedEnvVars", "")));

        Assert.Equal(WorkerProjectedState.Empty, projection.Settings["Security:AllowedEnvVars"].State);
        Assert.Empty(Root(projection).GetSection("Security:AllowedEnvVars").GetChildren());
        var security = Consumer(projection);
        Assert.False(EnvAllowed(security, "SYNTHETIC_ALLOWED"));
        Assert.False(EnvAllowed(security, "PATH"));
    }

    [Fact]
    public void HigherPopulatedOverExplicitEmpty_MergesOnlyAboveTheEmptyLayer()
    {
        var security = Consumer(Project(
            Layer(Defaults, ("Security:AllowedEnvVars:1", "LOWER_RESURRECTED")),
            Layer(Operator, ("Security:AllowedEnvVars", null)),
            Layer(Policy, ("Security:AllowedEnvVars:0", "POLICY_VALUE"))));
        Assert.True(EnvAllowed(security, "POLICY_VALUE"));
        Assert.False(EnvAllowed(security, "LOWER_RESURRECTED"));
    }

    [Fact]
    public void ExplicitEmptyDenyList_IsAnAuthorizedReplacementOfLowerEntries()
    {
        // CF-R7 / owner disposition 1: an administrative clear replaces lower deny entries.
        var projection = Project(
            Layer(Defaults, ("Security:AdditionalBlockedExtensions:0", ".csv")),
            Layer(Operator, ("Security:AdditionalBlockedExtensions", "")));
        Assert.Equal(WorkerProjectedState.Empty, projection.Settings["Security:AdditionalBlockedExtensions"].State);
        Assert.True(FileTypeAllowed(Consumer(projection), "sample.csv"));

        var unreplaced = Consumer(Project(Layer(Defaults, ("Security:AdditionalBlockedExtensions:0", ".csv"))));
        Assert.False(FileTypeAllowed(unreplaced, "sample.csv"));
    }

    [Fact]
    public void AssignmentDenyRestriction_UnionsWithTheEffectiveDenySet()
    {
        var projection = TryWith(Restrict("Security:AdditionalBlockedExtensions", ".json"),
            Layer(Operator, ("Security:AdditionalBlockedExtensions:7", ".csv"))).GetProjectionOrThrow();
        var security = Consumer(projection);
        Assert.True(FileTypeAllowed(security, "sample.txt"));
        Assert.False(FileTypeAllowed(security, "sample.csv"));
        Assert.False(FileTypeAllowed(security, "sample.json"));

        // An assignment deny is added after an administrative clear, never cleared by it.
        var cleared = TryWith(Restrict("Security:AdditionalBlockedExtensions", ".json"),
            Layer(Defaults, ("Security:AdditionalBlockedExtensions:0", ".csv")),
            Layer(Operator, ("Security:AdditionalBlockedExtensions", ""))).GetProjectionOrThrow();
        Assert.False(FileTypeAllowed(Consumer(cleared), "sample.json"));
        Assert.True(FileTypeAllowed(Consumer(cleared), "sample.csv"));
    }

    [Fact]
    public void DisjointHosts_RefuseInsteadOfWidening()
    {
        AssertRefused(TryWith(Restrict("Security:AllowedHosts", "b.example.com"), Layer(Operator, ("Security:AllowedHosts:0", "a.example.com"))),
            WorkerProjectionCodes.EmptyAuthorizationUnrepresentable, "Security:AllowedHosts");
        AssertRefused(TryWith(Restrict("Security:AllowedHosts", "b.example.com"),
                Layer(Operator, ("Security:AllowedHosts:0", "*")), Layer(Policy, ("Security:AllowedHosts:0", "a.example.com"))),
            WorkerProjectionCodes.EmptyAuthorizationUnrepresentable, "Security:AllowedHosts");
    }

    [Fact]
    public void DisjointEnvironmentIntersection_DeniesAll()
    {
        var projection = TryWith(Restrict("Security:AllowedEnvVars", "ASSIGNMENT_ONLY"),
            Layer(Operator, ("Security:AllowedEnvVars:0", "OPERATOR_ONLY"))).GetProjectionOrThrow();
        Assert.Equal(WorkerProjectedState.Empty, projection.Settings["Security:AllowedEnvVars"].State);
        var security = Consumer(projection);
        Assert.False(EnvAllowed(security, "OPERATOR_ONLY"));
        Assert.False(EnvAllowed(security, "ASSIGNMENT_ONLY"));
    }

    [Fact]
    public void HostIntersection_NarrowsAndNeverWidens()
    {
        var security = Consumer(TryWith(Restrict("Security:AllowedHosts", "api.example.com", "*.svc.example.com", "elsewhere.test"),
            Layer(Operator, ("Security:AllowedHosts:0", "*.example.com"), ("Security:AllowedHosts:1", "other.test"))).GetProjectionOrThrow());
        Assert.True(HostAllowed(security, "api.example.com"));
        Assert.True(HostAllowed(security, "db.svc.example.com"));
        Assert.False(HostAllowed(security, "web.example.com"));
        Assert.False(HostAllowed(security, "other.test"));
        Assert.False(HostAllowed(security, "elsewhere.test"));
    }

    [Fact]
    public void AbsentWildcardDefault_IntersectsToTheRestriction()
    {
        var security = Consumer(TryWith(Restrict("Security:AllowedHosts", "only.example.com"), Layer(Operator, ("Engine:BatchSize", "10"))).GetProjectionOrThrow());
        Assert.True(HostAllowed(security, "only.example.com"));
        Assert.False(HostAllowed(security, "anything.else"));
    }

    [Fact]
    public void RestrictedSparseList_KeepsSourceIndexAndProvenance()
    {
        var projection = TryWith(Restrict("Security:AllowedEnvVars", "SYNTHETIC_TEST"),
            Layer(Operator, ("Security:AllowedEnvVars:65535", "SYNTHETIC_TEST"), ("Security:AllowedEnvVars:4", "SYNTHETIC_OTHER"))).GetProjectionOrThrow();
        var element = Assert.Single(projection.Settings["Security:AllowedEnvVars"].Elements);
        Assert.Equal(new WorkerListElement(65535, "SYNTHETIC_TEST", nameof(Operator)), element);
        Assert.Equal("SYNTHETIC_TEST", Root(projection)["Security:AllowedEnvVars:65535"]);
    }

    [Fact]
    public void MultiSourceList_RecordsEachElementsSource()
    {
        var elements = Project(
                Layer(Registry, ("Security:AllowedEnvVars:65535", "FROM_REGISTRY")),
                Layer(Operator, ("Security:AllowedEnvVars:0", "FROM_OPERATOR")))
            .Settings["Security:AllowedEnvVars"].Elements;
        Assert.Equal([new WorkerListElement(0, "FROM_OPERATOR", "Operator"), new WorkerListElement(65535, "FROM_REGISTRY", "Registry")], elements);
    }

    [Fact]
    public void Restrictions_ForFlagsNeverWiden()
    {
        var layer = Layer(Operator, ("Security:RequireSpillEncryption", "true"), ("Engine:AllowPlaintextSecrets", "false"));
        Assert.Equal("true", TryWith(RestrictScalar("Security:RequireSpillEncryption", "false"), layer).GetProjectionOrThrow()
            .Settings["Security:RequireSpillEncryption"].Value);
        Assert.Equal("false", TryWith(RestrictScalar("Engine:AllowPlaintextSecrets", "true"), layer).GetProjectionOrThrow()
            .Settings["Engine:AllowPlaintextSecrets"].Value);
    }

    [Theory]
    [InlineData("Security:PathProtectionMode", "Unrestricted", WorkerProjectionCodes.RestrictionUnsupported)]
    [InlineData("Engine:TotalMemoryGrantMB", "100", WorkerProjectionCodes.RestrictionUnsupported)]
    [InlineData("Tools:Limits:MaxParamLength", "5", WorkerProjectionCodes.RestrictionUnsupported)]
    [InlineData("Engine:MemoryGovernorPolicy", "SpillOrFail", WorkerProjectionCodes.RestrictionUnsupported)]
    [InlineData("Security:MaxParallelDegree", "-5", WorkerProjectionCodes.RestrictionInvalid)]
    [InlineData("Security:MaxInternalOperations", "0", WorkerProjectionCodes.RestrictionInvalid)]
    public void UnsupportedOrMalformedRestriction_Refuses(string path, string value, string code) =>
        AssertRefused(TryWith(RestrictScalar(path, value), Layer(Operator, ("Engine:BatchSize", "10"))), code, path);

    // ── CF-R1: Docker image approval at the operation ───────────────────────────────────────────

    private static readonly string PinnedOther = "synthetic.example/other@sha256:" + new string('1', 64);
    private static readonly string PinnedTool = "synthetic.example/tool@sha256:" + new string('2', 64);

    private static bool ToolImageAllowed(IConfiguration configuration, string image)
    {
        try { ProcessPolicyRules.EnforceContainerToolImage(new SystemExecutionContext(), image, configuration); return true; }
        catch (ETL_SQL.Core.Common.Exceptions.ExecutionException) { return false; }
    }

    [Theory]
    [InlineData("Governance:Docker:AllowedImages")]
    [InlineData("Security:AllowedDockerImages")]
    public void EmptyEffectiveDockerApproval_Refuses(string path)
    {
        AssertRefused(Try(Layer(Operator, (path, ""))), WorkerProjectionCodes.EmptyAuthorizationUnrepresentable, path);
        AssertRefused(Try(Layer(Defaults, (path + ":0", PinnedTool)), Layer(Operator, (path, ""))),
            WorkerProjectionCodes.EmptyAuthorizationUnrepresentable, path);
    }

    [Theory]
    [InlineData("Governance:Docker:AllowedImages")]
    [InlineData("Security:AllowedDockerImages")]
    public void DockerApprovalRestriction_IsRefusedUntilItCanNarrowTheUnion(string path)
    {
        AssertRefused(TryWith(Restrict(path), Layer(Operator, (path + ":0", PinnedTool))), WorkerProjectionCodes.RestrictionUnsupported, path);
        AssertRefused(TryWith(Restrict(path, PinnedTool), Layer(Operator, (path + ":0", PinnedTool))), WorkerProjectionCodes.RestrictionUnsupported, path);
    }

    [Fact]
    public void PopulatedDockerApproval_AllowsOnlyApprovedPinnedImages()
    {
        var root = Root(Project(Layer(Operator, ("Governance:Docker:AllowedImages:0", PinnedTool))));
        Assert.True(ToolImageAllowed(root, PinnedTool));
        Assert.False(ToolImageAllowed(root, PinnedOther));
    }

    [Fact]
    public void OneEmptyDockerMember_IsSafeWhenTheUnionIsPopulated()
    {
        var root = Root(Project(Layer(Operator, ("Governance:Docker:AllowedImages", ""), ("Security:AllowedDockerImages:0", PinnedTool))));
        Assert.True(ToolImageAllowed(root, PinnedTool));
        Assert.False(ToolImageAllowed(root, PinnedOther));
    }

    // ── CF-R2: ceilings use each consumer's meaning ─────────────────────────────────────────────

    [Fact]
    public void InternalOperationCeiling_RestrictionNarrowsTheRealConsumer()
    {
        var operatorLayer = Layer(Operator, ("Security:MaxInternalOperations", "2"));
        var before = Consumer(Project(operatorLayer));
        Assert.True(Allowed(() => before.CheckRunawayProtection(OperationType.EngineInternal, 2, 0)));
        Assert.False(Allowed(() => before.CheckRunawayProtection(OperationType.EngineInternal, 3, 0)));

        // 0 has two meanings among the consumers (100000 and deny-all), so it is never accepted.
        AssertRefused(TryWith(RestrictScalar("Security:MaxInternalOperations", "0"), operatorLayer),
            WorkerProjectionCodes.RestrictionInvalid, "Security:MaxInternalOperations");
        var narrowed = Consumer(TryWith(RestrictScalar("Security:MaxInternalOperations", "1"), operatorLayer).GetProjectionOrThrow());
        Assert.False(Allowed(() => narrowed.CheckRunawayProtection(OperationType.EngineInternal, 2, 0)));
        var wider = Consumer(TryWith(RestrictScalar("Security:MaxInternalOperations", "50"), operatorLayer).GetProjectionOrThrow());
        Assert.False(Allowed(() => wider.CheckRunawayProtection(OperationType.EngineInternal, 3, 0)));
    }

    [Theory]
    [InlineData(null, "5", "5")]          // omitted: default 100, narrowed to 5
    [InlineData("50", "0", "50")]         // 0 is unlimited: never narrower than 50
    [InlineData("0", "5", "5")]           // unlimited narrowed to 5
    [InlineData("50", "500", "50")]       // a larger limit never widens
    [InlineData("0", "0", "0")]           // unlimited stays unlimited
    public void LiveObjectCeilings_ComposeByEffectiveLimit(string? operatorValue, string restriction, string expected)
    {
        foreach (var path in new[] { "Engine:MaxConnectionsPerScript", "Engine:MaxTempTablesPerScript", "Engine:MaxVariablesPerScript", "Engine:MaxVisualsPerScript" })
        {
            var layer = operatorValue is null ? Layer(Operator, ("Engine:BatchSize", "1")) : Layer(Operator, (path, operatorValue));
            var setting = TryWith(RestrictScalar(path, restriction), layer).GetProjectionOrThrow().Settings[path];
            Assert.Equal(expected, setting.State == WorkerProjectedState.Values ? setting.Value : WorkerSettingCatalog.Entries[path].DefaultValue);
        }
    }

    [Fact]
    public async Task LiveObjectCeiling_RestrictionIsEnforcedByTheEvaluator()
    {
        var projection = TryWith(RestrictScalar("Engine:MaxVariablesPerScript", "2"),
            Layer(Operator, ("Engine:MaxVariablesPerScript", "0"))).GetProjectionOrThrow();
        await using var provider = BuildEngine(Root(projection));
        var evaluator = provider.GetRequiredService<Evaluator>();
        Assert.Equal(2, evaluator.MaxVariablesPerScript);
        await Assert.ThrowsAnyAsync<Exception>(() => TestHelpers.Execute(evaluator, "DECLARE @a INT = 1; DECLARE @b INT = 2; DECLARE @c INT = 3;"));
    }

    [Fact]
    public void ContainerCpuCeiling_IsSecurityAndNotOverridable()
    {
        var entry = WorkerSettingCatalog.Entries["Tools:Limits:MaxContainerCpus"];
        Assert.Equal(WorkerSecurityRole.Ceiling, entry.Role);
        AssertRefused(Try(Layer(Override, ("Tools:Limits:MaxContainerCpus", "64"))), WorkerProjectionCodes.IneligibleSource, "Tools:Limits:MaxContainerCpus");
        Assert.Equal("1.5", TryWith(RestrictScalar("Tools:Limits:MaxContainerCpus", "1.5"), Layer(Operator, ("Engine:BatchSize", "1")))
            .GetProjectionOrThrow().Settings["Tools:Limits:MaxContainerCpus"].Value);
    }

    // ── CF-R3: canonical identities ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("security:allowedenvvars")]
    [InlineData("SECURITY__ALLOWEDENVVARS")]
    public void CaseOrSeparatorEquivalentRestriction_IsApplied(string key)
    {
        var assignment = Assignment(restrictions: new Dictionary<string, WorkerSettingRestriction>(StringComparer.Ordinal) { [key] = new(Values: []) });
        var projection = TryWith(assignment, Layer(Operator, ("Security:AllowedEnvVars:0", "SYNTHETIC_A"))).GetProjectionOrThrow();
        Assert.False(EnvAllowed(Consumer(projection), "SYNTHETIC_A"));
    }

    [Fact]
    public void EquivalentKeys_AreRefusedAsDuplicates()
    {
        var restrictions = new Dictionary<string, WorkerSettingRestriction>(StringComparer.Ordinal)
        {
            ["Security:AllowedEnvVars"] = new(Values: ["SYNTHETIC_A"]),
            ["security__allowedenvvars"] = new(Values: []),
        };
        AssertRefused(TryWith(Assignment(restrictions: restrictions), Layer(Operator, ("Security:AllowedEnvVars:0", "SYNTHETIC_A"))),
            WorkerProjectionCodes.DuplicateField, "Security:AllowedEnvVars");

        var parent = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Governance:Tools:RequireUseGrants"] = "true",
            ["governance__tools__requireusegrants"] = "false",
        };
        AssertRefused(TryWith(Assignment(parent: parent)), WorkerProjectionCodes.DuplicateField, "Governance:Tools:RequireUseGrants");
    }

    [Fact]
    public void UnknownField_IsReportedWithoutTheCallersText()
    {
        var restrictions = new Dictionary<string, WorkerSettingRestriction> { [Marker + ":field"] = new(Scalar: Marker) };
        AssertRefused(TryWith(Assignment(restrictions: restrictions)), WorkerProjectionCodes.UnknownField, WorkerProjectionDiagnostic.UnrecognizedPath);
        var parent = new Dictionary<string, string?> { ["Governance:Tools:RequireUseGrants"] = "true", [Marker] = Marker };
        AssertRefused(TryWith(Assignment(parent: parent)), WorkerProjectionCodes.UnknownField, WorkerProjectionDiagnostic.UnrecognizedPath);
    }

    [Fact]
    public void EquivalentNumericIndices_Refuse() =>
        AssertRefused(Try(Layer(Operator, ("Security:AllowedEnvVars:0", "SYNTHETIC_A"), ("Security:AllowedEnvVars:00", "SYNTHETIC_B"))),
            WorkerProjectionCodes.MalformedShape, "Security:AllowedEnvVars");

    // ── CF-R4: immutability and one validated construction path ─────────────────────────────────

    [Fact]
    public void PublishedCollections_AreReadOnlyThroughEveryInterface()
    {
        var projection = Project(Layer(Operator, ("Security:AllowedEnvVars:0", "SYNTHETIC_A"),
            ("Security:AllowedEnvVars:1", "SYNTHETIC_B")), Layer(Operator, ("Security:AdditionalBlockedExtensions", "")));
        Assert.True(Assert.IsAssignableFrom<ICollection<KeyValuePair<string, WorkerProjectedSetting>>>(projection.Settings).IsReadOnly);
        Assert.True(Assert.IsAssignableFrom<ICollection<WorkerListElement>>(projection.Settings["Security:AllowedEnvVars"].Elements).IsReadOnly);
        Assert.True(Assert.IsAssignableFrom<ICollection<WorkerProjectionDiagnostic>>(projection.Diagnostics).IsReadOnly);
        Assert.True(Assert.IsAssignableFrom<ICollection<KeyValuePair<string, WorkerSettingContract>>>(WorkerSettingCatalog.Entries).IsReadOnly);
        Assert.True(Assert.IsAssignableFrom<ICollection<WorkerExcludedPath>>(WorkerSettingCatalog.Excluded).IsReadOnly);
        Assert.True(Assert.IsAssignableFrom<ICollection<string>>(WorkerSettingCatalog.Entries["Security:PathProtectionMode"].AllowedValues).IsReadOnly);

        var root = (WorkerContractConfigurationRoot)Root(projection);
        Assert.True(Assert.IsAssignableFrom<ICollection<IConfigurationProvider>>(root.Providers).IsReadOnly);
        Assert.Throws<NotSupportedException>(() => ((ICollection<IConfigurationProvider>)root.Providers).Add(root.Providers.Single()));
        Assert.Contains("Security:AdditionalBlockedExtensions", root.ExplicitEmptyPaths);
        Assert.True(Assert.IsAssignableFrom<ICollection<string>>(root.ExplicitEmptyPaths).IsReadOnly);
    }

    [Fact]
    public void ContractRoot_IsImmutableAndNeverReloads()
    {
        var root = Root(Project(Layer(Operator, ("Engine:BatchSize", "10"), ("Security:AdditionalBlockedExtensions:0", ".csv"))));
        var rootToken = root.GetReloadToken();
        var providerToken = root.Providers.Single().GetReloadToken();

        root["Engine:BatchSize"] = "99";
        root["Security:AllowedHosts:0"] = "*";
        root.GetSection("Security:AdditionalBlockedExtensions:0").Value = ".txt";
        root.Providers.Single().Set("Engine:BatchSize", "98");
        root.Providers.Single().Load();
        root.Reload();

        Assert.Equal("10", root["Engine:BatchSize"]);
        Assert.Null(root["Security:AllowedHosts:0"]);
        Assert.Equal(".csv", root["Security:AdditionalBlockedExtensions:0"]);
        var security = new SecurityService(NullLogger.Instance) { IsTestMode = false };
        security.UpdateFromConfiguration(root);
        Assert.False(FileTypeAllowed(security, "example.csv"));
        Assert.False(rootToken.HasChanged);
        Assert.False(providerToken.HasChanged);
        Assert.True(WorkerContractConfiguration.IsContractRoot(root));
        Assert.False(WorkerContractConfiguration.IsContractRoot(new ConfigurationBuilder().AddInMemoryCollection().Build()));
    }

    [Fact]
    public void Build_RejectsAProjectionOutsideTheContract()
    {
        var custom = new Dictionary<string, WorkerSettingContract>(StringComparer.OrdinalIgnoreCase)
        {
            ["Test:Field"] = new() { Path = "Test:Field", Shape = WorkerSettingShape.Scalar, ValueType = WorkerValueType.Text, Consumer = "test", Sources = Operator },
        };
        var foreign = WorkerConfigurationProjector.Project([Layer(Operator, ("Test:Field", Marker))], NoParent, custom).GetProjectionOrThrow();
        var ex = Assert.Throws<WorkerContractValidationException>(() => WorkerContractConfiguration.Build(foreign));
        Assert.DoesNotContain(Marker, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Projection_HasNoUnvalidatedReconstructionPath()
    {
        var projection = Project(Layer(Operator, ("Engine:BatchSize", "10")));
        var json = System.Text.Json.JsonSerializer.Serialize(projection);
        Assert.ThrowsAny<Exception>(() => System.Text.Json.JsonSerializer.Deserialize<WorkerConfigurationProjection>(json));
        Assert.Empty(typeof(WorkerConfigurationProjection).GetConstructors());
        Assert.Empty(typeof(WorkerProjectedSetting).GetConstructors());
        Assert.Empty(typeof(WorkerProjectionResult).GetConstructors());
        Assert.Empty(typeof(WorkerConfigurationLayer).GetConstructors());
        Assert.Empty(typeof(WorkerContractConfigurationRoot).GetConstructors());
        Assert.Empty(typeof(WorkerContractConfigurationProvider).GetConstructors());
    }

    // ── CF-R6: diagnostics and downstream messages never carry rejected text ────────────────────

    [Fact]
    public void ProtectionScopeParser_DoesNotEchoTheRejectedValue()
    {
        var ex = Assert.ThrowsAny<InvalidOperationException>(() => ConnectionCatalogOptions.FromConfiguration(key =>
            key.EndsWith("ProtectionScope", StringComparison.OrdinalIgnoreCase) ? Marker : null));
        Assert.DoesNotContain(Marker, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedJsonSource_IsReportedWithoutItsContent()
    {
        var ex = Assert.Throws<WorkerConfigurationSourceException>(() => Json(Operator, "{ \"Security\": " + Marker));
        Assert.DoesNotContain(Marker, ex.Message, StringComparison.Ordinal);
    }

    // ── CF-R7: canonical digest ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Digest_IsStableAndOrderIndependent()
    {
        var a = Project(Layer(Operator, ("Engine:BatchSize", "10"), ("Security:AllowedEnvVars:3", "A_NAME"), ("Security:AllowedEnvVars:1", "B_NAME")));
        var b = Project(Layer(Operator, ("Security:AllowedEnvVars:1", "B_NAME"), ("Security:AllowedEnvVars:3", "A_NAME"), ("Engine:BatchSize", "10")));
        Assert.Equal(a.Digest, b.Digest);
        Assert.NotEqual(a.Digest, Project(Layer(Operator, ("Engine:BatchSize", "11"), ("Security:AllowedEnvVars:3", "A_NAME"), ("Security:AllowedEnvVars:1", "B_NAME"))).Digest);
    }

    [Fact]
    public void Digest_DistinguishesAdversarialElementTextIndicesSourcesAndEmptyMarkers()
    {
        const string path = "Security:AllowedDockerImages";
        var digests = new[]
        {
            Project(Layer(Operator, (path + ":0", "a"), (path + ":1", "b"))).Digest,
            Project(Layer(Operator, (path + ":0", "a|1=b"))).Digest,
            Project(Layer(Operator, (path + ":0", "a\",\"index\":1,\"value\":\"b"))).Digest,
            Project(Layer(Operator, (path + ":1", "a"), (path + ":0", "b"))).Digest,
            Project(Layer(Operator, (path + ":0", "a"), (path + ":2", "b"))).Digest,
            Project(Layer(Defaults, (path + ":0", "a"), (path + ":1", "b"))).Digest,
            Project(Layer(Operator, ("Security:AllowedEnvVars", ""))).Digest,
            Project(Layer(Operator, ("Engine:BatchSize", "1"))).Digest,
        };
        Assert.Equal(digests.Length, digests.Distinct().Count());
        Assert.NotEqual(Project().Digest, TryWith(Assignment(WorkerAssignmentKind.TenantJob, parent: new Dictionary<string, string?>
        {
            ["Governance:Tools:RequireUseGrants"] = "true",
            ["Session:Root"] = OperatingSystem.IsWindows() ? @"C:\Tenants\t1" : "/tenants/t1",
        })).GetProjectionOrThrow().Digest);
    }

    [Fact]
    public void Digest_OmitsSealedValues()
    {
        var sealedCatalog = new Dictionary<string, WorkerSettingContract>(StringComparer.OrdinalIgnoreCase)
        {
            ["Test:Sealed"] = new()
            {
                Path = "Test:Sealed",
                Shape = WorkerSettingShape.Scalar,
                ValueType = WorkerValueType.Text,
                Consumer = "test",
                Sources = Operator,
                Sensitivity = WorkerSensitivity.Sealed,
            },
        };
        var one = WorkerConfigurationProjector.Project([Layer(Operator, ("Test:Sealed", "ENC:first"))], NoParent, sealedCatalog).GetProjectionOrThrow();
        var two = WorkerConfigurationProjector.Project([Layer(Operator, ("Test:Sealed", "ENC:second"))], NoParent, sealedCatalog).GetProjectionOrThrow();
        Assert.Equal(one.Digest, two.Digest);
        Assert.Equal("ENC:second", two.Settings["Test:Sealed"].Value);
    }

    // ── CF-R8: required parent authority and provider grants ────────────────────────────────────

    [Fact]
    public void TenantJob_WithoutTenantSessionRoot_Refuses()
    {
        AssertRefused(TryWith(Assignment(WorkerAssignmentKind.TenantJob)), WorkerProjectionCodes.ParentValueRequired, "Session:Root");
        var root = OperatingSystem.IsWindows() ? @"C:\Tenants\t1" : "/tenants/t1";
        var projection = TryWith(Assignment(WorkerAssignmentKind.TenantJob, parent: new Dictionary<string, string?>
        {
            ["Governance:Tools:RequireUseGrants"] = "true",
            ["Session:Root"] = root,
        }), Layer(Operator, ("Session:Root", Marker))).GetProjectionOrThrow();
        Assert.Equal(root, Root(projection)["Session:Root"]);
    }

    [Theory]
    [InlineData(WorkerAssignmentKind.HostJob)]
    [InlineData(WorkerAssignmentKind.TenantJob)]
    public void HostedJob_WithoutToolGrantRequirement_Refuses(WorkerAssignmentKind kind) =>
        AssertRefused(TryWith(Assignment(kind, parent: new Dictionary<string, string?> { ["Session:Root"] = OperatingSystem.IsWindows() ? @"C:\T" : "/t" })),
            WorkerProjectionCodes.ParentValueRequired, "Governance:Tools:RequireUseGrants");

    [Fact]
    public void ParentValues_CanOnlySetParentOwnedFields() =>
        AssertRefused(TryWith(Assignment(parent: new Dictionary<string, string?>
        {
            ["Governance:Tools:RequireUseGrants"] = "true",
            ["Security:PathProtectionMode"] = "Unrestricted",
        })), WorkerProjectionCodes.ParentValueNotParentOwned, "Security:PathProtectionMode");

    [Fact]
    public void ParentOwnedSettings_IgnoreLayersAndUseTheParentValue()
    {
        var projection = TryWith(Assignment(parent: new Dictionary<string, string?>
        {
            ["Engine:TotalMemoryGrantMB"] = "256",
            ["Governance:Tools:RequireUseGrants"] = "true",
        }), Layer(Operator, ("Engine:TotalMemoryGrantMB", "999999"), ("Governance:Tools:RequireUseGrants", "false"))).GetProjectionOrThrow();
        Assert.Equal("256", projection.Settings["Engine:TotalMemoryGrantMB"].Value);
        Assert.Equal("true", projection.Settings["Governance:Tools:RequireUseGrants"].Value);
        Assert.Contains(projection.Diagnostics, d => d.Code == WorkerProjectionCodes.ParentOwned && d.Path == "Engine:TotalMemoryGrantMB");
    }

    [Fact]
    public void UngrantedAssignment_ReceivesNoSecretProviderWhateverTheOperatorConfigured()
    {
        var projection = Project(Layer(Operator, ("Governance:Secrets:Provider", "Environment"), ("Governance:Secrets:EnvironmentPrefix", "SYNTHETIC_"),
            ("Secrets:Provider", "Environment")));
        var root = Root(projection);
        Assert.Null(root["Governance:Secrets:Provider"]);
        Assert.Null(root["Governance:Secrets:EnvironmentPrefix"]);
        Assert.Null(root["Secrets:Provider"]);
        Assert.Contains(projection.Diagnostics, d => d.Code == WorkerProjectionCodes.SecretProviderNotGranted);
        using var engine = BuildEngine(root);
        Assert.Null(engine.GetService<ISecretProvider>());
    }

    [Fact]
    public void GrantedAssignment_ReceivesTheGrantedProvider()
    {
        var root = Root(TryWith(Assignment(grant: new WorkerSecretProviderGrant("Environment")),
            Layer(Operator, ("Governance:Secrets:Provider", "Environment"), ("Governance:Secrets:EnvironmentPrefix", "SYNTHETIC_"))).GetProjectionOrThrow());
        Assert.Equal("SYNTHETIC_", SecretProviderOptions.FromConfiguration(key => root[key]).EnvironmentPrefix);
        using (var engine = BuildEngine(root))
            Assert.IsType<EnvironmentSecretProvider>(engine.GetService<ISecretProvider>());

        // Outside a contract root the established host default is unchanged.
        using var host = BuildEngine(new ConfigurationBuilder().AddInMemoryCollection().Build());
        Assert.IsType<EnvironmentSecretProvider>(host.GetService<ISecretProvider>());
    }

    [Theory]
    [InlineData("OsSecretStore", "Environment", WorkerProjectionCodes.SecretProviderGrantMismatch)]
    [InlineData("HttpsVault", "HttpsVault", WorkerProjectionCodes.SecretProviderUnsupported)]
    [InlineData("PortalStore", "PortalStore", WorkerProjectionCodes.SecretProviderUnsupported)]
    [InlineData("Unknown", "Environment", WorkerProjectionCodes.SecretProviderUnsupported)]
    public void UnsupportedOrMismatchedGrant_Refuses(string grant, string descriptor, string code) =>
        AssertRefused(TryWith(Assignment(grant: new WorkerSecretProviderGrant(grant)), Layer(Operator, ("Governance:Secrets:Provider", descriptor))),
            code, "Governance:Secrets:Provider");

    // ── Q-CF9: actual behavior per input state ──────────────────────────────────────────────────

    [Fact]
    public void AllowedHosts_ActualBehavior_ForEachInputState()
    {
        Assert.True(HostAllowed(Consumer(Project(Layer(Operator, ("Engine:BatchSize", "1")))), "any.example"));
        Assert.True(HostAllowed(Consumer(Project(Layer(Operator, ("Security:AllowedHosts:0", "*")))), "any.example"));
        var populated = Consumer(Project(Layer(Operator, ("Security:AllowedHosts:65535", "a.example"))));
        Assert.True(HostAllowed(populated, "a.example"));
        Assert.False(HostAllowed(populated, "b.example"));
        Assert.True(Try(Layer(Operator, ("Security:AllowedHosts", ""))).IsRefused);
        Assert.True(Try(Layer(Operator, ("Security:AllowedHosts:0", "a b"))).IsRefused);
    }

    [Fact]
    public void AllowedEnvVars_ActualBehavior_ForEachInputState()
    {
        Assert.False(EnvAllowed(Consumer(Project(Layer(Operator, ("Engine:BatchSize", "1")))), "SYNTHETIC_A"));
        Assert.False(EnvAllowed(Consumer(Project(Layer(Operator, ("Security:AllowedEnvVars", null)))), "SYNTHETIC_A"));
        Assert.True(EnvAllowed(Consumer(Project(Layer(Operator, ("Security:AllowedEnvVars:0", "*")))), "SYNTHETIC_A"));
        var sparse = Consumer(Project(Layer(Operator, ("Security:AllowedEnvVars:40", "SYNTHETIC_A"))));
        Assert.True(EnvAllowed(sparse, "SYNTHETIC_A"));
        Assert.False(EnvAllowed(sparse, "SYNTHETIC_B"));
        Assert.True(Try(Layer(Operator, ("Security:AllowedEnvVars:0", "A B"))).IsRefused);
    }

    [Fact]
    public void RelativeBlockedPathSegments_ArePreserved()
    {
        var projection = Project(Layer(Operator, ("Security:AdditionalBlockedPaths:0", "secrets")));
        Assert.Equal("secrets", Assert.Single(projection.Settings["Security:AdditionalBlockedPaths"].Elements).Value);
    }

    [Fact]
    public void InstallationLayers_AreClassifiedInHostPrecedenceOrderAndReadOnce()
    {
        var dir = Path.Combine(Path.GetTempPath(), "etlsql_cf_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, ETL_SQL.Common.ConfigurationExtensions.DefaultsFileName),
                """{ "Engine": { "BatchSize": 1 }, "Security": { "AllowedEnvVars": [ "*" ] } }""");
            File.WriteAllText(Path.Combine(dir, "appsettings.json"), """{ "Engine": { "BatchSize": 3 }, "Security": { "AllowedEnvVars": [ ] } }""");
            File.WriteAllText(Path.Combine(dir, ETL_SQL.Common.ConfigurationExtensions.InstalledSecretsFileName), """{ "Engine": { "BatchSize": 4 } }""");
            var policy = new EffectiveEnterprisePolicy(true, true, "Live", "v1", "test",
                DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow,
                null, new Dictionary<string, string?> { ["Engine:BatchSize"] = "7" });

            var layers = WorkerConfigurationLayers.ForInstallation(dir,
                new Dictionary<string, string?> { ["Engine__BatchSize"] = "5" },
                new Dictionary<string, string?> { ["Engine:BatchSize"] = "6" },
                policy, new FixedRegistry(new Dictionary<string, string> { ["InstallFolder"] = dir }));

            Assert.Equal([Defaults, Registry, Operator, InstalledSecrets, Env.Environment, Override, Policy], layers.Select(layer => layer.Kind).ToArray());
            var projection = WorkerConfigurationProjector.Project(layers, HostJob).GetProjectionOrThrow();
            Assert.Equal("7", projection.Settings["Engine:BatchSize"].Value);
            Assert.Equal(WorkerProjectedState.Empty, projection.Settings["Security:AllowedEnvVars"].State);
            Assert.False(EnvAllowed(Consumer(projection), "ANY_NAME"));

            File.WriteAllText(Path.Combine(dir, "appsettings.json"), """{ "Security": { "AllowedHosts": [ ] } }""");
            AssertRefused(WorkerConfigurationProjector.Project(WorkerConfigurationLayers.ForInstallation(dir, new Dictionary<string, string?>(),
                registry: new FixedRegistry(null)), HostJob), WorkerProjectionCodes.EmptyAuthorizationUnrepresentable, "Security:AllowedHosts");

            File.WriteAllText(Path.Combine(dir, "appsettings.json"), """{ "Security": { "AllowedHosts": {} } }""");
            AssertRefused(WorkerConfigurationProjector.Project(WorkerConfigurationLayers.ForInstallation(dir, new Dictionary<string, string?>(),
                registry: new FixedRegistry(null)), HostJob), WorkerProjectionCodes.MalformedShape, "Security:AllowedHosts");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ── Catalog self-checks ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Catalog_EntriesAreConsistent()
    {
        foreach (var entry in WorkerSettingCatalog.Entries.Values)
        {
            if (entry.Role == WorkerSecurityRole.AllowList)
                Assert.NotEqual(WorkerEmptySemantics.NotApplicable, entry.EmptySemantics);
            if (entry.Role is WorkerSecurityRole.RequireFlag or WorkerSecurityRole.PermitFlag)
                Assert.True(bool.TryParse(entry.DefaultValue, out _), entry.Path);
            if (entry.Role == WorkerSecurityRole.Ceiling && entry.Scope == WorkerSettingScope.Host)
            {
                Assert.True(entry.DefaultValue is not null && entry.Minimum is not null, entry.Path);
                Assert.True(WorkerConfigurationProjector.IsValidValue(entry, entry.DefaultValue), entry.Path);
            }
            if (entry.ValueType == WorkerValueType.Enum)
                Assert.False(entry.AllowedValues.IsDefaultOrEmpty, entry.Path);
            if (entry.Scope != WorkerSettingScope.Host)
                Assert.Equal(WorkerSettingSources.None, entry.Sources);
            if (entry.IsSecurity && entry.Scope == WorkerSettingScope.Host)
            {
                Assert.False(entry.Sources.HasFlag(InstalledSecrets), entry.Path);
                Assert.False(entry.Sources.HasFlag(Override), entry.Path);
            }
            Assert.False(WorkerSettingCatalog.Excluded.Any(excluded => excluded.Path.Equals(entry.Path, StringComparison.OrdinalIgnoreCase)), entry.Path);
        }
        foreach (var path in new[] { "Engine:MemoryGovernorPolicy", "Engine:SpillMinimumFreeDiskMB", "Engine:ScriptHashPolicy", "Tools:Limits:MaxContainerCpus" })
            Assert.True(WorkerSettingCatalog.Entries[path].IsSecurity, path);
        Assert.False(WorkerSettingCatalog.Entries.ContainsKey("Security:RequireWhatIfForDestructiveStatements"));
        Assert.False(WorkerSettingCatalog.Entries.ContainsKey("Security:RequireTransactionForMutations"));
        Assert.Equal(WorkerValueType.Int, WorkerSettingCatalog.Entries["Tools:Limits:MaxRows"].ValueType);
    }

    private sealed class FixedRegistry(IReadOnlyDictionary<string, string>? values) : IInstallerRegistry
    {
        public IReadOnlyDictionary<string, string>? ReadInstallValues() => values;
    }
}
