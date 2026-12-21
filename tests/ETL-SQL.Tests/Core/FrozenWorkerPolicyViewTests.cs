using System.Net.Http;
using ETL_SQL.Core.Governance;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Tests.Core;

/// <summary>
/// durable dispatch PA, P5 (Q-P1): a job worker has one enterprise policy view, installed once from what its parent
/// supplied. Configuration and static consumers see the same object; nothing in the worker can fetch, refresh
/// or replace it. Every test leaves frozen mode in <c>finally</c>, because the policy runtime is process-wide.
/// </summary>
public sealed class FrozenWorkerPolicyViewTests
{
    private static EffectiveEnterprisePolicy View(string version = "v7") => new(
        IsEnrolled: true,
        IsAvailable: true,
        Status: "Live",
        PolicyVersion: version,
        Source: "parent",
        IssuedAtUtc: null,
        ExpiresAtUtc: null,
        LoadedAtUtc: null,
        Document: null,
        ConfigurationValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Connectors:AllowedTypes:0"] = "MSSQL",
            ["Security:MaxParallelDegree"] = "2",
        });

    [Fact]
    public void TheInstalledViewIsCurrentAndTheConfigurationLayerUsesThatSameObject()
    {
        var view = View();
        try
        {
            EnterprisePolicyRuntime.InstallFrozenWorkerView(view);

            Assert.True(EnterprisePolicyRuntime.IsFrozenWorkerView);
            Assert.Same(view, EnterprisePolicyRuntime.Current);
            var configuration = new ConfigurationBuilder().AddEnterprisePolicy().Build();
            Assert.Equal("MSSQL", configuration["Connectors:AllowedTypes:0"]);
            Assert.Equal("2", configuration["Security:MaxParallelDegree"]);
            var provider = Assert.IsType<EnterprisePolicyConfigurationProvider>(Assert.Single(configuration.Providers));
            Assert.False(provider.IsSubscribed);
        }
        finally
        {
            EnterprisePolicyRuntime.ResetFrozenWorkerViewForTests();
        }
    }

    [Fact]
    public void ConfigurationFromAnyOtherPolicyIsRefused()
    {
        try
        {
            EnterprisePolicyRuntime.InstallFrozenWorkerView(View());

            Assert.Throws<InvalidOperationException>(() => new ConfigurationBuilder().AddEnterprisePolicy(View("other")));
            Assert.Throws<InvalidOperationException>(() => new ConfigurationBuilder().AddEnterprisePolicy(EffectiveEnterprisePolicy.Standalone));
        }
        finally
        {
            EnterprisePolicyRuntime.ResetFrozenWorkerViewForTests();
        }
    }

    [Fact]
    public async Task MachineInitializationRefreshAndChangeAreRefusedAndNoChangeIsRaised()
    {
        var view = View();
        var raised = 0;
        void OnChanged(EffectiveEnterprisePolicy _) => raised++;
        var factoryCalls = 0;
        EnterprisePolicyRuntime.PolicyChanged += OnChanged;
        try
        {
            EnterprisePolicyRuntime.InstallFrozenWorkerView(view);

            Assert.Throws<InvalidOperationException>(() => EnterprisePolicyRuntime.SetCurrent(View("refreshed")));
            Assert.Throws<InvalidOperationException>(() => EnterprisePolicyRuntime.ApplyIfCurrent(view, () => { }));
            // Refused before anything machine-side runs (enrollment read, outbox, transport), not later at SetCurrent.
            var initialization = await Assert.ThrowsAsync<InvalidOperationException>(() => EnterprisePolicyRuntime.InitializeFromMachineAsync(
                new EnterpriseEnrollmentStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "enrollment.json")),
                _ => { factoryCalls++; return new HttpClient(); }));
            Assert.Contains("machine policy initialization", initialization.Message, StringComparison.Ordinal);
            Assert.Throws<InvalidOperationException>(() => EnterprisePolicyRuntime.InstallFrozenWorkerView(View("second")));

            Assert.Same(view, EnterprisePolicyRuntime.Current);
            Assert.Equal(0, raised);
            Assert.Equal(0, factoryCalls);
        }
        finally
        {
            EnterprisePolicyRuntime.PolicyChanged -= OnChanged;
            EnterprisePolicyRuntime.ResetFrozenWorkerViewForTests();
        }
    }

    /// <summary>Positive control: outside a worker, the parent's refresh path is unchanged.</summary>
    [Fact]
    public void OutsideAWorkerRefreshStillReplacesThePolicyAndReloadsConfiguration()
    {
        var before = EnterprisePolicyRuntime.Current;
        try
        {
            Assert.False(EnterprisePolicyRuntime.IsFrozenWorkerView);
            var configuration = new ConfigurationBuilder().AddEnterprisePolicy(EnterprisePolicyRuntime.SetCurrent(View("v1"))).Build();
            var provider = Assert.IsType<EnterprisePolicyConfigurationProvider>(Assert.Single(configuration.Providers));
            Assert.True(provider.IsSubscribed);

            var refreshed = new EffectiveEnterprisePolicy(true, true, "Live", "v2", "parent", null, null, null, null,
                new Dictionary<string, string?> { ["Security:MaxParallelDegree"] = "9" });
            EnterprisePolicyRuntime.SetCurrent(refreshed);

            Assert.Equal("9", configuration["Security:MaxParallelDegree"]);
            (provider as IDisposable)?.Dispose();
        }
        finally
        {
            EnterprisePolicyRuntime.SetCurrent(before);
        }
    }
}
