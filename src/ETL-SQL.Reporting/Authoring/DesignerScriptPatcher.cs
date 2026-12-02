using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using CoreParser = ETL_SQL.Core.Parser.Parser;

namespace ETL_SQL.Reporting.Authoring;

/// <summary>
/// Reconciles designer state with Report-SQL by editing only affected presentation spans. Data-prep
/// statements, unrelated presentation statements, line endings, and trivia outside a changed clause
/// are retained byte-for-byte. Unparseable source is returned unchanged.
/// </summary>
public sealed class DesignerScriptPatcher
{
    private readonly DesignerScriptGenerationService _generator;

    public DesignerScriptPatcher(DesignerScriptGenerationService? generator = null)
    {
        _generator = generator ?? new DesignerScriptGenerationService();
    }

    public string Patch(string? script, DesignerAuthoringState state)
    {
        if (string.IsNullOrWhiteSpace(script))
            return _generator.Generate(state);

        Script ast;
        try
        {
            ast = new CoreParser(new Lexer(script).Tokenize(), script).Parse();
            if (ast.Diagnostics.Any(diagnostic => diagnostic.Severity == ETL_SQL.Core.Common.DiagnosticSeverity.Error))
                return script;
        }
        catch
        {
            return script;
        }

        if (ast.Statements.Count == 0)
            return script;

        var lineEnding = DetectLineEnding(script);
        var replacements = new List<SpanReplacement>();

        PatchParameters(script, ast, state.Parameters, lineEnding, replacements);
        PatchReportStyle(script, ast, state.ReportStyle, lineEnding, replacements);
        PatchDatasets(script, ast, state.Datasets ?? [], lineEnding, replacements);

        var visuals = (state.Pages ?? [])
            .SelectMany(page => page.Visuals ?? [])
            .GroupBy(visual => DesignerScriptGenerationService.SanitizeName(visual.Name, visual.Id), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        PatchElements(script, ast, visuals, lineEnding, replacements);
        PatchPages(script, ast, state.Pages ?? [], lineEnding, replacements);
        PatchBookmarks(script, ast, state.Bookmarks, lineEnding, replacements);

        var patched = ApplyReplacements(script, replacements);

        // Last line of defence. Clause spans are found by balancing parentheses, so a script the
        // parser accepted but that has an unbalanced parenthesis inside a clause — the shape a
        // split-screen author produces mid-keystroke — can hand back a span that runs past the
        // statement's own closing paren. Replacing it then deletes the terminator and writes a broken
        // document over a working one. Refusing the edit is always better than corrupting the file.
        return ParsesWithoutError(patched) ? patched : script;
    }

    private static bool ParsesWithoutError(string script)
    {
        try
        {
            var ast = new CoreParser(new Lexer(script).Tokenize(), script).Parse();
            return !ast.Diagnostics.Any(d => d.Severity == ETL_SQL.Core.Common.DiagnosticSeverity.Error);
        }
        catch
        {
            return false;
        }
    }

    private static void PatchParameters(
        string script,
        Script ast,
        IReadOnlyList<DesignerAuthoringParameter>? parameters,
        string lineEnding,
        List<SpanReplacement> replacements)
    {
        if (parameters is null) return;

        var existing = ast.Statements
            .SelectMany(statement => statement is BlockStatement block
                ? block.Statements.OfType<DeclareStatement>().Select(declaration => (Declaration: declaration, Patchable: false))
                : statement is DeclareStatement declaration
                    ? [(Declaration: declaration, Patchable: true)]
                    : [])
            .GroupBy(item => item.Declaration.VariableName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var desiredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var additions = new List<string>();

        foreach (var parameter in parameters)
        {
            var name = parameter.Name.StartsWith('@') ? parameter.Name : "@" + parameter.Name;
            desiredNames.Add(name);
            var desired = DesignerScriptGenerationService.GenerateParameter(parameter with { Name = name });
            if (!existing.TryGetValue(name, out var existingParameter))
            {
                additions.Add(desired);
                continue;
            }

            var statement = existingParameter.Declaration;
            var same = string.Equals(statement.DataType, parameter.DataType, StringComparison.OrdinalIgnoreCase)
                && string.Equals(statement.InitialValue?.ToSql(), parameter.InitialValue?.Trim(), StringComparison.Ordinal)
                && statement.IsInput == parameter.IsInput
                && statement.IsOutput == parameter.IsOutput
                && statement.IsRequired == parameter.IsRequired
                && statement.IsSensitive == parameter.IsSensitive;
            if (!same && existingParameter.Patchable)
                AddStatementReplacementIfChanged(script, statement, desired, replacements);
        }

        foreach (var (name, existingParameter) in existing)
            if (!desiredNames.Contains(name) && existingParameter.Patchable)
                replacements.Add(DeletionReplacement(script, existingParameter.Declaration));

        if (additions.Count > 0)
            replacements.Add(new SpanReplacement(0, 0,
                string.Join(lineEnding, additions) + lineEnding + lineEnding));
    }

    private static void PatchReportStyle(
        string script,
        Script ast,
        DesignerAuthoringReportStyle? style,
        string lineEnding,
        List<SpanReplacement> replacements)
    {
        if (style is null || string.IsNullOrWhiteSpace(style.Theme)) return;

        var desired = $"SET REPORT THEME = '{DesignerScriptGenerationService.EscapeStr(style.Theme)}';";
        var existing = (Statement?)ast.Statements.OfType<SetReportMetadataStatement>()
            .FirstOrDefault(statement => statement.Key.Equals("THEME", StringComparison.OrdinalIgnoreCase))
            ?? ast.Statements.OfType<CreateStyleStatement>().FirstOrDefault(statement => statement.StyleName == null);

        if (existing is null)
        {
            replacements.Add(new SpanReplacement(0, 0, desired + lineEnding + lineEnding));
            return;
        }

        AddStatementReplacementIfChanged(script, existing, desired, replacements);
    }

    private static void PatchDatasets(
        string script,
        Script ast,
        IReadOnlyList<DesignerAuthoringDataset> datasets,
        string lineEnding,
        List<SpanReplacement> replacements)
    {
        var existing = ast.Statements.OfType<CreateDatasetStatement>().ToDictionary(
            statement => DesignerScriptGenerationService.NormalizeDatasetName(statement.TempTableName),
            StringComparer.OrdinalIgnoreCase);
        var desiredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var additions = new List<string>();

        foreach (var dataset in datasets)
        {
            var name = DesignerScriptGenerationService.NormalizeDatasetName(dataset.Name);
            desiredNames.Add(name);
            var query = string.IsNullOrWhiteSpace(dataset.Query)
                ? "SELECT 1 AS Placeholder"
                : dataset.Query.Trim().TrimEnd(';');
            var lifespan = DesignerScriptGenerationService.DatasetLifespanClauses(dataset);
            if (existing.TryGetValue(name, out var statement))
            {
                PatchExistingDataset(script, statement, dataset, query, replacements);
                continue;
            }

            additions.Add($"CREATE DATASET {name}{lifespan} AS ({lineEnding}  {query}{lineEnding});");
        }

        foreach (var (name, statement) in existing)
            if (!desiredNames.Contains(name))
                replacements.Add(DeletionReplacement(script, statement));

        if (additions.Count == 0) return;
        var firstPresentation = ast.Statements.FirstOrDefault(statement =>
            statement is CreateVisualStatement or CreateContainerStatement or CreateButtonStatement or CreatePageStatement);
        var insertAt = firstPresentation?.StartOffset ?? script.Length;
        var suffix = insertAt == script.Length && !script.EndsWith(lineEnding, StringComparison.Ordinal)
            ? lineEnding + lineEnding
            : string.Empty;
        replacements.Add(new SpanReplacement(
            insertAt,
            insertAt,
            suffix + string.Join(lineEnding + lineEnding, additions) + lineEnding + lineEnding));
    }

    /// <summary>
    /// Reconciles author bookmarks. A null <paramref name="bookmarks"/> means "this designer does not
    /// edit bookmarks" and leaves every existing <c>CREATE BOOKMARK</c> untouched — an older client
    /// that cannot represent them must never delete them by omission. An empty list is an explicit
    /// "no bookmarks" and does remove them.
    /// </summary>
    private static void PatchBookmarks(
        string script,
        Script ast,
        IReadOnlyList<DesignerAuthoringBookmark>? bookmarks,
        string lineEnding,
        List<SpanReplacement> replacements)
    {
        if (bookmarks is null) return;

        var existing = ast.Statements.OfType<CreateBookmarkStatement>()
            .GroupBy(statement => statement.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var desiredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var additions = new List<string>();

        foreach (var bookmark in bookmarks)
        {
            var desired = DesignerScriptGenerationService.GenerateBookmark(bookmark, lineEnding);
            if (desired.Length == 0) continue;
            var name = DesignerScriptGenerationService.SanitizeName(bookmark.Name, bookmark.Id);
            desiredNames.Add(name);

            if (existing.TryGetValue(name, out var statement))
                AddStatementReplacementIfChanged(script, statement, desired, replacements);
            else
                additions.Add(desired);
        }

        foreach (var (name, statement) in existing)
            if (!desiredNames.Contains(name))
                replacements.Add(DeletionReplacement(script, statement));

        if (additions.Count == 0) return;

        // Bookmarks reference pages and named objects, so a new one is appended after everything
        // already declared rather than spliced into the middle of the presentation block.
        var insertAt = script.Length;
        var prefix = script.EndsWith(lineEnding, StringComparison.Ordinal) ? lineEnding : lineEnding + lineEnding;
        replacements.Add(new SpanReplacement(
            insertAt,
            insertAt,
            prefix + string.Join(lineEnding + lineEnding, additions) + lineEnding));
    }

    private static void PatchElements(
        string script,
        Script ast,
        IReadOnlyList<DesignerAuthoringVisual> visuals,
        string lineEnding,
        List<SpanReplacement> replacements)
    {
        var statements = ast.Statements
            .Where(statement => statement is CreateVisualStatement or CreateContainerStatement or CreateButtonStatement)
            .ToList();
        var byName = statements.ToDictionary(GetElementName, StringComparer.OrdinalIgnoreCase);
        var desiredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var visual in visuals)
        {
            var name = DesignerScriptGenerationService.SanitizeName(visual.Name, visual.Id);
            desiredNames.Add(name);
            var desired = DesignerScriptGenerationService.GenerateElement(visual, visuals, lineEnding);
            if (byName.TryGetValue(name, out var statement))
            {
                var original = GetStatementText(script, statement);
                var patched = PatchElementStatement(original, desired);
                if (!string.Equals(original, patched, StringComparison.Ordinal))
                    replacements.Add(new SpanReplacement(statement.StartOffset, GetStatementEnd(script, statement), patched));
                continue;
            }

            var firstPage = ast.Statements.OfType<CreatePageStatement>().FirstOrDefault();
            var insertAt = firstPage?.StartOffset ?? script.Length;
            replacements.Add(new SpanReplacement(insertAt, insertAt, desired + lineEnding + lineEnding));
        }

        foreach (var statement in statements)
        {
            if (desiredNames.Contains(GetElementName(statement))) continue;
            replacements.Add(DeletionReplacement(script, statement));
        }
    }

    private static void PatchPages(
        string script,
        Script ast,
        IReadOnlyList<DesignerAuthoringPage> pages,
        string lineEnding,
        List<SpanReplacement> replacements)
    {
        var existingPages = ast.Statements.OfType<CreatePageStatement>().ToList();
        var byName = existingPages.ToDictionary(page => page.Name, StringComparer.OrdinalIgnoreCase);
        var matched = new HashSet<CreatePageStatement>();

        for (var index = 0; index < pages.Count; index++)
        {
            var page = pages[index];
            var name = DesignerScriptGenerationService.SanitizeName(
                string.IsNullOrWhiteSpace(page.Name) ? $"Page{index + 1}" : page.Name);
            var desired = DesignerScriptGenerationService.GeneratePage(name, page.Mode, page.Visuals ?? [], page.PrintLayout, lineEnding);

            CreatePageStatement? statement = null;
            if (byName.TryGetValue(name, out var named))
                statement = named;
            else if (index < existingPages.Count && !matched.Contains(existingPages[index]))
                statement = existingPages[index];

            if (statement is null)
            {
                var prefix = script.EndsWith(lineEnding, StringComparison.Ordinal) ? lineEnding : lineEnding + lineEnding;
                replacements.Add(new SpanReplacement(script.Length, script.Length, prefix + desired));
                continue;
            }

            matched.Add(statement);
            var original = GetStatementText(script, statement);
            var patched = PatchPageStatement(original, desired);
            if (!string.Equals(original, patched, StringComparison.Ordinal))
                replacements.Add(new SpanReplacement(statement.StartOffset, GetStatementEnd(script, statement), patched));
        }

        foreach (var page in existingPages)
            if (!matched.Contains(page))
                replacements.Add(DeletionReplacement(script, page));
    }

    private static string PatchElementStatement(string original, string desired)
    {
        var patched = PatchHeader(original, desired, @"\bCREATE\s+(?:OR\s+(?:ALTER|REPLACE)\s+)?(?:VISUAL|CONTAINER|BUTTON)\s+[^\s]+(?:\s+AS\s+[^\s(]+)?");
        // Every clause of a visual sits at the statement's own level, so the search is pinned there.
        // Without the pin, a keyword nested inside another clause is read as a clause of its own:
        // CASCADE's `MODE = LOCAL` was found as the HTML visual's MODE clause and inserted a second
        // time at the top level, and the result did not parse — which the guard at the end of Patch
        // then turned into "the edit silently did nothing".
        const int statementLevel = 1;
        foreach (var clause in new[] { "TITLE", "SUBTITLE", "SOURCE", "MODE", "TEMPLATE", "CHART", "DEFAULT", "MAPPINGS", "OPTIONS", "STYLE", "FORMATTING", "OVERLAYS", "ACTIONS", "INTERACTIONS", "EMIT_FILTER", "ROW_DETAIL", "TOOLTIP", "CASCADE", "FALLBACK", "LAYOUT", "PRINT_LAYOUT" })
        {
            // If the desired state does not specify a CHART clause, keep existing CHART trivia intact
            if (clause == "CHART" && FindClause(original, clause, statementLevel) is not null && FindClause(desired, clause, statementLevel) is null)
                continue;
            if (clause == "MAPPINGS" && ContainsNativeMicroChartSyntax(original) && !ContainsEquivalentNativeMicroChartSyntax(original, desired))
                continue;
            patched = PatchClause(patched, desired, clause, statementLevel);
        }
        return patched;
    }

    private static bool ContainsNativeMicroChartSyntax(string statement) =>
        Regex.IsMatch(statement, @"\bSPARKLINE\s*(?:\(|=)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
        Regex.IsMatch(statement, @"\bPROGRESS_BAR\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool ContainsEquivalentNativeMicroChartSyntax(string original, string desired)
    {
        if (Regex.IsMatch(original, @"\bSPARKLINE\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
            !Regex.IsMatch(desired, @"\bSPARKLINE\s*=\s*[^,()]+\(\s*X\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return false;
        if (Regex.IsMatch(original, @"\bSPARKLINE\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
            !Regex.IsMatch(desired, @"\bSPARKLINE\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return false;
        if (Regex.IsMatch(original, @"\bPROGRESS_BAR\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
            !Regex.IsMatch(desired, @"\bPROGRESS_BAR\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return false;
        return true;
    }

    private static string PatchPageStatement(string original, string desired)
    {
        var patched = PatchHeader(original, desired, @"\bCREATE\s+(?:OR\s+(?:ALTER|REPLACE)\s+)?PAGE\s+[^\s]+\s+AS\s+(?:DASHBOARD|PAGINATED)");
        // STRUCTURE is regenerated from grid coordinates, so it comes back in the canonical
        // slash-separated form even when the author wrote the same grid across several lines. Compare
        // the grids rather than the text so an untouched layout keeps the author's formatting.
        if (!DescribesTheSameGrid(FindClause(patched, "STRUCTURE"), FindClause(desired, "STRUCTURE")))
            patched = PatchClause(patched, desired, "STRUCTURE");
        patched = PatchClause(patched, desired, "MAP");
        patched = PatchClause(patched, desired, "PRINT_LAYOUT");
        return patched;
    }

    private static bool DescribesTheSameGrid(ClauseSpan? existing, ClauseSpan? desired)
    {
        if (existing is null || desired is null) return false;

        var left = StructureGrid(existing.Value.Text);
        var right = StructureGrid(desired.Value.Text);
        if (left is null || right is null || left.Count != right.Count) return false;

        return left.Zip(right).All(pair => pair.First.SequenceEqual(pair.Second, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Rows of slots, split the way the runtime page compiler splits them.</summary>
    private static List<List<string>>? StructureGrid(string clause)
    {
        var literal = Regex.Match(clause, @"'((?:[^']|'')*)'", RegexOptions.CultureInvariant);
        if (!literal.Success) return null;

        return literal.Groups[1].Value
            .Split(['/', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(row => row
                .Split([' ', '\t'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToList())
            .ToList();
    }

    private static string PatchHeader(string original, string desired, string pattern)
    {
        var existingMatch = Regex.Match(original, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var desiredMatch = Regex.Match(desired, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!existingMatch.Success || !desiredMatch.Success
            || NormalizeHeader(existingMatch.Value) == NormalizeHeader(desiredMatch.Value))
            return original;
        return original[..existingMatch.Index] + desiredMatch.Value + original[(existingMatch.Index + existingMatch.Length)..];
    }

    /// <summary>
    /// A header for comparison only, with the brackets around a name removed.
    ///
    /// <para>The generator always brackets a name and an author usually does not, so
    /// <c>CREATE PAGE Main</c> and <c>CREATE PAGE [Main]</c> read as different headers and the
    /// statement was rewritten every time the designer merely looked at it. Brackets are quoting, not
    /// identity — the two name the same page — so they are stripped before the comparison and never
    /// from anything that gets written.</para>
    /// </summary>
    private static string NormalizeHeader(string header) =>
        SemanticNormalize(Regex.Replace(header, @"\[([^\]]*)\]", "$1", RegexOptions.CultureInvariant));

    private static string PatchClause(string original, string desiredStatement, string keyword, int? atDepth = null)
    {
        var existing = FindClause(original, keyword, atDepth);
        var desired = FindClause(desiredStatement, keyword, atDepth);
        if (existing is null && desired is null) return original;
        if (existing is not null && desired is not null
            && SemanticNormalize(existing.Value.Text) == SemanticNormalize(desired.Value.Text))
            return original;

        if (existing is not null && desired is null)
        {
            var end = existing.Value.End;
            while (end < original.Length && char.IsWhiteSpace(original[end])) end++;
            if (end < original.Length && original[end] == ',') end++;
            return original.Remove(existing.Value.Start, end - existing.Value.Start);
        }

        if (existing is null && desired is not null)
        {
            var close = FindOuterClosingParenthesis(original);
            if (close < 0) return original;
            var lineEnding = DetectLineEnding(original);
            var indent = DetectBodyIndent(original);
            // The separator depends on whether a sibling clause already precedes this one, not on how
            // the author wrapped their lines. Looking only at the character immediately before the
            // closing paren reads the newline of a multi-line statement and drops the comma, splicing
            // two clauses together with nothing between them.
            var previous = close - 1;
            while (previous >= 0 && char.IsWhiteSpace(original[previous])) previous--;
            var needsSeparator = previous >= 0 && original[previous] is not '(' and not ',';
            // Insert the clause first, then the comma, so the later offset stays valid. The comma
            // goes right after the preceding clause rather than onto a line of its own.
            var patched = original.Insert(close, indent + desired.Value.Text + lineEnding);
            return needsSeparator ? patched.Insert(previous + 1, ",") : patched;
        }

        var replacement = PreserveComments(existing!.Value.Text, desired!.Value.Text, DetectLineEnding(original));
        return original[..existing.Value.Start] + replacement + original[existing.Value.End..];
    }

    /// <summary>
    /// Finds a clause by keyword. <paramref name="atDepth"/> pins the parenthesis level it must sit
    /// at — 1 for a clause of the statement itself — so a keyword appearing inside another clause,
    /// or inside an inline <c>SELECT</c>, is not mistaken for a clause of its own. Passing null keeps
    /// the older any-level behaviour, which the page patcher relies on for clauses nested in LAYOUT.
    /// </summary>
    private static ClauseSpan? FindClause(string text, string keyword, int? atDepth = null)
    {
        var depth = 0;
        var inString = false;
        var inLineComment = false;
        var inBlockComment = false;
        for (var index = 0; index < text.Length; index++)
        {
            var current = text[index];
            var next = index + 1 < text.Length ? text[index + 1] : '\0';
            if (inLineComment)
            {
                if (current is '\r' or '\n') inLineComment = false;
                continue;
            }
            if (inBlockComment)
            {
                if (current == '*' && next == '/') { inBlockComment = false; index++; }
                continue;
            }
            if (!inString && current == '-' && next == '-') { inLineComment = true; index++; continue; }
            if (!inString && current == '/' && next == '*') { inBlockComment = true; index++; continue; }
            if (current == '\'')
            {
                if (inString && next == '\'') { index++; continue; }
                inString = !inString;
                continue;
            }
            if (inString) continue;
            if (current == '(') { depth++; continue; }
            if (current == ')') { depth--; continue; }
            if (depth < 1 || (atDepth.HasValue && depth != atDepth.Value) || !IsWordAt(text, index, keyword)) continue;

            var start = index;
            var cursor = index + keyword.Length;
            while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
            if (cursor < text.Length && text[cursor] == '=')
            {
                cursor++;
                var end = FindTopLevelDelimiter(text, cursor, depth);
                // The clause ends at its value, not at the delimiter: the whitespace before the next
                // comma or the closing parenthesis is the statement's layout. Kept in the span, a
                // rewrite of the last clause dropped the line break before `)` (ST60).
                while (end > cursor && char.IsWhiteSpace(text[end - 1])) end--;
                return new ClauseSpan(start, end, text[start..end]);
            }
            if (cursor < text.Length && text[cursor] == '(')
            {
                var end = FindMatchingParenthesis(text, cursor);
                if (end >= 0) return new ClauseSpan(start, end + 1, text[start..(end + 1)]);
            }
        }
        return null;
    }

    private static int FindTopLevelDelimiter(string text, int start, int targetDepth)
    {
        var depth = targetDepth;
        var inString = false;
        for (var index = start; index < text.Length; index++)
        {
            var current = text[index];
            var next = index + 1 < text.Length ? text[index + 1] : '\0';
            if (current == '\'')
            {
                if (inString && next == '\'') { index++; continue; }
                inString = !inString;
            }
            if (inString) continue;
            if (current == '(') depth++;
            else if (current == ')')
            {
                if (depth == targetDepth) return index;
                depth--;
            }
            else if (current == ',' && depth == targetDepth) return index;
        }
        return text.Length;
    }

    private static int FindMatchingParenthesis(string text, int open)
    {
        var depth = 0;
        var inString = false;
        var inLineComment = false;
        var inBlockComment = false;
        for (var index = open; index < text.Length; index++)
        {
            var current = text[index];
            var next = index + 1 < text.Length ? text[index + 1] : '\0';
            if (inLineComment) { if (current is '\r' or '\n') inLineComment = false; continue; }
            if (inBlockComment) { if (current == '*' && next == '/') { inBlockComment = false; index++; } continue; }
            if (!inString && current == '-' && next == '-') { inLineComment = true; index++; continue; }
            if (!inString && current == '/' && next == '*') { inBlockComment = true; index++; continue; }
            if (current == '\'')
            {
                if (inString && next == '\'') { index++; continue; }
                inString = !inString;
                continue;
            }
            if (inString) continue;
            if (current == '(') depth++;
            else if (current == ')' && --depth == 0) return index;
        }
        return -1;
    }

    private static int FindOuterClosingParenthesis(string text)
    {
        var open = text.IndexOf('(');
        return open < 0 ? -1 : FindMatchingParenthesis(text, open);
    }

    private static bool IsWordAt(string text, int index, string word)
    {
        if (index + word.Length > text.Length
            || !text.AsSpan(index, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase))
            return false;
        return (index == 0 || !IsWordCharacter(text[index - 1]))
            && (index + word.Length == text.Length || !IsWordCharacter(text[index + word.Length]));
    }

    private static bool IsWordCharacter(char value) => char.IsLetterOrDigit(value) || value == '_';

    private static string PreserveComments(string original, string replacement, string lineEnding)
    {
        var comments = Regex.Matches(original, @"--[^\r\n]*|/\*[\s\S]*?\*/", RegexOptions.CultureInvariant)
            .Select(match => match.Value)
            .Where(comment => !comment.StartsWith("/* ETL-SQL-STUDIO-FILTER ", StringComparison.Ordinal))
            .Where(comment => !replacement.Contains(comment, StringComparison.Ordinal))
            .ToList();
        if (comments.Count == 0) return replacement;
        var close = replacement.LastIndexOf(')');
        if (close < 0) return replacement + " " + string.Join(" ", comments);
        var indent = DetectBodyIndent(original) + "    ";
        var trivia = lineEnding + string.Join(lineEnding, comments.Select(comment => indent + comment)) + lineEnding + DetectBodyIndent(original);
        return replacement.Insert(close, trivia);
    }

    private static string SemanticNormalize(string text)
    {
        var withoutComments = Regex.Replace(text, @"--[^\r\n]*|/\*[\s\S]*?\*/", string.Empty);
        return Regex.Replace(withoutComments, @"\s+", string.Empty).TrimEnd(',').ToUpperInvariant();
    }

    private static string DetectLineEnding(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private static string DetectBodyIndent(string statement)
    {
        var match = Regex.Match(statement, @"(?:\r\n|\n)([ \t]+)\S", RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value : "    ";
    }

    private static string GetElementName(Statement statement) => statement switch
    {
        CreateVisualStatement visual => visual.Name,
        CreateContainerStatement container => container.Name,
        CreateButtonStatement button => button.Name,
        _ => throw new ArgumentOutOfRangeException(nameof(statement))
    };

    private static string GetStatementText(string script, Statement statement) =>
        script[statement.StartOffset..GetStatementEnd(script, statement)];

    private static int GetStatementEnd(string script, Statement statement)
    {
        var end = Math.Clamp(statement.EndOffset, statement.StartOffset, script.Length);
        if (end < script.Length && script[end] == ';') end++;
        return end;
    }

    private static void AddStatementReplacementIfChanged(
        string script,
        Statement statement,
        string desired,
        List<SpanReplacement> replacements)
    {
        var end = GetStatementEnd(script, statement);
        var original = script[statement.StartOffset..end];
        if (SemanticNormalize(original) != SemanticNormalize(desired))
            replacements.Add(new SpanReplacement(statement.StartOffset, end, PreserveComments(original, desired, DetectLineEnding(script))));
    }

    private static SpanReplacement DeletionReplacement(string script, Statement statement)
    {
        var end = GetStatementEnd(script, statement);
        while (end < script.Length && script[end] is '\r' or '\n') end++;
        return new SpanReplacement(statement.StartOffset, end, string.Empty);
    }

    private static string ApplyReplacements(string script, IEnumerable<SpanReplacement> replacements)
    {
        var ordered = replacements
            .Select((replacement, index) => (Replacement: replacement, Index: index))
            .OrderByDescending(item => item.Replacement.Start)
            .ThenByDescending(item => item.Replacement.End)
            .ThenByDescending(item => item.Index)
            .Select(item => item.Replacement)
            .ToList();
        if (ordered.Count == 0) return script;
        var builder = new StringBuilder(script);
        var nextStart = int.MaxValue;
        foreach (var replacement in ordered)
        {
            var start = Math.Clamp(replacement.Start, 0, builder.Length);
            var end = Math.Clamp(replacement.End, start, builder.Length);
            if (end > nextStart) throw new InvalidOperationException("Designer script replacements overlap.");
            builder.Remove(start, end - start).Insert(start, replacement.Text);
            nextStart = start;
        }
        return builder.ToString();
    }

    private readonly record struct ClauseSpan(int Start, int End, string Text);
    /// <summary>
    /// Edits only the two things designer state models about an existing dataset — its source query
    /// and its TTL — and leaves every other byte of the statement where it was.
    ///
    /// <para>This used to regenerate the whole statement from designer state, and designer state
    /// models neither <c>ACCESS</c> nor <c>COMPRESS</c> nor <c>ENCRYPT</c>/<c>PASSWORD</c>/
    /// <c>KEYFILE</c>. Any edit that changed a dataset's query — applying a dataset-scoped filter is
    /// one, and it is one click — therefore rewrote <c>ACCESS PUBLIC</c> back to the private default
    /// and dropped the encryption mode, silently, in a file the author had already reviewed. A clause
    /// nothing in the pipeline models must survive the pipeline untouched, and the way to guarantee
    /// that is to never write the bytes that hold it.</para>
    ///
    /// <para>It also means <c>PASSWORD = '…'</c> is never read out of the script and written back
    /// through the designer round-trip, which is a journey a secret has no reason to make.</para>
    /// </summary>
    private static void PatchExistingDataset(
        string script,
        CreateDatasetStatement statement,
        DesignerAuthoringDataset dataset,
        string query,
        List<SpanReplacement> replacements)
    {
        var source = statement.SourceQuery;
        if (source.StartOffset > 0 && source.EndOffset > source.StartOffset && source.EndOffset <= script.Length)
        {
            var written = script[source.StartOffset..source.EndOffset].Trim().TrimEnd(';');
            if (!string.Equals(written, query, StringComparison.Ordinal))
                replacements.Add(new SpanReplacement(source.StartOffset, source.EndOffset, query));
        }

        var desiredTtl = NormalizeDatasetTtl(dataset.Ttl);
        var writtenTtl = NormalizeDatasetTtl(statement.Ttl);
        if (string.Equals(desiredTtl, writtenTtl, StringComparison.OrdinalIgnoreCase)) return;

        var clause = FindDatasetTtlClause(script, statement);
        if (clause is { } span)
        {
            replacements.Add(desiredTtl.Length == 0
                // Take the space that separated it, so removing the only option leaves the statement
                // reading exactly as it did before one was added.
                ? new SpanReplacement(TrimSpaceBefore(script, span.Start), span.End, string.Empty)
                : new SpanReplacement(span.Start, span.End, $"TTL = '{EscapeDatasetString(desiredTtl)}'"));
            return;
        }

        if (desiredTtl.Length == 0) return;
        var insertAt = DatasetNameEnd(script, statement);
        if (insertAt >= 0)
            replacements.Add(new SpanReplacement(insertAt, insertAt, $" TTL = '{EscapeDatasetString(desiredTtl)}'"));
    }

    /// <summary>Durations round-trip as authored text, which may or may not arrive already quoted.</summary>
    private static string NormalizeDatasetTtl(string? value) => (value ?? string.Empty).Trim().Trim('\'');

    private static string EscapeDatasetString(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static int TrimSpaceBefore(string script, int start)
    {
        while (start > 0 && script[start - 1] == ' ') start--;
        return start;
    }

    /// <summary>
    /// The span of an existing <c>TTL = '…'</c> clause, found by relexing the statement's own bytes.
    /// The clause has no AST node of its own and the options before <c>AS</c> are order-free, so
    /// there is nowhere else its position could come from.
    /// </summary>
    private static (int Start, int End)? FindDatasetTtlClause(string script, CreateDatasetStatement statement)
    {
        var tokens = DatasetOptionTokens(script, statement);
        for (var index = 0; index < tokens.Count; index++)
        {
            if (tokens[index].Type != TokenType.TTL) continue;

            var last = tokens[index];
            for (var next = index + 1; next < tokens.Count; next++)
            {
                if (tokens[next].Type == TokenType.EQUALS)
                {
                    last = tokens[next];
                    continue;
                }
                if (tokens[next].Type == TokenType.STRING_LITERAL) last = tokens[next];
                break;
            }
            return (statement.StartOffset + tokens[index].Offset, statement.StartOffset + last.EndOffset);
        }
        return null;
    }

    /// <summary>The offset just past the <c>&amp;name</c>, where a new option clause goes.</summary>
    private static int DatasetNameEnd(string script, CreateDatasetStatement statement)
    {
        var tokens = DatasetOptionTokens(script, statement, includeName: true);
        return tokens.Count == 0 ? -1 : statement.StartOffset + tokens[0].EndOffset;
    }

    /// <summary>
    /// The tokens between the dataset name and <c>AS</c>, with offsets relative to the statement.
    /// </summary>
    private static IReadOnlyList<Token> DatasetOptionTokens(
        string script,
        CreateDatasetStatement statement,
        bool includeName = false)
    {
        if (statement.StartOffset < 0
            || statement.EndOffset <= statement.StartOffset
            || statement.EndOffset > script.Length)
        {
            return [];
        }

        List<Token> tokens;
        try
        {
            tokens = new Lexer(script[statement.StartOffset..statement.EndOffset]).Tokenize();
        }
        catch
        {
            return [];
        }

        // CREATE DATASET &name <options…> AS
        var start = tokens.FindIndex(token => token.Type == TokenType.DATASET);
        if (start < 0 || start + 1 >= tokens.Count) return [];

        var options = new List<Token>();
        for (var index = start + 1; index < tokens.Count; index++)
        {
            if (tokens[index].Type == TokenType.AS) break;
            if (index == start + 1 && !includeName) continue;
            options.Add(tokens[index]);
        }
        return options;
    }

    private readonly record struct SpanReplacement(int Start, int End, string Text);
}
