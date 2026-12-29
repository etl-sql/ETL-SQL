using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.CredentialAdmission;

/// <summary>
/// Catalog entries without an access list are never silently shared with hosted jobs. The parent
/// decides per run (Deny unless configured; SingleTenantOnly only in a verified single trust domain;
/// Listed only for grants naming the entry and the run's scope) and the worker's catalog enforces it.
/// </summary>
public sealed class LegacyCatalogAdmissionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private const string Unscoped = "_unscoped";
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";

    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        var map = new Dictionary<string, string?>();
        foreach (var (key, value) in values) map[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(map).Build();
    }

    /// <summary>A complete, valid SingleTrusted declaration for a Solo host (legacy authorization, no tenants).</summary>
    private static (string, string?)[] SoloDeclaration(params (string, string?)[] overrides)
    {
        var values = new Dictionary<string, string?>
        {
            [LegacyCatalogAdmissionPolicy.ModePath] = "SingleTenantOnly",
            [TrustDomain.ModePath] = "SingleTrusted",
            [TrustDomain.CustodianPath] = "ops-custodian",
            [TrustDomain.ScopePath] = Unscoped,
            [TrustDomain.ExpiresPath] = "2027-01-31T00:00:00Z",
            ["Orchestrator:RequireFederatedIdentity"] = "false",
        };
        foreach (var (key, value) in overrides) values[key] = value;
        var list = new List<(string, string?)>();
        foreach (var pair in values) list.Add((pair.Key, pair.Value));
        return list.ToArray();
    }

    private static LegacyCatalogAdmission Decide(IConfiguration configuration, string partition = Unscoped) =>
        LegacyCatalogAdmissionPolicy.Decide(configuration, partition, Now).Admission;

    // ── the worker's catalog enforces the decision ─────────────────────────────────────────────

    private static async Task<LocalConnectionCatalogProvider> SeededCatalogAsync(string root, LegacyCatalogAdmission? admission)
    {
        var writer = new LocalConnectionCatalogProvider(root, LocalVaultProtectionScope.CurrentUser);
        await writer.StoreAsync(new SharedConnectionDefinition(
            "legacy_wh", "POSTGRES", null, new Dictionary<string, string> { ["HOST"] = "pg01" }, false));
        await writer.StoreAsync(new SharedConnectionDefinition(
            "other_wh", "POSTGRES", null, new Dictionary<string, string> { ["HOST"] = "pg02" }, false));
        await writer.StoreAsync(new SharedConnectionDefinition(
            "owned_wh", "POSTGRES", null, new Dictionary<string, string> { ["HOST"] = "pg03" }, false,
            OwnerPrincipal: "alice"));
        return new LocalConnectionCatalogProvider(root, LocalVaultProtectionScope.CurrentUser, legacyAdmission: admission);
    }

    private static string TempRoot() => Path.Combine(Path.GetTempPath(), $"etl-legacy-admission-{Guid.NewGuid():N}");

    [Fact]
    public async Task ADeniedWorkerCatalogRefusesAnEntryWithoutAnAccessList_AndNamesIt()
    {
        var root = TempRoot();
        try
        {
            var catalog = await SeededCatalogAsync(root, LegacyCatalogAdmission.Deny);
            var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => catalog.ResolveAsync("legacy_wh"));
            Assert.Contains("'legacy_wh'", error.Message);
            Assert.Contains("Governance:Connections:LegacyUnrestricted", error.Message);
            Assert.DoesNotContain("pg01", error.Message);

            // An entry with an access list is decided by its list, exactly as before.
            var owner = new ExecutionIdentity { EffectiveUser = "alice", RealUser = "alice", IsAdmin = false };
            Assert.Equal("pg03", (await catalog.ResolveAsync("owned_wh", owner)).Options["HOST"]);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AListedWorkerCatalogResolvesOnlyTheListedEntry()
    {
        var root = TempRoot();
        try
        {
            var catalog = await SeededCatalogAsync(root, LegacyCatalogAdmission.Listed(["LEGACY_WH"]));
            Assert.Equal("pg01", (await catalog.ResolveAsync("legacy_wh")).Options["HOST"]);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => catalog.ResolveAsync("other_wh"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ServiceAndAllCatalogsResolveEntriesWithoutAnAccessList()
    {
        var root = TempRoot();
        try
        {
            Assert.Equal("pg02", (await (await SeededCatalogAsync(root, null)).ResolveAsync("other_wh")).Options["HOST"]);
            Assert.Equal("pg02", (await new LocalConnectionCatalogProvider(root, LocalVaultProtectionScope.CurrentUser,
                legacyAdmission: LegacyCatalogAdmission.All).ResolveAsync("other_wh")).Options["HOST"]);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ── the transported decision ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("deny")]
    [InlineData("ALL")]
    [InlineData("All")]
    [InlineData("allow")]
    [InlineData("listed:")]
    [InlineData("listed:a,")]
    [InlineData("listed:a,../b")]
    [InlineData("listed:*")]
    [InlineData("listed:a b")]
    [InlineData("Listed:a")]
    public void AnythingButADecisionAdmitsNothing(string? value)
    {
        var admission = LegacyCatalogAdmission.Parse(value);
        Assert.False(admission.AdmitsAll);
        Assert.Empty(admission.ListedAliases);
        Assert.False(admission.Admits("a"));
        Assert.Equal("deny", admission.Serialize());
    }

    [Fact]
    public void DecisionsRoundTrip()
    {
        Assert.True(LegacyCatalogAdmission.Parse("all").AdmitsAll);
        var listed = LegacyCatalogAdmission.Parse(LegacyCatalogAdmission.Listed(["wh_b", "wh-a"]).Serialize());
        Assert.Equal("listed:wh-a,wh_b", listed.Serialize());
        Assert.True(listed.Admits("WH-A"));
        Assert.False(listed.Admits("wh_c"));
    }

    [Fact]
    public void AJobWorkerCompositionWithoutADecisionAdmitsNothing_AndAServiceIsUnchanged()
    {
        Func<string, string?> worker = name => name == WorkerConfigurationBoundary.WorkerMarkerEnvironmentName ? "1" : null;
        var none = DependencyInjectionExtensions.BuildConnectionCatalogOptions(Config(), worker);
        Assert.NotNull(none.LegacyAdmission);
        Assert.False(none.LegacyAdmission!.Admits("legacy_wh"));

        var listed = DependencyInjectionExtensions.BuildConnectionCatalogOptions(
            Config((LegacyCatalogAdmission.ConfigurationPath, "listed:legacy_wh")), worker);
        Assert.True(listed.LegacyAdmission!.Admits("legacy_wh"));

        var service = DependencyInjectionExtensions.BuildConnectionCatalogOptions(
            Config((LegacyCatalogAdmission.ConfigurationPath, "deny")), _ => null);
        Assert.Null(service.LegacyAdmission);
    }

    // ── the parent's decision: modes ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("Deny")]
    [InlineData("deny")]
    [InlineData("Allow")]
    [InlineData("Unrestricted")]
    [InlineData("SingleTenant")]
    public void HostedRunsAdmitNothingUnlessAModeSaysOtherwise(string? mode)
    {
        var configuration = Config(SoloDeclaration((LegacyCatalogAdmissionPolicy.ModePath, mode)));
        Assert.Equal("deny", Decide(configuration).Serialize());
    }

    [Fact]
    public void AnUnknownModeIsReported()
    {
        var decision = LegacyCatalogAdmissionPolicy.Decide(
            Config((LegacyCatalogAdmissionPolicy.ModePath, "Allow")), Unscoped, Now);
        Assert.Equal(LegacyCatalogAdmissionPolicy.Reasons.ModeInvalid, decision.Reason);
    }

    [Fact]
    public void SingleTenantOnlyAdmitsAllInAVerifiedSingleTrustDomain_UntilItsExpiry()
    {
        var decision = LegacyCatalogAdmissionPolicy.Decide(Config(SoloDeclaration()), Unscoped, Now);
        Assert.True(decision.Admission.AdmitsAll);
        Assert.Null(decision.Reason);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero), decision.ReevaluateAt);
    }

    [Fact]
    public void SingleTenantOnlyOnADedicatedHostAdmitsOnlyItsTenant()
    {
        var configuration = Config(SoloDeclaration(
            ("Orchestrator:RequireFederatedIdentity", null),
            ("Orchestrator:TenantId", TenantA),
            (TrustDomain.ScopePath, TenantA)));
        Assert.True(Decide(configuration, TenantA).AdmitsAll);
        Assert.Equal("deny", Decide(configuration, TenantB).Serialize());
        Assert.Equal("deny", Decide(configuration, Unscoped).Serialize());
    }

    public static TheoryData<string, string?, string> UnverifiedDeclarations() => new()
    {
        { TrustDomain.ModePath, null, TrustDomain.Reasons.Shared },
        { TrustDomain.ModePath, "Shared", TrustDomain.Reasons.Shared },
        { TrustDomain.ModePath, "Trusted", TrustDomain.Reasons.ModeInvalid },
        { TrustDomain.CustodianPath, null, TrustDomain.Reasons.CustodianMissing },
        { TrustDomain.CustodianPath, "  ", TrustDomain.Reasons.CustodianMissing },
        { TrustDomain.ScopePath, null, TrustDomain.Reasons.ScopeInvalid },
        { TrustDomain.ScopePath, "*", TrustDomain.Reasons.ScopeInvalid },
        { TrustDomain.ScopePath, "Tenant-A", TrustDomain.Reasons.ScopeInvalid },
        { TrustDomain.ExpiresPath, null, TrustDomain.Reasons.ExpiryInvalid },
        { TrustDomain.ExpiresPath, "next year", TrustDomain.Reasons.ExpiryInvalid },
        { TrustDomain.ExpiresPath, "2027-01-31T00:00:00", TrustDomain.Reasons.ExpiryInvalid },
        { TrustDomain.ExpiresPath, "2026-12-14T12:00:00Z", TrustDomain.Reasons.Expired },
        { TrustDomain.ExpiresPath, "2026-12-01T00:00:00+00:00", TrustDomain.Reasons.Expired },
        { "Orchestrator:RequireFederatedIdentity", null, TrustDomain.Reasons.MultiplePartitionsPossible },
        { "Orchestrator:RequireFederatedIdentity", "true", TrustDomain.Reasons.MultiplePartitionsPossible },
        { "Orchestrator:TenantId", TenantA, TrustDomain.Reasons.HostTenancyMismatch },
        { "Portal:SharedTenancy:Enabled", "true", TrustDomain.Reasons.SharedTenancyEnabled },
        { "SaaS:Onboarding:TenantId", TenantB, TrustDomain.Reasons.SharedTenancyEnabled },
        { "Orchestration:SandboxExecution:Enabled", "true", TrustDomain.Reasons.IsolationTierClaimed },
        { "Orchestration:SandboxExecution:Profiles:p1:IsolationTier", "Hardened", TrustDomain.Reasons.IsolationTierClaimed },
        { "Orchestration:SandboxExecution:Profiles:p1:IsolationTier", "dedicated", TrustDomain.Reasons.IsolationTierClaimed },
    };

    [Theory]
    [MemberData(nameof(UnverifiedDeclarations))]
    public void SingleTenantOnlyAdmitsNothingWhenTheTrustDomainDoesNotVerify(string key, string? value, string reason)
    {
        var decision = LegacyCatalogAdmissionPolicy.Decide(Config(SoloDeclaration((key, value))), Unscoped, Now);
        Assert.Equal("deny", decision.Admission.Serialize());
        Assert.Equal(reason, decision.Reason);
        Assert.Null(decision.ReevaluateAt);
    }

    [Fact]
    public void ARunOutsideTheDeclaredScopeIsNotInTheTrustDomain()
    {
        var verdict = TrustDomain.Evaluate(Config(SoloDeclaration()), TenantA, Now);
        Assert.False(verdict.IsSingleTrusted);
        Assert.Equal(TrustDomain.Reasons.RunOutsideScope, verdict.Reason);
    }

    [Fact]
    public void TheTrustDomainLapsesAtExpiryWithoutAConfigurationChange()
    {
        var configuration = Config(SoloDeclaration());
        var verdict = TrustDomain.Evaluate(configuration, Unscoped, Now);
        Assert.True(verdict.IsSingleTrusted);
        Assert.False(TrustDomain.Evaluate(configuration, Unscoped, verdict.ReevaluateAt!.Value).IsSingleTrusted);
        Assert.True(TrustDomain.Evaluate(configuration, Unscoped, verdict.ReevaluateAt.Value.AddTicks(-1)).IsSingleTrusted);
    }

    // ── the parent's decision: Listed ────────────────────────────────────────────────────────

    private static (string, string?)[] Grants(params (string? Alias, string? Scope)[] grants)
    {
        var values = new List<(string, string?)> { (LegacyCatalogAdmissionPolicy.ModePath, "Listed") };
        for (var i = 0; i < grants.Length; i++)
        {
            if (grants[i].Alias is not null)
                values.Add(($"{LegacyCatalogAdmissionPolicy.GrantsPath}:{i}:Alias", grants[i].Alias));
            if (grants[i].Scope is not null)
                values.Add(($"{LegacyCatalogAdmissionPolicy.GrantsPath}:{i}:Scope", grants[i].Scope));
        }
        return values.ToArray();
    }

    [Fact]
    public void ListedAdmitsTheGrantsForTheRunsScopeOnly()
    {
        var configuration = Config(Grants(("wh_a", TenantA), ("wh_shared", TenantA), ("wh_b", TenantB), ("wh_solo", Unscoped)));
        Assert.Equal("listed:wh_a,wh_shared", Decide(configuration, TenantA).Serialize());
        Assert.Equal("listed:wh_b", Decide(configuration, TenantB).Serialize());
        Assert.Equal("listed:wh_solo", Decide(configuration, Unscoped).Serialize());
        Assert.Equal("deny", Decide(configuration, "tenant-c").Serialize());
    }

    [Fact]
    public void ListedNeedsNoTrustDeclaration_AndNoGrantsAdmitNothing()
    {
        Assert.Equal("listed:wh_a", Decide(Config(Grants(("wh_a", TenantA))), TenantA).Serialize());
        Assert.Equal("deny", Decide(Config(Grants()), TenantA).Serialize());
    }

    public static TheoryData<string?, string?> AmbiguousGrants() => new()
    {
        { null, TenantA },
        { "wh_a", null },
        { "", TenantA },
        { "*", TenantA },
        { "wh/a", TenantA },
        { "..", TenantA },
        { "wh_a", "*" },
        { "wh_a", "" },
        { "wh_a", "Tenant-A" },
        { "WH_OK", TenantA },
    };

    [Theory]
    [MemberData(nameof(AmbiguousGrants))]
    public void OneMalformedOrAmbiguousGrantVoidsTheWholeList(string? alias, string? scope)
    {
        // The second grant duplicates the first, case aside, when the alias is "WH_OK".
        var configuration = Config(Grants(("wh_ok", TenantA), (alias, scope)));
        var decision = LegacyCatalogAdmissionPolicy.Decide(configuration, TenantA, Now);
        Assert.Equal("deny", decision.Admission.Serialize());
        Assert.Equal(LegacyCatalogAdmissionPolicy.Reasons.GrantsInvalid, decision.Reason);
    }

    [Fact]
    public void AGrantWithAnExtraOrNestedFieldVoidsTheList()
    {
        var extra = Config([.. Grants(("wh_a", TenantA)), ($"{LegacyCatalogAdmissionPolicy.GrantsPath}:0:Note", "x")]);
        var scalar = Config([.. Grants(("wh_a", TenantA)), ($"{LegacyCatalogAdmissionPolicy.GrantsPath}:1", "wh_b")]);
        var nested = Config([.. Grants(("wh_a", TenantA)), ($"{LegacyCatalogAdmissionPolicy.GrantsPath}:0:Scope:x", "y")]);
        Assert.Equal("deny", Decide(extra, TenantA).Serialize());
        Assert.Equal("deny", Decide(scalar, TenantA).Serialize());
        Assert.Equal("deny", Decide(nested, TenantA).Serialize());
    }

    // ── both transports carry the parent's decision ──────────────────────────────────────────

    private static ProcessJobExecutor Executor(IConfiguration configuration, string tempDir) => new(
        Options.Create(new ProcessJobExecutorOptions()),
        new ChildProcessTracker(NullLogger<ChildProcessTracker>.Instance, Path.Combine(tempDir, "child-pids.json")),
        NullLogger<ProcessJobExecutor>.Instance,
        configuration);

    [Fact]
    public void TheChildEnvironmentCarriesThePartitionsDecision()
    {
        var tempDir = TempRoot();
        Directory.CreateDirectory(tempDir);
        try
        {
            var configuration = Config([
                .. Grants(("wh_a", TenantA), ("wh_solo", Unscoped)),
                ("Session:Root", Path.Combine(tempDir, "sessions")),
            ]);
            var executor = Executor(configuration, tempDir);
            Assert.Equal("listed:wh_solo", executor.BuildChildHostEnvironment(Unscoped, Now)["Governance__Connections__LegacyAdmission"]);
            Assert.Equal("listed:wh_a", executor.BuildChildHostEnvironment(TenantA, Now)["Governance__Connections__LegacyAdmission"]);

            var unset = Executor(Config(("Session:Root", Path.Combine(tempDir, "sessions"))), tempDir);
            Assert.Equal("deny", unset.BuildChildHostEnvironment(Unscoped, Now)["Governance__Connections__LegacyAdmission"]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AWarmRunnerStartedBeforeTheDeclarationExpiredIsNeverUsedAfterIt()
    {
        // Warm runners are pooled by the environment decided at dispatch. Once the declaration
        // lapses, the next dispatch decides Deny, so it draws from a different pool and a runner
        // started under the earlier admission is never handed another job.
        var tempDir = TempRoot();
        Directory.CreateDirectory(tempDir);
        try
        {
            var executor = Executor(Config([.. SoloDeclaration(), ("Session:Root", Path.Combine(tempDir, "sessions"))]), tempDir);
            var exe = Path.Combine(tempDir, "ETL-SQL.exe");
            var before = ProcessJobExecutor.BuildWarmRunnerPoolKey(
                Unscoped, exe, 2, 30, executor.BuildChildHostEnvironment(Unscoped, Now));
            var after = ProcessJobExecutor.BuildWarmRunnerPoolKey(
                Unscoped, exe, 2, 30, executor.BuildChildHostEnvironment(Unscoped, new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero)));
            Assert.NotEqual(before, after);
            Assert.Equal(before, ProcessJobExecutor.BuildWarmRunnerPoolKey(
                Unscoped, exe, 2, 30, executor.BuildChildHostEnvironment(Unscoped, Now.AddHours(1))));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TheChildEnvironmentDecisionFollowsTheDeclarationsExpiry()
    {
        var tempDir = TempRoot();
        Directory.CreateDirectory(tempDir);
        try
        {
            var executor = Executor(Config([.. SoloDeclaration(), ("Session:Root", Path.Combine(tempDir, "sessions"))]), tempDir);
            Assert.Equal("all", executor.BuildChildHostEnvironment(Unscoped, Now)["Governance__Connections__LegacyAdmission"]);
            Assert.Equal("deny", executor.BuildChildHostEnvironment(
                Unscoped, new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero))["Governance__Connections__LegacyAdmission"]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // ── a run inside the service obeys the same decision ─────────────────────────────────────

    [Fact]
    public async Task TheRunScopeAppliesToAServiceCatalog_FlowsIntoStartedWork_AndEnds()
    {
        var root = TempRoot();
        try
        {
            var catalog = await SeededCatalogAsync(root, null);
            using (LegacyCatalogAdmission.EnterRunScope(LegacyCatalogAdmission.Listed(["legacy_wh"])))
            {
                Assert.Equal("pg01", (await catalog.ResolveAsync("legacy_wh")).Options["HOST"]);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => catalog.ResolveAsync("other_wh"));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Task.Run(() => catalog.ResolveAsync("other_wh")));

                using (LegacyCatalogAdmission.EnterRunScope(LegacyCatalogAdmission.Deny))
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => catalog.ResolveAsync("legacy_wh"));
                Assert.Equal("pg01", (await catalog.ResolveAsync("legacy_wh")).Options["HOST"]);
            }

            Assert.Null(LegacyCatalogAdmission.RunScope);
            Assert.Equal("pg02", (await catalog.ResolveAsync("other_wh")).Options["HOST"]);

            // A worker's own decision is never widened by a scope.
            var worker = new LocalConnectionCatalogProvider(root, LocalVaultProtectionScope.CurrentUser,
                legacyAdmission: LegacyCatalogAdmission.Deny);
            using (LegacyCatalogAdmission.EnterRunScope(LegacyCatalogAdmission.All))
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => worker.ResolveAsync("other_wh"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<ScriptExecutionResult> RunInServiceAsync(string root, params (string Key, string? Value)[] extra)
    {
        var catalogRoot = Path.Combine(root, "catalog");
        await new LocalConnectionCatalogProvider(catalogRoot, LocalVaultProtectionScope.CurrentUser).StoreAsync(
            new SharedConnectionDefinition("legacy_csv", "CSV", Path.Combine(root, "in.csv"), new Dictionary<string, string>(), false));
        var values = new Dictionary<string, string?>
        {
            ["Orchestrator:DatabasePath"] = Path.Combine(root, "orch.db"),
            ["Session:Root"] = Path.Combine(root, "sessions"),
            ["Session:PersistenceDefault"] = "false",
            ["Governance:ConnectionCatalog:Provider"] = "Local",
            ["Governance:ConnectionCatalog:LocalRoot"] = catalogRoot,
            ["Governance:ConnectionCatalog:ProtectionScope"] = "CurrentUser",
        };
        foreach (var (key, value) in extra) values[key] = value;
        await using var provider = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(
            ETL_SQL.TestSupport.TrustedLocalHost.Declared(values));
        var executor = provider.GetRequiredService<IScriptExecutor>();
        try
        {
            return await executor.ExecuteTextAsync(
                "CREATE CONNECTION c AS CSV('SHARED:legacy_csv');\nSELECT 1 AS ok;", Guid.NewGuid().ToString("N"), jobName: "LegacyInService");
        }
        finally
        {
            await ((IAsyncDisposable)executor).DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task AJobRunInsideTheServiceIsRefusedAnEntryWithoutAnAccessListByDefault()
    {
        var root = TempRoot();
        Directory.CreateDirectory(root);
        try
        {
            var denied = await RunInServiceAsync(root);
            Assert.False(denied.Success);
            Assert.Contains("'legacy_csv' has no access list", denied.ErrorMessage);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AJobRunInsideTheServiceUsesAListedEntry()
    {
        var root = TempRoot();
        Directory.CreateDirectory(root);
        try
        {
            var listed = await RunInServiceAsync(root, [.. Grants(("legacy_csv", Unscoped))]);
            Assert.True(listed.Success, listed.ErrorMessage);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, "listed:wh_solo")]
    [InlineData(TenantA, "listed:wh_a")]
    [InlineData(TenantB, "deny")]
    [InlineData("Not A Tenant", "deny")]
    public void AJobRunInsideTheServiceIsDecidedForItsOwnTenant(string? tenant, string expected)
    {
        var services = new ServiceCollection()
            .AddSingleton(Config(Grants(("wh_a", TenantA), ("wh_solo", Unscoped))))
            .BuildServiceProvider();
        var adapter = new ScriptExecutorAdapter(services, new ETL_SQL.Core.CliContext(),
            new Moq.Mock<ETL_SQL.Common.ILogger>().Object, new Moq.Mock<ILineageCatalogStore>().Object);
        var identity = tenant is null ? null : new ExecutionIdentity
        {
            EffectiveUser = "synthetic",
            RealUser = "synthetic",
            IsAdmin = false,
            TenantId = tenant,
        };
        Assert.Equal(expected, adapter.DecideLegacyAdmission(identity, Now).Serialize());

        var unconfigured = new ScriptExecutorAdapter(new ServiceCollection().BuildServiceProvider(), new ETL_SQL.Core.CliContext(),
            new Moq.Mock<ETL_SQL.Common.ILogger>().Object, new Moq.Mock<ILineageCatalogStore>().Object);
        Assert.Equal("deny", unconfigured.DecideLegacyAdmission(identity, Now).Serialize());
    }
}
