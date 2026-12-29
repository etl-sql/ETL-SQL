using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #255: a window function read from a default (columnar) <c>#temp</c> table returned NULL for
/// every row. The plain-projection fast path replayed the rows through the streaming row engine, which
/// does not compute window functions. Each shape runs in a persistent session (row-store #temp) and outside one
/// (columnar #temp), plain and spilled. Expected values are written out by hand, not computed by the engine.
/// </summary>
public class ColumnarTempWindowFunctionTests
{
    private const string Rows = "(1, {0}, 10), (2, {1}, 20), (3, {1}, 30)";

    public static TheoryData<string, string, string, string> Shapes => new()
    {
        { "INT", "1", "2", "SELECT id, ROW_NUMBER() OVER (PARTITION BY k ORDER BY id) AS w FROM {0}" },
        { "VARCHAR(5)", "'a'", "'b'", "SELECT id, RANK() OVER (PARTITION BY k ORDER BY id) AS w FROM {0}" },
        { "UNIQUEIDENTIFIER", "CAST('00000000-0000-0000-0000-000000000001' AS UNIQUEIDENTIFIER)", "CAST('11111111-2222-3333-4444-555555555555' AS UNIQUEIDENTIFIER)", "SELECT id, ROW_NUMBER() OVER (PARTITION BY k ORDER BY id) AS w FROM {0}" },
        { "VARBINARY", "CAST('0x01' AS VARBINARY)", "CAST('0x02' AS VARBINARY)", "SELECT id, ROW_NUMBER() OVER (PARTITION BY k ORDER BY id) AS w FROM {0}" },
        { "INT", "1", "2", "SELECT id, SUM(amt) OVER (PARTITION BY k) AS w FROM {0}" },
        { "INT", "1", "2", "SELECT id, SUM(amt) OVER () AS w FROM {0}" },
        { "INT", "1", "2", "SELECT id, ROW_NUMBER() OVER (ORDER BY id) AS w FROM {0}" },
        { "INT", "1", "2", "SELECT id, ROW_NUMBER() OVER (PARTITION BY k ORDER BY id) + 0 AS w FROM {0} WHERE id > 0" },
    };

    // id → expected window value, per query shape; written out, not derived from the engine.
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["ROW_NUMBER() OVER (PARTITION BY k"] = "1=1 2=1 3=2",
        ["RANK() OVER (PARTITION BY k"] = "1=1 2=1 3=2",
        ["SUM(amt) OVER (PARTITION BY k)"] = "1=10 2=50 3=50",
        ["SUM(amt) OVER ()"] = "1=60 2=60 3=60",
        ["ROW_NUMBER() OVER (ORDER BY id)"] = "1=1 2=2 3=3",
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task AWindowOverAColumnarTempTableIsComputed(string keyType, string k1, string k2, string query)
    {
        var expected = Expected.First(e => query.Contains(e.Key, StringComparison.Ordinal)).Value;
        foreach (var persistent in new[] { false, true })
            foreach (var spill in new[] { false, true })
            {
                var setup = (spill ? "SET TEMP_TABLE_SPILL_THRESHOLD = 2;\nSET EXTERNAL_SORT_CHUNK_SIZE = 2;\n" : "")
                    + $"CREATE TABLE #u (id INT, k {keyType}, amt INT);\n"
                    + $"INSERT INTO #u VALUES {string.Format(CultureInfo.InvariantCulture, Rows, k1, k2)};\n";

                Assert.Equal(expected, await RunAsync(setup, string.Format(CultureInfo.InvariantCulture, query, "#u") + ";", persistent, $"persistent={persistent}, spill={spill}"));
                Assert.Equal(expected, await RunAsync(setup,
                    string.Format(CultureInfo.InvariantCulture, query.Replace(" FROM {0}", " INTO #out FROM {0}", StringComparison.Ordinal), "#u") + ";\nSELECT id, w FROM #out ORDER BY id;",
                    persistent, $"into, persistent={persistent}, spill={spill}"));
            }
    }

    private static async Task<string> RunAsync(string setup, string script, bool persistent, string label)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        // A persistent session keeps #temp tables in the row store; outside one they are columnar.
        eval.IsPersistentSession = persistent;
        await eval.Evaluate(new Lexer(setup).TokenizeToScript());
        await eval.Evaluate(new Lexer(script).TokenizeToScript());
        var result = eval.LastResult ?? throw new InvalidOperationException("no result: " + label);
        return string.Join(" ", result.Rows
            .Select(r => (Id: Convert.ToInt32(r["id"], CultureInfo.InvariantCulture), W: Convert.ToString(r["w"], CultureInfo.InvariantCulture) ?? "NULL"))
            .OrderBy(x => x.Id)
            .Select(x => $"{x.Id}={(x.W.Length == 0 ? "NULL" : x.W)}"));
    }
}
