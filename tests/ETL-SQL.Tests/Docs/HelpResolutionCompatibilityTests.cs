using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Metadata;
using Xunit;
using static ETL_SQL.Tests.Docs.HelpTestHarness;

namespace ETL_SQL.Tests.Docs;

/// <summary>
/// HELP resolution compatibility and candidate validity. The compatibility baseline is the
/// pre-Discoverability resolver: an exact unqualified topic opens its top-level page (statement,
/// keyword, operation), and category-qualified forms select their own category.
/// </summary>
public sealed class HelpResolutionCompatibilityTests
{
    [Theory]
    [InlineData("CREATE JOB")]
    [InlineData("CREATE SCHEDULE")]
    [InlineData("TRIGGER")]
    public async Task JobCommandsResolveSchedulingHelp(string topic)
    {
        var (h, l) = NewHarness();
        await RunAsync(h, "HELP " + topic);
        Assert.Contains("TRIGGER JOB", l.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GotoHelpExplainsLabelsAndBatchScope()
    {
        var (h, l) = NewHarness();
        await RunAsync(h, "HELP GOTO");
        Assert.Contains("GOTO Cleanup;", l.Output, StringComparison.Ordinal);
        Assert.Contains("same GO batch", l.Output, StringComparison.OrdinalIgnoreCase);
    }

    // Words the handler treats as category/redirect selectors rather than topics.
    private static readonly HashSet<string> CategorySelectors = new(StringComparer.OrdinalIgnoreCase)
        { "CONNECTION", "FUNCTION", "SNIPPETS", "REPORT", "VISUAL", "STATEMENT" };

    private static (Harness H, RecordingLogger L) NewHarness()
    {
        var logger = new RecordingLogger();
        return (Create(logger), logger);
    }

    [Fact]
    public async Task BareHelpDirectory_OpensDirectoryManagement_AndQualifiedFormOpensTheFunction()
    {
        var (h, l) = NewHarness();
        var topLevel = h.Docs.GetTopLevelHelp("DIRECTORY");
        var function = h.Docs.GetHelp("FUNCTION", "DIRECTORY");
        Assert.False(string.IsNullOrWhiteSpace(topLevel));
        Assert.False(string.IsNullOrWhiteSpace(function));
        Assert.NotEqual(topLevel, function);

        await RunAsync(h, "HELP DIRECTORY");
        Assert.Equal("HELP: DIRECTORY", l.Lines[0]);
        Assert.Contains(topLevel!, l.Lines);

        l.Lines.Clear();
        await RunAsync(h, "HELP FUNCTION DIRECTORY");
        Assert.Equal("HELP: FUNCTION DIRECTORY", l.Lines[0]);
        Assert.Contains(function!, l.Lines);
        Assert.DoesNotContain(topLevel!, l.Lines);

        l.Lines.Clear();
        await RunAsync(h, "HELP FUNCTION directory");   // case-insensitive qualified form
        Assert.Contains(function!, l.Lines);
    }

    [Fact]
    public async Task EveryExactTopLevelTopic_ResolvesToItsOwnPage_AsBeforeDiscoverability()
    {
        var (h, l) = NewHarness();
        var checkedTopics = 0;
        foreach (var topic in h.Docs.GetTopics().Where(t => !CategorySelectors.Contains(t)).OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
        {
            var page = h.Docs.GetTopLevelHelp(topic);
            if (string.IsNullOrWhiteSpace(page)) continue;

            // Legacy resolver: GetHelp(topic) returned the top-level page whenever one existed.
            Assert.Equal(page, h.Docs.GetHelp(topic));

            l.Lines.Clear();
            await RunAsync(h, "HELP " + FormatToken(topic));
            Assert.True(l.Lines.Contains(page), $"HELP {topic} did not open its top-level page. {FirstDifference(page, l.Lines)}");
            checkedTopics++;
        }
        Assert.True(checkedTopics > 20);
    }

    private static string FirstDifference(string page, List<string> written)
    {
        if (written.Count < 2) return $"Written: {string.Join(" | ", written)}";
        var (expected, actual) = (page.Split('\n'), written[1].Split('\n'));
        var line = expected.Zip(actual).TakeWhile(p => p.First == p.Second).Count();
        return $"{written[0]}, line {line + 1}: expected '{expected.ElementAtOrDefault(line)}', written '{actual.ElementAtOrDefault(line)}'";
    }

    [Fact]
    public void OverlappingNames_AreAudited_AndEveryOverlapHasADeterministicQualifiedRoute()
    {
        var (h, _) = NewHarness();
        var overlaps = new List<string>();
        foreach (var topic in h.Docs.GetTopics().Where(t => !string.IsNullOrWhiteSpace(h.Docs.GetTopLevelHelp(t))))
        {
            foreach (var category in h.Docs.GetTopics().Where(c => c != topic))
            {
                var qualified = h.Docs.GetHelp(category, topic);
                if (string.IsNullOrWhiteSpace(qualified)) continue;
                // Overlap: a top-level page and a category page share a name. Both must differ in
                // content only if they are different documents; the qualified route must exist.
                overlaps.Add($"{topic} (top-level) overlaps {category} {topic}");
            }
        }

        // Documented overlaps; a new entry must be reviewed for the bare-HELP precedence rule.
        // Precedence: exact top-level page > FUNCTION page > other category page > registries.
        Assert.Contains(overlaps, o => o.StartsWith("DIRECTORY (top-level) overlaps FUNCTION", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PrefixDiscovery_StillOffersBothDirectoryRoutes()
    {
        var (h, l) = NewHarness();
        await RunAsync(h, "HELP DIRECT");
        Assert.Contains("HELP DIRECTORY", l.Output, StringComparison.Ordinal);
        Assert.Contains("HELP FUNCTION DIRECTORY", l.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExactMatch_TakesPrecedenceOverLongerPrefixMatches()
    {
        var (h, l) = NewHarness();
        await RunAsync(h, "HELP DATEADD");
        Assert.DoesNotContain("Multiple HELP topics", l.Output, StringComparison.Ordinal);
        Assert.StartsWith("HELP: ", l.Lines[0], StringComparison.Ordinal);
    }

    // ── Candidate validity ──

    private static string FormatToken(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z_@][A-Za-z0-9_@]*$") ? name : $"'{name}'";

    private static IEnumerable<string> ProbePrefixes(Harness h)
    {
        // Every first letter, digit and the Money Command sigil, plus the two-letter prefixes that
        // the first pass actually produces.
        var firstPass = new List<string>();
        for (var c = 'A'; c <= 'Z'; c++) firstPass.Add(c.ToString());
        firstPass.AddRange(["$", "@", "_"]);
        var all = new HashSet<string>(firstPass, StringComparer.OrdinalIgnoreCase);
        foreach (var p in firstPass.Where(p => char.IsLetter(p[0])))
            foreach (var cand in h.Handler.FindCandidates(p, h.Context))
                if (cand.Name.Length >= 2 && char.IsLetter(cand.Name[1]))
                    all.Add(cand.Name[..2]);
        return all.OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EveryEmittedCandidateCommand_ResolvesToItsIntendedTopic()
    {
        var (h, l) = NewHarness();
        var seenCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<string>();

        foreach (var prefix in ProbePrefixes(h))
        {
            foreach (var cand in h.Handler.FindCandidates(prefix, h.Context))
            {
                if (!seenCommands.Add(cand.Command)) continue;
                l.Lines.Clear();
                try
                {
                    await RunAsync(h, cand.Command);
                }
                catch (Exception ex)
                {
                    failures.Add($"{cand.Command}: {ex.GetType().Name} {ex.Message}");
                    continue;
                }

                var header = l.Lines.FirstOrDefault() ?? string.Empty;
                var name = cand.Name.TrimStart('$');
                var isCategoryIndex = cand.Category == "TOPIC" && CategorySelectors.Contains(cand.Name);
                var intended = isCategoryIndex
                    ? !l.Output.Contains("No help topic matched", StringComparison.Ordinal)
                      && !l.Output.Contains("Multiple HELP topics match", StringComparison.Ordinal)
                    : header.StartsWith("HELP: ", StringComparison.Ordinal)
                    && header.Contains(name, StringComparison.OrdinalIgnoreCase)
                    && !l.Output.Contains("No help topic matched", StringComparison.Ordinal)
                    && !l.Output.Contains("Multiple HELP topics match", StringComparison.Ordinal);
                if (!intended)
                    failures.Add($"{cand.Command} -> '{header}'");
            }
        }

        Assert.True(seenCommands.Count > 100, "candidate probe covered too little of the corpus");
        Assert.True(failures.Count == 0, "Candidates that do not resolve:\n" + string.Join("\n", failures));
    }

    [Theory]
    [InlineData("HELP 'MATCH-RECOGNIZE'")]
    [InlineData("HELP 'SELECT-MODIFIERS'")]
    [InlineData("HELP 'SERVICE-ACCOUNTS'")]
    [InlineData("HELP 'SET-OPERATIONS'")]
    [InlineData("HELP SEND")]
    public async Task PreviouslyFailingCandidates_NowResolve(string command)
    {
        var (h, l) = NewHarness();
        await RunAsync(h, command);
        Assert.DoesNotContain("No help topic matched", l.Output, StringComparison.Ordinal);
        // A group with several pages (SEND) lists them; every other form opens its page.
        Assert.True(l.Lines[0].StartsWith("HELP: ", StringComparison.Ordinal)
            || l.Lines[0].StartsWith("Multiple HELP topics match", StringComparison.Ordinal));
    }

    [Fact]
    public void Candidates_AreUniqueOrderedStableAndCategoryQualified()
    {
        var (h, _) = NewHarness();
        foreach (var prefix in new[] { "S", "D", "DATE", "SE", "$", "T" })
        {
            var first = h.Handler.FindCandidates(prefix, h.Context);
            var again = h.Handler.FindCandidates(prefix.ToLowerInvariant(), h.Context);

            Assert.Equal(first.Select(c => c.Command), again.Select(c => c.Command));
            Assert.Equal(first.Count, first.Select(c => (c.Category, c.Name)).Distinct().Count());
            Assert.Equal(first.Count, first.Select(c => c.Command).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            var ordered = first.OrderBy(c => c.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
            Assert.Equal(ordered.Select(c => c.Command), first.Select(c => c.Command));

            foreach (var c in first.Where(c => c.Category is not "TOPIC"))
                Assert.StartsWith("HELP " + (c.Category == "SNIPPETS" ? "SNIPPETS" : FormatToken(c.Category)) + " ", c.Command, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DisplayLimit_ShowsExactlyTheCapAndReportsTheOmittedCount()
    {
        var (h, l) = NewHarness();
        var total = h.Handler.FindCandidates("S", h.Context).Count;
        Assert.True(total > Cap);

        await RunAsync(h, "HELP S");

        Assert.Equal(Cap, l.Lines.Count(x => x.Contains(" -> HELP ", StringComparison.Ordinal)));
        Assert.Contains($"... and {total - Cap} more match(es) not shown", l.Output, StringComparison.Ordinal);
        Assert.Contains($"({total} total)", l.Output, StringComparison.Ordinal);
    }

    private const int Cap = ETL_SQL.Engine.Handlers.HelpStatementHandler.MaxCandidateListItems;

    [Fact]
    public async Task GroupWithoutItsOwnPage_OffersItsSubTopics()
    {
        var (h, l) = NewHarness();
        var send = h.Handler.FindCandidates("SEND", h.Context);
        Assert.DoesNotContain(send, c => c.Category == "TOPIC" && c.Name == "SEND");
        Assert.NotEmpty(send);

        await RunAsync(h, "HELP SEND");
        Assert.DoesNotContain("No help topic matched", l.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SnippetCandidates_UseParserSupportedForms()
    {
        var (h, l) = NewHarness();
        var hyphenated = new SnippetLibrary("").GetAll().First(s => s.Trigger.Contains('-'));
        var cands = h.Handler.FindCandidates(hyphenated.Trigger, h.Context);
        var candidate = Assert.Single(cands, c => c.Name == hyphenated.Trigger);

        await RunAsync(h, candidate.Command);
        Assert.Contains($"HELP: SNIPPET {hyphenated.Trigger}", l.Lines);
    }

    [Fact]
    public async Task ScopedSnippetPrefixList_EmitsRunnableQuotedCommandsForHyphenatedTriggers()
    {
        var (h, l) = NewHarness();
        await RunAsync(h, "HELP SNIPPETS 'transform-'");
        var commands = l.Lines
            .Where(line => line.Contains(" -> HELP ", StringComparison.Ordinal))
            .Select(line => line[(line.IndexOf(" -> ", StringComparison.Ordinal) + 4)..].Trim())
            .ToList();

        Assert.NotEmpty(commands);
        Assert.Contains(commands, c => c.Contains("'transform-", StringComparison.OrdinalIgnoreCase));

        foreach (var cmd in commands)
        {
            l.Lines.Clear();
            await RunAsync(h, cmd);
            Assert.StartsWith("HELP: SNIPPET ", l.Lines[0], StringComparison.Ordinal);
            Assert.DoesNotContain("No help topic matched", l.Output, StringComparison.Ordinal);
        }
    }
}
