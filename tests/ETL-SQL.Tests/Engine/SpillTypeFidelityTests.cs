using System.Globalization;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// A statement that writes to disk because it needs more memory must return the same values, with the same types, as when
/// it fits in memory (#344).
/// </summary>
public class SpillTypeFidelityTests
{
    private const string Spill =
        "SET TEMP_TABLE_SPILL_THRESHOLD = 2; SET EXTERNAL_SORT_CHUNK_SIZE = 3; SET JOIN_SPILL_THRESHOLD = 1; SET WINDOW_SPILL_THRESHOLD = 1;";

    private static readonly string[] s_queries =
    [
        "SELECT v FROM #t",
        "SELECT k, v FROM #t ORDER BY k DESC",
        "SELECT k, v FROM #t ORDER BY v, k",
        "SELECT DISTINCT v FROM #t",
        "SELECT v, COUNT(*) AS n FROM #t GROUP BY v",
        "SELECT k, MIN(v) AS v FROM #t GROUP BY k",
        "SELECT a.k, b.v FROM #t a JOIN #t b ON a.k = b.k",
        "SELECT a.k, b.v FROM #t a LEFT JOIN #t b ON a.v = b.v",
        "SELECT k, v, ROW_NUMBER() OVER (PARTITION BY v ORDER BY k) AS n FROM #t",
        "SELECT k, FIRST_VALUE(v) OVER (PARTITION BY k ORDER BY k) AS v FROM #t",
        "SELECT v FROM #t UNION SELECT v FROM #t",
    ];

    public static TheoryData<string, string> Values()
    {
        string[] expressions =
        [
            "CAST(k AS INT)",
            "CAST(k AS BIGINT)",
            "CAST(9007199254740992 AS BIGINT) + k",
            "CAST(k AS SMALLINT)",
            "CAST(k AS TINYINT)",
            "CAST(k AS DECIMAL(10,2))",
            "CAST('1234567890123456789012.123456' AS DECIMAL(28,6))",
            "CAST(k AS FLOAT) / 3",
            "CAST('1e300' AS FLOAT)",
            "CAST('1e-40' AS FLOAT)",
            "CAST('0.1' AS REAL)",
            "CAST(k % 2 AS BIT)",
            "CAST('11111111-2222-3333-4444-55555555555' + CAST(k AS VARCHAR(1)) AS UNIQUEIDENTIFIER)",
            "CAST('2026-12-23T01:02:0' + CAST(k AS VARCHAR(1)) + '.1234567-06:00' AS DATETIMEOFFSET)",
            "CAST('01:02:03.123456' + CAST(k AS VARCHAR(1)) AS TIME)",
            "CAST('2026-12-0' + CAST(k AS VARCHAR(1)) AS DATE)",
            "CAST('2026-12-23 01:02:03.123456' + CAST(k AS VARCHAR(1)) AS DATETIME2)",
            "CAST('abc' + CAST(k AS VARCHAR(1)) AS VARBINARY(10))",
            "CONCAT('00', k)",
            "CONCAT('2026-12-0', k)",
            "''",
            "NULL",
            // The first value used to give its type to all the others: 2.5 became 2.
            "CASE WHEN k = 1 THEN CAST(1 AS INT) ELSE CAST(k AS DECIMAL(10,2)) + 0.5 END",
            "CASE WHEN k = 1 THEN CAST(1 AS INT) ELSE CAST(k AS BIGINT) + 3000000000 END",
            "CASE WHEN k < 5 THEN NULL ELSE CAST(k AS FLOAT) END",
            "CASE WHEN k < 5 THEN CAST(k AS INT) ELSE CAST('2026-12-0' + CAST(k AS VARCHAR(1)) AS DATE) END",
            "CASE WHEN k = 7 THEN 'text' ELSE CAST(k AS INT) END",
            "CASE WHEN k = 3 THEN NULL WHEN k = 4 THEN CAST(1 AS BIT) ELSE CAST(k AS DECIMAL(10,3)) END",
        ];
        var data = new TheoryData<string, string>();
        foreach (var format in new[] { "Arrow", "Json" })
            foreach (var expression in expressions)
                data.Add(format, expression);
        return data;
    }

    [Theory]
    [MemberData(nameof(Values))]
    public async Task A_spilled_statement_returns_the_values_of_one_in_memory(string format, string expression)
    {
        var expected = await RunAsync(expression, spill: false, format);
        var actual = await RunAsync(expression, spill: true, format);

        var differences = s_queries
            .Where((_, i) => expected[i] != actual[i])
            .Select(query => (query, i: Array.IndexOf(s_queries, query)))
            .Select(pair => $"{pair.query}\n  in memory: {expected[pair.i]}\n  spilled:   {actual[pair.i]}");
        Assert.Equal("", string.Join("\n", differences));
    }

    private static async Task<List<string>> RunAsync(string expression, bool spill, string format)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.SpillFormat = format;
        evaluator.IsPersistentSession = false;
        Task Run(string script) => evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());

        await Run((spill ? Spill : "")
            + "CREATE TABLE #s (k INT); INSERT INTO #s VALUES (1),(2),(3),(4),(5),(6),(7),(8);"
            + $"SELECT k, {expression} AS v INTO #t FROM #s;");
        Assert.Equal(spill, evaluator.Telemetry.TotalSpilledBytes > 0);

        var results = new List<string>();
        foreach (var query in s_queries)
        {
            await Run(query + ";");
            var rows = evaluator.LastResult!.Rows.Select(row => Show(row["v"]));
            // Without ORDER BY the order of the rows is not part of the result.
            if (!query.Contains("#t ORDER BY", StringComparison.Ordinal)) rows = rows.Order(StringComparer.Ordinal);
            results.Add(string.Join(" | ", rows));
        }
        return results;
    }

    private static string Show(object? value) => value switch
    {
        null => "null",
        byte[] bytes => "byte[] " + Convert.ToHexString(bytes),
        DateTime date => $"DateTime {date:O} {date.Kind}",
        DateTimeOffset moment => $"DateTimeOffset {moment:O}",
        double number => $"Double {number:R}",
        _ => value.GetType().Name + " " + Convert.ToString(value, CultureInfo.InvariantCulture)
    };
}
