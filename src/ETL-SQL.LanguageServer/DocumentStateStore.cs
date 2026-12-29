using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Core;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;

namespace ETL_SQL.LSP
{
    /// <summary>
    /// Singleton store for parsed document state. Shared between TextDocumentHandler (writer)
    /// and all LSP feature providers (readers: Hover, Definition, Completion, Formatting).
    /// </summary>
    public class DocumentStateStore
    {
        private readonly ETL_SQL.Common.ILogger _logger;

        public DocumentStateStore(ETL_SQL.Common.ILogger? logger = null)
        {
            _logger = logger ?? ETL_SQL.Common.NullLogger.Instance;
        }

        private readonly ConcurrentDictionary<DocumentUri, DocumentState> _states = new();

        // Stores only parser-level diagnostics so the slow lint pass can append to them
        // without needing to re-run the full fast parse path.
        private readonly ConcurrentDictionary<DocumentUri, List<Diagnostic>> _parserDiagnostics = new();

        /// <summary>Updates the stored state for a document after a successful parse + analysis cycle.</summary>
        public void SetState(DocumentUri uri, string text, Script script, ILineageTracker lineage)
        {
            script ??= new Script();
            _states[uri] = new DocumentState(text, script, lineage, BuildDeclarationIndex(script));
        }

        /// <summary>Updates only the raw text of a document state, leaving the previous AST and lineage intact (or initializing if first time).</summary>
        public void UpdateText(DocumentUri uri, string text)
        {
            _states.AddOrUpdate(uri,
                _ => new DocumentState(text, new Script(), new LineageTracker(_logger)),
                (_, oldState) => oldState with { Text = text });
        }

        /// <summary>Attempts to retrieve the current state for a document URI.</summary>
        public bool TryGetState(DocumentUri uri, out DocumentState state)
            => _states.TryGetValue(uri, out state!);

        /// <summary>Removes everything stored for a document: state, parser diagnostics, and notebook context.</summary>
        public void RemoveState(DocumentUri uri)
        {
            _states.TryRemove(uri, out _);
            _parserDiagnostics.TryRemove(uri, out _);
            // Notebook contexts are keyed by the URI string the completion provider looks up.
            _notebookContexts.TryRemove(uri.ToString(), out _);
        }

        /// <summary>Returns the raw text of a document, or null if the URI is not tracked.</summary>
        public string? GetDocumentText(DocumentUri uri)
            => _states.TryGetValue(uri, out var s) ? s.Text : null;

        /// <summary>Convenience alias for <see cref="GetDocumentText"/> used by the debounced lint path.</summary>
        public string? GetText(DocumentUri uri) => GetDocumentText(uri);

        /// <summary>Returns the current document state, or null if the URI is not tracked.</summary>
        public DocumentState? GetState(DocumentUri uri)
            => _states.TryGetValue(uri, out var s) ? s : null;

        /// <summary>Stores the parser-only diagnostics produced by <c>FastAnalyzeAsync</c>.</summary>
        public void SetParserDiagnostics(DocumentUri uri, List<Diagnostic> diagnostics)
            => _parserDiagnostics[uri] = diagnostics;

        /// <summary>Returns the last cached parser diagnostics, or an empty list if none stored yet.</summary>
        public List<Diagnostic> GetParserDiagnostics(DocumentUri uri)
            => _parserDiagnostics.TryGetValue(uri, out var d) ? d : new List<Diagnostic>();

        private readonly ConcurrentDictionary<string, NotebookContext> _notebookContexts = new();

        public void SetNotebookContext(string uri, string prefix, string path)
        {
            _notebookContexts[uri] = new NotebookContext(prefix, path);
        }

        public string GetNotebookPrefix(string uri)
            => _notebookContexts.TryGetValue(uri, out var context) ? context.Prefix : "";

        public string? GetNotebookPath(string uri)
            => _notebookContexts.TryGetValue(uri, out var context) ? context.Path : null;

        public bool TryFindDeclaration(string name, DocumentUri preferredUri, out DocumentUri uri, out DocumentDeclaration declaration)
        {
            if (_states.TryGetValue(preferredUri, out var preferredState) &&
                preferredState.Declarations.TryGetValue(name, out declaration!))
            {
                uri = preferredUri;
                return true;
            }

            foreach (var pair in _states)
            {
                if (pair.Key.Equals(preferredUri)) continue;
                if (pair.Value.Declarations.TryGetValue(name, out declaration!))
                {
                    uri = pair.Key;
                    return true;
                }
            }

            uri = default!;
            declaration = default!;
            return false;
        }

        private static IReadOnlyDictionary<string, DocumentDeclaration> BuildDeclarationIndex(Script script)
        {
            var shared = ETL_SQL.Analysis.Services.ScriptDeclarationIndex.Build(script);
            var declarations = new Dictionary<string, DocumentDeclaration>(shared.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in shared)
                declarations[kvp.Key] = new DocumentDeclaration(kvp.Value.Name, kvp.Value.Line, kvp.Value.Column);
            return declarations;
        }
    }

    /// <summary>Immutable snapshot of a parsed document.</summary>
    public record DocumentState(string Text, Script Script, ILineageTracker Lineage, IReadOnlyDictionary<string, DocumentDeclaration> Declarations)
    {
        public DocumentState(string text, Script script, ILineageTracker lineage)
            : this(text, script, lineage, new Dictionary<string, DocumentDeclaration>(StringComparer.OrdinalIgnoreCase))
        {
        }
    }

    public record DocumentDeclaration(string Name, int Line, int Column);

    /// <summary>Immutable notebook context so prefix and path are updated atomically.</summary>
    public record NotebookContext(string Prefix, string Path);
}
