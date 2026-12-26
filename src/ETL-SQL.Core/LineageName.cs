using System;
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
