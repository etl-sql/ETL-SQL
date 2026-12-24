using System.Globalization;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// The rules for BIT, very small and very large FLOAT values, and values with an offset (#344, #345). Every operator must
/// follow the same rule, with and without a spill.
/// </summary>
public class ValueComparisonRuleTests
{
    private const string Spill =
        "SET TEMP_TABLE_SPILL_THRESHOLD = 1; SET EXTERNAL_SORT_CHUNK_SIZE = 1; SET JOIN_SPILL_THRESHOLD = 1; SET WINDOW_SPILL_THRESHOLD = 1;";

    // 1 and 3 are the same moment. 1 and 2 have the same local time.
    private const string Moments =
        "CREATE TABLE #t (id INT, v DATETIMEOFFSET); INSERT INTO #t VALUES "
        + "(1, CAST('2026-12-23T10:00:00-06:00' AS DATETIMEOFFSET)), "
        + "(2, CAST('2026-12-23T10:00:00+01:00' AS DATETIMEOFFSET)), "
        + "(3, CAST('2026-12-23T16:00:00+00:00' AS DATETIMEOFFSET)); ";

    [Theory]
    [InlineData("SELECT COUNT(*) AS n FROM #t GROUP BY v ORDER BY COUNT(*)", "1,2")]
    [InlineData("SELECT COUNT(*) AS n FROM (SELECT DISTINCT v FROM #t) d", "2")]
    [InlineData("SELECT COUNT(DISTINCT v) AS n FROM #t WHERE id > 0", "2")]
    [InlineData("SELECT a.id * 10 + b.id AS n FROM #t a JOIN #t b ON a.v = b.v WHERE a.id < b.id", "13")]
    [InlineData("SELECT a.id * 10 + b.id AS n FROM #t a CROSS JOIN #t b WHERE a.v = b.v AND a.id < b.id", "13")]
    [InlineData("SELECT a.id * 10 + b.id AS n FROM #t a CROSS JOIN #t b WHERE a.v < b.v ORDER BY b.id", "21,23")]
    [InlineData("SELECT a.id * 10 + b.id AS n FROM #t a CROSS JOIN #t b WHERE a.v > b.v ORDER BY a.id", "12,32")]
    [InlineData("SELECT id AS n FROM #t ORDER BY v, id", "2,1,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v IN (SELECT v FROM #t WHERE id = 3) ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v IN (CAST('2026-12-23T16:00:00+00:00' AS DATETIMEOFFSET)) ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v BETWEEN CAST('2026-12-23T15:00:00+00:00' AS DATETIMEOFFSET) AND CAST('2026-12-23T17:00:00+00:00' AS DATETIMEOFFSET) ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v = '2026-12-23T08:00:00-08:00' ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v = CAST('2026-12-23 16:00:00' AS DATETIME) ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v = (SELECT MIN(v) FROM #t)", "2")]
    [InlineData("SELECT id AS n FROM #t WHERE v = (SELECT MAX(v) FROM #t) ORDER BY id", "1,3")]
    [InlineData("SELECT COUNT(*) AS n FROM (SELECT v FROM #t UNION SELECT v FROM #t) u", "2")]
    [InlineData("SELECT COUNT(*) AS n FROM (SELECT v FROM #t WHERE id = 1 EXCEPT SELECT v FROM #t WHERE id = 3) u", "0")]
    [InlineData("SELECT COUNT(*) AS n FROM (SELECT v FROM #t WHERE id = 1 INTERSECT SELECT v FROM #t WHERE id <> 1) u", "1")]
    [InlineData("SELECT ROW_NUMBER() OVER (PARTITION BY v ORDER BY id) AS n FROM #t ORDER BY id", "1,1,2")]
    public async Task Values_with_an_offset_compare_by_their_moment(string query, string expected)
    {
        Assert.Equal(expected, await RunAsync(Moments + query));
        Assert.Equal(expected, await RunAsync(Spill + Moments + query));
    }

    [Theory]
    [InlineData("")]
    [InlineData(Spill)]
    public async Task A_group_returns_a_value_with_its_offset(string settings)
    {
        Assert.Equal(
            "2026-12-23T10:00:00.0000000+01:00,2026-12-23T10:00:00.0000000-06:00",
            await RunAsync(settings + Moments + "SELECT v AS n FROM #t GROUP BY v ORDER BY v"));
    }

    private const string Bits =
        "CREATE TABLE #t (id INT, v BIT); INSERT INTO #t VALUES (1, 1), (2, 0), (3, 1); "
        + "CREATE TABLE #n (x INT); INSERT INTO #n VALUES (1), (2); ";

    [Theory]
    [InlineData("SELECT id AS n FROM #t WHERE v = 1 ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v <> 1", "2")]
    [InlineData("SELECT id AS n FROM #t WHERE v IN (1) ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v IN (SELECT x FROM #n) ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t JOIN #n ON v = x ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v = 'true' ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v > 0 ORDER BY id", "1,3")]
    [InlineData("SELECT id AS n FROM #t ORDER BY v, id", "2,1,3")]
    [InlineData("SELECT v AS n FROM #t GROUP BY v ORDER BY v", "False,True")]
    public async Task Bit_equals_the_numbers_1_and_0(string query, string expected)
    {
        Assert.Equal(expected, await RunAsync(Bits + query));
        Assert.Equal(expected, await RunAsync(Spill + Bits + query));
    }

    // 1e-40 and 2e-40 are 0 as a decimal, and 1e300 is too large for one.
    private const string Floats =
        "CREATE TABLE #t (id INT, v FLOAT); INSERT INTO #t VALUES (1, CAST('1e-40' AS FLOAT)), (2, CAST('2e-40' AS FLOAT)), "
        + "(3, CAST('1e300' AS FLOAT)), (4, CAST('0' AS FLOAT)), (5, CAST('-1e-40' AS FLOAT)), (6, CAST('5' AS FLOAT)); ";

    [Theory]
    [InlineData("SELECT COUNT(*) AS n FROM (SELECT v FROM #t GROUP BY v) g", "6")]
    [InlineData("SELECT COUNT(*) AS n FROM (SELECT DISTINCT v FROM #t) g", "6")]
    [InlineData("SELECT COUNT(*) AS n FROM #t a JOIN #t b ON a.v = b.v", "6")]
    [InlineData("SELECT id AS n FROM #t ORDER BY v", "5,4,1,2,6,3")]
    [InlineData("SELECT id AS n FROM #t WHERE v = 0", "4")]
    [InlineData("SELECT id AS n FROM #t WHERE v > 0 ORDER BY id", "1,2,3,6")]
    [InlineData("SELECT id AS n FROM #t WHERE v = 5", "6")]
    public async Task Very_small_and_large_floats_stay_apart(string query, string expected)
    {
        Assert.Equal(expected, await RunAsync(Floats + query));
        Assert.Equal(expected, await RunAsync(Spill + Floats + query));
    }

    [Theory]
    [InlineData("DATETIME2", "2026-12-23T01:02:03.1234567")]
    [InlineData("DATETIME2(3)", "2026-12-23T01:02:03.1230000")]
    [InlineData("SMALLDATETIME", "2026-12-23T01:02:03.1234567")]
    public async Task Cast_converts_to_the_other_date_and_time_names(string type, string expected)
    {
        var value = await RunAsync($"SELECT CAST('2026-12-23 01:02:03.1234567' AS {type}) AS n;");
        Assert.StartsWith(expected, value);
    }

    private static async Task<string> RunAsync(string script)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = false;
        await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());
        return string.Join(",", evaluator.LastResult!.Rows.Select(row => row["n"] switch
        {
            DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset moment => moment.ToString("O", CultureInfo.InvariantCulture),
            var value => Convert.ToString(value, CultureInfo.InvariantCulture)
        }));
    }
}
