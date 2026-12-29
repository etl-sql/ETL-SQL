using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Formatting;
using Microsoft.Extensions.Configuration;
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
    /// Handles document formatting requests using the ETL-SQL <see cref="SqlFormatter"/>.
    /// </summary>
    public class FormattingProvider : IDocumentFormattingHandler, IDocumentRangeFormattingHandler
    {
        private readonly ILogger<FormattingProvider> _logger;
        private readonly DocumentStateStore _store;
        private readonly ILanguageServerConfiguration _configuration;

        public FormattingProvider(ILogger<FormattingProvider> logger, DocumentStateStore store, ILanguageServerConfiguration configuration)
        {
            _logger = logger;
            _store = store;
            _configuration = configuration;
        }

        public Task<TextEditContainer?> Handle(DocumentFormattingParams request, CancellationToken cancellationToken)
        {
            if (!_store.TryGetState(request.TextDocument.Uri, out var state))
                return Task.FromResult<TextEditContainer?>(null);

            string? filePath = null;
            try
            {
                filePath = new System.Uri(request.TextDocument.Uri.ToString()).LocalPath;
            }
            catch (Exception ex) when (ex is UriFormatException or InvalidOperationException)
            {
                filePath = null; // not a file URI (e.g. untitled:): no workspace .etlsqlformat.json applies
            }

            // 1. Try loading from workspace or local folder .etlsqlformat.json first
            var options = FormatterOptions.LoadFromWorkspace(filePath);
            if (options == null)
            {
                // 2. If no workspace file, fall back to VS Code client configuration via LSP Configuration
                options = new FormatterOptions();
                try
                {
                    var formatSection = _configuration.GetSection("etlsql:format");
                    if (formatSection.Exists())
                    {
                        var keywordCasing = formatSection.GetValue<string>("keywordCasing");
                        if (!string.IsNullOrEmpty(keywordCasing)) options.KeywordCasing = keywordCasing;

                        var indentSize = formatSection.GetValue<int?>("indentSize");
                        if (indentSize.HasValue) options.IndentSize = indentSize.Value;

                        var commaPlacement = formatSection.GetValue<string>("commaPlacement");
                        if (!string.IsNullOrEmpty(commaPlacement)) options.CommaPlacement = commaPlacement;

                        var indentJoins = formatSection.GetValue<bool?>("indentJoins");
                        if (indentJoins.HasValue) options.IndentJoins = indentJoins.Value;

                        var onClauseOnNewLine = formatSection.GetValue<bool?>("onClauseOnNewLine");
                        if (onClauseOnNewLine.HasValue) options.OnClauseOnNewLine = onClauseOnNewLine.Value;

                        var caseWhenThenNewLine = formatSection.GetValue<bool?>("caseWhenThenNewLine");
                        if (caseWhenThenNewLine.HasValue) options.CaseWhenThenNewLine = caseWhenThenNewLine.Value;

                        var breakoutWindowFunctions = formatSection.GetValue<bool?>("breakoutWindowFunctions");
                        if (breakoutWindowFunctions.HasValue) options.BreakoutWindowFunctions = breakoutWindowFunctions.Value;

                    }
                    else
                    {
                        // 3. Fall back to executable folder config or defaults
                        options = FormatterOptions.LoadFromFile(filePath);
                    }
                }
                catch (InvalidOperationException ex)
                {
                    // A setting that does not convert (indentSize: "abc") makes every client setting
                    // unusable; say so rather than silently formatting with other options.
                    LogUnreadableClientSettings(ex);
                    // 3. Fall back to executable folder config or defaults
                    options = FormatterOptions.LoadFromFile(filePath);
                }
            }

            var formatted = SqlFormatter.Format(state.Text, options);
            var lines = state.Text.Split('\n');
            var endLine = lines.Length - 1;
            var endCol = lines[endLine].Length;

            return Task.FromResult<TextEditContainer?>(new TextEditContainer(new TextEdit
            {
                Range = new LSPRange(0, 0, endLine, endCol),
                NewText = formatted
            }));
        }

        private void LogUnreadableClientSettings(InvalidOperationException ex) =>
            _logger.LogWarning("The etlsql.format settings could not be read ({Reason}); formatting with the "
                + ".etlsqlformat.json beside the language server, or the defaults, instead.", ex.Message);

        public Task<TextEditContainer> Handle(DocumentRangeFormattingParams request, CancellationToken cancellationToken)
        {
            if (!_store.TryGetState(request.TextDocument.Uri, out var state))
                return Task.FromResult(new TextEditContainer());

            string? filePath = null;
            try
            {
                filePath = new System.Uri(request.TextDocument.Uri.ToString()).LocalPath;
            }
            catch (Exception ex) when (ex is UriFormatException or InvalidOperationException)
            {
                filePath = null; // not a file URI (e.g. untitled:): no workspace .etlsqlformat.json applies
            }

            var options = FormatterOptions.LoadFromWorkspace(filePath);
            if (options == null)
            {
                options = new FormatterOptions();
                try
                {
                    var formatSection = _configuration.GetSection("etlsql:format");
                    if (formatSection.Exists())
                    {
                        var keywordCasing = formatSection.GetValue<string>("keywordCasing");
                        if (!string.IsNullOrEmpty(keywordCasing)) options.KeywordCasing = keywordCasing;

                        var indentSize = formatSection.GetValue<int?>("indentSize");
                        if (indentSize.HasValue) options.IndentSize = indentSize.Value;

                        var commaPlacement = formatSection.GetValue<string>("commaPlacement");
                        if (!string.IsNullOrEmpty(commaPlacement)) options.CommaPlacement = commaPlacement;

                        var indentJoins = formatSection.GetValue<bool?>("indentJoins");
                        if (indentJoins.HasValue) options.IndentJoins = indentJoins.Value;

                        var onClauseOnNewLine = formatSection.GetValue<bool?>("onClauseOnNewLine");
                        if (onClauseOnNewLine.HasValue) options.OnClauseOnNewLine = onClauseOnNewLine.Value;

                        var caseWhenThenNewLine = formatSection.GetValue<bool?>("caseWhenThenNewLine");
                        if (caseWhenThenNewLine.HasValue) options.CaseWhenThenNewLine = caseWhenThenNewLine.Value;

                        var breakoutWindowFunctions = formatSection.GetValue<bool?>("breakoutWindowFunctions");
                        if (breakoutWindowFunctions.HasValue) options.BreakoutWindowFunctions = breakoutWindowFunctions.Value;
                    }
                    else
                    {
                        options = FormatterOptions.LoadFromFile(filePath);
                    }
                }
                catch (InvalidOperationException ex)
                {
                    LogUnreadableClientSettings(ex);
                    options = FormatterOptions.LoadFromFile(filePath);
                }
            }

            var range = request.Range;
            var lines = state.Text.Split('\n');
            var selectedLines = new List<string>();

            for (int lineIdx = Math.Max(0, range.Start.Line); lineIdx <= range.End.Line; lineIdx++)
            {
                if (lineIdx >= lines.Length) break;
                var lineText = lines[lineIdx];
                // Clamp columns to the synced line: a stale or malformed range must not throw.
                int startChar = lineIdx == range.Start.Line ? Math.Clamp(range.Start.Character, 0, lineText.Length) : 0;
                int endChar = lineIdx == range.End.Line ? Math.Clamp(range.End.Character, startChar, lineText.Length) : lineText.Length;
                if (lineIdx == range.Start.Line || lineIdx == range.End.Line)
                {
                    selectedLines.Add(lineText.Substring(startChar, endChar - startChar));
                }
                else
                {
                    selectedLines.Add(lineText);
                }
            }

            var selectionText = string.Join("\n", selectedLines);
            var formatted = SqlFormatter.Format(selectionText, options);

            return Task.FromResult(new TextEditContainer(new TextEdit
            {
                Range = range,
                NewText = formatted
            }));
        }

        public DocumentFormattingRegistrationOptions GetRegistrationOptions(DocumentFormattingCapability capability, ClientCapabilities clientCapabilities)
            => new DocumentFormattingRegistrationOptions { DocumentSelector = TextDocumentSelector.ForLanguage("etlsql", "rptsql") };

        public DocumentRangeFormattingRegistrationOptions GetRegistrationOptions(DocumentRangeFormattingCapability capability, ClientCapabilities clientCapabilities)
            => new DocumentRangeFormattingRegistrationOptions { DocumentSelector = TextDocumentSelector.ForLanguage("etlsql", "rptsql") };
    }
}
