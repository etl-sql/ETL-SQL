using System.Net;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Tests.Core;

/// <summary>
/// durable dispatch PA, P5 (records 07 §5, 09 §3.2–3.3): the parent projects one worker view from its effective policy.
/// The view keeps the policy state, times and authoritative hash exactly, carries every governed value a worker
/// enforces, and lapses at its offline deadline. Tests that install a view leave frozen mode in <c>finally</c>.
/// </summary>
public sealed class WorkerPolicyProjectorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    /// <summary>A document that emits every key <see cref="OrganizationPolicyDocument.ToPolicyValues"/> can emit.</summary>
    private static OrganizationPolicyDocument MaximalDocument() => new()
    {
        Connectors = new ConnectorPolicySection { AllowedTypes = ["MSSQL", "POSTGRES"] },
        Filesystem = new FilesystemPolicySection { ApprovedRoots = [Path.GetTempPath()], AllowedWriteExtensions = [".csv"] },
        Network = new NetworkPolicySection
        {
            AllowedSchemes = ["https"],
            AllowedPorts = [443],
            EgressFenceExemptions = ["169.254.169.254"],
            DeniedEgressRanges = ["10.99.0.0/16"],
        },
        Execution = new ExecutionPolicySection
        {
            AllowedModes = [ScriptExecutionMode.Batch, ScriptExecutionMode.Scheduled],
            MaxParallelDegree = 2,
            MaxFileOperationsPerScript = 10,
            MaxRecursiveNestingDepth = 3,
            MaxSpillBytesPerScript = 1024,
            MaxSmtpEmailsPerScript = 1,
            MaxStringResultSize = 4096,
            MaxNativeBlockTimeoutSeconds = 30,
            MaxNativeBlockRetries = 1,
        },
        Process = new ProcessPolicySection { AllowedDockerImages = ["registry.example/etl:1"] },
        RemoteExecution = new RemoteExecutionPolicySection { Mode = RemoteExecutionMode.AllowedHosts, AllowedHosts = ["db.example.com"] },
        MutationGuardrails = new MutationGuardrailPolicySection { RequireRemoteAuditForMutations = true, RequireSpillEncryption = true },
        Cryptography = new CryptographyPolicySection { ForbidLegacyAlgorithms = true, RequirePgpIntegrity = true },
        SecurityEvents = new SecurityEventPolicySection
        {
            CollectorEndpoint = "https://collector.example/events",
            FailClosedMaxTerminalFailures = 1,
            FailClosedMaxOldestEventSeconds = 60,
            FailClosedMaxPendingEvents = 10,
            FailClosedMaxOutboxBytes = 1024,
        },
        SaasOnboarding = new SaasOnboardingAuthorizationPolicySection { Enabled = true, TenantId = "t", PortalHost = "p.example" },
        SaasUpgrade = new SaasUpgradeAuthorizationPolicySection { Enabled = true, TenantId = "t" },
        SaasDeletion = new SaasDeletionAuthorizationPolicySection { Enabled = true, TenantId = "t" },
    };

    private static EffectiveEnterprisePolicy Parent(string status = "Live", DateTimeOffset? offlineDeadline = null, DateTimeOffset? expires = null)
    {
        var document = MaximalDocument();
        return new EffectiveEnterprisePolicy(true, true, status, "v9", "authority", Now.AddHours(-1), expires ?? Now.AddDays(1), Now,
            document, EnterprisePolicyConfiguration.Flatten(document.ToPolicyValues()))
        {
            OfflineDeadlineUtc = offlineDeadline,
        };
    }

    private static ExecutionPolicySnapshot Capture(EffectiveEnterprisePolicy policy) =>
        ExecutionPolicySnapshot.Capture(policy, "worker", ScriptExecutionMode.Scheduled, "script-hash");

    [Fact]
    public void EveryGovernedKeyIsIncludedOrExcludedButNeverBoth()
    {
        var registryKeys = GovernancePolicyRegistry.CreateDefault().Definitions.Select(d => d.Key);
        var emittedKeys = MaximalDocument().ToPolicyValues().Keys;
        var unclassified = registryKeys.Concat(emittedKeys).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(key => !WorkerPolicyProjector.IsClassified(key)).ToArray();
        var both = WorkerPolicyProjector.IncludedKeys.Keys.Where(WorkerPolicyProjector.IsExcluded).ToArray();

        Assert.True(unclassified.Length == 0, "Classify for the worker view (include with its consumer, or exclude with a reason): " + string.Join(", ", unclassified));
        Assert.Empty(both);
    }

    [Fact]
    public void TheViewCarriesEveryIncludedValueAndNoExcludedOne()
    {
        var parent = Parent();
        var view = WorkerPolicyProjector.Project(parent);

        foreach (var (key, value) in parent.ConfigurationValues)
        {
            if (WorkerPolicyProjector.IsExcluded(key))
                Assert.False(view.ConfigurationValues.ContainsKey(key), key);
            else
                Assert.Equal(value, view.ConfigurationValues[key]);
        }
        Assert.Equal("10", view.ConfigurationValues["SecurityEvents:FailClosedMaxPendingEvents"]);
        Assert.Equal("10.99.0.0/16", view.ConfigurationValues["Security:DeniedEgressRanges:0"]);
        Assert.DoesNotContain(view.ConfigurationValues.Keys, k => k.StartsWith("SaaS:", StringComparison.OrdinalIgnoreCase));
        Assert.False(view.ConfigurationValues.ContainsKey("SecurityEvents:CollectorEndpoint"));
    }

    [Fact]
    public void AnUnclassifiedValueIsCarriedRatherThanDropped()
    {
        var parent = Parent() with
        {
            ConfigurationValues = new Dictionary<string, string?>(Parent().ConfigurationValues, StringComparer.OrdinalIgnoreCase)
            {
                ["Security:SomeFutureCeiling"] = "5",
            },
        };

        Assert.Equal("5", WorkerPolicyProjector.Project(parent).ConfigurationValues["Security:SomeFutureCeiling"]);
    }

    [Theory]
    [InlineData("Live")]
    [InlineData("Cached")]
    public void StateTimesAndHashAreCarriedExactly(string status)
    {
        var lapseAt = status == "Cached" ? Now.AddHours(2) : (DateTimeOffset?)null;
        var parent = Parent(status, lapseAt);
        var view = WorkerPolicyProjector.Project(parent);

        Assert.True(view.IsWorkerView);
        Assert.Null(view.Document);
        Assert.Equal((parent.IsEnrolled, parent.IsAvailable, parent.Status, parent.PolicyVersion, parent.IssuedAtUtc, parent.ExpiresAtUtc),
            (view.IsEnrolled, view.IsAvailable, view.Status, view.PolicyVersion, view.IssuedAtUtc, view.ExpiresAtUtc));
        Assert.Equal(lapseAt, view.OfflineDeadlineUtc);
        Assert.Equal(Capture(parent).PolicyHash, view.PolicyHash);
        Assert.NotNull(view.PolicyHash);
    }

    [Fact]
    public void EnrolledUnavailableStaysUnavailableAndIsDeniedAtTheBoundary()
    {
        var parent = new EffectiveEnterprisePolicy(true, false, "Unavailable", null, null, null, null, Now, null,
            new Dictionary<string, string?>(), "unreachable");
        var view = WorkerPolicyProjector.Project(parent);

        Assert.Equal((true, false, "Unavailable"), (view.IsEnrolled, view.IsAvailable, view.Status));
        var freshness = Capture(view).GetFreshness(view);
        Assert.False(freshness.CanContinue);
    }

    [Fact]
    public void StandaloneStaysStandalone()
    {
        var view = WorkerPolicyProjector.Project(EffectiveEnterprisePolicy.Standalone);

        Assert.Equal((false, false, "Standalone"), (view.IsEnrolled, view.IsAvailable, view.Status));
        Assert.True(Capture(view).GetFreshness(view).CanContinue);
    }

    [Fact]
    public void AViewWithoutADocumentIsNotReadAsAChangedPolicy()
    {
        var view = WorkerPolicyProjector.Project(Parent());
        var snapshot = Capture(view);

        var freshness = snapshot.GetFreshness(view);

        Assert.True(freshness.CanContinue);
        Assert.False(freshness.CurrentPolicyChanged);
        Assert.Equal(Capture(Parent()).PolicyHash, snapshot.PolicyHash);
    }

    [Fact]
    public void AWorkerViewLapsesAtItsOfflineDeadlineBeforeItsSignedExpiry()
    {
        var lapseAt = Now.AddMinutes(5);
        var view = WorkerPolicyProjector.Project(Parent("Cached", lapseAt, expires: Now.AddDays(3)));
        var snapshot = Capture(view);

        Assert.True(snapshot.GetFreshness(view, lapseAt.AddSeconds(-1)).CanContinue);
        var lapsed = snapshot.GetFreshness(view, lapseAt.AddSeconds(1));
        Assert.False(lapsed.CanContinue);
        Assert.Contains("offline", lapsed.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheCapturedAndTheCurrentViewEachLapseAtTheirOwnDeadline()
    {
        var lapseAt = Now.AddMinutes(5);
        var lapsing = WorkerPolicyProjector.Project(Parent("Cached", lapseAt, expires: Now.AddDays(3)));
        var fresh = WorkerPolicyProjector.Project(Parent("Live", expires: Now.AddDays(3)));
        var after = lapseAt.AddSeconds(1);

        // The run's captured view lapsed, though the current one is fresh: the run stops.
        var captured = Capture(lapsing).GetFreshness(fresh, after);
        Assert.False(captured.CanContinue);
        Assert.False(captured.CurrentPolicyChanged);

        // The current view lapsed, though the run captured a fresh one: the run stops too.
        var current = Capture(fresh).GetFreshness(lapsing, after);
        Assert.False(current.CanContinue);
        Assert.True(current.CurrentPolicyChanged);
    }

    [Fact]
    public void AParentsOwnFreshnessIgnoresTheOfflineDeadline()
    {
        // Dormancy: the parent's behaviour is unchanged; only a projected worker view enforces the deadline.
        var lapseAt = Now.AddMinutes(5);
        var parent = Parent("Cached", lapseAt, expires: Now.AddDays(3));

        Assert.True(Capture(parent).GetFreshness(parent, lapseAt.AddSeconds(1)).CanContinue);
    }

    [Fact]
    public void AViewIsProjectedOnceAndAnAvailablePolicyNeedsAHash()
    {
        var view = WorkerPolicyProjector.Project(Parent());
        Assert.Throws<InvalidOperationException>(() => WorkerPolicyProjector.Project(view));

        var hashless = Parent() with { Document = null, PolicyHash = null };
        Assert.Throws<InvalidOperationException>(() => WorkerPolicyProjector.Project(hashless));
    }

    [Fact]
    public void TheInstalledViewDrivesTheEgressFenceAndTheConnectorAddressCheck()
    {
        var view = WorkerPolicyProjector.Project(Parent());
        try
        {
            EnterprisePolicyRuntime.InstallFrozenWorkerView(view);

            Assert.Throws<ETL_SQL.Services.SecurityException>(() => InfrastructureEgressFence.EnforceHost("10.99.1.2"));
            Assert.Throws<ETL_SQL.Services.SecurityException>(() =>
                ConnectorPolicyAuthorizer.EnforceResolvedAddress("db.example.com", IPAddress.Parse("192.168.10.10")));
            ConnectorPolicyAuthorizer.EnforceResolvedAddress("db.example.com", IPAddress.Parse("93.184.216.34"));
        }
        finally
        {
            EnterprisePolicyRuntime.ResetFrozenWorkerViewForTests();
        }
    }

    [Fact]
    public void ASnapshotCapturedFromTheViewCarriesTheFilesystemValues()
    {
        // FileSystemPolicyAuthorizer reads the captured snapshot's governed values at each boundary.
        var view = WorkerPolicyProjector.Project(Parent());
        var snapshot = Capture(view);

        Assert.True(snapshot.IsWorkerView);
        Assert.Equal(Path.GetTempPath(), snapshot.GovernedValues["Security:EnterpriseApprovedRoots:0"]);
        Assert.Equal(".csv", snapshot.GovernedValues["Security:AllowedWriteExtensions:0"]);
    }
}
