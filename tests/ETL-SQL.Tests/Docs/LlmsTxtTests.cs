using System;
using System.IO;
using System.Linq;
using Xunit;

namespace ETL_SQL.Tests.Docs;

/// <summary>
/// Keeps the root <c>llms.txt</c> in sync with the cookbook indexes and proves every link resolves to
/// a file in the repo. Run with <c>ETLSQL_REGEN_LLMS_TXT=1</c> to rewrite it after adding a recipe.
/// </summary>
[Trait("Category", "Docs")]
public sealed class LlmsTxtTests
{
    private static readonly string RepoRoot =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void LlmsTxt_MatchesGenerator()
    {
        var expected = LlmsTxtGenerator.Generate(RepoRoot);
        var path = Path.Combine(RepoRoot, LlmsTxtGenerator.OutputPath);

        if (Environment.GetEnvironmentVariable("ETLSQL_REGEN_LLMS_TXT") == "1")
        {
            File.WriteAllText(path, expected);
            return;
        }

        Assert.True(File.Exists(path), "llms.txt is missing; regenerate with ETLSQL_REGEN_LLMS_TXT=1 dotnet test --filter LlmsTxtTests");
        Assert.True(Normalize(File.ReadAllText(path)) == Normalize(expected),
            "llms.txt is out of date; regenerate with ETLSQL_REGEN_LLMS_TXT=1 dotnet test --filter LlmsTxtTests");
    }

    [Fact]
    public void LlmsTxt_EveryLinkResolves()
    {
        var missing = LlmsTxtGenerator.LinkedPaths(RepoRoot)
            .Where(p => !File.Exists(Path.Combine(RepoRoot, p.Replace('/', Path.DirectorySeparatorChar))))
            .ToList();
        Assert.True(missing.Count == 0, "llms.txt links to missing files: " + string.Join(", ", missing));
    }

    [Fact]
    public void LlmsTxt_ListsEveryCookbookRecipe()
    {
        var linked = LlmsTxtGenerator.LinkedPaths(RepoRoot).ToHashSet(StringComparer.Ordinal);
        var unlisted = new[] { "etl", "report" }
            .SelectMany(c => Directory.GetFiles(Path.Combine(RepoRoot, "docs", "cookbooks", c), "*.md")
                .Where(f => !string.Equals(Path.GetFileName(f), "README.md", StringComparison.OrdinalIgnoreCase))
                .Select(f => $"docs/cookbooks/{c}/{Path.GetFileName(f)}"))
            .Where(p => !linked.Contains(p))
            .ToList();
        Assert.True(unlisted.Count == 0, "Recipes missing from their cookbook README (and so from llms.txt): " + string.Join(", ", unlisted));
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n").TrimEnd();
}
