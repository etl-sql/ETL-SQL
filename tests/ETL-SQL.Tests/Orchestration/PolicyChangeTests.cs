using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Scheduling;

namespace ETL_SQL.Tests.Orchestration;

public sealed class PolicyChangeTests
{
    private static readonly PolicyChange Change = new(DateTimeOffset.UnixEpoch, true, false, false);
    private static EffectiveEnterprisePolicy View(string key, params string[] values) =>
        new(true, true, "Live", "v", null, DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue, null, null,
            values.Select((value, index) => (value, index)).ToDictionary(
                item => values.Length == 1 ? key : $"{key}:{item.index}", item => (string?)item.value));

    public static IEnumerable<object[]> Rules()
    {
        foreach (var key in WorkerPolicyProjector.IncludedKeys.Keys)
        {
            (string loose, string tight) = key switch
            {
                "Security:PathProtectionMode" => ("Restricted", "Defined"),
                "Security:RemoteExecutionMode" => ("TrustedOrchestrator", "Disabled"),
                "Engine:AllowPlaintextSecrets" => ("true", "false"),
                "Security:DeniedEgressRanges" => ("a", "a,b"),
                "Secrets:Provider" => ("Environment", "OsSecretStore"),
                _ when key.Contains("Max", StringComparison.Ordinal) => ("100", "9"),
                _ when key.Contains("Allowed", StringComparison.Ordinal)
                    || key is "Security:EnterpriseApprovedRoots" or "Security:EgressFenceExemptions" => ("a,b", "a"),
                _ => ("false", "true")
            };
            yield return [key, loose, tight];
        }
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void ComparesEachProjectedField(string key, string loose, string tight)
    {
        var prior = View(key, loose.Split(','));
        var next = View(key.ToLowerInvariant(), tight.Split(','));
        Assert.True(Change.IsCritical(prior, next));
        Assert.Equal(key == "Secrets:Provider", Change.IsCritical(next, prior));
        Assert.False(Change.IsCritical(prior, prior));
        Assert.False(Change.IsCritical(next, next));
    }

    [Theory]
    [InlineData("Security:RemoteExecutionMode", "AllowedHosts", "TrustedOrchestrator")]
    [InlineData("Secrets:Provider", "OsSecretStore", "HttpsVault")]
    [InlineData("Secrets:Provider", "Environment", "HttpsVault")]
    public void ReplacingAnAuthorityFencesTheOldViewInEitherDirection(string key, string first, string second)
    {
        Assert.True(Change.IsCritical(View(key, first), View(key, second)));
        Assert.True(Change.IsCritical(View(key, second), View(key, first)));
        Assert.False(Change.IsCritical(View(key, first), View(key, first.ToUpperInvariant())));
    }

    [Fact]
    public void ProviderOmissionDoesNotProveTheEffectiveProvider()
    {
        const string key = "Secrets:Provider";
        var omitted = View(key);
        var selected = View(key, "Environment");
        Assert.True(Change.IsCritical(omitted, selected));
        Assert.True(Change.IsCritical(selected, omitted));
        Assert.False(Change.IsCritical(omitted, omitted));
    }

    [Fact]
    public void RemoteModeWideningFromDisabledDoesNotFence()
    {
        const string key = "Security:RemoteExecutionMode";
        Assert.False(Change.IsCritical(View(key, "Disabled"), View(key, "AllowedHosts")));
        Assert.True(Change.IsCritical(View(key, "AllowedHosts"), View(key, "Disabled")));
    }

    [Fact]
    public void StatusAndTimeApplyEvenWithoutValueChanges()
    {
        var prior = View("unused");
        var unavailable = prior with { IsAvailable = false, Status = "Unavailable" };
        Assert.True(Change.IsCritical(prior, unavailable));
        Assert.False((Change with { FailClosed = false }).IsCritical(prior, unavailable));
        Assert.True((Change with { Revoked = true }).IsCritical(prior, prior));
        Assert.True((Change with { FailedClosed = true }).IsCritical(prior, prior));
        Assert.True(Change.IsCritical(prior with { ExpiresAtUtc = Change.ObservedAt }, prior));
        Assert.True(Change.IsCritical(prior, prior with { OfflineDeadlineUtc = Change.ObservedAt }));
    }

    [Fact]
    public void RootComparisonPreservesPathWhitespace()
    {
        var path = Path.Combine(Path.GetTempPath(), "approved");
        var first = View("Security:EnterpriseApprovedRoots:0", path);
        var second = View("security:enterpriseapprovedroots:0", path + " ");
        Assert.True(Change.IsCritical(first, second));
        Assert.True(Change.IsCritical(second, first));
    }

    [Theory]
    [InlineData("Security:AllowedDockerImages", true)]
    [InlineData("Security:EgressFenceExemptions", true)]
    [InlineData("Security:AllowedEnvVars", true)]
    [InlineData("Security:AllowedExecutionModes", false)]
    [InlineData("Security:EnterpriseApprovedRoots", false)]
    [InlineData("Security:AllowedWriteExtensions", false)]
    [InlineData("Connectors:AllowedTypes", false)]
    public void EmptyListUsesConsumerSemantics(string key, bool emptyDenies)
    {
        var empty = View(key);
        var list = View(key + ":0", "a");
        Assert.Equal(emptyDenies, Change.IsCritical(list, empty));
        Assert.Equal(!emptyDenies, Change.IsCritical(empty, list));
    }
}
