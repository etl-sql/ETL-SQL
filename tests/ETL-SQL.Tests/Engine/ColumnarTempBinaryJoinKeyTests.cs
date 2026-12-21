using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #256: a join whose only key is a VARBINARY column failed on two columnar #temp tables
/// ("Physical join key type 'Byte[]' is not supported"), because the native kernel had no byte[] key.
/// Each join kind runs in a persistent session (row-store #temp) and outside one (columnar #temp), and
/// must give the rows written out by hand: binary keys match by content, a NULL key matches nothing,
/// and keys that share a prefix (0x01 and 0x0102) are different keys.
/// </summary>
public sealed class ColumnarTempBinaryJoinKeyTests
{
    private const string Setup = """
        CREATE TABLE #bin_a (id INT, b VARBINARY);
        CREATE TABLE #bin_b (bid INT, b VARBINARY, label VARCHAR(20));
        INSERT INTO #bin_a VALUES (1, CAST('0x01' AS VARBINARY)), (2, CAST('0x0102' AS VARBINARY)), (3, CAST('0xff' AS VARBINARY)), (4, NULL), (5, CAST('0x01' AS VARBINARY));
        INSERT INTO #bin_b VALUES (10, CAST('0x01' AS VARBINARY), 'one'), (11, CAST('0x0102' AS VARBINARY), 'one-two'), (12, CAST('0x01' AS VARBINARY), 'one-again'), (13, NULL, 'null'), (14, CAST('0x02' AS VARBINARY), 'two');
        """;

    public static TheoryData<bool, string, string> Cases()
    {
        var data = new TheoryData<bool, string, string>();
        foreach (var persistent in new[] { false, true })
        {
            data.Add(persistent,
                "SELECT a.id, b.label FROM #bin_a a INNER JOIN #bin_b b ON a.b = b.b",
                "1:one|1:one-again|2:one-two|5:one|5:one-again");
            data.Add(persistent,
                "SELECT a.id, b.label FROM #bin_a a LEFT JOIN #bin_b b ON a.b = b.b",
                "1:one|1:one-again|2:one-two|3:NULL|4:NULL|5:one|5:one-again");
            data.Add(persistent,
                "SELECT a.id FROM #bin_a a LEFT SEMI JOIN #bin_b b ON a.b = b.b",
                "1|2|5");
            data.Add(persistent,
                "SELECT a.id FROM #bin_a a LEFT ANTI JOIN #bin_b b ON a.b = b.b",
                "3|4");
        }
        return data;
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static string Render(IEnumerable<Row> rows) => string.Join("|", rows
        .Select(row => string.Join(":", row.GetColumnNames().Where(name => !name.Contains('.'))
            .Select(name => row[name] is null ? "NULL" : Convert.ToString(row[name], System.Globalization.CultureInfo.InvariantCulture))))
        .Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task BinaryKeyJoin_MatchesByContent_DirectAndThroughSelectInto(bool persistent, string query, string expected)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = provider as IAsyncDisposable;
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var ev = provider.GetRequiredService<Evaluator>();
        ev.IsPersistentSession = persistent;
        await ev.Evaluate(Parse(Setup));

        await ev.Evaluate(Parse(query + ";"));
        Assert.Equal(expected, Render(ev.LastResult!.Rows));

        await ev.Evaluate(Parse(query.Replace(" FROM #bin_a", " INTO #joined FROM #bin_a", StringComparison.Ordinal) + ";"));
        await ev.Evaluate(Parse("SELECT * FROM #joined;"));
        Assert.Equal(expected, Render(ev.LastResult!.Rows));
    }
}
