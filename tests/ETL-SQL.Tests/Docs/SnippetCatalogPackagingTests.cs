using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using ETL_SQL.Core.Metadata;
using Xunit;

namespace ETL_SQL.Tests.Docs;

/// <summary>
/// Source-to-embedded-to-loaded verification of the built-in Money Command catalog. The expected
/// set comes from the authored <c>snippets/*.md</c> files, never from a hardcoded count, so an
/// omitted file, an unexpected entry or a silent load failure each fail on their own evidence.
/// </summary>
public sealed class SnippetCatalogPackagingTests
{
    private const string ResourcePrefix = "ETL_SQL.Core.Resources.Help.Snippets.";

    /// <summary>Compares the three inventories; returns one problem string per defect.</summary>
    internal static IReadOnlyList<string> Verify(
        IReadOnlyDictionary<string, string> source,
        IReadOnlyDictionary<string, string> embedded,
        IReadOnlyList<SnippetDef> loaded)
    {
        var problems = new List<string>();
        var names = StringComparer.OrdinalIgnoreCase;

        foreach (var file in source.Keys.Except(embedded.Keys, names).OrderBy(n => n, names))
            problems.Add($"omitted from embedded catalog: {file}");
        foreach (var file in embedded.Keys.Except(source.Keys, names).OrderBy(n => n, names))
            problems.Add($"unexpected embedded entry: {file}");

        var expectedTriggers = new Dictionary<string, string>(names);
        foreach (var (file, text) in source.OrderBy(kv => kv.Key, names))
        {
            var def = SnippetLibrary.TryParseSnippet(text, out var reason);
            if (def is null)
            {
                problems.Add($"source file {file} is not a valid snippet: {reason}");
                continue;
            }
            if (!expectedTriggers.TryAdd(def.Trigger, file))
                problems.Add($"duplicate trigger {def.Trigger} in {file} and {expectedTriggers[def.Trigger]}");
        }

        foreach (var (file, text) in embedded.OrderBy(kv => kv.Key, names))
        {
            if (source.TryGetValue(file, out var original) && Normalize(original) != Normalize(text))
                problems.Add($"embedded content differs from source: {file}");
            if (SnippetLibrary.TryParseSnippet(text, out _) is null)
                problems.Add($"embedded entry failed to parse (silent load failure): {file}");
        }

        var loadedTriggers = loaded.Select(d => d.Trigger).ToHashSet(names);
        foreach (var (trigger, file) in expectedTriggers.OrderBy(kv => kv.Key, names))
            if (!loadedTriggers.Contains(trigger))
                problems.Add($"intended snippet not loaded: {trigger} ({file})");
        foreach (var trigger in loadedTriggers.Except(expectedTriggers.Keys, names).OrderBy(t => t, names))
            problems.Add($"loaded snippet has no source file: {trigger}");
        if (loaded.Count != loadedTriggers.Count)
            problems.Add("loaded catalog contains duplicate triggers");

        return problems;
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n").TrimEnd();

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "snippets")) && File.Exists(Path.Combine(dir.FullName, "GOALS.md")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Repository root with snippets/ not found.");
    }

    private static Dictionary<string, string> ReadSource() =>
        Directory.GetFiles(Path.Combine(FindRepositoryRoot(), "snippets"), "*.md")
            .Where(f => !Path.GetFileName(f).Equals("README.md", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => Path.GetFileName(f), File.ReadAllText, StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, string> ReadEmbedded()
    {
        var assembly = typeof(SnippetLibrary).Assembly;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames()
                     .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".md", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            result[name[ResourcePrefix.Length..]] = reader.ReadToEnd();
        }
        return result;
    }

    private static IReadOnlyList<SnippetDef> ReadLoaded() => new SnippetLibrary("").GetAll();

    [Fact]
    public void ShippedCatalog_SourceEmbeddedAndLoadedInventoriesAgree()
    {
        var source = ReadSource();
        Assert.NotEmpty(source);

        var problems = Verify(source, ReadEmbedded(), ReadLoaded());

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Verification_FailsWhenAnIntendedSourceFileIsOmittedFromTheEmbeddedCatalog()
    {
        var source = ReadSource();
        var embedded = ReadEmbedded();
        var omitted = embedded.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).First();
        var omittedTrigger = SnippetLibrary.TryParseSnippet(embedded[omitted], out _)!.Trigger;

        // A packaging omission removes the file from both the embedded set and what loads from it.
        var partialEmbedded = embedded.Where(kv => kv.Key != omitted).ToDictionary(kv => kv.Key, kv => kv.Value);
        var partialLoaded = ReadLoaded().Where(d => d.Trigger != omittedTrigger).ToList();

        var problems = Verify(source, partialEmbedded, partialLoaded);

        Assert.Contains(problems, p => p == $"omitted from embedded catalog: {omitted}");
        Assert.Contains(problems, p => p.StartsWith("intended snippet not loaded: " + omittedTrigger, StringComparison.Ordinal));
        // Both inventories shrinking together would pass a count comparison; this one does not.
        Assert.Equal(partialEmbedded.Count, partialLoaded.Count);
    }

    [Fact]
    public void Verification_FailsOnUnexpectedEmbeddedEntries()
    {
        var embedded = ReadEmbedded();
        embedded["zz_stray.md"] = "---\ntrigger: $zz_stray\nlabel: stray\n---\nSELECT 1;\n";

        var problems = Verify(ReadSource(), embedded, ReadLoaded());

        Assert.Contains("unexpected embedded entry: zz_stray.md", problems);
    }

    [Fact]
    public void Verification_FailsOnSilentLoadFailures()
    {
        var source = ReadSource();
        var embedded = ReadEmbedded();
        var victim = embedded.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).First();
        var victimTrigger = SnippetLibrary.TryParseSnippet(embedded[victim], out _)!.Trigger;

        // Present in source and embedded, but corrupted so the loader drops it.
        embedded[victim] = embedded[victim].Replace("trigger:", "trgger:", StringComparison.Ordinal);
        var loaded = ReadLoaded().Where(d => d.Trigger != victimTrigger).ToList();

        var problems = Verify(source, embedded, loaded);

        Assert.Contains(problems, p => p.StartsWith("embedded entry failed to parse", StringComparison.Ordinal) && p.EndsWith(victim, StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("intended snippet not loaded: " + victimTrigger, StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("embedded content differs from source", StringComparison.Ordinal));
    }

    // ── Structural metadata and placeholder validation is preserved and tightened ──

    private static string Snippet(string trigger, string body) => $"---\ntrigger: {trigger}\nlabel: label\n---\n{body}\n";

    [Theory]
    [InlineData("$")]
    [InlineData("$bad trigger")]
    [InlineData("bare")]
    [InlineData("$1starts_with_digit")]
    [InlineData("$PWD=value")]
    [InlineData("$tab\ttrigger")]
    public void MalformedTriggers_AreRejectedWithAReason(string trigger)
    {
        Assert.Null(SnippetLibrary.TryParseSnippet(Snippet(trigger, "SELECT 1;"), out var reason));
        Assert.Contains("trigger", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("$csv")]
    [InlineData("$page_layout")]
    [InlineData("$transform-dedup")]
    public void WellFormedTriggers_AreAccepted(string trigger) =>
        Assert.NotNull(SnippetLibrary.TryParseSnippet(Snippet(trigger, "SELECT «column»;"), out _));

    [Theory]
    [InlineData("SELECT « »;", "empty")]
    [InlineData("SELECT «»;", "empty")]
    [InlineData("SELECT «one «two» three»;", "nested")]
    [InlineData("SELECT «open;", "unbalanced")]
    [InlineData("SELECT close»;", "unbalanced")]
    public void MalformedPlaceholders_AreRejectedWithAReason(string body, string expected)
    {
        Assert.Null(SnippetLibrary.TryParseSnippet(Snippet("$test", body), out var reason));
        Assert.Contains(expected, reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingFrontMatterMetadata_IsRejected()
    {
        Assert.Null(SnippetLibrary.ParseSnippet("---\nlabel: no trigger\n---\nSELECT 1;"));
        Assert.Null(SnippetLibrary.ParseSnippet("SELECT 1;"));
    }
}
