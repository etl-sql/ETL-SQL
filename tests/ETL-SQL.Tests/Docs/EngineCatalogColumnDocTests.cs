using System.Text.RegularExpressions;
using ETL_SQL.Core;
using Xunit;

namespace ETL_SQL.Tests.Docs;

/// <summary>
/// SQL examples that read an <c>eng.*</c> table must use its real column names. Examples written with the C# property
/// names (<c>TargetTable</c> for <c>target_table</c>) fail with "Unknown column".
/// </summary>
public sealed class EngineCatalogColumnDocTests
{
    // Design records and roadmaps discuss code and past shapes, not runnable examples.
    private static readonly string[] Excluded = ["architecture/decisions/", "architecture/roadmaps/", "releases/"];

    [Fact]
    public void EngExamples_UseTheCatalogsColumnNames()
    {
        var docs = Path.Combine(RepoRoot(), "docs");
        var wrong = new List<string>();
        var examples = 0;
        foreach (var file in Directory.EnumerateFiles(docs, "*.md", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(docs, file).Replace('\\', '/');
            if (Excluded.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))) continue;

            foreach (Match block in Regex.Matches(File.ReadAllText(file).Replace("\r\n", "\n"), @"^```sql\n(?<sql>.*?)^```", RegexOptions.Singleline | RegexOptions.Multiline))
            {
                var sql = block.Groups["sql"].Value;
                foreach (var table in Regex.Matches(sql, @"\beng\.(?<table>\w+)").Select(m => m.Groups["table"].Value).Distinct())
                {
                    if (!EngineCatalog.TableColumns.TryGetValue(table, out var columns)) continue;
                    examples++;
                    wrong.AddRange(columns.Select(column => column.Name).Where(column => column.Contains('_'))
                        .Where(column => Regex.IsMatch(sql, $@"\b{PropertyName(column)}\b", RegexOptions.IgnoreCase))
                        .Select(column => $"{name}: eng.{table} has {column}, not {PropertyName(column)}"));
                }
            }
        }

        Assert.True(examples > 20, $"Only {examples} examples were read.");
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    private static string PropertyName(string column) =>
        string.Concat(column.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AGENTS.md"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
