using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// COMPAT_BREAK 0.24.0: INTO from native SQL loads only the last result-producing rowset, for
/// every form. Before, a SQLite block loaded its first rowset and EXEC (...) AT loaded every
/// rowset under the first one's columns.
/// </summary>
[Trait("CompatBreak", "0.24.0")]
public sealed class ExecuteIntoLastRowsetCompatTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithSqlite(Func<Evaluator, List<string>, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-into-compat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            var logger = provider.GetRequiredService<ILogger>();
            logger.SuppressConsole = true;
            var messages = new List<string>();
            logger.OnMessage += (message, _, _) => { lock (messages) messages.Add(message); };
            var evaluator = provider.GetRequiredService<Evaluator>();
            var path = Path.Combine(directory, "c.db").Replace('\\', '/');
            await evaluator.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE='{path}');"));
            await test(evaluator, messages);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<List<object?>> Values(Evaluator ev, string table)
    {
        await ev.Evaluate(Parse($"SELECT * FROM {table};"));
        return ev.LastResult!.Rows.Select(r => r[0]).ToList();
    }

    [Fact]
    public async Task PreviewShowsTheListWithoutWriting() => await WithSqlite(async (ev, messages) =>
    {
        await ev.Evaluate(Parse("SET WHAT_IF ON; EXECUTE db INTO #a, _, #b BEGIN SELECT 1; SELECT 2; SELECT 3; END;"));
        Assert.Contains(messages, m => m.Contains("INTO #a, _, #b"));
        Assert.False(ev.Connections.ContainsKey("#a"));
        Assert.False(ev.Connections.ContainsKey("#b"));
    });

    [Fact]
    public async Task Block_LoadsTheLastRowset_AndWarns() => await WithSqlite(async (ev, messages) =>
    {
        await ev.Evaluate(Parse("EXECUTE db INTO #b\nBEGIN\nSELECT 11 AS v; SELECT 22 AS v;\nEND"));
        Assert.Equal([22L], (await Values(ev, "#b")).Select(v => Convert.ToInt64(v)));
        Assert.Contains(messages, m => m.Contains("INTO #b") && m.Contains("only the last is loaded"));
    });

    [Fact]
    public async Task DynamicExec_LoadsTheLastRowset_AndCountsRowsetsNotBatches() => await WithSqlite(async (ev, messages) =>
    {
        await ev.Evaluate(Parse("""
            DECLARE @sql VARCHAR(400) = 'WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10001) SELECT i AS v FROM n; SELECT 0 AS w;';
            EXEC (@sql) AT db INTO #d;
            """));
        Assert.Equal(2, ev.LastResultSets.Count);
        Assert.Equal(10001, ev.LastResultSets[0].Rows.Count);
        await ev.Evaluate(Parse("SELECT * FROM #d;"));
        Assert.Equal(["w"], ev.LastResult!.ColumnNames);
        Assert.Equal(0L, Convert.ToInt64(Assert.Single(ev.LastResult.Rows)["w"]));
        Assert.Contains(messages, m => m.Contains("INTO #d") && m.Contains("2 rowsets"));
    });

    [Fact]
    public async Task OneRowset_DoesNotWarn() => await WithSqlite(async (ev, messages) =>
    {
        await ev.Evaluate(Parse("EXEC ('CREATE TABLE t(x INTEGER); SELECT 5 AS v;') AT db INTO #one;"));
        Assert.Equal([5L], (await Values(ev, "#one")).Select(v => Convert.ToInt64(v)));
        Assert.DoesNotContain(messages, m => m.Contains("only the last is loaded"));
    });
}
