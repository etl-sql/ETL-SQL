using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using ETL_SQL.Core.Common;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>The storage kind of a resolved write target.</summary>
public enum TargetKind
{
    Temp,
    Local,
    Database,
    File,
    Stream,
}

/// <summary>
/// Pure, credential-free identity for a write target (issue #166 / DESIGN-166a §4.1).
/// Never conflates <c>#stg</c> with <c>stg</c> or same-named tables across connections.
/// </summary>
public sealed record TargetIdentity(
    TargetKind Kind,
    string? ConnectionIdentity,
    string ObjectName,
    string DisplayName)
{
    /// <summary>
    /// Deterministic canonical key for history storage and lookup.
    /// Contains no credentials, connection strings, or URL query strings.
    /// </summary>
    public string HistoryKey
    {
        get
        {
            var kind = Kind.ToString().ToLowerInvariant();
            var conn = string.IsNullOrEmpty(ConnectionIdentity)
                ? string.Empty
                : ConnectionIdentity.ToLowerInvariant();
            var obj = Kind == TargetKind.File
                ? ObjectName
                : NormalizeObjectNameForKey(Kind, ObjectName);
            return $"{kind}|{conn}|{obj}";
        }
    }

    /// <summary>
    /// Bare table/object name for unqualified ambiguity checks.
    /// Preserves leading <c>#</c> and <c>&amp;</c> prefixes so temp targets never collide with local or database targets.
    /// </summary>
    public string BareObjectName
    {
        get
        {
            if (Kind is TargetKind.Temp or TargetKind.Local or TargetKind.File or TargetKind.Stream)
                return ObjectName;

            var lastDot = FindLastUnquotedDot(ObjectName);
            return lastDot >= 0 ? ObjectName[(lastDot + 1)..] : ObjectName;
        }
    }

    /// <summary>Sanitizes a display name so secrets, credentials, and URL query strings cannot leak.</summary>
    public static string SanitizeDisplayName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return string.Empty;

        var redacted = SecretRedactor.Redact(displayName.Trim()) ?? string.Empty;
        if (Uri.TryCreate(redacted, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Scheme)
            && uri.Scheme is not ("file" or "FILE") && uri.Scheme.Length > 1)
        {
            var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
            return uri.IsDefaultPort ? $"{uri.Scheme}://{uri.Host}{path}" : $"{uri.Scheme}://{uri.Host}:{uri.Port}{path}";
        }

        return redacted;
    }

    /// <summary>Strips URL userinfo and query strings for stream endpoint identities.</summary>
    public static string SanitizeStreamObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Scheme) && uri.Scheme.Length > 1)
        {
            var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
            return uri.IsDefaultPort ? $"{uri.Host}{path}".ToLowerInvariant() : $"{uri.Host}:{uri.Port}{path}".ToLowerInvariant();
        }

        var queryIdx = trimmed.IndexOfAny(['?', '#']);
        if (queryIdx >= 0) trimmed = trimmed[..queryIdx];
        return (SecretRedactor.Redact(trimmed) ?? string.Empty).ToLowerInvariant();
    }

    internal static string NormalizeObjectNameForKey(TargetKind kind, string objectName)
    {
        if (string.IsNullOrEmpty(objectName)) return string.Empty;
        if (kind is TargetKind.Temp or TargetKind.Local or TargetKind.Stream)
            return objectName.ToLowerInvariant();

        if (kind == TargetKind.File)
            return OperatingSystem.IsWindows() ? objectName.ToLowerInvariant() : objectName;

        // Database: preserve double-quoted/bracket-quoted identifier parts, fold unquoted parts.
        var parts = SplitQualifiedIdentifier(objectName);
        var sb = new StringBuilder(objectName.Length);
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0) sb.Append('.');
            var part = parts[i];
            if ((part.Length >= 2 && part[0] == '"' && part[^1] == '"')
                || (part.Length >= 2 && part[0] == '[' && part[^1] == ']')
                || (part.Length >= 2 && part[0] == '`' && part[^1] == '`'))
            {
                sb.Append(part);
            }
            else
            {
                sb.Append(part.ToLower(CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    internal static List<string> SplitQualifiedIdentifier(string name)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (quote != '\0')
            {
                current.Append(c);
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"') { quote = '"'; current.Append(c); }
            else if (c is '[') { quote = ']'; current.Append(c); }
            else if (c is '`') { quote = '`'; current.Append(c); }
            else if (c == '.')
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            else current.Append(c);
        }
        parts.Add(current.ToString());
        return parts;
    }

    private static int FindLastUnquotedDot(string name)
    {
        char quote = '\0';
        int last = -1;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"') quote = '"';
            else if (c is '[') quote = ']';
            else if (c is '`') quote = '`';
            else if (c == '.') last = i;
        }
        return last;
    }
}

/// <summary>Compares <see cref="TargetIdentity"/> instances by canonical kind, connection, and object identity.</summary>
public sealed class TargetIdentityComparer : IEqualityComparer<TargetIdentity>
{
    public static TargetIdentityComparer Instance { get; } = new();

    public bool Equals(TargetIdentity? x, TargetIdentity? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null) return false;
        if (x.Kind != y.Kind) return false;
        if (!string.Equals(x.ConnectionIdentity, y.ConnectionIdentity, StringComparison.OrdinalIgnoreCase))
            return false;

        var normX = TargetIdentity.NormalizeObjectNameForKey(x.Kind, x.ObjectName);
        var normY = TargetIdentity.NormalizeObjectNameForKey(y.Kind, y.ObjectName);
        return string.Equals(normX, normY, StringComparison.Ordinal);
    }

    public int GetHashCode(TargetIdentity obj)
    {
        var hash = new HashCode();
        hash.Add(obj.Kind);
        hash.Add(obj.ConnectionIdentity?.ToLowerInvariant(), StringComparer.Ordinal);
        hash.Add(TargetIdentity.NormalizeObjectNameForKey(obj.Kind, obj.ObjectName), StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
