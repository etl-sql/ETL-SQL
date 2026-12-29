using System;
using System.Collections.Generic;
using System.Globalization;

namespace ETL_SQL.TestSupport;

/// <summary>
/// Settings that declare a test host one trusted domain, so jobs may run inside the service process.
/// Without them an in-process run is refused (the default for any host). The expiry is always in the
/// future, and the scope is the host's one partition.
/// </summary>
internal static class TrustedLocalHost
{
    /// <summary>
    /// A declaration for a host with no tenant (<c>_unscoped</c>); such a host must not require
    /// federated identity, which would let more than one tenant partition reach it.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string?>> Declaration() =>
        DeclarationFor("_unscoped", requireFederatedIdentity: false);

    /// <summary>A declaration for a host fixed to one tenant (<c>Orchestrator:TenantId</c>).</summary>
    public static IEnumerable<KeyValuePair<string, string?>> DeclarationForTenant(string tenantId) =>
        DeclarationFor(tenantId, requireFederatedIdentity: null);

    /// <summary>Adds the unscoped declaration to <paramref name="settings"/> and returns it.</summary>
    public static T Declared<T>(T settings) where T : IDictionary<string, string?>
    {
        foreach (var (key, value) in Declaration())
            settings[key] = value;
        return settings;
    }

    private static IEnumerable<KeyValuePair<string, string?>> DeclarationFor(string scope, bool? requireFederatedIdentity)
    {
        yield return new("Execution:TrustDomain", "SingleTrusted");
        yield return new("Execution:TrustDomainDeclaration:Custodian", "test-custodian");
        yield return new("Execution:TrustDomainDeclaration:Scope", scope);
        yield return new("Execution:TrustDomainDeclaration:ExpiresUtc",
            DateTimeOffset.UtcNow.AddDays(30).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        if (requireFederatedIdentity is { } require)
            yield return new("Orchestrator:RequireFederatedIdentity", require ? "true" : "false");
        else
            yield return new("Orchestrator:TenantId", scope);
    }
}
