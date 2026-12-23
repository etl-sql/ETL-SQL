using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using ETL_SQL.Services;

namespace ETL_SQL.Common.WorkerConfiguration;

/// <summary>
/// The reviewed worker configuration contract: every path a job worker may receive, and every path
/// it deliberately never receives. Both lists live here so one review covers both. Projection is
/// driven by <see cref="Entries"/> alone; a path missing from it never reaches a worker, whatever the
/// discovery tooling found. Every collection published here is frozen.
/// </summary>
public static class WorkerSettingCatalog
{
    /// <summary>Bumped whenever an entry is added, removed or changes meaning.</summary>
    public const int ContractVersion = 5;

    /// <summary>Union group of the two host Docker image approvals.</summary>
    public const string DockerImagesGroup = "DockerImages";

    /// <summary>Largest CPU count Docker can represent (long.MaxValue nano-CPUs).</summary>
    private const decimal MaximumContainerCpus = 9_223_372_036.854775807m;

    /// <summary>Secret providers a worker can construct from a granted descriptor.</summary>
    public static ImmutableArray<string> WorkerSecretProviders { get; } = ["Environment", "OsSecretStore"];

    private const WorkerSettingSources Security = WorkerSettingSources.OperatorAndPolicy;
    private const WorkerSettingSources Tuning = WorkerSettingSources.Tuning;
    private const WorkerSettingSources Operator = WorkerSettingSources.OperatorLayers;

    private static readonly string[] SecretProviderNames = ["Environment", "OsSecretStore", "HttpsVault", "PortalStore"];

    private static readonly string[] ToolIsolationProfiles =
    [
        "Hardened", "HardenedSandbox", "HardenedShared", "HostileTenant", "ContainerStandard", "IsolatedContainer",
        "TrustedNative", "DedicatedTrusted",
    ];

    private static readonly Lazy<FrozenDictionary<string, WorkerSettingContract>> EntriesByPath =
        new(() => BuildEntries().ToFrozenDictionary(entry => entry.Path, StringComparer.OrdinalIgnoreCase));

    /// <summary>The contract: a frozen map of immutable entries.</summary>
    public static IReadOnlyDictionary<string, WorkerSettingContract> Entries => EntriesByPath.Value;

    public static bool TryGet(string path, out WorkerSettingContract entry) =>
        Entries.TryGetValue(path, out entry!);

    /// <summary>
    /// Paths and roots a worker never receives, with the reason. Classification only: anything not
    /// in <see cref="Entries"/> is already absent.
    /// </summary>
    public static IReadOnlyList<WorkerExcludedPath> Excluded { get; } = ImmutableArray.Create<WorkerExcludedPath>(
    [
        // Service and administration roots with no job-worker consumer.
        new("SaaS", "Tenant lifecycle administration; parent and admin commands only."),
        new("Scheduler", "Scheduler service tuning; parent only."),
        new("Jobs", "Job host tuning; parent only."),
        new("Doctor", "Diagnostics command; not a job path."),
        new("Kestrel", "Service HTTP endpoints."),
        new("Cluster", "Node heartbeat; parent only."),
        new("Installer", "Installer bookkeeping."),
        new("Snippets", "Editor snippet store."),
        new("Metadata", "Editor and language-service caches; the engine uses its defaults."),
        new("Portal", "Portal service settings, including its secrets. The worker consumer " +
            "Portal:SubscriptionRetryDelaySeconds is a catalog entry and is projected."),
        new("Orchestrator", "Orchestrator service settings, including its secrets and store authority. " +
            "The store connection reaches a worker only through interim exception E-1 in the assignment (CA), " +
            "removed by durable dispatch."),
        new("Orchestration:JobThrottle", "Parent admission control."),
        new("Session:TenantRoot", "Parent derives the tenant's Session:Root from it."),
        new("Orchestration:SandboxAdmission", "Parent admission control."),
        new("Orchestration:SandboxExecution", "Parent sandbox launcher."),
        new("Logging:TestLog", "Test harness only."),
        new("ConnectionStrings", "Not read by job workers."),

        // Delivered through the frozen enterprise policy view (PA), not the operator contract.
        new("SecurityEvents", "Collector and fail-closed thresholds: parent health gate and policy view (PA)."),
        new("Audit", "Policy view (PA)."),
        new("Security:AllowedSchemes", "Enforced from the policy snapshot (PA); empty means unrestricted there."),
        new("Security:AllowedPorts", "Enforced from the policy snapshot (PA); empty means unrestricted there."),
        new("Security:AllowedWriteExtensions", "Enforced from the policy snapshot (PA)."),
        new("Security:AllowedExecutionModes", "Enforced from the policy snapshot (PA)."),
        new("Security:RemoteExecutionMode", "Enforced from the policy snapshot (PA)."),
        new("Security:MaxSpillBytesPerScript", "Enforced from the policy snapshot (PA)."),
        new("Security:RequireWhatIfForDestructiveStatements",
            "MutationGuardrailPolicy reads only the enrolled policy snapshot (PA); projecting it enforces nothing."),
        new("Security:RequireTransactionForMutations",
            "MutationGuardrailPolicy reads only the enrolled policy snapshot (PA); projecting it enforces nothing."),
        new("Connectors:AllowedTypes", "Enforced from the policy snapshot (PA); empty means unrestricted there."),
        new("Security:AuthorizedHosts", "Never enforced, and no longer read; Security:AllowedHosts is the outbound host list."),
        new("Security:EnterpriseApprovedRoots", "Enforced from the policy snapshot; not projected from operator config."),
        new("Orchestration:DurableDispatch", "Host-side durable dispatch cutover configuration; never projected to job workers."),

        // Credentials: never projected.
        new("Governance:Secrets:VaultBearerToken", "Credential; provider authority is exception E-3 (CA)."),
        new("Governance:Secrets:VaultEndpoint", "Vault authority; exception E-3 (CA)."),
        new("Secrets", "Alternate secrets root; a worker reads Governance:Secrets only."),
        new("Connectors:Ftp", "Connector host defaults carry credentials (C8)."),
        new("Connectors:Sftp", "Connector host defaults carry credentials (C8)."),
        new("Connectors:AzureBlob", "Connector host defaults carry credentials (C8)."),
        new("Smtp", "Connector host defaults carry credentials (C8)."),
        new("Sftp", "Connector host defaults carry credentials (C8)."),
        new("AzureBlob", "Connector host defaults carry credentials (C8)."),

        // Inputs to the parent's per-run legacy catalog decision (CA): the worker receives only the
        // decision, Governance:Connections:LegacyAdmission.
        new("Governance:Connections:LegacyUnrestricted", "Parent derives the run's legacy catalog admission (CA)."),
        new("Governance:Connections:LegacyUnrestrictedGrants", "Parent derives the run's legacy catalog admission (CA)."),
        new("Execution:TrustDomain", "Trust-domain declaration; evaluated by the parent (CA)."),
        new("Execution:TrustDomainDeclaration", "Trust-domain declaration; evaluated by the parent (CA)."),
        new("Execution:OwnerlessJobIdentity", "Parent decides whom a job without an owner runs as."),
    ]);

    /// <summary>
    /// String literals shaped like configuration paths that are not configuration: policy decision
    /// keys, script syntax and test data. The inventory scan ignores them.
    /// </summary>
    public static IReadOnlyList<string> NotConfiguration { get; } = ImmutableArray.Create<string>(
    [
        "Engine:SecurityGuardrail", "EnterprisePolicy:Freshness", "Connectors:Destination",
        "Process:AllowedDockerImages", "Filesystem:Read", "Filesystem:Write", "Filesystem:ArchiveExtraction",
        "SECRET:name", "SHARED:alias", "TYPE:FIELD", "EMIT_FILTER:TARGETS", "aa:bb:cc:dd",
        "color:high", "color:low", "color:max", "color:mid", "color:min", "COLOR:Domestic",
        "JITTER:HEIGHT", "JITTER:KEY", "JITTER:SEED", "JITTER:WIDTH",
        // Dispatch store values: outbox resolutions and the scheduler principal key.
        "CLOSED_UNDELIVERED:CANCELLED", "CLOSED_UNDELIVERED:SUPERSEDED_BY_RECONCILIATION", "CLOSED_UNDELIVERED:REPLACED_BY_NEW_START", "svc:scheduler",
    ]);

    /// <summary>True when <paramref name="path"/> is an entry, below a list entry, or excluded.</summary>
    public static bool IsClassified(string path)
    {
        if (Entries.ContainsKey(path)) return true;
        if (NotConfiguration.Contains(path, StringComparer.OrdinalIgnoreCase)) return true;
        if (Excluded.Any(excluded => IsAtOrBelow(path, excluded.Path))) return true;
        // A list element such as Security:ApprovedSafeZones:65535.
        var separator = path.LastIndexOf(':');
        return separator > 0
            && int.TryParse(path[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            && Entries.TryGetValue(path[..separator], out var parent)
            && parent.Shape == WorkerSettingShape.List;
    }

    internal static bool IsAtOrBelow(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + ":", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<WorkerSettingContract> BuildEntries()
    {
        WorkerSettingContract Tune(string path, WorkerValueType type, string consumer) => new()
        {
            Path = path,
            Shape = WorkerSettingShape.Scalar,
            ValueType = type,
            Consumer = consumer,
            Sources = Tuning,
        };

        // A ceiling's domain is the range every consumer reads the same way: below Minimum a
        // consumer clamps, substitutes its default or disagrees with another consumer, so such a
        // value is malformed. UnlimitedValue is the one sentinel all consumers read as "no limit".
        WorkerSettingContract Ceiling(string path, WorkerValueType type, string consumer, string defaultValue,
            decimal minimum, decimal? unlimited = null) => new()
            {
                Path = path,
                Shape = WorkerSettingShape.Scalar,
                ValueType = type,
                Consumer = consumer,
                Sources = Security,
                Role = WorkerSecurityRole.Ceiling,
                DefaultValue = defaultValue,
                Minimum = minimum,
                UnlimitedValue = unlimited,
            };

        WorkerSettingContract Flag(string path, WorkerSecurityRole role, string consumer, string defaultValue = "false") => new()
        {
            Path = path,
            Shape = WorkerSettingShape.Scalar,
            ValueType = WorkerValueType.Bool,
            Consumer = consumer,
            Sources = Security,
            Role = role,
            DefaultValue = defaultValue,
        };

        WorkerSettingContract Fixed(string path, WorkerValueType type, string consumer,
            WorkerSensitivity sensitivity = WorkerSensitivity.Public, WorkerSettingSources sources = Security,
            IEnumerable<string>? allowed = null) => new()
            {
                Path = path,
                Shape = WorkerSettingShape.Scalar,
                ValueType = type,
                Consumer = consumer,
                Sources = sources,
                Role = WorkerSecurityRole.Fixed,
                Sensitivity = sensitivity,
                AllowedValues = allowed is null ? [] : [.. allowed],
            };

        static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

        // ── Security (SecurityService.UpdateFromConfiguration and the egress fence) ─────────────
        yield return new()
        {
            Path = "Security:AllowedHosts",
            Shape = WorkerSettingShape.List,
            ValueType = WorkerValueType.HostPattern,
            Consumer = "SecurityService.ValidateHost",
            Sources = Security,
            Role = WorkerSecurityRole.AllowList,
            // UpdateFromConfiguration keeps its "*" default for an empty list.
            EmptySemantics = WorkerEmptySemantics.ConsumerWidens,
            AbsentAuthorizesAll = true,
        };
        yield return new()
        {
            Path = "Security:AllowedEnvVars",
            Shape = WorkerSettingShape.List,
            ValueType = WorkerValueType.EnvVarName,
            Consumer = "SecurityService.ValidateEnvVar",
            Sources = Security,
            Role = WorkerSecurityRole.AllowList,
            EmptySemantics = WorkerEmptySemantics.DenyAll,
        };
        yield return new()
        {
            Path = "Security:ApprovedSafeZones",
            Shape = WorkerSettingShape.List,
            ValueType = WorkerValueType.AbsolutePath,
            Consumer = "SecurityService.ValidatePath (guardrail exception zones)",
            Sources = Security,
            Role = WorkerSecurityRole.AllowList,
            EmptySemantics = WorkerEmptySemantics.DenyAll,
        };
        yield return new()
        {
            Path = "Security:EgressFenceExemptions",
            Shape = WorkerSettingShape.List,
            ValueType = WorkerValueType.ExactHost,
            Consumer = "InfrastructureEgressFence.SetLocalExemptions",
            Sources = Security,
            Role = WorkerSecurityRole.AllowList,
            EmptySemantics = WorkerEmptySemantics.DenyAll,
        };
        yield return new()
        {
            Path = "Security:DeniedEgressRanges",
            Shape = WorkerSettingShape.List,
            ValueType = WorkerValueType.Cidr,
            Consumer = "InfrastructureEgressFence.SetLocalDeniedRanges",
            Sources = Security,
            Role = WorkerSecurityRole.DenyList,
        };
        yield return new()
        {
            // Rooted paths and relative path segments, as NormalizeConfiguredBlockedPath accepts.
            Path = "Security:AdditionalBlockedPaths",
            Shape = WorkerSettingShape.List,
            ValueType = WorkerValueType.PathText,
            Consumer = "SecurityService.EnforceAdditionalBlockedPaths",
            Sources = Security,
            Role = WorkerSecurityRole.DenyList,
        };
        yield return new()
        {
            Path = "Security:AdditionalBlockedExtensions",
            Shape = WorkerSettingShape.List,
            ValueType = WorkerValueType.Extension,
            Consumer = "SecurityService.ValidateFileType",
            Sources = Security,
            Role = WorkerSecurityRole.DenyList,
        };
        yield return Fixed("Security:PathProtectionMode", WorkerValueType.Enum, "SecurityService.ProtectionMode",
            allowed: Enum.GetNames<PathProtectionMode>());
        yield return Ceiling("Security:MaxFileOperationsPerScript", WorkerValueType.Int, "SecurityService.CheckRunawayProtection",
            Text(SecurityService.DefaultMaxFileOperations), minimum: 0);
        yield return Ceiling("Security:MaxRecursiveNestingDepth", WorkerValueType.Int, "SecurityService.CheckRunawayProtection",
            Text(SecurityService.DefaultMaxRecursiveDepth), minimum: 0);
        // Parallel handlers clamp below 1 to 1.
        yield return Ceiling("Security:MaxParallelDegree", WorkerValueType.Int, "SecurityService; parallel handlers",
            Text(SecurityService.DefaultMaxParallelDegree), minimum: 1);
        yield return Ceiling("Security:MaxStringResultSize", WorkerValueType.Long, "SecurityService.ValidateStringSize",
            Text(SecurityService.DefaultMaxStringResultSize), minimum: 0);
        // SecurityService substitutes its default below 0; the send counter reads below 0 as unlimited.
        yield return Ceiling("Security:MaxSmtpEmailsPerScript", WorkerValueType.Int, "SecurityService; SystemExecutionContext",
            Text(SecurityService.DefaultMaxSmtpEmailsPerScript), minimum: 0);
        // SecurityService substitutes 100000 for 0 or less, while the evaluator keeps 0.
        yield return Ceiling("Security:MaxInternalOperations", WorkerValueType.Int, "SecurityService; Evaluator",
            "100000", minimum: 1);
        // 0 is an invalid regex timeout and -1 is infinite.
        yield return Ceiling("Security:RegexMatchTimeoutMs", WorkerValueType.Int, "SecurityService; regex functions",
            Text((long)SecurityService.DefaultRegexMatchTimeout.TotalMilliseconds), minimum: 1) with
        {
            Maximum = int.MaxValue - 1,
        };
        yield return Flag("Security:RequireSpillEncryption", WorkerSecurityRole.RequireFlag, "DefaultThresholds.RequireSpillEncryption");
        yield return Flag("Security:ForbidLegacyCrypto", WorkerSecurityRole.RequireFlag, "PgpCryptoPolicy");
        yield return Flag("Security:RequirePgpIntegrity", WorkerSecurityRole.RequireFlag, "PgpCryptoPolicy");
        yield return Flag("Security:RequirePinnedDockerImages", WorkerSecurityRole.RequireFlag, "ProcessPolicyRules.RequiresPinnedDigest");
        yield return Flag("Security:SpillEncryptionEnabled", WorkerSecurityRole.RequireFlag, "DefaultThresholds.SpillEncryptionEnabled", "true");
        yield return Tune("Security:SpillCompressionEnabled", WorkerValueType.Bool, "Spill storage");
        yield return Tune("Security:SpillCompressionLevel", WorkerValueType.Text, "Spill storage");
        yield return Tune("Security:SpillFormat", WorkerValueType.Text, "Spill storage");

        // ── Docker image approvals ─────────────────────────────────────────────────────────────
        // ProcessPolicyRules.ReadHostAllowedImages reads both lists as one union. EnforceDockerImage
        // denies on an empty union, but EnforceContainerToolImage then skips host approval: an
        // effective empty union is unrepresentable, and a restriction of one member cannot narrow
        // the union. Enrolled execution reads the governed snapshot instead (PA).
        yield return new()
        {
            Path = "Security:AllowedDockerImages",
            Shape = WorkerSettingShape.List,
            ValueType = WorkerValueType.ImageReference,
            Consumer = "ProcessPolicyRules.ReadHostAllowedImages",
            Sources = Security,
            Role = WorkerSecurityRole.AllowList,
            EmptySemantics = WorkerEmptySemantics.ConsumerWidens,
            AcceptsDelimitedScalar = true,
            UnionGroup = DockerImagesGroup,
        };
        yield return new()
        {
            Path = "Governance:Docker:AllowedImages",
            Shape = WorkerSettingShape.List,
            ValueType = WorkerValueType.ImageReference,
            Consumer = "ProcessPolicyRules.ReadHostAllowedImages",
            Sources = Operator,
            Role = WorkerSecurityRole.AllowList,
            EmptySemantics = WorkerEmptySemantics.ConsumerWidens,
            AcceptsDelimitedScalar = true,
            UnionGroup = DockerImagesGroup,
        };
        yield return Flag("Governance:Docker:RequirePinnedDigest", WorkerSecurityRole.RequireFlag, "ProcessPolicyRules.RequiresPinnedDigest");
        yield return Flag("Governance:Spill:RequireEncryption", WorkerSecurityRole.RequireFlag, "DefaultThresholds.RequireSpillEncryption");

        // ── Secret provider descriptor: projected only for a granted assignment ────────────────
        // HttpsVault needs endpoint and credential authority delivered separately (E-3, CA) and
        // PortalStore exists only in the Portal host; a grant naming either refuses.
        foreach (var entry in new[]
                 {
                     Fixed("Governance:Secrets:Provider", WorkerValueType.Enum, "SecretProviderFactory",
                         WorkerSensitivity.Internal, Operator, SecretProviderNames),
                     Fixed("Governance:Secrets:EnvironmentPrefix", WorkerValueType.Identifier, "EnvironmentSecretProvider",
                         WorkerSensitivity.Internal, Operator) with { SecretProvider = "Environment" },
                     Fixed("Governance:Secrets:OsStoreRoot", WorkerValueType.AbsolutePath, "OsSecretStoreProvider",
                         WorkerSensitivity.Internal, Operator) with { SecretProvider = "OsSecretStore" },
                     // SecretProviderFactory hands the protection scope to the OS store only.
                     Fixed("Governance:Secrets:ProtectionScope", WorkerValueType.Enum, "LocalStoreProtection.ParseProtectionScope",
                         WorkerSensitivity.Internal, Operator, Enum.GetNames<LocalVaultProtectionScope>()) with { SecretProvider = "OsSecretStore" },
                     Fixed("Governance:Secrets:ServiceIdentity", WorkerValueType.Text, "OsSecretStoreProvider",
                         WorkerSensitivity.Internal, Operator) with { SecretProvider = "OsSecretStore" },
                 })
        {
            yield return entry with { RequiresSecretProviderGrant = true };
        }
        yield return Fixed("Governance:Secrets:SensitiveConnectionFields", WorkerValueType.Text,
            "SecretResolvableFields.ConfigureOrganizationFields", WorkerSensitivity.Internal, Operator);

        // ── Catalogs: only the providers a worker can construct ────────────────────────────────
        yield return Fixed("Governance:ConnectionCatalog:Provider", WorkerValueType.Enum, "ConnectionCatalogProviderFactory",
            WorkerSensitivity.Internal, Operator, ["Local"]);
        yield return Fixed("Governance:ConnectionCatalog:LocalRoot", WorkerValueType.AbsolutePath, "ConnectionCatalogOptions",
            WorkerSensitivity.Internal, Operator);
        yield return Fixed("Governance:ConnectionCatalog:ProtectionScope", WorkerValueType.Enum, "LocalStoreProtection.ParseProtectionScope",
            WorkerSensitivity.Internal, Operator, Enum.GetNames<LocalVaultProtectionScope>());
        yield return Fixed("Governance:ConnectionCatalog:ServiceIdentity", WorkerValueType.Text, "ConnectionCatalogOptions",
            WorkerSensitivity.Internal, Operator);
        yield return Fixed("Governance:Tools:Provider", WorkerValueType.Enum, "ToolCatalogProviderFactory",
            WorkerSensitivity.Internal, Operator, ["Local"]);
        yield return Fixed("Governance:Tools:LocalRoot", WorkerValueType.AbsolutePath, "ToolCatalogOptions", WorkerSensitivity.Internal, Operator);
        yield return Fixed("Governance:Tools:OsStoreRoot", WorkerValueType.AbsolutePath, "ToolCatalogOptions", WorkerSensitivity.Internal, Operator);
        yield return Fixed("Governance:Tools:ArtifactRoot", WorkerValueType.AbsolutePath, "Tool artifacts", WorkerSensitivity.Internal, Operator);
        yield return Fixed("Governance:Tools:OwnershipMode", WorkerValueType.Enum, "BuildToolCatalogOptions",
            WorkerSensitivity.Internal, Operator, Enum.GetNames<ToolCatalogOwnershipMode>());
        yield return Fixed("Governance:Tools:ServiceIdentity", WorkerValueType.Text, "ToolCatalogOptions", WorkerSensitivity.Internal, Operator);
        yield return Flag("Governance:Tools:ValidateOwnership", WorkerSecurityRole.RequireFlag, "BuildToolCatalogOptions", "true");
        yield return Flag("Governance:Tools:RequireArtifactApproval", WorkerSecurityRole.RequireFlag, "BuildToolCatalogOptions");
        yield return new()
        {
            // Set by the parent for each run (ProcessJobExecutor); layers cannot change it. A missing
            // value would silently mean "grants not required", so every hosted assignment needs it.
            Path = "Governance:Tools:RequireUseGrants",
            Shape = WorkerSettingShape.Scalar,
            ValueType = WorkerValueType.Bool,
            Consumer = "BuildToolCatalogOptions",
            Sources = WorkerSettingSources.None,
            Scope = WorkerSettingScope.Assignment,
            Role = WorkerSecurityRole.RequireFlag,
            DefaultValue = "false",
            RequiredFor = WorkerAssignmentKinds.All,
        };
        yield return new()
        {
            // The run's admission for catalog entries without an access list: deny, all, or
            // listed:<aliases>. Derived by the parent for each run; layers cannot change it. Not
            // required: a worker that cannot read it admits none of those entries.
            Path = LegacyCatalogAdmission.ConfigurationPath,
            Shape = WorkerSettingShape.Scalar,
            ValueType = WorkerValueType.Text,
            Consumer = "BuildConnectionCatalogOptions",
            Sources = WorkerSettingSources.None,
            Scope = WorkerSettingScope.Assignment,
            Sensitivity = WorkerSensitivity.Internal,
            DefaultValue = "deny",
        };

        // ── Tools ──────────────────────────────────────────────────────────────────────────────
        yield return Flag("Tools:AllowNativeToolsForTenants", WorkerSecurityRole.PermitFlag, "ExecuteToolStatementHandler");
        yield return Fixed("Tools:Limits:RequiredIsolationProfile", WorkerValueType.Enum, "ExecuteToolStatementHandler",
            allowed: ToolIsolationProfiles);
        yield return Fixed("Tools:Limits:HardenedContainerRuntime", WorkerValueType.Text, "ExecuteToolStatementHandler");
        // A tool definition's MAX_PARAM_LENGTH replaces this value, so it is not a ceiling.
        yield return Fixed("Tools:Limits:MaxParamLength", WorkerValueType.Int, "ExecuteToolStatementHandler") with
        {
            Minimum = 1,
            Maximum = 1_048_576,
        };
        yield return Ceiling("Tools:Limits:MaxStderrChars", WorkerValueType.Int, "ExecuteToolStatementHandler", "65536", minimum: 2);
        yield return Ceiling("Tools:Limits:CleanupTimeoutSeconds", WorkerValueType.Int, "ExecuteToolStatementHandler", "30", minimum: 1);
        yield return Ceiling("Tools:Limits:MaxContainerMemoryMb", WorkerValueType.Long, "ExecuteToolStatementHandler", "4096", minimum: 0);
        // Docker converts CPUs to a signed 64-bit nano-CPU count: larger values cannot be represented.
        yield return Ceiling("Tools:Limits:MaxContainerCpus", WorkerValueType.Number, "ExecuteToolStatementHandler", "4", minimum: 0) with
        {
            Maximum = MaximumContainerCpus,
        };
        yield return Ceiling("Tools:Limits:MaxContainerPidsLimit", WorkerValueType.Long, "ExecuteToolStatementHandler", "1024", minimum: 0);
        yield return Ceiling("Tools:Limits:MaxLineChars", WorkerValueType.Int, "ExecuteToolStatementHandler", "1048576", minimum: 1);
        yield return Ceiling("Tools:Limits:MaxBytes", WorkerValueType.Long, "ExecuteToolStatementHandler", "104857600", minimum: 1);
        yield return Ceiling("Tools:Limits:MaxRows", WorkerValueType.Int, "ExecuteToolStatementHandler", "1000000", minimum: 1);
        // Per-tool defaults, each bounded by its Max* ceiling at the operation.
        yield return Tune("Tools:Limits:DefaultContainerMemoryMb", WorkerValueType.Long, "ExecuteToolStatementHandler");
        yield return Tune("Tools:Limits:DefaultContainerCpus", WorkerValueType.Number, "ExecuteToolStatementHandler") with
        {
            Maximum = MaximumContainerCpus,
        };
        yield return Tune("Tools:Limits:DefaultContainerPidsLimit", WorkerValueType.Long, "ExecuteToolStatementHandler");

        // ── Engine ─────────────────────────────────────────────────────────────────────────────
        yield return Flag("Engine:AllowPlaintextSecrets", WorkerSecurityRole.PermitFlag, "SecurityService defaults");
        yield return Flag("Engine:NoSaveSensitive", WorkerSecurityRole.RequireFlag, "SecurityService defaults");
        yield return Flag("Engine:NoSaveConnection", WorkerSecurityRole.RequireFlag, "SecurityService defaults");
        yield return Flag("Engine:ConnectionEncryption", WorkerSecurityRole.RequireFlag, "SecurityService defaults");
        // The consumer maps anything but "Block" to "Warn".
        yield return Fixed("Engine:ScriptHashPolicy", WorkerValueType.Enum, "DefaultThresholds.ScriptHashPolicy",
            allowed: ["Warn", "Block"]);
        yield return Fixed("Engine:SpillRoot", WorkerValueType.PathText, "Spill storage");
        // SpillOnly lets work continue under memory pressure: an operator decision, never a run's.
        yield return Fixed("Engine:MemoryGovernorPolicy", WorkerValueType.Enum, "DefaultThresholds.MemoryGovernorPolicy",
            allowed: Enum.GetNames<MemoryGovernorPolicy>());
        // Free-space reserve on the spill volume; 0 disables it.
        yield return Fixed("Engine:SpillMinimumFreeDiskMB", WorkerValueType.Long, "DefaultThresholds.SpillMinimumFreeDiskMB") with
        {
            Minimum = 0,
        };
        yield return Ceiling("Engine:MaxNativeBlockTimeoutSeconds", WorkerValueType.Int, "DefaultThresholds (clamps below 1)", "3600", minimum: 1);
        yield return Ceiling("Engine:MaxNativeBlockRetries", WorkerValueType.Int, "DefaultThresholds (clamps below 0)", "3", minimum: 0);
        yield return Ceiling("Engine:MaxRowsProcessed", WorkerValueType.Long, "ExecutionTelemetryManager (0 is unlimited)", "0",
            minimum: 0, unlimited: 0);
        foreach (var path in new[]
                 {
                     "Engine:MaxConnectionsPerScript", "Engine:MaxTempTablesPerScript",
                     "Engine:MaxVariablesPerScript", "Engine:MaxVisualsPerScript",
                 })
        {
            // LiveObjectLimits enforces only a positive limit: 0 disables it.
            yield return Ceiling(path, WorkerValueType.Int, "Evaluator; LiveObjectLimits (0 is unlimited)", "100",
                minimum: 0, unlimited: 0);
        }
        // The evaluator trims at the limit, while the context reads 0 as unlimited.
        yield return Ceiling("Engine:MaxMessages", WorkerValueType.Int, "Evaluator message buffer", "1000", minimum: 1);
        yield return Ceiling("Engine:MaxRecursiveDepth", WorkerValueType.Int, "CteManager", "10000", minimum: 0);
        yield return new()
        {
            Path = "Engine:TotalMemoryGrantMB",
            Shape = WorkerSettingShape.Scalar,
            ValueType = WorkerValueType.Int,
            Consumer = "MemoryGrantArbiter",
            Sources = WorkerSettingSources.None,
            Scope = WorkerSettingScope.Assignment,
            Role = WorkerSecurityRole.Ceiling,
            Minimum = 0,
        };
        yield return new()
        {
            Path = "Engine:OperatorMemoryGrantMB",
            Shape = WorkerSettingShape.Scalar,
            ValueType = WorkerValueType.Int,
            Consumer = "MemoryGrantArbiter",
            Sources = WorkerSettingSources.None,
            Scope = WorkerSettingScope.Assignment,
            Role = WorkerSecurityRole.Ceiling,
            Minimum = 1,
        };
        foreach (var path in new[]
                 {
                     "Engine:BatchSize", "Engine:MaxInMemoryBatches", "Engine:ForeachPageSize", "Engine:JoinSpillThreshold",
                     "Engine:ExternalHashPartitions", "Engine:MaxLastResultRows", "Engine:ExternalSortChunkSize",
                     "Engine:WindowSpillThreshold", "Engine:ConnectionPreviewLimit", "Engine:DefaultHistoryLimit",
                     "Engine:SubqueryCacheSize", "Engine:TempTableSpillThresholdRows",
                     "Engine:DataQuality:AlertRealertHours", "Engine:DataQuality:HistoryRuns",
                     "Engine:DataQuality:MinHistoryRuns", "Engine:DataQuality:MinSigmaHistoryRuns",
                     "Engine:Diagnostics:ProbeTimeoutSeconds", "Engine:Adaptive:SampleMs", "Engine:Adaptive:MinBatchRows",
                     "Engine:Adaptive:MaxPipelineDepth", "Engine:Adaptive:MinOperatorGrantRequestMB",
                     "Session:PersistentSessionTTLHours", "Session:StaleSessionRetentionDays",
                     "Portal:SubscriptionRetryDelaySeconds", "Engine:BatchTargetBytes",
                     "Connectors:DataWarehouse:DefaultCommandTimeoutSeconds", "Connectors:DataWarehouse:SchemaCacheTtlSeconds",
                     "Connectors:DataWarehouse:SchemaDiskCacheMaxAgeDays",
                     "Connectors:DataWarehouse:SchemaSoftRefreshIntervalSeconds", "Connectors:Retry:MaxAttempts",
                 })
        {
            yield return Tune(path, WorkerValueType.Long, "Engine tuning");
        }
        foreach (var path in new[]
                 {
                     "Engine:CaseSensitiveComparison", "Engine:LineageEnabled", "Engine:TelemetryEnabled",
                     "Engine:UseColumnarTempTables", "Engine:AuditAdHocRuns", "Engine:Adaptive:Enabled",
                     "Lineage:ImportCatalogMetadata", "Session:PersistenceDefault",
                 })
        {
            yield return Tune(path, WorkerValueType.Bool, "Engine tuning");
        }
        foreach (var path in new[]
                 {
                     "Engine:Adaptive:CpuHigh", "Engine:Adaptive:CpuLow", "Engine:Adaptive:MemoryHigh",
                     "Engine:Adaptive:MemoryLow", "Engine:Adaptive:GrantHigh", "Engine:Adaptive:GrantLow",
                     "Connectors:Retry:BaseDelaySeconds",
                 })
        {
            yield return Tune(path, WorkerValueType.Number, "Engine tuning");
        }
        foreach (var path in new[]
                 {
                     "Engine:DateFormat", "Engine:StartOfWeek", "Lineage:Namespace",
                     "Reporting:DefaultLocale", "Reporting:DefaultNullLabel", "Logging:LogLevel:Default",
                     "Logging:AppLog:Format",
                 })
        {
            yield return Tune(path, WorkerValueType.Text, "Engine tuning");
        }
        foreach (var path in new[]
                 {
                     "Logging:AppLog:FileSizeLimitMb", "Logging:AppLog:RetentionDays",
                     "Logging:ScriptLog:FileSizeLimitMb", "Logging:ScriptLog:DefaultRetentionDays",
                 })
        {
            yield return Tune(path, WorkerValueType.Long, "Logging");
        }

        // Locations the worker writes to or sends data to: operator-only, never per-run overrides.
        yield return Fixed("Logging:AppLog:Directory", WorkerValueType.PathText, "Application log", sources: Operator);
        yield return Fixed("Logging:ScriptLog:Directory", WorkerValueType.PathText, "Script log", sources: Operator);
        yield return Fixed("Lineage:OpenLineageFile", WorkerValueType.PathText, "Lineage export", sources: Operator);
        yield return Fixed("Lineage:OpenLineageEndpoint", WorkerValueType.AbsoluteUri, "Lineage export", sources: Operator);
        yield return Fixed("Reporting:TemplatePath", WorkerValueType.PathText, "Report templates", sources: Operator);

        // ── Tenant- and assignment-derived ─────────────────────────────────────────────────────
        yield return new()
        {
            // Without it SessionStateManager falls back to the service account's sessions folder.
            Path = "Session:Root",
            Shape = WorkerSettingShape.Scalar,
            ValueType = WorkerValueType.AbsolutePath,
            Consumer = "SessionStateManager",
            Sources = WorkerSettingSources.None,
            Scope = WorkerSettingScope.Tenant,
            Role = WorkerSecurityRole.Fixed,
            RequiredFor = WorkerAssignmentKinds.TenantJob,
        };
        foreach (var field in new[] { "MaxGlobalMemoryMB", "HysteresisMemoryMB", "SystemMemoryFloorMB", "MaxStreamingCursors", "ResourceWaitTimeoutSeconds" })
        {
            yield return new()
            {
                Path = "Orchestration:ResourceManagement:" + field,
                Shape = WorkerSettingShape.Scalar,
                ValueType = WorkerValueType.Int,
                Consumer = "BufferManagerOptions",
                Sources = WorkerSettingSources.None,
                Scope = WorkerSettingScope.Assignment,
                Role = WorkerSecurityRole.Ceiling,
                Minimum = 0,
            };
        }
    }
}
