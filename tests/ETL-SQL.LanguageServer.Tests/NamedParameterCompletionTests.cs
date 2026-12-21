using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Metadata;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Services;
using ETL_SQL.LSP;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Xunit;

namespace ETL_SQL.LanguageServer.Tests;

public sealed class NamedParameterCompletionTests
{
    private const string ScriptText = """
        DECLARE @x INT = 10;
        EXECUTE db WITH (minId = @x, status = 'Active')
        BEGIN
            SELECT id FROM items WHERE id > ?min AND status = ?
        END
        SELECT ?
        """;

    [Fact]
    public async Task Completion_InsideNamedExecuteBlock_OffersAllWithParametersOnQuestionMark()
    {
        var (provider, uri) = CreateProvider(ScriptText);
        var position = PositionAfter(ScriptText, "status = ?");

        var result = await provider.Handle(new CompletionParams
        {
            TextDocument = new TextDocumentIdentifier(uri),
            Position = position,
            Context = new CompletionContext { TriggerKind = CompletionTriggerKind.TriggerCharacter, TriggerCharacter = "?" }
        }, CancellationToken.None);

        Assert.Contains(result, item => item.Label == "?minId" && item.Kind == CompletionItemKind.Variable);
        Assert.Contains(result, item => item.Label == "?status" && item.Kind == CompletionItemKind.Variable);
    }

    [Fact]
    public async Task Completion_InsideNamedExecuteBlock_FiltersByPrefix()
    {
        var (provider, uri) = CreateProvider(ScriptText);
        var position = PositionAfter(ScriptText, "id > ?min");

        var result = await provider.Handle(new CompletionParams
        {
            TextDocument = new TextDocumentIdentifier(uri),
            Position = position,
            Context = new CompletionContext { TriggerKind = CompletionTriggerKind.Invoked }
        }, CancellationToken.None);

        var item = Assert.Single(result);
        Assert.Equal("?minId", item.Label);
        Assert.Equal("?minId", item.TextEdit!.TextEdit!.NewText);
    }

    [Fact]
    public async Task Completion_AfterEndOfBlock_DoesNotOfferBlockParameters()
    {
        var (provider, uri) = CreateProvider(ScriptText);
        var position = PositionAfter(ScriptText, "SELECT ?");

        var result = await provider.Handle(new CompletionParams
        {
            TextDocument = new TextDocumentIdentifier(uri),
            Position = position,
            Context = new CompletionContext { TriggerKind = CompletionTriggerKind.TriggerCharacter, TriggerCharacter = "?" }
        }, CancellationToken.None);

        Assert.DoesNotContain(result, item => item.Label == "?minId" || item.Label == "?status");
    }

    private static (CompletionProvider Provider, DocumentUri Uri) CreateProvider(string text)
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var loggerFactory = services.GetRequiredService<ILoggerFactory>();
        var uri = DocumentUri.From("untitled:named-params.etlsql");
        var store = new DocumentStateStore();
        var script = new Parser(new Lexer(text).Tokenize(), text).Parse();
        store.SetState(uri, text, script, new ETL_SQL.Core.LineageTracker(ETL_SQL.Common.NullLogger.Instance));
        var metadata = new MetadataManager(ETL_SQL.Common.NullLogger.Instance, new ETL_SQL.Data.ConnectorRegistry());
        var help = new LanguageHelpRegistry();
        var provider = new CompletionProvider(
            store,
            new LanguageService(metadata, help),
            new DatasetStore(loggerFactory.CreateLogger<DatasetStore>()));
        return (provider, uri);
    }

    private static Position PositionAfter(string text, string anchor)
    {
        var normalized = text.Replace("\r\n", "\n");
        var offset = normalized.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(offset >= 0);
        offset += anchor.Length;
        var before = normalized[..offset];
        return new Position(before.Count(c => c == '\n'), offset - (before.LastIndexOf('\n') + 1));
    }
}
