using System;
using System.Globalization;
using System.Linq;
using ETL_SQL.Orchestrator.Execution;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Orchestrator.Governance.CredentialAdmission;

/// <summary>
/// The operator's trust-domain declaration and the conditions the software can check for it. A host
/// is in a shared trust domain unless the operator declares <c>SingleTrusted</c>, names a custodian,
/// a scope (its one tenant partition) and an expiry, and every checkable condition holds. The
/// conditions are necessary, not sufficient: that every author is trusted rests on the declaration.
/// </summary>
public static class TrustDomain
{
    public const string ModePath = "Execution:TrustDomain";
    public const string CustodianPath = "Execution:TrustDomainDeclaration:Custodian";
    public const string ScopePath = "Execution:TrustDomainDeclaration:Scope";
    public const string ExpiresPath = "Execution:TrustDomainDeclaration:ExpiresUtc";

    /// <summary>Reasons a host is not a verified single trust domain. Stable; never carry values.</summary>
    public static class Reasons
    {
        public const string Shared = "TRUST_DOMAIN_SHARED";
        public const string ModeInvalid = "TRUST_DOMAIN_MODE_INVALID";
        public const string CustodianMissing = "TRUST_DOMAIN_CUSTODIAN_MISSING";
        public const string ScopeInvalid = "TRUST_DOMAIN_SCOPE_INVALID";
        public const string ExpiryInvalid = "TRUST_DOMAIN_EXPIRY_INVALID";
        public const string Expired = "TRUST_DOMAIN_EXPIRED";
        public const string HostTenancyMismatch = "TRUST_DOMAIN_HOST_TENANCY_MISMATCH";
        public const string MultiplePartitionsPossible = "TRUST_DOMAIN_MULTIPLE_PARTITIONS_POSSIBLE";
        public const string RunOutsideScope = "TRUST_DOMAIN_RUN_OUTSIDE_SCOPE";
        public const string SharedTenancyEnabled = "TRUST_DOMAIN_SHARED_TENANCY_ENABLED";
        public const string IsolationTierClaimed = "TRUST_DOMAIN_ISOLATION_TIER_CLAIMED";
    }

    /// <summary>
    /// Evaluates the declaration for one run, at <paramref name="now"/>. A verified verdict carries
    /// the moment it lapses, so a holder re-evaluates at expiry without a configuration event.
    /// </summary>
    public static TrustDomainVerdict Evaluate(IConfiguration? configuration, string runPartition, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(runPartition);
        if (configuration is null)
            return TrustDomainVerdict.Shared(Reasons.Shared);

        var mode = configuration[ModePath];
        if (string.IsNullOrWhiteSpace(mode) || string.Equals(mode.Trim(), "Shared", StringComparison.OrdinalIgnoreCase))
            return TrustDomainVerdict.Shared(Reasons.Shared);
        if (!string.Equals(mode.Trim(), "SingleTrusted", StringComparison.OrdinalIgnoreCase))
            return TrustDomainVerdict.Shared(Reasons.ModeInvalid);

        if (string.IsNullOrWhiteSpace(configuration[CustodianPath]))
            return TrustDomainVerdict.Shared(Reasons.CustodianMissing);

        var scope = configuration[ScopePath];
        if (!IsPartition(scope))
            return TrustDomainVerdict.Shared(Reasons.ScopeInvalid);

        if (!TryParseExpiry(configuration[ExpiresPath], out var expires))
            return TrustDomainVerdict.Shared(Reasons.ExpiryInvalid);
        if (expires <= now)
            return TrustDomainVerdict.Shared(Reasons.Expired);

        // Exactly one tenant partition. A Dedicated host serves one tenant; a host without a tenant
        // has none only when no caller can carry one (legacy authorization, explicitly configured).
        var hostTenant = configuration["Orchestrator:TenantId"];
        if (!string.IsNullOrWhiteSpace(hostTenant))
        {
            if (!string.Equals(hostTenant.Trim(), scope, StringComparison.Ordinal))
                return TrustDomainVerdict.Shared(Reasons.HostTenancyMismatch);
        }
        else if (scope != WorkerSessionRoots.UnscopedTenantPartition)
        {
            return TrustDomainVerdict.Shared(Reasons.HostTenancyMismatch);
        }
        else if (configuration.GetValue<bool?>("Orchestrator:RequireFederatedIdentity") != false)
        {
            return TrustDomainVerdict.Shared(Reasons.MultiplePartitionsPossible);
        }

        if (!string.Equals(runPartition, scope, StringComparison.Ordinal))
            return TrustDomainVerdict.Shared(Reasons.RunOutsideScope);

        if (configuration.GetValue<bool?>("Portal:SharedTenancy:Enabled") == true
            || configuration.GetSection("SaaS").GetChildren().Any())
            return TrustDomainVerdict.Shared(Reasons.SharedTenancyEnabled);

        if (configuration.GetValue<bool?>("Orchestration:SandboxExecution:Enabled") == true
            || configuration.GetSection("Orchestration:SandboxExecution:Profiles").GetChildren()
                .Any(profile => IsHardenedOrDedicated(profile["IsolationTier"])))
            return TrustDomainVerdict.Shared(Reasons.IsolationTierClaimed);

        return TrustDomainVerdict.SingleTrusted(expires);
    }

    /// <summary>A tenant id or the unscoped partition.</summary>
    internal static bool IsPartition(string? value) =>
        value == WorkerSessionRoots.UnscopedTenantPartition
        || (value is not null && ETL_SQL.Core.Multitenancy.TenantId.TryParse(value, out var tenant)
            && string.Equals(tenant.Value, value, StringComparison.Ordinal));

    private static bool TryParseExpiry(string? value, out DateTimeOffset expires)
    {
        expires = default;
        // An offset (or Z) is required: a time without one names a different instant on each host.
        return !string.IsNullOrWhiteSpace(value)
            && DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            && parsed.Kind != DateTimeKind.Unspecified
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out expires);
    }

    private static bool IsHardenedOrDedicated(string? tier) =>
        string.Equals(tier?.Trim(), "Hardened", StringComparison.OrdinalIgnoreCase)
        || string.Equals(tier?.Trim(), "Dedicated", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The trust domain for one run. Only a verified verdict is <see cref="IsSingleTrusted"/>.</summary>
public sealed record TrustDomainVerdict
{
    private TrustDomainVerdict(bool singleTrusted, string? reason, DateTimeOffset? reevaluateAt)
    {
        IsSingleTrusted = singleTrusted;
        Reason = reason;
        ReevaluateAt = reevaluateAt;
    }

    public bool IsSingleTrusted { get; }

    /// <summary>Why the host is shared for this run; null when verified.</summary>
    public string? Reason { get; }

    /// <summary>When a verified verdict lapses (the declaration's expiry); null when shared.</summary>
    public DateTimeOffset? ReevaluateAt { get; }

    internal static TrustDomainVerdict Shared(string reason) => new(false, reason, null);

    internal static TrustDomainVerdict SingleTrusted(DateTimeOffset expires) => new(true, null, expires);
}
