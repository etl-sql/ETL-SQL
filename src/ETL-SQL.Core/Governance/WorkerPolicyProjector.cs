using System.Collections.ObjectModel;

namespace ETL_SQL.Core.Governance;

/// <summary>
/// Projects the parent's effective enterprise policy into the one view a job worker installs
/// (<see cref="EnterprisePolicyRuntime.InstallFrozenWorkerView"/>; durable dispatch PA, P5; records 07 §5 and 09 §3.2–3.3).
/// The view carries the policy state exactly (Standalone, Live, Cached or Unavailable, never reinterpreted),
/// its version, signed times, offline deadline and authoritative hash, and the governed values that a
/// worker-side consumer enforces. It carries no document. Dormant: nothing dispatches it yet.
/// </summary>
public static class WorkerPolicyProjector
{
    /// <summary>
    /// Governed keys with a worker-side consumer, each mapped to that consumer. They are always carried.
    /// </summary>
    public static IReadOnlyDictionary<string, string> IncludedKeys { get; } = new ReadOnlyDictionary<string, string>(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Connectors:AllowedTypes"] = "ConnectorPolicyAuthorizer (connector types)",
            ["Security:AllowedHosts"] = "ConnectorPolicyAuthorizer (host allowlist, resolved-address check)",
            ["Security:AllowedSchemes"] = "ConnectorPolicyAuthorizer (schemes)",
            ["Security:AllowedPorts"] = "ConnectorPolicyAuthorizer (ports)",
            ["Security:EgressFenceExemptions"] = "InfrastructureEgressFence (exact-literal exemptions)",
            ["Security:DeniedEgressRanges"] = "InfrastructureEgressFence (operator-denied ranges)",
            ["Security:PathProtectionMode"] = "SecurityService (filesystem posture)",
            ["Security:EnterpriseApprovedRoots"] = "FileSystemPolicyAuthorizer (approved roots)",
            ["Security:AllowedWriteExtensions"] = "FileSystemPolicyAuthorizer (write extensions)",
            ["Security:AllowedEnvVars"] = "ENV() function",
            ["Security:MaxFileOperationsPerScript"] = "OperationPolicyBoundary.EnforceCeiling",
            ["Security:MaxRecursiveNestingDepth"] = "OperationPolicyBoundary.EnforceCeiling",
            ["Security:MaxSpillBytesPerScript"] = "OperationPolicyBoundary.EnforceCeiling (spill)",
            ["Security:MaxParallelDegree"] = "OperationPolicyBoundary.EnforceCeiling (parallel degree)",
            ["Security:MaxSmtpEmailsPerScript"] = "OperationPolicyBoundary.EnforceCeiling (SMTP)",
            ["Security:MaxStringResultSize"] = "OperationPolicyBoundary.EnforceCeiling (string results)",
            ["Engine:MaxNativeBlockTimeoutSeconds"] = "native block OPTION (TIMEOUT_SECONDS) ceiling",
            ["Engine:MaxNativeBlockRetries"] = "native block OPTION (RETRY) ceiling",
            ["Security:AllowedDockerImages"] = "USE DOCKER image control",
            ["Security:AllowedExecutionModes"] = "OperationPolicyBoundary.EnforceAllowedExecutionMode",
            ["Security:RemoteExecutionMode"] = "OperationPolicyBoundary.EnforceRemoteExecutionMode",
            ["Security:RequireWhatIfForDestructiveStatements"] = "mutation guardrails",
            ["Security:RequireTransactionForMutations"] = "mutation guardrails",
            ["Security:RequireSpillEncryption"] = "spill encryption (SET SPILL_ENCRYPTION)",
            ["Security:ForbidLegacyCrypto"] = "PGP and cryptographic output",
            ["Security:RequirePgpIntegrity"] = "PGP decryption",
            ["Engine:AllowPlaintextSecrets"] = "engine secret persistence",
            ["Engine:NoSaveSensitive"] = "engine secret persistence",
            ["Engine:NoSaveConnection"] = "engine connection persistence",
            ["Engine:ConnectionEncryption"] = "engine connection persistence",
            ["Secrets:Provider"] = "SecretProviders (SECRET: references)",
            ["Audit:RemoteDeliveryRequired"] = "mutation audit fail-closed",
            ["Audit:OutboxMaxBytes"] = "audit outbox backpressure",
            ["SecurityEvents:FailClosedMaxTerminalFailures"] = "SecurityEventHealthGate (Evaluator)",
            ["SecurityEvents:FailClosedMaxOldestEventSeconds"] = "SecurityEventHealthGate (Evaluator)",
            ["SecurityEvents:FailClosedMaxPendingEvents"] = "SecurityEventHealthGate (Evaluator)",
            ["SecurityEvents:FailClosedMaxOutboxBytes"] = "SecurityEventHealthGate (Evaluator)",
        });

    /// <summary>
    /// Governed keys with no worker-side consumer, each with the reason. A key ending in ':' names a prefix.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ExcludedKeys { get; } = new ReadOnlyDictionary<string, string>(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SecurityEvents:CollectorEndpoint"] = "Collector delivery runs in the parent.",
            ["SecurityEvents:BatchSize"] = "Collector delivery runs in the parent.",
            ["SecurityEvents:IntervalSeconds"] = "Collector delivery runs in the parent.",
            ["SecurityEvents:LeaseSeconds"] = "Collector delivery runs in the parent.",
            ["SecurityEvents:MinimumForwardedSeverity"] = "Collector delivery runs in the parent.",
            ["SaaS:"] = "Deployment-plane onboarding, upgrade and deletion authorizations are host operations, never job operations.",
        });

    /// <summary>The governed key a flattened configuration key belongs to (list items end in ':index').</summary>
    public static string BaseKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var colon = key.LastIndexOf(':');
        return colon > 0 && colon < key.Length - 1 && key.AsSpan(colon + 1).IndexOfAnyExceptInRange('0', '9') < 0
            ? key[..colon]
            : key;
    }

    /// <summary>True when the key is explicitly excluded; an unclassified key is never excluded.</summary>
    public static bool IsExcluded(string key)
    {
        var baseKey = BaseKey(key);
        foreach (var excluded in ExcludedKeys.Keys)
        {
            if (excluded.EndsWith(':')
                    ? baseKey.StartsWith(excluded, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(baseKey, excluded, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>True when the key is either included or excluded.</summary>
    public static bool IsClassified(string key) => IncludedKeys.ContainsKey(BaseKey(key)) || IsExcluded(key);

    /// <summary>
    /// Projects <paramref name="parent"/> into a worker view. A governed value that is not explicitly excluded is
    /// carried, so a key added later and not yet classified is enforced rather than dropped.
    /// </summary>
    public static EffectiveEnterprisePolicy Project(EffectiveEnterprisePolicy parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (parent.IsWorkerView)
            throw new InvalidOperationException("A worker view is projected once, from the parent's own policy.");

        var hash = parent.PolicyHash ?? ExecutionPolicySnapshot.ComputePolicyHash(parent.Document);
        if (parent.IsAvailable && hash is null)
            throw new InvalidOperationException("An available enterprise policy has no authoritative hash to project.");

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in parent.ConfigurationValues)
        {
            if (!IsExcluded(key))
                values[key] = value;
        }

        return new EffectiveEnterprisePolicy(
            parent.IsEnrolled,
            parent.IsAvailable,
            parent.Status,
            parent.PolicyVersion,
            parent.Source,
            parent.IssuedAtUtc,
            parent.ExpiresAtUtc,
            parent.LoadedAtUtc,
            Document: null,
            new ReadOnlyDictionary<string, string?>(values),
            parent.Error)
        {
            PolicyHash = hash,
            OfflineDeadlineUtc = parent.OfflineDeadlineUtc,
            IsWorkerView = true,
        };
    }
}
