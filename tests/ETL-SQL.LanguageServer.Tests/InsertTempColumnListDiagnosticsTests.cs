using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using ETL_SQL.Core.Services;
using ETL_SQL.LSP;
using Microsoft.Extensions.Logging.Abstractions;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Xunit;

namespace ETL_SQL.LanguageServer.Tests;

/// <summary>
/// GitHub #180 (FND-013a): the editor shows no column warning for an <c>INSERT INTO #t (cols)</c> naming
/// columns the temp table declares, and still shows one for a column it lacks.
/// </summary>
public class InsertTempColumnListDiagnosticsTests
{
    private static readonly DocumentUri Uri = DocumentUri.From("untitled:fnd-013a.etlsql");

    private static async Task<string[]> ColumnDiagnosticsAsync(string text)
    {
        var store = new DocumentStateStore();
        var metadata = new MetadataManager(ETL_SQL.Common.NullLogger.Instance, new ETL_SQL.Data.ConnectorRegistry())
        {
            SchemaCacheDirectory = null,
            DisableBackgroundRefresh = true
        };
        var handler = new TextDocumentHandler(NullLoggerFactory.Instance, metadata, store);
        await handler.FastAnalyzeAsync(Uri, text);
        var lint = (Task<List<Diagnostic>>)typeof(TextDocumentHandler)
            .GetMethod("RunLintAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(handler, [Uri, store.GetState(Uri)!.Script])!;
        return (await lint).Select(d => d.Message).Where(m => m.Contains("not found in target table")).ToArray();
    }

    [Theory]
    [InlineData("CREATE TABLE #t (a INT, b VARCHAR(10));\nINSERT INTO #t (a, b) SELECT 1, 'x';\nINSERT INTO #t (a, b) VALUES (2, 'y');")]
    [InlineData("SELECT 1 AS a, 'x' AS b INTO #t;\nINSERT INTO #t (b, a) VALUES ('y', 2);")]
    public async Task DeclaredColumnsShowNoWarning(string text)
        => Assert.Empty(await ColumnDiagnosticsAsync(text));

    // The language server knows the columns of a temp table built by SELECT INTO, so it flags a wrong one there too.
    [Theory]
    [InlineData("CREATE TABLE #t (a INT, b VARCHAR(10));\nINSERT INTO #t (a, zz) VALUES (3, 'z');")]
    [InlineData("SELECT 1 AS a, 'x' AS b INTO #t;\nINSERT INTO #t (a, zz) VALUES (3, 'z');")]
    public async Task AnUndeclaredColumnStillShowsOne(string text)
        => Assert.Single(await ColumnDiagnosticsAsync(text));
}
