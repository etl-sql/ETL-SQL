using System.IO;
using System.Text.RegularExpressions;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Engine.Services;

internal sealed partial class ConnectionSecretResolver(ISecretProvider? secretProvider)
{
    private const string SecretPrefix = "SECRET:";

    public async Task<string> ResolveTargetAsync(
        string target,
        CancellationToken cancellationToken,
        string? connectorType = null,
        IReadOnlyCollection<string>? entrySensitiveFields = null,
        bool allowCatalogAuthorizedSecrets = false,
        ExecutionIdentity? identity = null,
        IConnectionCatalogProvider? connectionCatalog = null)
    {
        if (string.IsNullOrEmpty(target))
            return target;

        if (CapabilityReference.IsCapabilityReference(target))
            return CapabilityReference.ResolvePath(target);

        if (IsSecretReference(target))
        {
            EnsureDirectSecretAuthorized(allowCatalogAuthorizedSecrets, identity, connectionCatalog);
            return await ResolveSecretValueAsync(target, cancellationToken).ConfigureAwait(false);
        }

        return await ReplaceConnectionStringSecretFieldsAsync(
            target, connectorType, entrySensitiveFields, allowCatalogAuthorizedSecrets, identity, connectionCatalog, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<Dictionary<string, string>> ResolveOptionsAsync(
        Dictionary<string, string> options,
        CancellationToken cancellationToken,
        string? connectorType = null,
        IReadOnlyCollection<string>? entrySensitiveFields = null,
        bool allowCatalogAuthorizedSecrets = false,
        ExecutionIdentity? identity = null,
        IConnectionCatalogProvider? connectionCatalog = null)
    {
        var resolved = new Dictionary<string, string>(options, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in options)
        {
            if (CapabilityReference.IsCapabilityReference(value))
            {
                if (IsFilePathField(key))
                {
                    resolved[key] = CapabilityReference.ResolvePath(value);
                }
                else
                {
                    var content = CapabilityReference.ResolveContent(value);
                    SecretRedactor.RegisterRuntimeSecret(content);
                    resolved[key] = content;
                }
                continue;
            }

            if (!IsSecretReference(value))
                continue;

            if (!IsResolvableField(key, connectorType, entrySensitiveFields))
                throw UnresolvedSecretReferenceError(key);

            EnsureDirectSecretAuthorized(allowCatalogAuthorizedSecrets, identity, connectionCatalog);
            resolved[key] = await ResolveSecretValueAsync(value, cancellationToken).ConfigureAwait(false);
        }

        return resolved;
    }

    private static bool IsFilePathField(string key) =>
        key.Equals("KEYFILE", StringComparison.OrdinalIgnoreCase)
        || key.Equals("KEY_FILE", StringComparison.OrdinalIgnoreCase)
        || key.Equals("CREDENTIAL_FILE", StringComparison.OrdinalIgnoreCase)
        || key.Equals("CREDENTIALS_FILE", StringComparison.OrdinalIgnoreCase)
        || key.Equals("PRIVATE_KEY_FILE", StringComparison.OrdinalIgnoreCase)
        || key.Equals("SERVICE_ACCOUNT_KEY_FILE", StringComparison.OrdinalIgnoreCase)
        || key.Equals("SSL_CERT", StringComparison.OrdinalIgnoreCase)
        || key.Equals("SSL_KEY", StringComparison.OrdinalIgnoreCase)
        || key.Equals("CERTIFICATE_PATH", StringComparison.OrdinalIgnoreCase)
        || key.Equals("PATH", StringComparison.OrdinalIgnoreCase)
        || key.Equals("FILE", StringComparison.OrdinalIgnoreCase)
        || key.Equals("FILEPATH", StringComparison.OrdinalIgnoreCase)
        || key.Equals("FILE_PATH", StringComparison.OrdinalIgnoreCase);

    // Resolvable = built-in credential set ∪ org-designated (global or connector-scoped) ∪ fields
    // the catalog entry itself classifies as sensitive.
    private static bool IsResolvableField(
        string key, string? connectorType, IReadOnlyCollection<string>? entrySensitiveFields) =>
        SecretResolvableFields.IsResolvable(key, connectorType)
        || (entrySensitiveFields?.Contains(key, StringComparer.OrdinalIgnoreCase) ?? false);

    private async Task<string> ReplaceConnectionStringSecretFieldsAsync(
        string target,
        string? connectorType,
        IReadOnlyCollection<string>? entrySensitiveFields,
        bool allowCatalogAuthorizedSecrets,
        ExecutionIdentity? identity,
        IConnectionCatalogProvider? connectionCatalog,
        CancellationToken cancellationToken)
    {
        var matches = ConnectionStringSecretFieldRegex().Matches(target);
        if (matches.Count == 0)
            return target;

        var resolved = target;
        foreach (Match match in matches.Cast<Match>().Reverse())
        {
            var key = match.Groups["key"].Value;
            if (!IsResolvableField(key, connectorType, entrySensitiveFields))
                throw UnresolvedSecretReferenceError(key);

            EnsureDirectSecretAuthorized(allowCatalogAuthorizedSecrets, identity, connectionCatalog);
            var reference = match.Groups["value"].Value;
            var secret = await ResolveSecretValueAsync(reference, cancellationToken).ConfigureAwait(false);
            resolved = resolved.Remove(match.Groups["value"].Index, match.Groups["value"].Length)
                .Insert(match.Groups["value"].Index, secret);
        }

        return resolved;
    }

    private void EnsureDirectSecretAuthorized(
        bool allowCatalogAuthorizedSecrets,
        ExecutionIdentity? identity,
        IConnectionCatalogProvider? connectionCatalog)
    {
        if (allowCatalogAuthorizedSecrets)
            return;

        // When running under an authenticated execution identity or against a governed shared catalog
        // / Portal secret store, scripts must not bypass SHARED: ACLs via raw SECRET: references.
        var isGovernedCatalog = connectionCatalog is not null
            && connectionCatalog is not LocalConnectionCatalogProvider
            && !string.Equals(connectionCatalog.ProviderName, "Unconfigured", StringComparison.OrdinalIgnoreCase);
        var isPortalSecretStore = string.Equals(secretProvider?.ProviderName, "PortalStore", StringComparison.OrdinalIgnoreCase);

        // COMPAT_BREAK: 0.24 — a hosted run without an identity is unscoped, not local: it is bound
        // like any other identity and may use only catalog-authorized secrets.
        var hostedUnscoped = identity is null && HostedRun.IsActive();
        if (identity is null && !isGovernedCatalog && !isPortalSecretStore && !hostedUnscoped)
            return;

        if (identity is { IsAdmin: true })
            return;

        var actor = string.IsNullOrWhiteSpace(identity?.RealUser) ? "unknown" : identity.RealUser;
        var effective = string.IsNullOrWhiteSpace(identity?.EffectiveUser) ? actor : identity.EffectiveUser;
        SecurityEventRuntime.Emit(SecurityEventContract.Create(
            SecurityEventSeverity.Error,
            SecurityEventType.OperationDenied,
            actor,
            effective,
            "SECRET_REFERENCE",
            SecurityEventDecision.Denied,
            $"DIRECT_SECRET_USE_DENIED: Provider={secretProvider?.ProviderName ?? "(none)"}; Catalog={connectionCatalog?.ProviderName ?? "(none)"}"
                + (hostedUnscoped ? "; Run=HostedUnscoped" : "")) with
        {
            HostName = Environment.MachineName
        });

        throw new ExecutionException(hostedUnscoped
            ? "A scheduled job without an owner cannot use direct SECRET: references. Reference a SHARED: catalog " +
              "connection admitted for it (Governance:Connections:LegacyUnrestricted), or assign the job an owner and " +
              "reference a catalog connection granted to that owner."
            : "Direct SECRET: references in scripts require administrator authorization. Reference an authorized SHARED: catalog connection instead.");
    }

    internal static bool IsSecretReference(string value) =>
        value.Trim().StartsWith(SecretPrefix, StringComparison.OrdinalIgnoreCase);

    // A SECRET: reference on a field outside the resolvable set would otherwise reach the
    // connector as the literal text "SECRET:name" — reject it up front instead.
    private static ExecutionException UnresolvedSecretReferenceError(string key) =>
        new($"Connection field '{key}' uses a SECRET: reference, but secrets are only resolved for credential fields " +
            $"({string.Join(", ", SecretResolvableFields.CredentialKeys.Order(StringComparer.OrdinalIgnoreCase))})" +
            (SecretResolvableFields.OrganizationFields.Count > 0
                ? $" and organization-designated fields ({string.Join(", ", SecretResolvableFields.OrganizationFields.Order(StringComparer.OrdinalIgnoreCase))})"
                : string.Empty) +
            ". The connector would receive the literal reference text instead of the secret value. " +
            "To treat this field as sensitive, add it to Governance:Secrets:SensitiveConnectionFields.");

    private async Task<string> ResolveSecretValueAsync(string reference, CancellationToken cancellationToken)
    {
        if (secretProvider == null)
            throw new InvalidOperationException("A SECRET: reference was used, but no ISecretProvider is configured.");

        var name = reference[SecretPrefix.Length..].Trim();
        var result = await secretProvider.ResolveAsync(name, cancellationToken).ConfigureAwait(false);
        SecretRedactor.RegisterRuntimeSecret(result.Value);
        return result.Value;
    }

    [GeneratedRegex(@"(?i)(?:^|;)\s*(?<key>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<quote>['""]?)(?<value>SECRET:[^;'""]+)\k<quote>")]
    private static partial Regex ConnectionStringSecretFieldRegex();
}
