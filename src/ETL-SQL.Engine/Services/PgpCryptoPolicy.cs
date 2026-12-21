using ETL_SQL.Common;
using ETL_SQL.Core.Governance;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// The organization floor for PGP (TODO CR01). Signed enterprise policy and local deployment config
/// both apply; either one set to true wins, so local config can be stricter but never weaker.
/// </summary>
public static class PgpCryptoPolicy
{
    public const string ForbidLegacyKey = "Security:ForbidLegacyCrypto";
    public const string RequireIntegrityKey = "Security:RequirePgpIntegrity";

    /// <summary>
    /// Allowed unless the profile writes a legacy algorithm and policy forbids that. A denial is
    /// emitted as a security event by <see cref="OperationPolicyDecision.Deny"/>.
    /// </summary>
    public static OperationPolicyDecision LegacyOutputDecision(ExecutionPolicySnapshot snapshot, IConfiguration? config,
        string operation, PgpProfile profile)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.UsesLegacyAlgorithms && IsSet(snapshot, config, ForbidLegacyKey))
        {
            return OperationPolicyDecision.Deny(snapshot, ForbidLegacyKey, operation, "modern algorithms only",
                $"{operation} asked for legacy PGP output ({profile.Describe()}), and policy {ForbidLegacyKey} forbids it.");
        }
        return OperationPolicyDecision.Allow(snapshot, ForbidLegacyKey, operation, "legacy output allowed by opt-in",
            "Allowed.");
    }

    /// <summary>True when the statement, enterprise policy or local config requires an integrity packet.</summary>
    public static bool RequireIntegrity(ExecutionPolicySnapshot snapshot, IConfiguration? config, bool statementOption)
        => statementOption || IsSet(snapshot, config, RequireIntegrityKey);

    private static bool IsSet(ExecutionPolicySnapshot snapshot, IConfiguration? config, string key)
    {
        if (snapshot.IsEnrolled
            && snapshot.GovernedValues.TryGetValue(key, out var governed)
            && bool.TryParse(governed, out var enterprise)
            && enterprise)
            return true;
        return config?.GetValue<bool?>(key) ?? false;
    }
}
