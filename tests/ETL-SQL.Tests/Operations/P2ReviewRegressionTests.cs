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

    [Fact]
    public async Task TransformSplit_JsonObjectArrayWithNullElements_DoesNotThrowMixedTypes()
    {
        const string sql = """
            CREATE TABLE #src (id INT, payload VARCHAR(200));
            INSERT INTO #src VALUES (1, '[{"a": 10}, null, {"a": 20}]');
            TRANSFORM #out_skip FROM #src USING SPLIT (SOURCE_COL = 'payload', JSON_PATH = '$', MODE = 'ROWS', KEEP_EMPTY = OFF);
            TRANSFORM #out_keep FROM #src USING SPLIT (SOURCE_COL = 'payload', JSON_PATH = '$', MODE = 'ROWS', KEEP_EMPTY = ON);
            SELECT
                (SELECT COUNT(*) FROM #out_skip) AS skip_cnt,
                (SELECT COUNT(*) FROM #out_keep) AS keep_cnt;
            """;

        await using var eval = await RunScriptAsync(sql);
        Assert.NotNull(eval.LastResult);
        Assert.Single(eval.LastResult!.Rows);
        Assert.Equal(2m, Convert.ToDecimal(eval.LastResult.Rows[0]["skip_cnt"]));
        Assert.Equal(3m, Convert.ToDecimal(eval.LastResult.Rows[0]["keep_cnt"]));
    }

    [Fact]
    public async Task TransformIntoCsvTarget_OverwritesWithoutCallingUnsupportedTruncate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"etlsql_p2_5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var csvPath = Path.Combine(tempDir, "out.csv");
        try
        {
            var escaped = csvPath.Replace("'", "''");
            var sql = $"""
                CREATE CONNECTION csv_out AS CSV('{escaped}');
                CREATE TABLE #src (k VARCHAR(10), v INT);
                INSERT INTO #src VALUES ('a', 1), ('a', 2), ('b', 3);
                TRANSFORM csv_out FROM #src USING DEDUPLICATE (KEY_COLS = 'k');
                SELECT COUNT(*) AS cnt FROM csv_out;
                """;

            await using var eval = await RunScriptAsync(sql);
            Assert.NotNull(eval.LastResult);
            Assert.Equal(2m, Convert.ToDecimal(eval.LastResult!.Rows[0]["cnt"]));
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
