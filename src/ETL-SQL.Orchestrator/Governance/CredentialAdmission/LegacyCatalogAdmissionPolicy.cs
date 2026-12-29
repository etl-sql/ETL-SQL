using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Governance;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Orchestrator.Governance.CredentialAdmission;

/// <summary>
/// Decides, for one hosted run, which catalog entries without an access list the job may use.
/// <c>Governance:Connections:LegacyUnrestricted</c> is <c>Deny</c> unless set:
/// <list type="bullet">
/// <item><c>SingleTenantOnly</c> admits them all, only when the trust domain verifies for the run;</item>
/// <item><c>Listed</c> admits the grants (<c>LegacyUnrestrictedGrants:n:Alias</c> and <c>:Scope</c>)
/// whose scope is the run's tenant partition. One malformed or ambiguous grant voids the list.</item>
/// </list>
/// Anything unset, unknown or unverified admits nothing.
/// </summary>
public static class LegacyCatalogAdmissionPolicy
{
    public const string ModePath = "Governance:Connections:LegacyUnrestricted";
    public const string GrantsPath = "Governance:Connections:LegacyUnrestrictedGrants";

    /// <summary>Why a run's admission is narrower than its mode asks. Stable; never carry values.</summary>
    public static class Reasons
    {
        public const string ModeInvalid = "LEGACY_MODE_INVALID";
        public const string GrantsInvalid = "LEGACY_GRANTS_INVALID";
    }

    public static LegacyCatalogAdmissionDecision Decide(IConfiguration? configuration, string runPartition, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(runPartition);
        var mode = configuration?[ModePath]?.Trim();
        if (string.IsNullOrEmpty(mode) || string.Equals(mode, "Deny", StringComparison.OrdinalIgnoreCase))
            return new(LegacyCatalogAdmission.Deny, null);

        if (string.Equals(mode, "SingleTenantOnly", StringComparison.OrdinalIgnoreCase))
        {
            var verdict = TrustDomain.Evaluate(configuration, runPartition, now);
            return verdict.IsSingleTrusted
                ? new(LegacyCatalogAdmission.All, null, verdict.ReevaluateAt)
                : new(LegacyCatalogAdmission.Deny, verdict.Reason);
        }

        if (string.Equals(mode, "Listed", StringComparison.OrdinalIgnoreCase))
        {
            return TryReadGrants(configuration!, out var grants)
                ? new(LegacyCatalogAdmission.Listed(grants
                    .Where(grant => string.Equals(grant.Scope, runPartition, StringComparison.Ordinal))
                    .Select(grant => grant.Alias)), null)
                : new(LegacyCatalogAdmission.Deny, Reasons.GrantsInvalid);
        }

        return new(LegacyCatalogAdmission.Deny, Reasons.ModeInvalid);
    }

    /// <summary>
    /// Reads every grant, or fails: each needs exactly an alias and a scope, both valid, and no
    /// alias may be granted twice in one scope (whatever the letter case).
    /// </summary>
    private static bool TryReadGrants(IConfiguration configuration, out List<(string Alias, string Scope)> grants)
    {
        grants = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in configuration.GetSection(GrantsPath).GetChildren())
        {
            var fields = child.GetChildren().ToList();
            var alias = child["Alias"];
            var scope = child["Scope"];
            if (child.Value is not null
                || fields.Count != 2
                || fields.Any(field => field.GetChildren().Any())
                || !LegacyCatalogAdmission.IsValidAlias(alias)
                || !TrustDomain.IsPartition(scope)
                || !seen.Add(scope + "\n" + alias))
            {
                grants = [];
                return false;
            }

            grants.Add((alias!, scope!));
        }

        return true;
    }
}

/// <summary>A run's admission, why it is narrower than asked (if it is), and when it lapses.</summary>
public sealed record LegacyCatalogAdmissionDecision(
    LegacyCatalogAdmission Admission,
    string? Reason,
    DateTimeOffset? ReevaluateAt = null);
