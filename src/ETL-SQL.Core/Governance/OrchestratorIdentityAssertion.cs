using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ETL_SQL.Core.Multitenancy;

namespace ETL_SQL.Core.Governance;

/// <summary>
/// Short-lived, HMAC-authenticated identity assertion issued by a Portal for the Orchestrator.
/// It is deliberately audience-bound and separate from the browser's Portal JWT, so neither token
/// can be replayed against the other service even when both are rooted in the same deployment.
/// </summary>
public static class OrchestratorIdentityAssertion
{
    public const string HeaderName = "X-Orchestrator-Identity";
    public const string RequireVerifiedCallerHeader = "X-Orchestrator-Require-Verified-Caller";
    public const string Issuer = "etl-sql-portal";
    public const string Audience = "etl-sql-orchestrator-api";

    /// <summary>
    /// Version 2 carries the caller's scopes, which cap what any object grant can authorize.
    ///
    /// <para>v1 is rejected outright rather than accepted for a rolling-upgrade window. A v1 token
    /// carries no scopes, and a token with no scopes is indistinguishable from one whose scopes are
    /// simply empty — so accepting it would mean choosing between refusing every legacy caller and
    /// treating "unscoped" as "unlimited", and the second is a privilege escalation wearing a
    /// compatibility shim. No release shipped a deployment that needs the window.</para>
    /// </summary>
    public const int CurrentVersion = 2;
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string Create(OrchestratorCaller caller, string signingSecret, DateTimeOffset? now = null)
    {
        ValidateSecret(signingSecret);
        var issuedAt = now ?? DateTimeOffset.UtcNow;
        var payload = new OrchestratorIdentityPayload(
            CurrentVersion,
            Issuer,
            Audience,
            issuedAt.ToUnixTimeSeconds(),
            issuedAt.Add(DefaultLifetime).ToUnixTimeSeconds(),
            Guid.NewGuid().ToString("N"),
            caller.SubjectType,
            caller.SubjectId,
            caller.DisplayName,
            caller.Roles,
            caller.GroupIds,
            caller.TenantId,
            caller.Scopes,
            caller.GroupNames,
            caller.Groups);
        var encodedPayload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions));
        var signature = Sign(encodedPayload, signingSecret);
        return encodedPayload + "." + Base64UrlEncode(signature);
    }

    public static bool TryValidate(
        string? assertion,
        string signingSecret,
        out OrchestratorCaller? caller,
        out string error,
        DateTimeOffset? now = null)
    {
        caller = null;
        error = string.Empty;
        try
        {
            ValidateSecret(signingSecret);
            if (string.IsNullOrWhiteSpace(assertion))
            {
                error = "A federated Orchestrator identity assertion is required.";
                return false;
            }

            var separator = assertion.IndexOf('.');
            if (separator <= 0 || separator != assertion.LastIndexOf('.'))
            {
                error = "The Orchestrator identity assertion is malformed.";
                return false;
            }

            var encodedPayload = assertion[..separator];
            var suppliedSignature = Base64UrlDecode(assertion[(separator + 1)..]);
            var expectedSignature = Sign(encodedPayload, signingSecret);
            if (suppliedSignature.Length != expectedSignature.Length
                || !CryptographicOperations.FixedTimeEquals(suppliedSignature, expectedSignature))
            {
                error = "The Orchestrator identity assertion signature is invalid.";
                return false;
            }

            var payload = JsonSerializer.Deserialize<OrchestratorIdentityPayload>(
                Base64UrlDecode(encodedPayload), JsonOptions);
            if (payload is null
                || payload.Version != CurrentVersion
                || !string.Equals(payload.Issuer, Issuer, StringComparison.Ordinal)
                || !string.Equals(payload.Audience, Audience, StringComparison.Ordinal))
            {
                error = "The Orchestrator identity assertion has an invalid issuer, audience, or version.";
                return false;
            }

            var observedAt = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
            if (payload.IssuedAt > observedAt + 30 || payload.ExpiresAt < observedAt
                || payload.ExpiresAt - payload.IssuedAt > (long)DefaultLifetime.TotalSeconds)
            {
                error = "The Orchestrator identity assertion is expired or outside its allowed lifetime.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(payload.SubjectType)
                || string.IsNullOrWhiteSpace(payload.SubjectId)
                || string.IsNullOrWhiteSpace(payload.Nonce))
            {
                error = "The Orchestrator identity assertion does not identify a principal.";
                return false;
            }

            string? tenantId = null;
            if (!string.IsNullOrWhiteSpace(payload.TenantId))
                tenantId = TenantId.FromTrustedSource(payload.TenantId).Value;

            caller = new OrchestratorCaller(
                Normalize(payload.SubjectType, 32),
                Normalize(payload.SubjectId, 128),
                Normalize(payload.DisplayName, 128),
                NormalizeMany(payload.Roles, 64),
                NormalizeMany(payload.GroupIds, 128),
                tenantId,
                NormalizeMany(payload.Scopes, 64),
                NormalizeMany(payload.GroupNames, 128),
                NormalizeGroups(payload.Groups));
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            error = "The Orchestrator identity assertion is malformed.";
            return false;
        }
    }

    public static void ValidateSecret(string signingSecret)
    {
        if (string.IsNullOrWhiteSpace(signingSecret) || Encoding.UTF8.GetByteCount(signingSecret) < 32)
            throw new ArgumentException("Orchestrator identity signing secret must contain at least 32 UTF-8 bytes.", nameof(signingSecret));
    }

    internal static byte[] Sign(string encodedPayload, string signingSecret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signingSecret));
        return hmac.ComputeHash(Encoding.ASCII.GetBytes(encodedPayload));
    }

    internal static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Base64UrlDecode(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        normalized += (normalized.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new FormatException() };
        return Convert.FromBase64String(normalized);
    }

    private static string Normalize(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var character in value.Trim())
        {
            if (character is < (char)0x20 or > (char)0x7E) continue;
            if (builder.Length == maxLength) break;
            builder.Append(character);
        }
        return builder.ToString();
    }

    private static string[] NormalizeMany(IReadOnlyList<string>? values, int maxLength)
    {
        if (values is null || values.Count == 0) return [];
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            var normalized = Normalize(value, maxLength);
            if (normalized.Length > 0) unique.Add(normalized);
        }
        return [.. unique];
    }

    // Names keep every letter here: a shortened name could look like another group's.
    private static PrincipalGroup[]? NormalizeGroups(IReadOnlyList<PrincipalGroup>? groups) => groups is null ? null :
    [
        .. groups.Where(g => g is { Key: not null, Name: not null })
            .Select(g => new PrincipalGroup(Normalize(g.Key, 128), g.Name.Trim()))
            .Where(g => g.Key.Length > 0 && g.Name.Length > 0)
    ];

    private sealed record OrchestratorIdentityPayload(
        int Version,
        string Issuer,
        string Audience,
        long IssuedAt,
        long ExpiresAt,
        string Nonce,
        string SubjectType,
        string SubjectId,
        string DisplayName,
        IReadOnlyList<string> Roles,
        IReadOnlyList<string> GroupIds,
        string? TenantId = null,
        IReadOnlyList<string>? Scopes = null,
        IReadOnlyList<string>? GroupNames = null,
        IReadOnlyList<PrincipalGroup>? Groups = null);
}

public sealed record OrchestratorCaller(
    string SubjectType,
    string SubjectId,
    string DisplayName,
    IReadOnlyList<string> Roles,
    /// <summary>
    /// The caller's group <b>principal keys</b> — stable, opaque, and what an object grant is written
    /// against. Not the numeric row ids these once were: a row id is only stable while the row is, so
    /// a grant that followed one could be inherited by whoever the id later belonged to.
    /// </summary>
    IReadOnlyList<string> GroupIds,
    string? TenantId = null,
    /// <summary>
    /// The scopes the issuing Portal attached to this caller. A <b>ceiling</b>, never a grant: it caps
    /// what an object ACL can authorize and widens nothing. Empty for an interactive user, whose
    /// authority is their roles and grants; a service caller with no scopes can do nothing.
    /// </summary>
    IReadOnlyList<string>? Scopes = null,
    /// <summary>
    /// The caller's group <em>names</em>, carried alongside <see cref="GroupIds"/> because the two
    /// answer different questions. A grant resolves against the key, which is stable across renames
    /// and re-provisioning; row-level security asks <c>HAS_GROUP('Finance')</c>, which is the name a
    /// script author wrote. Carrying only one means one of those silently never matches.
    /// </summary>
    IReadOnlyList<string>? GroupNames = null,
    /// <summary>
    /// The same groups with key and name together, for a caller who names a group and means its key.
    /// Null from a Portal that doesn't send it yet.
    /// </summary>
    IReadOnlyList<PrincipalGroup>? Groups = null)
{
    /// <summary>Scopes as a non-null list, so callers need not repeat the empty check.</summary>
    public IReadOnlyList<string> EffectiveScopes => Scopes ?? [];

    /// <summary>Group names as a non-null list. See <see cref="GroupNames"/>.</summary>
    public IReadOnlyList<string> EffectiveGroupNames => GroupNames ?? [];

    /// <summary>
    /// One entry for each of <see cref="GroupIds"/>, which stays the only list that decides membership.
    /// Without a name from the Portal, the key stands in for it.
    /// </summary>
    public IReadOnlyList<PrincipalGroup> EffectiveGroups =>
        [.. GroupIds.Select(id => Groups?.FirstOrDefault(g => g.Key.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? new(id, id))];

    public string PrincipalKey => $"{SubjectType}:{SubjectId}";
    public string AuditActor => string.IsNullOrWhiteSpace(DisplayName)
        ? PrincipalKey
        : $"{PrincipalKey}:{DisplayName}";

    public bool IsInRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
}
