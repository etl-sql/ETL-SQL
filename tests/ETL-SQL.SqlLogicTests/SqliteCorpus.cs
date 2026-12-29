using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ETL_SQL.SqlLogicTests;

/// <summary>
/// The files that come from SQLite expect SQLite's print format. When a test asks for a text value as an integer, SQLite's
/// own test program prints the integer that the text starts with, or 0. The query itself returns the text there too.
/// Only the imported files use this format. In our own files, text in an integer column is a failure (#238).
/// </summary>
internal static class SqliteCorpus
{
    private const string CountsFile = "TEXT-AS-INTEGER.json";

    private static readonly Regex s_leadingInteger = new(@"\A\s*[+-]?[0-9]+", RegexOptions.CultureInvariant);

    public static string TextAsInteger(string text)
    {
        var match = s_leadingInteger.Match(text);
        return match.Success && long.TryParse(match.Value, out var number)
            ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "0";
    }

    /// <summary>The imported files under <paramref name="root"/>, as paths with '/'.</summary>
    public static IReadOnlySet<string> ReadImportedFiles(string root)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "upstream", "PROVENANCE.json")));
        return manifest.RootElement.GetProperty("files").EnumerateArray()
            .Select(file => file.GetProperty("path").GetString()!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The number of queries in each file that need the format. The run requires exactly these numbers: a wrong text column
    /// also prints as 0, so a new use of the format must be looked at.
    /// </summary>
    public static IReadOnlyDictionary<string, int> ReadExpectedCounts(string root) =>
        new Dictionary<string, int>(
            JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(Path.Combine(root, "upstream", CountsFile)))!,
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns what is wrong with the number of uses in one file, or null.</summary>
    public static string? CheckCount(IReadOnlyDictionary<string, int> expected, string path, int actual)
    {
        var recorded = expected.GetValueOrDefault(path);
        return actual == recorded
            ? null
            : $"{actual} queries printed text as an integer, but {CountsFile} records {recorded}. Check that each of them returns the right column.";
    }
}
