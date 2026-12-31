using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Services;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Metadata;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// Handles the HELP statement, providing Markdown-first documentation, exact lookup,
/// category-scoped and unscoped prefix discovery, and consistent no-match guidance.
/// </summary>
public class HelpStatementHandler : IStatementHandler
{
    public const int MaxCandidateListItems = 30;

    public static readonly string[] CanonicalCategories =
    [
        "CONNECTION",
        "FUNCTION",
        "VISUAL",
        "REPORT",
        "SET",
        "VARIABLES",
        "SNIPPETS",
        "LOOP",
        "SHOW"
    ];

    /// <summary>One discoverable HELP topic: <c>Command</c> is a runnable statement that resolves to it.</summary>
    public sealed record HelpCandidate(string Category, string Name, string Command);

    private readonly IConnectorRegistry _connectorRegistry;
    private readonly ILogger _logger;
    private readonly SnippetLibrary _snippets;

    public HelpStatementHandler(IConnectorRegistry connectorRegistry, ILogger logger, SnippetLibrary? snippets = null)
    {
        _connectorRegistry = connectorRegistry;
        _logger = logger;
        _snippets = snippets ?? SnippetLibrary.Instance;
    }

    public Type SupportedStatementType => typeof(HelpStatement);

    /// <summary>Executes the HELP statement, displaying documentation or prefix-matched candidates.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (HelpStatement)statement;
        var topic = stmt.Topic?.Trim() ?? string.Empty;
        var subTopic = stmt.SubTopic?.Trim() ?? string.Empty;

        if ($"{topic} {subTopic}".Trim().ToUpperInvariant() is "CREATE JOB" or "CREATE SCHEDULE" or "TRIGGER" or "TRIGGER JOB")
        {
            topic = "SCHEDULE";
            subTopic = string.Empty;
        }

        // 1. Root Help
        if (string.IsNullOrEmpty(topic))
        {
            // Authored literals carry no secrets; they use the ordinary redacted path like every
            // other text that is not provenance-verified embedded documentation.
            _logger.WriteLine("ETL-SQL Help System", ConsoleColor.Cyan);
            _logger.WriteLine($"Categories: {string.Join(", ", CanonicalCategories)}");
            _logger.WriteLine("Examples:");
            _logger.WriteLine("  HELP SELECT           -- Direct command help");
            _logger.WriteLine("  HELP CONNECTION       -- List all data source types");
            _logger.WriteLine("  HELP VISUAL           -- List all chart/widget types");
            _logger.WriteLine("  HELP CONNECTION MSSQL -- Detailed connector options");
            _logger.WriteLine("  HELP SET BATCH_SIZE    -- SET option documentation");
            _logger.WriteLine("  HELP @@ROWCOUNT       -- System variable documentation");
            _logger.WriteLine("  HELP SNIPPETS         -- List all $trigger Money Commands");
            return;
        }

        // 2. Specialized Redirect: HELP STATEMENT <name>
        if (topic.Equals("STATEMENT", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(subTopic))
        {
            topic = subTopic;
            subTopic = string.Empty;
        }

        // 3. Category: CONNECTION
        if (topic.Equals("CONNECTION", StringComparison.OrdinalIgnoreCase))
        {
            HandleConnectionHelp(subTopic, context);
            return;
        }

        // 4. Category: FUNCTION
        if (topic.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase))
        {
            HandleFunctionHelp(subTopic, context);
            return;
        }

        // 5. Category: SNIPPETS
        if (topic.Equals("SNIPPETS", StringComparison.OrdinalIgnoreCase))
        {
            HandleSnippetsHelp(subTopic);
            return;
        }

        // 6. Category: REPORT / VISUAL (index redirects when no subtopic)
        if (topic.Equals("REPORT", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(subTopic))
        {
            // The report index is registered as the top-level REPORT page; fall back to the
            // INDEX sub-topic only when a registry stores it that way.
            var reportIndex = context.LanguageHelp.GetTopLevelHelp("REPORT");
            if (!string.IsNullOrWhiteSpace(reportIndex))
            {
                WriteHelpDocument("HELP: REPORT", reportIndex);
                return;
            }

            subTopic = "INDEX";
        }

        if (topic.Equals("VISUAL", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(subTopic))
        {
            topic = "REPORT";
            subTopic = "VISUAL";
        }

        // 7. Scoped lookup: HELP <topic> <subTopic>
        if (!string.IsNullOrEmpty(subTopic))
        {
            var scopedHelp = context.LanguageHelp.GetHelp(topic, subTopic);
            if (!string.IsNullOrWhiteSpace(scopedHelp))
            {
                WriteHelpDocument($"HELP: {topic.ToUpperInvariant()} {subTopic.ToUpperInvariant()}", scopedHelp);
                return;
            }

            // Scoped prefix fallback within the requested category/topic
            var scopedMatches = context.LanguageHelp.GetSubTopics(topic)
                .Where(sub => sub.StartsWith(subTopic, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(sub => sub, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (scopedMatches.Count == 1)
            {
                var matchedSub = scopedMatches[0];
                var resolved = context.LanguageHelp.GetHelp(topic, matchedSub);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    WriteHelpDocument($"HELP: {topic.ToUpperInvariant()} {matchedSub.ToUpperInvariant()}", resolved);
                    return;
                }
            }
            else if (scopedMatches.Count > 1)
            {
                var categoryUpper = topic.ToUpperInvariant();
                var candidates = scopedMatches
                    .Select(m => new HelpCandidate(categoryUpper, m.ToUpperInvariant(), $"HELP {FormatHelpToken(categoryUpper)} {FormatHelpToken(m.ToUpperInvariant())}"))
                    .ToList();
                WriteCandidateList($"{topic} {subTopic}", candidates);
                return;
            }

            WriteNoMatch($"{topic} {subTopic}");
            return;
        }

        // 8. Unscoped exact lookup. Precedence (the pre-Discoverability baseline, made deterministic):
        //    a. exact top-level page: statement, keyword, operation or category index
        //       (HELP DIRECTORY is directory management, HELP FILE is the file operation);
        //    b. FUNCTION page / sub-topic page / function registry (Markdown-first);
        //    c. connector with runtime options.
        //    Category-qualified forms (HELP FUNCTION DIRECTORY) always select their own category.
        var topLevel = context.LanguageHelp.GetTopLevelHelp(topic);
        if (!string.IsNullOrWhiteSpace(topLevel))
        {
            WriteHelpDocument($"HELP: {topic.ToUpperInvariant()}", topLevel);
            return;
        }

        var exactToken = AuthoritativeHelpResolver.ResolveToken(topic, context.LanguageHelp, context.FunctionRegistry);
        var exactConnector = exactToken is null || exactToken.Kind is "keyword" or "help"
            ? AuthoritativeHelpResolver.ResolveConnector(topic, context.LanguageHelp, _connectorRegistry)
            : null;
        if (exactConnector is not null)
        {
            var canonicalName = _connectorRegistry.GetConnector(topic)?.Name ?? topic;
            WriteResolved($"HELP: CONNECTION {canonicalName.ToUpperInvariant()}", exactConnector);
            return;
        }

        if (exactToken is not null)
        {
            WriteResolved($"HELP: {topic.ToUpperInvariant()}", exactToken);
            return;
        }

        // 9. Unscoped prefix fallback
        var prefixCandidates = CollectUnscopedPrefixCandidates(topic, context);
        if (prefixCandidates.Count == 1)
        {
            RenderSingleCandidate(prefixCandidates[0], context);
            return;
        }

        if (prefixCandidates.Count > 1)
        {
            WriteCandidateList(topic, prefixCandidates);
            return;
        }

        // 10. Clear, consistent no-match feedback (exit code 0)
        WriteNoMatch(topic);
        await Task.CompletedTask;
    }

    private void HandleConnectionHelp(string subTopic, IExecutionContext context)
    {
        if (string.IsNullOrEmpty(subTopic))
        {
            var helpText = context.LanguageHelp.GetHelp("CONNECTION");
            WriteHelpDocument("HELP: CONNECTION", helpText ?? "List of connection types not found.");
            return;
        }

        var exact = AuthoritativeHelpResolver.ResolveConnector(subTopic, context.LanguageHelp, _connectorRegistry);
        if (exact is not null)
        {
            var canonicalName = _connectorRegistry.GetConnector(subTopic)?.Name ?? subTopic;
            WriteResolved($"HELP: CONNECTION {canonicalName.ToUpperInvariant()}", exact);
            return;
        }

        var allNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in context.LanguageHelp.GetSubTopics("CONNECTION"))
            allNames.Add(sub.ToUpperInvariant());
        foreach (var reg in _connectorRegistry.GetRegisteredNames())
            allNames.Add((_connectorRegistry.GetConnector(reg)?.Name ?? reg).ToUpperInvariant());

        var matches = allNames
            .Where(name => name.StartsWith(subTopic, StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (matches.Count == 1)
        {
            var resolved = AuthoritativeHelpResolver.ResolveConnector(matches[0], context.LanguageHelp, _connectorRegistry);
            if (resolved is not null)
            {
                WriteResolved($"HELP: CONNECTION {matches[0]}", resolved);
                return;
            }
        }
        else if (matches.Count > 1)
        {
            var candidates = matches
                .Select(m => new HelpCandidate("CONNECTION", m, $"HELP CONNECTION {FormatHelpToken(m)}"))
                .ToList();
            WriteCandidateList($"CONNECTION {subTopic}", candidates);
            return;
        }

        WriteNoMatch($"CONNECTION {subTopic}");
    }

    private void HandleFunctionHelp(string subTopic, IExecutionContext context)
    {
        var functionRegistry = context.FunctionRegistry;
        if (string.IsNullOrEmpty(subTopic))
        {
            _logger.WriteLine("Available Functions:", ConsoleColor.Cyan);
            var names = functionRegistry.GetRegisteredNames()
                .Concat(context.LanguageHelp.GetSubTopics("FUNCTION"))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            for (var i = 0; i < names.Count; i += 3)
                _logger.WriteLine(string.Join("\t", names.Skip(i).Take(3).Select(n => n.PadRight(20))));
            _logger.WriteLine("\nUse HELP FUNCTION <name> for details.");
            return;
        }

        var exact = AuthoritativeHelpResolver.ResolveFunction(subTopic, context.LanguageHelp, functionRegistry);
        if (exact is not null)
        {
            WriteResolved($"HELP: FUNCTION {subTopic.ToUpperInvariant()}", exact);
            return;
        }

        var allFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in functionRegistry.GetRegisteredNames())
            allFunctions.Add(name.ToUpperInvariant());
        foreach (var name in context.LanguageHelp.GetSubTopics("FUNCTION"))
            allFunctions.Add(name.ToUpperInvariant());

        var matches = allFunctions
            .Where(name => name.StartsWith(subTopic, StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (matches.Count == 1)
        {
            var resolved = AuthoritativeHelpResolver.ResolveFunction(matches[0], context.LanguageHelp, functionRegistry);
            if (resolved is not null)
            {
                WriteResolved($"HELP: FUNCTION {matches[0]}", resolved);
                return;
            }
        }
        else if (matches.Count > 1)
        {
            var candidates = matches
                .Select(m => new HelpCandidate("FUNCTION", m, $"HELP FUNCTION {FormatHelpToken(m)}"))
                .ToList();
            WriteCandidateList($"FUNCTION {subTopic}", candidates);
            return;
        }

        WriteNoMatch($"FUNCTION {subTopic}");
    }

    private void HandleSnippetsHelp(string subTopic)
    {
        var snippets = _snippets.GetAll();

        if (string.IsNullOrEmpty(subTopic))
        {
            _logger.WriteLine("HELP: SNIPPETS", ConsoleColor.Cyan);
            _logger.WriteLine("Type $<trigger> at the start of a line to expand a scaffold template.\n");
            // Rows combine trigger and description, so they are mixed content: ordinary redaction.
            foreach (var s in snippets)
                _logger.WriteLine($"  {s.Trigger,-22} {s.Description}");

            var skipped = _snippets.SkippedUserFiles;
            if (skipped.Count > 0)
            {
                _logger.WriteLine("\nUser snippet files not loaded:", ConsoleColor.Yellow);
                foreach (var file in skipped)
                    _logger.WriteLine($"  {file}", ConsoleColor.Yellow);
            }

            _logger.WriteLine("\nUse HELP SNIPPETS <trigger> for the full template body. Example: HELP SNIPPETS bar");
            return;
        }

        var trigger = subTopic.StartsWith('$') ? subTopic : $"${subTopic}";
        var exact = snippets.FirstOrDefault(s => s.Trigger.Equals(trigger, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            WriteSnippetDetail(exact);
            return;
        }

        var prefixMatches = snippets
            .Where(s => s.Trigger.StartsWith(trigger, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Trigger, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (prefixMatches.Count == 1)
        {
            WriteSnippetDetail(prefixMatches[0]);
            return;
        }

        if (prefixMatches.Count > 1)
        {
            var candidates = prefixMatches
                .Select(s => new HelpCandidate("SNIPPETS", s.Trigger, $"HELP SNIPPETS {FormatHelpToken(s.Trigger.TrimStart('$'))}"))
                .ToList();
            WriteCandidateList($"SNIPPETS {subTopic}", candidates);
            return;
        }

        WriteNoMatch($"SNIPPETS {subTopic}");
        _logger.WriteLine("Use HELP SNIPPETS to list all available Money Commands.");
    }

    /// <summary>
    /// All unscoped prefix candidates for <paramref name="prefix"/>, deduplicated by category and
    /// name and ordered by category then name, before the display limit is applied.
    /// </summary>
    public IReadOnlyList<HelpCandidate> FindCandidates(string prefix, IExecutionContext context) =>
        CollectUnscopedPrefixCandidates(prefix, context);

    private List<HelpCandidate> CollectUnscopedPrefixCandidates(string prefix, IExecutionContext context)
    {
        var dedup = new Dictionary<(string Category, string Name), HelpCandidate>(new CategoryNameComparer());

        // Top-level language topics (statements, keywords, operations)
        foreach (var top in context.LanguageHelp.GetTopics())
        {
            var categoryUpper = top.ToUpperInvariant();
            var topMatches = top.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            var hasTopLevelPage = !string.IsNullOrWhiteSpace(context.LanguageHelp.GetTopLevelHelp(top));

            if (topMatches && hasTopLevelPage)
            {
                var candidate = new HelpCandidate("TOPIC", categoryUpper, $"HELP {FormatHelpToken(categoryUpper)}");
                dedup.TryAdd((candidate.Category, candidate.Name), candidate);
            }

            foreach (var sub in context.LanguageHelp.GetSubTopics(top))
            {
                // A group without its own page (for example SEND) is not itself a runnable
                // topic; its sub-topics are, so a matching group name offers them instead.
                if (!sub.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && !(topMatches && !hasTopLevelPage))
                    continue;

                var subUpper = sub.ToUpperInvariant();
                var candidate = new HelpCandidate(
                    categoryUpper, subUpper, $"HELP {FormatHelpToken(categoryUpper)} {FormatHelpToken(subUpper)}");
                dedup.TryAdd((candidate.Category, candidate.Name), candidate);
            }
        }

        // Runtime-registered functions
        foreach (var fn in context.FunctionRegistry.GetRegisteredNames())
        {
            if (!fn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var upper = fn.ToUpperInvariant();
            var candidate = new HelpCandidate("FUNCTION", upper, $"HELP FUNCTION {FormatHelpToken(upper)}");
            dedup.TryAdd((candidate.Category, candidate.Name), candidate);
        }

        // Runtime-registered connectors
        foreach (var reg in _connectorRegistry.GetRegisteredNames())
        {
            var canonical = (_connectorRegistry.GetConnector(reg)?.Name ?? reg).ToUpperInvariant();
            if (!canonical.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && !reg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var candidate = new HelpCandidate("CONNECTION", canonical, $"HELP CONNECTION {FormatHelpToken(canonical)}");
            dedup.TryAdd((candidate.Category, candidate.Name), candidate);
        }

        // Money Commands when prefix starts with '$'
        if (prefix.StartsWith('$'))
        {
            foreach (var snippet in _snippets.GetByPrefix(prefix))
            {
                var candidate = new HelpCandidate("SNIPPETS", snippet.Trigger, $"HELP SNIPPETS {FormatHelpToken(snippet.Trigger.TrimStart('$'))}");
                dedup.TryAdd((candidate.Category, candidate.Name), candidate);
            }
        }

        return dedup.Values
            .OrderBy(c => c.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void RenderSingleCandidate(HelpCandidate candidate, IExecutionContext context)
    {
        switch (candidate.Category)
        {
            case "FUNCTION":
                HandleFunctionHelp(candidate.Name, context);
                return;
            case "CONNECTION":
                HandleConnectionHelp(candidate.Name, context);
                return;
            case "SNIPPETS":
                HandleSnippetsHelp(candidate.Name);
                return;
            case "TOPIC":
                {
                    var help = context.LanguageHelp.GetHelp(candidate.Name);
                    if (!string.IsNullOrWhiteSpace(help))
                    {
                        WriteHelpDocument($"HELP: {candidate.Name}", help);
                        return;
                    }
                    break;
                }
            default:
                {
                    var help = context.LanguageHelp.GetHelp(candidate.Category, candidate.Name);
                    if (!string.IsNullOrWhiteSpace(help))
                    {
                        WriteHelpDocument($"HELP: {candidate.Category} {candidate.Name}", help);
                        return;
                    }
                    break;
                }
        }

        WriteNoMatch(candidate.Name);
    }

    private void WriteSnippetDetail(SnippetDef snippet)
    {
        // The trigger is metadata (user files control it): always ordinary redaction. Description
        // and body earn the static path only when they are verified embedded text; a user
        // snippet, including one overriding a built-in trigger, never does.
        _logger.WriteLine($"HELP: SNIPPET {snippet.Trigger}", ConsoleColor.Cyan);
        WriteDocumentText($"{snippet.Description}", snippet.IsBuiltIn ? snippet.Description : null, suffix: "\n");
        WriteDocumentText(snippet.TuiBody, snippet.IsBuiltIn ? snippet.TuiBody : null);
    }

    /// <summary>
    /// Writes <paramref name="text"/> with ordinary redaction unless <paramref name="embeddedCandidate"/>
    /// is exactly a verified embedded resource text, in which case it uses the static path.
    /// </summary>
    private void WriteDocumentText(string text, string? embeddedCandidate, string suffix = "", ConsoleColor color = ConsoleColor.White)
    {
        var trusted = TrustedDocumentation.TryCreate(embeddedCandidate);
        if (trusted is not null)
        {
            _logger.WriteStaticDocumentation(trusted, color);
            if (suffix.Length > 0) _logger.WriteLine(suffix);
        }
        else
        {
            _logger.WriteLine(text + suffix, color);
        }
    }

    private void WriteHelpDocument(string header, string content)
    {
        _logger.WriteLine(header, ConsoleColor.Cyan);
        WriteDocumentText(content, content);
    }

    /// <summary>
    /// Renders resolved help by provenance: the embedded Markdown part may use the static path,
    /// while runtime registry prose and runtime option listings are always fully redacted.
    /// Parts are written separately so untrusted text is never combined into a trusted string.
    /// </summary>
    private void WriteResolved(string header, AuthoritativeHelpResolver.ResolvedHelp resolved)
    {
        _logger.WriteLine(header, ConsoleColor.Cyan);
        if (resolved.EmbeddedContent is null)
        {
            _logger.WriteLine(resolved.Content);
            return;
        }

        WriteDocumentText(resolved.EmbeddedContent, resolved.EmbeddedContent);
        if (!string.IsNullOrEmpty(resolved.RuntimeSupplement))
        {
            _logger.WriteLine(string.Empty);
            _logger.WriteLine(resolved.RuntimeSupplement);
        }
    }

    /// <summary>
    /// Candidate command token the parser accepts: plain words as-is, anything else (for example
    /// hyphenated page names, which lex as several tokens) as a single quoted token.
    /// </summary>
    internal static string FormatHelpToken(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z_@][A-Za-z0-9_@]*$")
            ? name
            : $"'{name.Replace("'", "''")}'";

    private void WriteCandidateList(string query, List<HelpCandidate> candidates)
    {
        // Query text is user-supplied: emit through sanitized WriteLine.
        _logger.WriteLine($"Multiple HELP topics match '{query}' ({candidates.Count} total):", ConsoleColor.Cyan);

        var shown = candidates.Take(MaxCandidateListItems).ToList();
        foreach (var group in shown.GroupBy(c => c.Category, StringComparer.OrdinalIgnoreCase))
        {
            // Candidate names come from user and runtime registries: ordinary redaction.
            _logger.WriteLine($"\n{group.Key}:", ConsoleColor.Yellow);
            foreach (var item in group)
                _logger.WriteLine($"  {item.Name,-28} -> {item.Command}");
        }

        if (candidates.Count > MaxCandidateListItems)
        {
            var omitted = candidates.Count - MaxCandidateListItems;
            _logger.WriteLine($"\n... and {omitted} more match(es) not shown. Use a more specific prefix or scope by category.");
        }
        else
        {
            _logger.WriteLine("\nRun one of the HELP commands above for full documentation.");
        }
    }

    private void WriteNoMatch(string query)
    {
        _logger.WriteLine($"No help topic matched '{query}'.", ConsoleColor.Yellow);
        _logger.WriteLine($"Available categories: {string.Join(", ", CanonicalCategories)}");
    }

    private sealed class CategoryNameComparer : IEqualityComparer<(string Category, string Name)>
    {
        public bool Equals((string Category, string Name) x, (string Category, string Name) y) =>
            string.Equals(x.Category, y.Category, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Category, string Name) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Category),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}
