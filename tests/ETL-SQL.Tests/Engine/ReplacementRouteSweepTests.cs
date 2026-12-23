using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #260: a statement replaces a destination only through <c>DestinationReplacement</c>, which keeps the previous
/// contents until the new result is complete. Any other call in the engine that empties or overwrites a destination
/// fails here until it goes through that class or is listed with its reason.
/// </summary>
public sealed class ReplacementRouteSweepTests
{
    private static readonly Dictionary<string, (int Count, string Reason)> Allowed = new(StringComparer.Ordinal)
    {
        ["Services/DestinationReplacement.cs"] = (4, "the shared route itself"),
        ["Handlers/SelectStatementHandler.cs"] = (1, "empties a destination with no safe method, after asking DestinationReplacement"),
        ["Handlers/TransformStatementHandler.cs"] = (2, "same, and the batch write that follows it"),
        ["Handlers/TruncateTableStatementHandler.cs"] = (1, "TRUNCATE TABLE is meant to empty the table"),
        ["Handlers/DeleteStatementHandler.cs"] = (1, "whole-table rewrite in one write (#260 step 6)"),
        ["Handlers/UpdateStatementHandler.cs"] = (1, "whole-table rewrite in one write (#260 step 6)"),
        ["Handlers/MergeStatementHandler.cs"] = (1, "whole-table rewrite in one write (#260 step 6)"),
        ["Handlers/EmailStatementHandler.cs"] = (1, "sends a message; nothing is replaced"),
        ["Handlers/ReplayQuarantineStatementHandler.cs"] = (2, "fills a private work table"),
        ["Services/TempTableStorageRouter.cs"] = (1, "fills a new temporary table"),
        ["Storage/VariableDataSource.cs"] = (1, "a table variable in memory"),
    };

    [Fact]
    public void OnlyTheSharedRouteReplacesADestination()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "src", "ETL-SQL.Engine"))) root = root.Parent;
        var engine = Path.Combine(Assert.IsType<DirectoryInfo>(root).FullName, "src", "ETL-SQL.Engine");

        var found = Directory.EnumerateFiles(engine, "*.cs", SearchOption.AllDirectories)
            .Select(file => (Name: Path.GetRelativePath(engine, file).Replace('\\', '/'), Count: Replacements(File.ReadAllText(file))))
            .Where(f => f.Count > 0 && !f.Name.StartsWith("obj/", StringComparison.Ordinal) && !f.Name.StartsWith("bin/", StringComparison.Ordinal))
            .ToDictionary(f => f.Name, f => f.Count);

        var drift = found.Keys.Union(Allowed.Keys).Order(StringComparer.Ordinal)
            .Where(name => found.GetValueOrDefault(name) != Allowed.GetValueOrDefault(name).Count)
            .Select(name => $"{name}: found {found.GetValueOrDefault(name)}, listed {Allowed.GetValueOrDefault(name).Count}")
            .ToList();
        Assert.True(drift.Count == 0, "Use DestinationReplacement, or list the call with its reason:\n" + string.Join("\n", drift));
    }

    [Theory]
    [InlineData("await MutationGuard.WriteBatches(d, new[] { t }.ToAsyncEnumerable());", 1)] // append is false by default
    [InlineData("await MutationGuard.WriteBatches(d,\n  Batches(a, b), append: false, token);", 1)]
    [InlineData("await MutationGuard.WriteBatches(d, b, append: !replace);", 1)]
    [InlineData("await MutationGuard.TruncateAsync(d);", 1)]
    [InlineData("await d.TruncateAsync();", 1)]
    [InlineData("await MutationGuard.WriteBatches(d, Batches(a), append: true, token);", 0)]
    [InlineData("await MutationGuard.WriteWorkTable(d, b, append: false);", 0)]
    public void TheSweepRecognizesAReplacement(string code, int expected) => Assert.Equal(expected, Replacements(code));

    private static int Replacements(string source)
    {
        var count = Regex.Matches(source, @"\.TruncateAsync\(").Count;
        foreach (Match call in Regex.Matches(source, @"MutationGuard\.WriteBatches\("))
        {
            var (at, depth) = (call.Index + call.Length, 1);
            while (depth > 0 && at < source.Length) depth += source[at++] switch { '(' => 1, ')' => -1, _ => 0 };
            if (!Regex.IsMatch(source[call.Index..at], @"append:\s*true\b")) count++;
        }
        return count;
    }
}
