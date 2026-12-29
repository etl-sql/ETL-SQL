using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Operations;

public sealed class P2ReviewRegressionTests
{
    private static async Task<Evaluator> RunScriptAsync(string sql, Action<Evaluator>? configure = null)
    {
        var sp = DependencyInjectionSetup.BuildServiceProvider();
        var eval = sp.GetRequiredService<Evaluator>();
        configure?.Invoke(eval);
        var tokens = new Lexer(sql).Tokenize();
        var script = new Parser(tokens, sql).Parse();
        await eval.Evaluate(script);
        return eval;
    }

    [Fact]
    public async Task ParallelFor_DisposesForksAndDoesNotRetainLoggerSubscriptions()
    {
        var sp = DependencyInjectionSetup.BuildServiceProvider();
        var logger = sp.GetRequiredService<ETL_SQL.Common.ILogger>();
        await using var eval = sp.GetRequiredService<Evaluator>();

        int before = GetOnMessageSubscriberCount(logger);

        const string sql = """
            CREATE TABLE #p2 (n INT);
            PARALLEL FOR @i = 1 TO 12
            BEGIN
                INSERT INTO #p2 VALUES (@i);
            END;
            SELECT COUNT(*) AS cnt FROM #p2;
            """;

        var tokens = new Lexer(sql).Tokenize();
        var script = new Parser(tokens, sql).Parse();
        await eval.Evaluate(script);

        int after = GetOnMessageSubscriberCount(logger);
        Assert.Equal(before, after);
        Assert.NotNull(eval.LastResult);
        Assert.Equal(12m, Convert.ToDecimal(eval.LastResult!.Rows[0]["cnt"]));
    }

    // A #temp table a PARALLEL branch creates belongs to the parent session, but its spilled batches
    // live in the branch's spill store. Disposing that store with the fork destroyed the data the
    // parent reads next: the read failed with a null spill session key (spill lane, cookbook
    // parallel-dimension-loader). The store now outlives the fork until the session ends.
    [Fact]
    public async Task Parallel_TempTablesSpilledInsideABranch_RemainReadableAfterTheBlock()
    {
        const string sql = """
            CREATE CONNECTION demo AS MOCKDB();
            PARALLEL
            BEGIN
                BEGIN
                    SELECT SaleID, Region, Total INTO #branchOrders FROM demo.Orders;
                END
                BEGIN
                    SELECT UserID, UserName INTO #branchUsers FROM demo.Users;
                END
            END;
            SELECT (SELECT COUNT(*) FROM #branchOrders) AS orders, (SELECT COUNT(*) FROM #branchUsers) AS users;
            """;

        await using var eval = await RunScriptAsync(sql, e =>
        {
            e.BatchSize = 7;
            e.MaxInMemoryBatches = 2;
            e.TempTableSpillThresholdRows = 25;
        });

        Assert.NotNull(eval.LastResult);
        Assert.Equal(250m, Convert.ToDecimal(eval.LastResult!.Rows[0]["orders"]));
        Assert.Equal(150m, Convert.ToDecimal(eval.LastResult!.Rows[0]["users"]));
    }

    [Theory]
    [InlineData("ON")]
    [InlineData("OFF")]
    public async Task TransformSplit_JsonObjectArrayWithNullElements_PreservesElementPositions(string keepEmpty)
    {
        var sql = $$"""
            CREATE TABLE #src (id INT, payload VARCHAR(200));
            INSERT INTO #src VALUES (0, '[null, null]');
            INSERT INTO #src VALUES (1, '[{"a": 10}, null, {"a": 20}]');
            TRANSFORM #out FROM #src USING SPLIT (
                SOURCE_COL = 'payload', JSON_PATH = '$', MODE = 'ROWS', KEEP_EMPTY = '{{keepEmpty}}', INDEX_COL = 'pos'
            );
            SELECT id, pos, a FROM #out ORDER BY id, pos;
            """;

        await using var eval = await RunScriptAsync(sql);
        Assert.NotNull(eval.LastResult);
        var actual = eval.LastResult!.Rows.Select(row => (
            Convert.ToDecimal(row["id"]),
            Convert.ToDecimal(row["pos"]),
            row["a"] is null or DBNull ? (decimal?)null : Convert.ToDecimal(row["a"])));
        (decimal Id, decimal Position, decimal? Value)[] expected = keepEmpty == "ON"
            ? [(0m, 1m, null), (0m, 2m, null), (1m, 1m, 10m), (1m, 2m, null), (1m, 3m, 20m)]
            : [(1m, 1m, 10m), (1m, 3m, 20m)];
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task TransformSplit_JsonColumns_PreservesNullSlots()
    {
        const string sql = """
            CREATE TABLE #src (payload VARCHAR(200));
            INSERT INTO #src VALUES ('[10, null, 20]');
            TRANSFORM #out FROM #src USING SPLIT (
                SOURCE_COL = 'payload', JSON_PATH = '$', MODE = 'COLUMNS', KEEP_EMPTY = 'OFF'
            );
            SELECT payload_1, payload_2, payload_3 FROM #out;
            """;

        await using var eval = await RunScriptAsync(sql);
        var row = Assert.Single(eval.LastResult!.Rows);
        Assert.Equal(10m, Convert.ToDecimal(row["payload_1"]));
        Assert.True(row["payload_2"] is null or DBNull);
        Assert.Equal(20m, Convert.ToDecimal(row["payload_3"]));
    }

    [Fact]
    public async Task TransformIntoCsvTarget_OverwritesWithoutCallingUnsupportedTruncate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"etlsql_p2_5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var csvPath = Path.Combine(tempDir, "out.csv");
        try
        {
            await File.WriteAllTextAsync(csvPath, "k,v\nold,99\n");
            var escaped = csvPath.Replace("'", "''");
            var sql = $"""
                CREATE CONNECTION csv_out AS CSV('{escaped}');
                CREATE TABLE #src (k VARCHAR(10), v INT);
                INSERT INTO #src VALUES ('a', 1), ('a', 2), ('b', 3);
                TRANSFORM csv_out FROM #src USING DEDUPLICATE (KEY_COLS = 'k');
                SELECT k FROM csv_out ORDER BY k;
                """;

            await using var eval = await RunScriptAsync(sql, eval => eval.BatchSize = 1);
            Assert.NotNull(eval.LastResult);
            Assert.Equal(new[] { "a", "b" }, eval.LastResult!.Rows.Select(row => row["k"]?.ToString()));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static int GetOnMessageSubscriberCount(ETL_SQL.Common.ILogger logger)
    {
        var field = logger.GetType().GetField("OnMessage",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var del = field?.GetValue(logger) as Delegate;
        return del?.GetInvocationList().Length ?? 0;
    }
}
