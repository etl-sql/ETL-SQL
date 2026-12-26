using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core;

/// <summary>
/// The name that lineage shows for a connection instead of its server and database. The engine reads it;
/// a connector never gets it.
/// </summary>
public static partial class LineageName
{
    public const string Option = "LINEAGE_NAME";
    public const int MaximumLength = 200;

    private const string ConnectionSpace = "etl-sql://connection/";
    private const string AliasSpace = "etl-sql://alias/";

    // They separate the parts of a table's name, a server or a path.
    private static readonly char[] Separators = ['.', ':', '/', '\\'];

    public static bool IsOption(string key) => key.Trim().Equals(Option, StringComparison.OrdinalIgnoreCase);

    /// <summary>The name without spaces around it, or an error that says what is wrong with it.</summary>
    public static string Validate(string? value)
    {
        var name = value?.Trim() ?? "";
        if (IsValid(name)) return name;
        throw new ExecutionException(
            $"{Option} must have 1 to {MaximumLength} characters, and none of . : / \\ or control characters.");
    }

    public static bool IsValid(string name) =>
        name.Length is > 0 and <= MaximumLength && name.IndexOfAny(Separators) < 0 && !name.Any(char.IsControl);

    /// <summary>
    /// What to warn about when a name tells what it should replace, or null. The warning does not repeat the name,
    /// because a connection string in it can hold a password.
    /// </summary>
    public static string? WarningFor(string connection, string? name, IEnumerable<string> servers)
    {
        if (name == null) return null;
        var problem = name.IndexOfAny(['=', ';']) >= 0 ? "looks like a connection string"
            : servers.Any(server => IsWordIn(server, name)) ? "seems to contain the server name"
            : null;
        return problem == null ? null
            : $"The {Option} of connection '{connection}' {problem}. Lineage shows this name to everyone, also when servers are hidden. Use a general name, such as 'Sales Warehouse'.";
    }

    /// <summary>The first part of each server name in the settings of a connection, such as prod-sql01 for prod-sql01.example.com.</summary>
    public static IEnumerable<string> ServersIn(string? connectorType, string? target, IEnumerable<KeyValuePair<string, string>>? options)
    {
        // The "Data Source" of a file database is a file.
        if (LineageTracker.IsFileConnector(connectorType) || "SQLITE".Equals(connectorType, StringComparison.OrdinalIgnoreCase)) return [];
        var places = (options ?? []).Where(o => ServerOptions.Contains(o.Key.Trim())).Select(o => o.Value).ToList();
        if (target != null)
        {
            places.AddRange(ServerField().Matches(target).Select(m => m.Groups[1].Value));
            if (target.Contains("://") || HostTargets.Contains(connectorType ?? "")) places.Add(target);
        }
        return places.SelectMany(p => p.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)).Select(FirstPart).Where(IsTelling);
    }

    private static readonly HashSet<string> ServerOptions = new(StringComparer.OrdinalIgnoreCase)
        { "SERVER", "HOST", "ACCOUNT", "URL", "URI", "ENDPOINT", "BOOTSTRAP_SERVERS", "TNS_NAME" };

    /// <summary>Connectors whose whole target can be a host.</summary>
    private static readonly HashSet<string> HostTargets = new(StringComparer.OrdinalIgnoreCase) { "FTP", "SFTP", "SMTP", "KAFKA" };

    /// <summary>Words that say what a service is and not where it is.</summary>
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
        { "localhost", "www", "api", "ftp", "sftp", "smtp", "mail", "db", "sql", "kafka" };

    private static string FirstPart(string server)
    {
        int scheme = server.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) server = server[(scheme + 3)..];
        else if (server.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) server = server[4..];
        server = server.TrimStart('/', '\\');
        int path = server.IndexOfAny(['/', '?', '#']);
        if (path >= 0) server = server[..path];
        server = server[(server.LastIndexOf('@') + 1)..];
        int end = server.IndexOfAny(Separators);
        return end < 0 ? server : server[..end];
    }

    private static bool IsTelling(string server) =>
        server.Length > 1 && !server.All(char.IsDigit) && !CommonWords.Contains(server);

    private static bool IsWordIn(string word, string text) =>
        Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The server of a connection string.</summary>
    [GeneratedRegex("""(?:^|;)\s*(?:server|host|address|addr|network address|account|data source)\s*=\s*["']?([^;"']+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerField();

    /// <summary>The OpenLineage namespace of a connection with this name. The type is not in it, so a database can move.</summary>
    public static string ToNamespace(string name) => ConnectionSpace + Uri.EscapeDataString(name);

    /// <summary>The OpenLineage namespace of a connection that has no name and whose server is hidden.</summary>
    public static string AliasNamespace(string alias) => AliasSpace + Uri.EscapeDataString(alias);

    /// <summary>Reads what <see cref="ToNamespace"/> wrote.</summary>
    public static bool TryFromNamespace(string? space, out string name) => TryRead(space, ConnectionSpace, out name);

    /// <summary>Reads what <see cref="AliasNamespace"/> wrote.</summary>
    public static bool TryAliasFromNamespace(string? space, out string alias) => TryRead(space, AliasSpace, out alias);

    private static bool TryRead(string? space, string prefix, out string value)
    {
        value = space?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true ? Uri.UnescapeDataString(space[prefix.Length..]) : "";
        return IsValid(value);
    }

    /// <summary>The connection alias at the start of a table's name; null for a temp table, a variable, a report or a dataset.</summary>
    public static string? AliasOf(string table)
    {
        int dot = table.IndexOf('.');
        return dot <= 0 || table[0] is '#' or '@' or '&' || table[..dot].Contains(':') ? null : table[..dot];
    }

    /// <summary>
    /// True for a formula that can name a table with its server or project: a subquery, a name with three parts or
    /// more, or a quoted name with a dot in it. Quotes and spaces allow many spellings, so it can't be cleaned safely.
    /// </summary>
    public static bool MayNameATable(string? formula) => formula != null && TableInFormula().IsMatch(formula);

    [GeneratedRegex("""\bSELECT\b|\.\s*(?:[\w-]+|\[[^\]]*\]|"[^"]*"|`[^`]*`)\s*\.|[\["`][^\]"`]*\.""", RegexOptions.IgnoreCase)]
    private static partial Regex TableInFormula();
}
