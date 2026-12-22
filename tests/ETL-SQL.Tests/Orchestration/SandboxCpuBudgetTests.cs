using System.Globalization;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

public sealed class SandboxCpuBudgetTests : IDisposable
{
    private const string Digest =
        "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "sandbox_cpu_budget_" + Guid.NewGuid().ToString("N")[..8]);

    public SandboxCpuBudgetTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(1.2346, "1.234")]
    [InlineData(0.999999999, "0.999")]
    [InlineData(0.01, "0.01")]
    [InlineData(1.5, "1.5")]
    [InlineData(2.0, "2")]
    public void FormatDockerCpus_RoundsDownNeverUp_AndEnforcesBounds(double raw, string expected)
    {
        var limits = Limits(raw);
        limits.Validate();
        Assert.Equal(expected, SandboxCpuBudget.FormatDockerCpus(limits));
    }

    [Fact]
    public void FormatDockerCpus_ExactMaximumEmitsLargestSignedNanoCpuValue()
    {
        var exact = 9_223_372_036.854775807m;
        var limits = Limits((double)exact) with { ExactMaxCpuCores = exact };
        limits.Validate();
        Assert.Equal("9223372036.854", SandboxCpuBudget.FormatDockerCpus(limits));
    }

    [Theory]
    [InlineData(0.0004)]
    [InlineData(0.009)]
    [InlineData(0.009999999)]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e10)]
    [InlineData(9_223_372_037.0)]
    public void Validate_RefusesSubMinimumZeroNegativeNonFiniteAndOverflow(double raw)
    {
        var limits = Limits(raw);
        Assert.Throws<ArgumentOutOfRangeException>(() => limits.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => SandboxCpuBudget.FormatDockerCpus(limits));
    }

    [Theory]
    [InlineData("0.999999999999999999999999999999")]
    [InlineData("0.009999999999999999999999999999999")]
    [InlineData("0.0004")]
    [InlineData("0.009999999")]
    [InlineData("9223372036.854775808")]
    [InlineData("10000000000")]
    [InlineData("1e2")]
    [InlineData("+1")]
    [InlineData("-1")]
    [InlineData("1,5")]
    [InlineData("\u0661")]
    [InlineData("1.")]
    [InlineData(".5")]
    [InlineData("1.2.3")]
    [InlineData("0")]
    [InlineData("")]
    public void HostingProfileLoad_RefusesOverPreciseExponentsSignsAndOutOfRangeCpuText(string rawCpu)
    {
        var config = BuildHostingConfig(rawCpu);
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddStandardDockerSandboxExecution(config));
    }

    [Theory]
    [InlineData("1.2346", "1.234")]
    [InlineData("0.999999999", "0.999")]
    [InlineData("0.010000000000", "0.01")]
    [InlineData(" 2 ", "2")]
    [InlineData("9223372036.854775807", "9223372036.854")]
    public void HostingProfileLoad_AcceptsExactBoundaryCpuTextAndEmitsRoundedDownArg(string rawCpu, string expectedArg)
    {
        var config = BuildHostingConfig(rawCpu);
        var services = new ServiceCollection();
        services.AddStandardDockerSandboxExecution(config);
        using var sp = services.BuildServiceProvider();
        var catalog = sp.GetRequiredService<SandboxWorkloadPolicyCatalog>();
        var limits = catalog.Profiles["standard"].Limits;
        limits.Validate();
        Assert.Equal(expectedArg, SandboxCpuBudget.FormatDockerCpus(limits));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("ar-SA")]
    public async Task ProviderRunArguments_EmitInvariantTruncatedCpusAcrossCultures(string cultureName)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            var commands = new StubCommands(
                Ok("[\"registry.example/etl-sql@" + Digest + "\"]"),
                Ok("29.6.2"),
                Ok("{\"runsc\":{\"path\":\"runsc\"},\"runc\":{\"path\":\"runc\"}}"),
                Ok("container-id"),
                Ok("created"));
            var artifacts = ArtifactStore();
            var artifact = await artifacts.PutScriptAsync("PRINT 'cpu-test';");
            var workspace = await Workspace().AssignAsync(Identity());
            var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);

            await provider.PrepareAsync(Request(artifact, 1.2346), workspace, default);

            var createArgs = commands.Calls.Single(c => c.FirstOrDefault() == "create");
            var idx = Array.IndexOf(createArgs, "--cpus");
            Assert.True(idx >= 0 && idx + 1 < createArgs.Length);
            Assert.Equal("1.234", createArgs[idx + 1]);
            await workspace.DestroyAsync();
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public async Task ProviderRunArguments_RefusesSubMinimumCpuLimitBeforeContainerCreate()
    {
        var commands = new StubCommands();
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'too-small';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            provider.PrepareAsync(Request(artifact, 0.0004), workspace, default));

        Assert.DoesNotContain(commands.Calls, c => c.FirstOrDefault() == "create");
        await workspace.DestroyAsync();
    }

    [Fact]
    public void ValidateAndFormat_RefuseMismatchedExactAndPublicCpuLimit()
    {
        var mismatched = Limits(4) with { ExactMaxCpuCores = 4m };
        var lowered = mismatched with { MaxCpuCores = 1 };
        Assert.Throws<ArgumentOutOfRangeException>(() => SandboxCpuBudget.Validate(lowered));
        Assert.Throws<ArgumentOutOfRangeException>(() => SandboxCpuBudget.FormatDockerCpus(lowered));

        var raised = mismatched with { MaxCpuCores = 8 };
        Assert.Throws<ArgumentOutOfRangeException>(() => SandboxCpuBudget.Validate(raised));
        Assert.Throws<ArgumentOutOfRangeException>(() => SandboxCpuBudget.FormatDockerCpus(raised));

        // Matching pair still formats cleanly.
        SandboxCpuBudget.Validate(mismatched);
        Assert.Equal("4", SandboxCpuBudget.FormatDockerCpus(mismatched));
    }

    [Trait("CompatBreak", "0.24")]
    [Theory]
    [InlineData("Hardened", "268435455", false)]
    [InlineData("Dedicated", "268435455", false)]
    [InlineData("Hardened", "268435456", true)]
    [InlineData("Standard", "134217728", true)]
    public void AProfileTooSmallForAHardenedRuntimeIsRefusedAtStartup(string tier, string memory, bool accepted)
    {
        var config = BuildHostingConfig("1");
        config["Orchestration:SandboxExecution:Profiles:standard:IsolationTier"] = tier;
        config["Orchestration:SandboxExecution:Profiles:standard:MaxMemoryBytes"] = memory;

        var error = Record.Exception(() => tier == "Standard"
            ? new ServiceCollection().AddStandardDockerSandboxExecution(config)
            : new ServiceCollection().AddHardenedSandboxExecution(config));

        Assert.Equal(accepted, error?.Message.Contains("MaxMemoryBytes", StringComparison.Ordinal) != true);
    }

    private static SandboxResourceLimits Limits(double cpus) => new()
    {
        MaxDuration = TimeSpan.FromMinutes(5),
        MaxMemoryBytes = 512 * 1024 * 1024,
        MaxScratchBytes = 1024 * 1024,
        MaxProcesses = 32,
        MaxCpuCores = cpus,
        MaxConnectorConcurrency = 8
    };

    private IConfiguration BuildHostingConfig(string rawCpu)
    {
        var values = new Dictionary<string, string?>
        {
            ["Orchestration:SandboxAdmission:Enabled"] = "true",
            ["Orchestration:SandboxAdmission:PoolCapacities:pool-std"] = "1",
            ["Orchestration:SandboxExecution:Enabled"] = "true",
            ["Orchestration:SandboxExecution:HostPolicyVersion"] = "policy-v1",
            ["Orchestration:SandboxExecution:PolicyVersion"] = "policy-v1",
            ["Orchestration:SandboxExecution:BindingVersion"] = "binding-v1",
            ["Orchestration:SandboxExecution:Image"] = "registry.example/etl-sql@" + Digest,
            ["Orchestration:SandboxExecution:ImageDigest"] = Digest,
            ["Orchestration:SandboxExecution:Runtime"] = "runc",
            ["Orchestration:SandboxExecution:ArtifactRoot"] = Path.Combine(_root, "cfg-artifacts"),
            ["Orchestration:SandboxExecution:WorkspaceRoot"] = Path.Combine(_root, "cfg-workspaces"),
            ["Orchestration:SandboxExecution:SessionRoot"] = Path.Combine(_root, "cfg-sessions"),
            ["Orchestration:SandboxExecution:MachineKeyRoot"] = ProvisionMachineKeyRoot(),
            ["Orchestration:SandboxExecution:Profiles:standard:PoolId"] = "pool-std",
            ["Orchestration:SandboxExecution:Profiles:standard:IsolationTier"] = "Standard",
            ["Orchestration:SandboxExecution:Profiles:standard:MaxDurationSeconds"] = "300",
            ["Orchestration:SandboxExecution:Profiles:standard:MaxMemoryBytes"] = "536870912",
            ["Orchestration:SandboxExecution:Profiles:standard:MaxScratchBytes"] = "1048576",
            ["Orchestration:SandboxExecution:Profiles:standard:MaxProcesses"] = "32",
            ["Orchestration:SandboxExecution:Profiles:standard:MaxCpuCores"] = rawCpu,
            ["Orchestration:SandboxExecution:Profiles:standard:MaxConnectorConcurrency"] = "8",
            ["Orchestration:SandboxExecution:Tenants:tenant-a:DefaultProfile"] = "standard",
            ["Orchestration:SandboxExecution:Tenants:tenant-a:AllowedProfiles:0"] = "standard",
            ["Orchestration:SandboxExecution:Tenants:tenant-a:Weight"] = "1",
            ["Orchestration:SandboxExecution:Tenants:tenant-a:MaxConcurrentAttempts"] = "1",
            ["Orchestration:SandboxExecution:Tenants:tenant-a:MaxQueuedAttempts"] = "2",
        };
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private DockerSandboxExecutionOptions Options() => new()
    {
        Image = "registry.example/etl-sql@" + Digest,
        ImageDigest = Digest,
        Runtime = "runsc",
        HostPolicyVersion = "host-policy-v1",
        SessionRoot = Path.Combine(_root, "sessions"),
        MachineKeyRoot = ProvisionMachineKeyRoot(),
        DedicatedTenantId = "tenant-a",
        DedicatedPoolId = "dedicated-tenant-a"
    };

    private string ProvisionMachineKeyRoot()
    {
        var root = Path.Combine(_root, "keys");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "tenant-a.key");
        if (!File.Exists(path))
            File.WriteAllText(path, new string('k', 64));
        return root;
    }

    private FileSystemImmutableSandboxArtifactStore ArtifactStore() => new(
        new ImmutableSandboxArtifactStoreOptions { RootPath = Path.Combine(_root, "artifacts") });

    private FileSystemSandboxWorkspaceProvider Workspace() => new(
        new FileSystemSandboxWorkspaceOptions { RootPath = Path.Combine(_root, "workspaces") });

    private static SandboxAssignmentIdentity Identity() => new(
        TenantContext.FromVerifiedCredential("tenant-a"), "run-1", "attempt-1");

    private static SandboxWorkloadRequest Request(ImmutableSandboxArtifact artifact, double maxCpuCores) => new()
    {
        Assignment = Identity(),
        ArtifactId = artifact.ArtifactId,
        ArtifactHash = artifact.Hash,
        PolicyVersion = "policy-v1",
        BindingVersion = "binding-v1",
        RequiredIsolationTier = SandboxIsolationTier.Dedicated,
        Limits = Limits(maxCpuCores),
        AdmissionPolicy = new ResolvedSandboxAdmissionPolicy
        {
            PoolId = "dedicated-tenant-a",
            TenantWeight = 1,
            MaxConcurrentAttempts = 1,
            MaxQueuedAttempts = 2
        },
        AdmissionId = "admission-cpu-test",
        SessionId = "session-1"
    };

    private static SandboxCommandResult Ok(string output) => new(0, output, "");

    private sealed class StubCommands(params SandboxCommandResult[] results) : ISandboxCommandRunner
    {
        private readonly Queue<SandboxCommandResult> _results = new(results);
        public List<string[]> Calls { get; } = [];

        public Task<SandboxCommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(arguments.ToArray());
            if (_results.Count == 0)
                throw new InvalidOperationException($"Unexpected command: {string.Join(' ', arguments)}");
            return Task.FromResult(_results.Dequeue());
        }
    }
}
