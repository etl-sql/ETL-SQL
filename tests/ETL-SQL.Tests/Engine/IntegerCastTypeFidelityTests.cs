using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Parquet;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #233, acceptance item 3: an explicit integer CAST or TRY_CAST keeps the requested integer type.
/// TINYINT is a byte, SMALLINT a 16-bit, INT/INTEGER a 32-bit and BIGINT a 64-bit integer, in the engine
/// and in a typed output (the Parquet schema), where the result used to be an exact decimal written as a
/// Decimal column. Arithmetic, comparison, grouping, joining and text output keep their results.
///
/// <para>Every case runs in a persistent and a non-persistent session, because #temp tables are
/// row-store in the first and columnar in the second. Expected values are written by hand.</para>
/// </summary>
public sealed class IntegerCastTypeFidelityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "etlsql-gh233-type-" + Guid.NewGuid().ToString("N"));

    public IntegerCastTypeFidelityTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithEvaluator(bool persistent, Func<Evaluator, Task> test)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = provider as IAsyncDisposable;
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = persistent;
        await test(evaluator);
    }

    private static async Task<List<Row>> Rows(Evaluator ev, string sql)
    {
        await ev.Evaluate(Parse(sql));
        return ev.LastResult!.Rows.ToList();
    }

    private string PathOf(string name) => Path.Combine(_directory, name).Replace('\\', '/');

    [Theory]
    [InlineData(1000000, "Arrow")]
    [InlineData(5, "Arrow")]
    [InlineData(5, "Json")]
    public Task TempTableIntegerWidthsSurviveReadbackAndParquetWrite(int threshold, string format) => WithEvaluator(false, async ev =>
    {
        ev.SpillFormat = format;
        ev.BatchSize = 10;
        ev.TempTableSpillThresholdRows = threshold;
        ev.Connections["#cert"] = Scale.StreamingRowSource.GrpVal(100, 10);
        await ev.Evaluate(Parse("""
            SELECT grp, CAST(grp AS TINYINT) AS t, CAST(grp - 5 AS SMALLINT) AS s,
                   CAST(grp AS INT) AS i, CAST(9007199254740993 AS BIGINT) AS b, val
            INTO #result FROM #cert;
            """));
        Assert.Equal(threshold == 5, ev.Telemetry.TotalSpilledBytes > 0);
        var rows = await Rows(ev, "SELECT grp, t, s, i, b, val FROM #result;");
        Assert.Equal(100, rows.Count);
        foreach (var row in rows)
        {
            var group = ((int)Assert.IsType<decimal>(row["val"]) - 1) % 10;
            Assert.Equal(group, Assert.IsType<int>(row["grp"]));
            Assert.Equal((byte)group, Assert.IsType<byte>(row["t"]));
            Assert.Equal((short)(group - 5), Assert.IsType<short>(row["s"]));
            Assert.Equal(group, Assert.IsType<int>(row["i"]));
            Assert.Equal(9007199254740993L, Assert.IsType<long>(row["b"]));
        }

        var csv = PathOf("integers.csv");
        await ev.Evaluate(Parse($"CREATE CONNECTION sink AS FLATFILE(PATH='{csv}'); SELECT t, s, i, b INTO sink FROM #result;"));
        var lines = await File.ReadAllLinesAsync(csv, CancellationToken.None);
        Assert.Equal(100, lines.Count(line => line.EndsWith(",9007199254740993", StringComparison.Ordinal)));

        var path = PathOf("integers.parquet");
        await ev.Evaluate(Parse($"CREATE CONNECTION dest AS PARQUET(PATH='{path}'); SELECT t, s, i, b INTO dest.FILE FROM #result;"));
        await using var stream = File.OpenRead(path);
        await using var reader = await ParquetReader.CreateAsync(stream);
        var fields = reader.Schema.GetDataFields().ToDictionary(f => f.Name, f => f.ClrType);
        Assert.Equal(typeof(byte), fields["t"]);
        Assert.Equal(typeof(short), fields["s"]);
        Assert.Equal(typeof(int), fields["i"]);
        Assert.Equal(typeof(long), fields["b"]);
    });


    public static TheoryData<bool, string, string, Type, object> Conversions()
    {
        var data = new TheoryData<bool, string, string, Type, object>();
        foreach (var persistent in new[] { false, true })
        {
            data.Add(persistent, "TINYINT", "5", typeof(byte), (byte)5);
            data.Add(persistent, "TINYINT", "'255'", typeof(byte), (byte)255);
            data.Add(persistent, "SMALLINT", "-32768", typeof(short), (short)-32768);
            data.Add(persistent, "SMALLINT", "5.7", typeof(short), (short)5);
            data.Add(persistent, "INT", "2147483647", typeof(int), 2147483647);
            data.Add(persistent, "INTEGER", "'-42'", typeof(int), -42);
            data.Add(persistent, "INT", "-3.9", typeof(int), -3);
            data.Add(persistent, "BIGINT", "9223372036854775807", typeof(long), 9223372036854775807L);
            data.Add(persistent, "BIGINT", "'9007199254740993'", typeof(long), 9007199254740993L);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Conversions))]
    public Task CastAndTryCast_ReturnTheRequestedIntegerType(bool persistent, string type, string input, Type clrType, object expected) =>
        WithEvaluator(persistent, async ev =>
        {
            foreach (var function in new[] { "CAST", "TRY_CAST" })
            {
                var value = (await Rows(ev, $"SELECT {function}({input} AS {type}) AS r;"))[0]["r"];
                Assert.IsType(clrType, value);
                Assert.Equal(expected, value);
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ColumnValues_KeepTheType_ThroughATempTable(bool persistent) => WithEvaluator(persistent, async ev =>
    {
        await ev.Evaluate(Parse("SELECT 1 AS k, 7.0 AS v INTO #s;\nINSERT INTO #s VALUES (2, NULL);\nINSERT INTO #s VALUES (3, 300);"));
        var direct = await Rows(ev, "SELECT k, CAST(v AS SMALLINT) AS s, TRY_CAST(v AS TINYINT) AS t FROM #s ORDER BY k;");
        Assert.Equal(new object?[] { (short)7, null, (short)300 }, direct.Select(r => r["s"]).ToArray());
        Assert.Equal(new object?[] { (byte)7, null, null }, direct.Select(r => r["t"]).ToArray());

        await ev.Evaluate(Parse("SELECT k, CAST(v AS INT) AS i, CAST(v AS BIGINT) AS b INTO #c FROM #s;"));
        var staged = await Rows(ev, "SELECT i, b FROM #c ORDER BY k;");
        Assert.Equal(new object?[] { 7, null, 300 }, staged.Select(r => r["i"]).ToArray());
        Assert.Equal(new object?[] { 7L, null, 300L }, staged.Select(r => r["b"]).ToArray());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ParquetOutput_WritesIntegerColumnsOfTheRequestedWidth(bool persistent) => WithEvaluator(persistent, async ev =>
    {
        var direct = PathOf($"direct_{persistent}.parquet");
        var staged = PathOf($"staged_{persistent}.parquet");
        const string projection =
            "CAST(5 AS TINYINT) AS t, CAST(-5 AS SMALLINT) AS s, CAST(5.9 AS INT) AS i, CAST('5' AS INTEGER) AS n, "
            + "CAST(9007199254740993 AS BIGINT) AS b, TRY_CAST('7' AS INT) AS ti";
        await ev.Evaluate(Parse(
            $"CREATE CONNECTION pd AS PARQUET(PATH='{direct}');\n"
            + $"SELECT {projection} INTO pd.FILE;\n"
            + $"SELECT {projection} INTO #p;\n"
            + "INSERT INTO #p VALUES (NULL, NULL, NULL, NULL, NULL, NULL);\n"
            + $"CREATE CONNECTION ps AS PARQUET(PATH='{staged}');\n"
            + "SELECT t, s, i, n, b, ti INTO ps.FILE FROM #p;"));

        foreach (var path in new[] { direct, staged })
        {
            await using var stream = File.OpenRead(path);
            await using var reader = await ParquetReader.CreateAsync(stream);
            var fields = reader.Schema.GetDataFields().ToDictionary(f => f.Name, f => f.ClrType);
            Assert.Equal(typeof(byte), fields["t"]);
            Assert.Equal(typeof(short), fields["s"]);
            Assert.Equal(typeof(int), fields["i"]);
            Assert.Equal(typeof(int), fields["n"]);
            Assert.Equal(typeof(long), fields["b"]);
            Assert.Equal(typeof(int), fields["ti"]);
        }

        var back = (await Rows(ev, "SELECT t, s, i, n, b, ti FROM pd.FILE;"))[0];
        Assert.Equal(5m, Convert.ToDecimal(back["t"]));
        Assert.Equal(-5m, Convert.ToDecimal(back["s"]));
        Assert.Equal(5m, Convert.ToDecimal(back["i"]));
        Assert.Equal(5m, Convert.ToDecimal(back["n"]));
        Assert.Equal(9007199254740993m, Convert.ToDecimal(back["b"]));
        Assert.Equal(7m, Convert.ToDecimal(back["ti"]));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Arithmetic_KeepsItsResults(bool persistent) => WithEvaluator(persistent, async ev =>
    {
        var row = (await Rows(ev,
            "SELECT CAST(7 AS INT) / CAST(2 AS INT) AS q, CAST(7 AS INT) % CAST(4 AS SMALLINT) AS m, "
            + "CAST(2147483647 AS INT) + 1 AS widened, CAST(255 AS TINYINT) * CAST(2 AS TINYINT) AS p, "
            + "CAST(5 AS BIGINT) - 7.5 AS d, CAST(7 AS INT) / 2.0 AS f;"))[0];
        Assert.Equal(3m, Convert.ToDecimal(row["q"]));
        Assert.Equal(3m, Convert.ToDecimal(row["m"]));
        Assert.Equal(2147483648m, Convert.ToDecimal(row["widened"]));
        Assert.Equal(510m, Convert.ToDecimal(row["p"]));
        Assert.Equal(-2.5m, Convert.ToDecimal(row["d"]));
        Assert.Equal(3.5m, Convert.ToDecimal(row["f"]));

        await ev.Evaluate(Parse("SELECT 2147483647 AS v INTO #big;\nINSERT INTO #big VALUES (2147483647);"));
        var sum = (await Rows(ev, "SELECT SUM(CAST(v AS INT)) AS total, MAX(CAST(v AS INT)) AS top FROM #big;"))[0];
        Assert.Equal(4294967294m, Convert.ToDecimal(sum["total"]));
        Assert.Equal(2147483647m, Convert.ToDecimal(sum["top"]));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Comparison_Grouping_Union_And_Join_TreatEqualNumbersAsEqual(bool persistent) => WithEvaluator(persistent, async ev =>
    {
        var compared = (await Rows(ev,
            "SELECT CASE WHEN CAST(5 AS INT) = 5.0 THEN 1 ELSE 0 END AS eq_dec, "
            + "CASE WHEN CAST(5 AS SMALLINT) = CAST(5 AS BIGINT) THEN 1 ELSE 0 END AS eq_int, "
            + "CASE WHEN CAST(5 AS TINYINT) < 5.5 THEN 1 ELSE 0 END AS lt, "
            + "CASE WHEN CAST(5 AS INT) IN (4, 5) THEN 1 ELSE 0 END AS in_list;"))[0];
        Assert.Equal(1m, Convert.ToDecimal(compared["eq_dec"]));
        Assert.Equal(1m, Convert.ToDecimal(compared["eq_int"]));
        Assert.Equal(1m, Convert.ToDecimal(compared["lt"]));
        Assert.Equal(1m, Convert.ToDecimal(compared["in_list"]));

        Assert.Single(await Rows(ev, "SELECT CAST(5 AS INT) AS v UNION SELECT 5 AS v UNION SELECT CAST(5 AS TINYINT) AS v;"));

        await ev.Evaluate(Parse(
            "SELECT 1 AS id, 5 AS v INTO #g;\nINSERT INTO #g VALUES (2, 5.0);\nINSERT INTO #g VALUES (3, 6);\n"
            + "SELECT 5 AS k, 'five' AS label INTO #l;\nINSERT INTO #l VALUES (6, 'six');"));
        foreach (var type in new[] { "TINYINT", "SMALLINT", "INT", "BIGINT" })
        {
            // Every width against the decimal literal, in the dedup paths (UNION, SELECT DISTINCT).
            Assert.Single(await Rows(ev, $"SELECT CAST(5 AS {type}) AS v UNION SELECT 5.0 AS v;"));
            await ev.Evaluate(Parse($"SELECT CAST(5 AS {type}) AS v INTO #mix_{type};\nINSERT INTO #mix_{type} VALUES (5.0);"));
            Assert.Single(await Rows(ev, $"SELECT DISTINCT v FROM #mix_{type};"));
            var mixedGroups = await Rows(ev, $"SELECT v, COUNT(*) AS c FROM #mix_{type} GROUP BY v;");
            Assert.Equal(2m, Convert.ToDecimal(Assert.Single(mixedGroups)["c"]));

            var groups = await Rows(ev, $"SELECT CAST(v AS {type}) AS g, COUNT(*) AS c FROM #g GROUP BY CAST(v AS {type}) ORDER BY g;");
            Assert.Equal(new[] { 5m, 6m }, groups.Select(r => Convert.ToDecimal(r["g"])).ToArray());
            Assert.Equal(new[] { 2m, 1m }, groups.Select(r => Convert.ToDecimal(r["c"])).ToArray());

            var distinct = await Rows(ev, $"SELECT DISTINCT CAST(v AS {type}) AS g FROM #g;");
            Assert.Equal(2, distinct.Count);

            var joined = await Rows(ev,
                $"SELECT g.id, l.label FROM #g AS g INNER JOIN #l AS l ON CAST(g.v AS {type}) = l.k ORDER BY g.id;");
            Assert.Equal(new[] { "five", "five", "six" }, joined.Select(r => (string?)r["label"]).ToArray());
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("CompatBreak", "0.24")]
    public Task Aggregates_AverageExactly_AndCountMixedIntegerAndDecimalValuesOnce(bool persistent) => WithEvaluator(persistent, async ev =>
    {
        // avg.md: AVG never applies integer division. 1 and 0 average to 0.5, also for INT input.
        await ev.Evaluate(Parse("CREATE TABLE #i (x INT, g INT);\nINSERT INTO #i VALUES (1, 1), (0, 1), (NULL, 1), (1, 2), (2, 2);"));
        var overall = (await Rows(ev, "SELECT AVG(x) AS a, AVG(DISTINCT x) AS ad, AVG(CAST(x AS BIGINT)) AS ab FROM #i;"))[0];
        Assert.Equal(1m, Convert.ToDecimal(overall["a"]));
        Assert.Equal(1m, Convert.ToDecimal(overall["ad"]));
        Assert.Equal(1m, Convert.ToDecimal(overall["ab"]));
        var grouped = await Rows(ev, "SELECT g, AVG(x) AS a, AVG(DISTINCT x) AS ad FROM #i GROUP BY g ORDER BY g;");
        Assert.Equal(new[] { 0.5m, 1.5m }, grouped.Select(r => Convert.ToDecimal(r["a"])).ToArray());
        Assert.Equal(new[] { 0.5m, 1.5m }, grouped.Select(r => Convert.ToDecimal(r["ad"])).ToArray());

        // One undeclared column holding CAST results (integers) and literals (decimals): 5 is one value.
        await ev.Evaluate(Parse("SELECT 1 AS k, CAST(5 AS INT) AS v INTO #m;\nINSERT INTO #m VALUES (1, 5);\nINSERT INTO #m VALUES (1, 5.0);\nINSERT INTO #m VALUES (1, CAST(7 AS SMALLINT));"));
        var distinct = (await Rows(ev, "SELECT COUNT(DISTINCT v) AS c, SUM(DISTINCT v) AS s, AVG(DISTINCT v) AS a, COUNT(v) AS n FROM #m;"))[0];
        Assert.Equal(2m, Convert.ToDecimal(distinct["c"]));
        Assert.Equal(12m, Convert.ToDecimal(distinct["s"]));
        Assert.Equal(6m, Convert.ToDecimal(distinct["a"]));
        Assert.Equal(4m, Convert.ToDecimal(distinct["n"]));
        var perGroup = await Rows(ev, "SELECT k, COUNT(DISTINCT v) AS c, SUM(DISTINCT v) AS s, AVG(DISTINCT v) AS a FROM #m GROUP BY k;");
        Assert.Equal(2m, Convert.ToDecimal(perGroup[0]["c"]));
        Assert.Equal(12m, Convert.ToDecimal(perGroup[0]["s"]));
        Assert.Equal(6m, Convert.ToDecimal(perGroup[0]["a"]));
    });

    // Before #233 item 3, CAST(5 AS INT) was the same exact decimal as the literal 5. Each function must
    // therefore give the cast the same answer it gives the literal (differential guard, both modes).
    public static TheoryData<bool, string> FunctionShapes()
    {
        var data = new TheoryData<bool, string>();
        string[] shapes =
        [
            "ABS({0} - 9)", "ROUND({0} / 3.0, 2)", "CEILING({0} / 2.0)", "FLOOR({0} / 2.0)", "POWER({0}, 3)",
            "SQRT({0} * 5)", "SIGN({0} - 9)", "COALESCE(NULL, {0})", "ISNULL(NULL, {0})", "NULLIF({0}, 5)",
            "CASE WHEN {0} > 4 THEN {0} * 2 ELSE 0 END", "CAST({0} AS DECIMAL(10,2))", "CAST({0} AS FLOAT)",
            "CAST({0} AS VARCHAR(20))", "LEFT('abcdefgh', {0})", "SUBSTRING('abcdefgh', {0}, 2)",
            "REPLICATE('x', {0})", "DATEADD(day, {0}, CAST('2024-01-01' AS DATE))", "CONCAT({0}, '|', {0} + 1)",
            "FORMAT({0}, 'N2')", "LEN(CAST({0} AS VARCHAR(10)))", "CHOOSE({0} - 3, 'a', 'b', 'c')",
            "{0} BETWEEN 4 AND 6", "IIF({0} = 5, 'five', 'other')", "GREATEST({0}, 4.5)", "LEAST({0}, 4.5)"
        ];
        foreach (var persistent in new[] { false, true })
            foreach (var shape in shapes)
                data.Add(persistent, shape);
        return data;
    }

    [Theory]
    [MemberData(nameof(FunctionShapes))]
    public Task Functions_GiveTheCastTheSameResultAsTheLiteral(bool persistent, string shape) => WithEvaluator(persistent, async ev =>
    {
        foreach (var type in new[] { "TINYINT", "SMALLINT", "INT", "BIGINT" })
        {
            var literal = await Outcome(ev, string.Format(System.Globalization.CultureInfo.InvariantCulture, shape, "5"));
            var cast = await Outcome(ev, string.Format(System.Globalization.CultureInfo.InvariantCulture, shape, $"CAST(5 AS {type})"));
            Assert.Equal(literal, cast);
        }
    });

    private static async Task<string> Outcome(Evaluator ev, string expression)
    {
        try
        {
            var value = (await Rows(ev, $"SELECT {expression} AS r;"))[0]["r"];
            return value switch
            {
                null => "NULL",
                byte or short or int or long or decimal => "number:" + Convert.ToDecimal(value).ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture),
                _ => value.GetType().Name + ":" + ETL_SQL.Core.Data.TypeConverter.ToInvariantText(value)
            };
        }
        catch (Exception ex)
        {
            return "error:" + ex.GetType().Name;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TextOutput_ShowsThePlainInteger(bool persistent) => WithEvaluator(persistent, async ev =>
    {
        var csv = PathOf($"out_{persistent}.csv");
        var text = (await Rows(ev, "SELECT CONCAT('n=', CAST(5 AS INT)) AS c, CAST(CAST(-5.9 AS SMALLINT) AS VARCHAR(10)) AS s;"))[0];
        Assert.Equal("n=5", text["c"]);
        Assert.Equal("-5", text["s"]);

        await ev.Evaluate(Parse(
            $"CREATE CONNECTION f AS FLATFILE(PATH='{csv}');\n"
            + "SELECT CAST(5 AS INT) AS i, CAST(255 AS TINYINT) AS t, CAST(9007199254740993 AS BIGINT) AS b INTO f;"));
        var lines = File.ReadAllLines(csv);
        Assert.Equal("5,255,9007199254740993", lines[^1]);
    });
}
