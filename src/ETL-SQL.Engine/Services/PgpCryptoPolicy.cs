using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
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

    /// <summary>
    /// Checks a profile before it is used. Legacy output needs PGP_ALLOW_LEGACY, passes the organization
    /// floor, and is logged and recorded as a security event.
    /// </summary>
    public static void AuthorizeOutput(PgpProfile profile, IExecutionContext context, IConfiguration? config, ILogger logger, string operation)
    {
        if (!profile.UsesLegacyAlgorithms) return;

        var snapshot = OperationPolicyBoundary.Refresh(context, operation);
        var decision = LegacyOutputDecision(snapshot, config, operation, profile);
        if (!decision.IsAllowed) throw new OperationPolicyDeniedException(decision);

        var reason = $"{operation} can write legacy PGP ({profile.Describe()}) because PGP_ALLOW_LEGACY = ON.";
        logger.Warning(reason + " Move this partner to AES and SHA-256 or stronger when they can read it.");
        SecurityEventRuntime.Emit(SecurityEventContract.Create(
            SecurityEventSeverity.Warning,
            SecurityEventType.OverrideAttempt,
            snapshot.Actor,
            snapshot.Actor,
            operation,
            SecurityEventDecision.Warning,
            reason) with
        {
            HostName = Environment.MachineName,
            ScriptHash = snapshot.ScriptHash,
            JobId = snapshot.JobId,
            CorrelationId = snapshot.CorrelationId,
            PolicyVersion = snapshot.PolicyVersion,
        });
    }

    /// <summary>
    /// Applies the organization floor to a file connection that encrypts (#539), as ENCRYPT FILE and DECRYPT
    /// FILE do: legacy output is refused or recorded, and a required integrity check is switched on.
    /// </summary>
    public static void ApplyToConnection(IConnector connector, Dictionary<string, string> options,
        IExecutionContext context, IConfiguration? config, ILogger logger, string operation)
    {
        if (!FileConnectorOptionValidator.IsFileConnector(connector) || !options.ContainsKey("ENCRYPT")) return;
        var encryption = new EncryptionOptions(options);
        if (!encryption.Enabled) return;
        AuthorizeOutput(encryption.Pgp, context, config, logger, operation);
        if (RequireIntegrity(OperationPolicyBoundary.Refresh(context, operation), config, encryption.RequireIntegrity))
            options["PGP_REQUIRE_INTEGRITY"] = "ON";
    }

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
