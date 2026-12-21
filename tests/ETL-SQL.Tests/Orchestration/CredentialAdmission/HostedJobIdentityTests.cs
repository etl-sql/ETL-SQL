using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.CredentialAdmission;

/// <summary>Whom a hosted job runs as. A job nobody owns does not run as whoever happened to start it.</summary>
public sealed class HostedJobIdentityTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly ExecutionIdentity Admin = new() { EffectiveUser = "user:root", RealUser = "user:root", IsAdmin = true, Roles = ["Admin"] };

    private static JobDefinition Job(string? owner, string? tenant = null) =>
        new("nightly", "SELECT 1;", 1, "HOUR", null, null, null, TenantId: tenant, CreatedBy: owner);

    private static IConfiguration Solo(string? identity, params (string Key, string Value)[] changes)
    {
        var values = new Dictionary<string, string?>
        {
            [HostedJobIdentity.OwnerlessPath] = identity,
            [TrustDomain.ModePath] = "SingleTrusted",
            [TrustDomain.CustodianPath] = "ops-custodian",
            [TrustDomain.ScopePath] = "_unscoped",
            [TrustDomain.ExpiresPath] = "2027-01-31T00:00:00Z",
            ["Orchestrator:RequireFederatedIdentity"] = "false",
        };
        foreach (var (key, value) in changes) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Theory]
    [InlineData("user:alice", 0)]
    [InlineData("service:loader", 2)]
    public void AnOwnedJob_RunsAsItsOwnerWhoeverStartsIt(string owner, int scopes)
    {
        var decision = HostedJobIdentity.Decide(Job(owner, "tenant-one"), Admin, null, Solo("service:jobs"), Now);
        Assert.Null(decision.Reason);
        Assert.Equal((owner, "tenant-one", false), (decision.Identity!.EffectiveUser, decision.Identity.TenantId, decision.Identity.IsAdmin));
        Assert.Equal(scopes, decision.Identity.Scopes.Count());
    }

    /// <summary>Nobody vouches for its script, so an administrator who starts it does not lend it an administrator's rights.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(" ", true)]
    [InlineData(null, false)]
    public void AJobWithoutAnOwner_IsRefused(string? owner, bool started)
    {
        var decision = HostedJobIdentity.Decide(Job(owner), started ? Admin : null, null, null, Now);
        Assert.Equal((null, HostedJobIdentity.Reasons.OwnerRequired), (decision.Identity, decision.Reason));
    }

    [Fact]
    public void OnAHostWithoutOwners_TheOperatorCanNameOneLimitedIdentity()
    {
        var identity = HostedJobIdentity.Decide(Job(null), Admin, null, Solo("service:jobs"), Now).Identity!;
        Assert.Equal(("service:jobs", "service:jobs", null, false), (identity.EffectiveUser, identity.RealUser, identity.TenantId, identity.IsAdmin));
        Assert.Equal([OrchestratorObjectAuthorizer.ScopeExecute, OrchestratorObjectAuthorizer.ScopeRead], identity.Scopes.Order());
        Assert.Empty(identity.Roles);
        Assert.Empty(identity.Groups);
    }

    /// <summary>Elsewhere an administrator can assign an owner, so one identity for everybody's jobs is not accepted.</summary>
    [Theory]
    [InlineData(TrustDomain.ModePath, "Shared")]
    [InlineData(TrustDomain.ExpiresPath, "2026-12-19T12:00:00Z")]
    [InlineData("Orchestrator:RequireFederatedIdentity", "true")]
    [InlineData("job tenant", "tenant-one")]
    public void TheNamedIdentity_IsUsedOnlyInAVerifiedSingleTrustDomain(string setting, string value)
    {
        var tenant = setting == "job tenant" ? value : null;
        var decision = HostedJobIdentity.Decide(Job(null, tenant), null, null, Solo("service:jobs", tenant is null ? [(setting, value)] : []), Now);
        Assert.Equal((null, HostedJobIdentity.Reasons.OwnerRequired), (decision.Identity, decision.Reason));
    }

    [Theory]
    [InlineData("jobs")]
    [InlineData("user:alice")]
    [InlineData("service:")]
    [InlineData("service:a b")]
    [InlineData("service:a\nb")]
    public void AnythingButAServicePrincipal_IsNotAnIdentityForThem(string identity)
    {
        var decision = HostedJobIdentity.Decide(Job(null), Admin, null, Solo(identity), Now);
        Assert.Equal((null, HostedJobIdentity.Reasons.IdentityInvalid), (decision.Identity, decision.Reason));
    }

    /// <summary>The submitter wrote the text that runs.</summary>
    [Fact]
    public void ASubmittedRevision_RunsAsItsSubmitterInTheJobsTenant()
    {
        var submitter = new ExecutionIdentity { EffectiveUser = "user:dave", RealUser = "user:dave", IsAdmin = false, TenantId = "tenant-two" };
        var identity = HostedJobIdentity.Decide(Job(null, "tenant-one"), Admin, submitter, null, Now).Identity!;
        Assert.Equal(("user:dave", "tenant-one", false), (identity.EffectiveUser, identity.TenantId, identity.IsAdmin));
    }
}
