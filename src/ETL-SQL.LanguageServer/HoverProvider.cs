using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Lineage;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Core;
using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using LSPRange = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;
using TextDocumentSelector = OmniSharp.Extensions.LanguageServer.Protocol.Models.TextDocumentSelector;

namespace ETL_SQL.LSP
{
    /// <summary>
    /// Handles hover requests. Renders the lineage graph and metadata for the column under the cursor.
    /// </summary>
    public class HoverProvider : IHoverHandler
    {
        private readonly ILogger<HoverProvider> _logger;
        private readonly DocumentStateStore _store;
        private readonly Core.Functions.IFunctionRegistry _functionRegistry;
        private readonly Core.Interfaces.ILanguageHelpRegistry _languageHelp;
        private readonly DatasetStore _datasets;

        public HoverProvider(ILogger<HoverProvider> logger, DocumentStateStore store, Core.Functions.IFunctionRegistry functionRegistry, Core.Interfaces.ILanguageHelpRegistry languageHelp, DatasetStore datasets)
        {
            _logger = logger;
            _store = store;
            _functionRegistry = functionRegistry;
            _languageHelp = languageHelp;
            _datasets = datasets;
        }

        public Task<Hover?> Handle(HoverParams request, CancellationToken cancellationToken)
        {
            _logger.LogInformation("Hover requested for {Uri} at {Line}:{Col}",
                request.TextDocument.Uri, request.Position.Line, request.Position.Character);

            if (!_store.TryGetState(request.TextDocument.Uri, out var state))
                return Task.FromResult<Hover?>(null);

            int line = (int)request.Position.Line + 1;
            int col = (int)request.Position.Character + 1;

            var entries = state.Lineage.GetFullLineage().ToList();
            var entry = entries.FirstOrDefault(e =>
                (line > e.Line || (line == e.Line && col >= e.Column)) &&
                (line < e.EndLine || (line == e.EndLine && col <= e.EndColumn)));

            // Word detection for function help
            var lines = state.Text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            string? word = null;
            string? compound = null;
            if (line >= 1 && line <= lines.Length)
            {
                var currentLine = lines[line - 1];
                int start = Math.Max(0, (int)request.Position.Character);
                if (start < currentLine.Length)
                {
                    int end = start;
                    while (start > 0 && (char.IsLetterOrDigit(currentLine[start - 1]) || currentLine[start - 1] == '_' || currentLine[start - 1] == '@' || currentLine[start - 1] == '#' || currentLine[start - 1] == '&')) start--;
                    while (end < currentLine.Length && (char.IsLetterOrDigit(currentLine[end]) || currentLine[end] == '_' || currentLine[end] == '@' || currentLine[end] == '#' || currentLine[end] == '&')) end++;
                    if (start < end)
                    {
                        word = currentLine.Substring(start, end - start);
                        compound = FileHelpTopic(currentLine, start);
                    }
                }
            }

            var resolvedHelp = word != null
                ? ETL_SQL.Analysis.Services.AuthoritativeHelpResolver.ResolveToken(compound ?? word, _languageHelp, _functionRegistry)
                : null;
            string? functionHelp = resolvedHelp?.Kind == "function" ? resolvedHelp.Content : null;
            string? keywordHelp = resolvedHelp is not null && resolvedHelp.Kind != "function" ? resolvedHelp.Content : null;

            // Dataset hover: word starts with & — look up in portal registry
            DatasetStore.DatasetEntry? datasetEntry = null;
            if (word != null && word.StartsWith('&'))
                datasetEntry = _datasets.Find(word);

            DocumentUri declarationUri = default!;
            DocumentDeclaration? declaration = null;
            var hasDeclaration = word != null &&
                _store.TryFindDeclaration(word, request.TextDocument.Uri, out declarationUri, out declaration);

            // Author bookmark hover: the identifier under the cursor names a bookmark declared in this
            // script, so show what applying it will actually do — page, typed parameters, and state.
            var bookmark = BookmarkSymbols.Find(state.Script, word);
            var cursorOffset = Offset(state.Text, (int)request.Position.Line, (int)request.Position.Character);
            var htmlVisual = HtmlVisualSymbols.ContainingVisual(state.Script, cursorOffset)
                ?? state.Script.Statements.OfType<CreateVisualStatement>()
                    .FirstOrDefault(visual => visual.VisualType == VisualType.Html && word is not null
                        && HtmlVisualSymbols.BindingOffsets(state.Text, visual, word).Any(offset =>
                            cursorOffset >= offset && cursorOffset <= offset + word.Length));
            var htmlHelp = word is not null && htmlVisual is not null
                ? HtmlVisualSymbols.Describe(state.Script, htmlVisual, word)
                : null;

            if (entry == null && functionHelp == null && keywordHelp == null && datasetEntry == null
                && !hasDeclaration && bookmark == null && htmlHelp == null)
                return Task.FromResult<Hover?>(null);

            var md = new List<string>();

            if (bookmark != null)
                md.Add(BookmarkSymbols.Describe(bookmark));

            if (htmlHelp != null)
                md.Add(htmlHelp);

            if (entry != null)
            {
                md.Add($"**Column**: `{entry.TargetColumn}`");

                if (entry.Metadata.Count > 0)
                {
                    md.Add("#### Metadata");
                    foreach (var m in entry.Metadata)
                    {
                        var key = m.Key.Equals("d", StringComparison.OrdinalIgnoreCase) ? "Description" : m.Key;
                        md.Add($"- **{key}**: {m.Value}");
                    }
                }
                else if (!string.IsNullOrEmpty(entry.Description))
                {
                    md.Add($"**Description**: {entry.Description}");
                }

                if (!string.IsNullOrEmpty(entry.DerivedFromDescriptions))
                    md.Add($"> [!NOTE]\n> Derived from: {entry.DerivedFromDescriptions}");

                var renderer = new LineageGraphRenderer();
                string graph = renderer.Render(state.Lineage, entry.TargetTable, entry.TargetColumn);
                md.Add("#### Lineage Graph");
                md.Add($"```text\n{graph.TrimEnd()}\n```");
            }

            if (datasetEntry != null)
            {
                if (md.Count > 0) md.Add("---");
                md.Add($"#### Dataset `{datasetEntry.Name}`");
                md.Add($"- **Folder**: `{datasetEntry.FolderPath}`");
                md.Add($"- **Access**: {datasetEntry.AccessLevel}");
                md.Add($"- **Rows**: {datasetEntry.RowCount:N0}");
                if (datasetEntry.LastRefresh.HasValue)
                    md.Add($"- **Last Refresh**: {datasetEntry.LastRefresh.Value:u}");
                else
                    md.Add("- **Last Refresh**: _never_");
                if (!string.IsNullOrWhiteSpace(datasetEntry.Ttl))
                    md.Add($"- **TTL**: {datasetEntry.Ttl}");
                if (datasetEntry.IsStale)
                    md.Add("> ⚠ This dataset is stale and will re-materialise on next script execution.");
            }

            if (hasDeclaration)
            {
                if (md.Count > 0) md.Add("---");
                md.Add($"#### Declaration `{declaration!.Name}`");
                md.Add($"- **File**: `{declarationUri}`");
                md.Add($"- **Line**: {declaration.Line}");
            }

            if (functionHelp != null)
            {
                if (md.Count > 0) md.Add("---");
                md.Add(ETL_SQL.Analysis.Services.AuthoritativeHelpResolver.ScaleDownHeaders(functionHelp));
            }

            if (keywordHelp != null)
            {
                if (md.Count > 0) md.Add("---");
                md.Add(ETL_SQL.Analysis.Services.AuthoritativeHelpResolver.ScaleDownHeaders(keywordHelp));
            }

            var content = new MarkedStringsOrMarkupContent(new MarkupContent
            {
                Kind = MarkupKind.Markdown,
                Value = string.Join("\n\n", md)
            });

            return Task.FromResult<Hover?>(new Hover { Contents = content });
        }

        private static string? FileHelpTopic(string line, int start)
        {
            var match = System.Text.RegularExpressions.Regex.Match(line,
                @"^\s*(?:HELP\s+)?(?<verb>COPY|MOVE|DELETE|RENAME|SPLIT|MERGE|SIGN|VERIFY|COMPRESS|DECOMPRESS|ENCRYPT|DECRYPT|SEND|RECEIVE|CREATE)\s+(?<kind>FILES?|DIRECTORY|INTEGRITY)\b(?:\s+(?<detail>INTEGRITY|SIGNATURE)\b)?",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100));
            if (!match.Success || start < match.Groups["verb"].Index || start >= match.Length) return null;
            var verb = match.Groups["verb"].Value.ToUpperInvariant();
            var kind = match.Groups["kind"].Value.ToUpperInvariant();
            if (verb == "VERIFY" && match.Groups["detail"].Value.Equals("INTEGRITY", StringComparison.OrdinalIgnoreCase))
                kind = "INTEGRITY";
            return $"{verb}.{kind}";
        }

        private static int Offset(string text, int line, int character)
        {
            var offset = 0;
            character = Math.Max(0, character);
            for (var currentLine = 0; currentLine < line && offset < text.Length; currentLine++)
            {
                var newline = text.IndexOf('\n', offset);
                offset = newline < 0 ? text.Length : newline + 1;
            }
            return Math.Min(text.Length, offset + character);
        }

        public HoverRegistrationOptions GetRegistrationOptions(HoverCapability capability, ClientCapabilities clientCapabilities)
            => new HoverRegistrationOptions { DocumentSelector = TextDocumentSelector.ForLanguage("etlsql", "rptsql") };
    }
}
