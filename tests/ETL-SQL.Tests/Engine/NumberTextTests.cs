using System.Globalization;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>How text becomes a number, and the limits of the FLOAT, TIME and VARBINARY types (#455 to #459).</summary>
public sealed class NumberTextTests
{
    private const string Small = "CREATE TABLE #t (f FLOAT); INSERT INTO #t VALUES (0.00005); ";

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("'1,5'", "FLOAT")]
    [InlineData("'1,5'", "REAL")]
    [InlineData("'1,5'", "DECIMAL(5,2)")]
    [InlineData("'1,5'", "MONEY")]
    [InlineData("'5,'", "INT")]
    [InlineData("'1,,234'", "INT")]
    [InlineData("'1234,567'", "INT")]
    [InlineData("'1,234,56'", "BIGINT")]
    [InlineData("'1.234,567'", "FLOAT")]
    [InlineData("'1e309'", "FLOAT")]
    [InlineData("'-1e309'", "FLOAT")]
    [InlineData("1e39", "REAL")]
    [InlineData("'1e39'", "REAL")]
    [InlineData("'24:00:00'", "TIME")]
    [InlineData("'99:10:00'", "TIME")]
    [InlineData("'-24:00:00'", "TIME")]
    public async Task Cast_RefusesTheValue(string value, string type)
    {
        await Assert.ThrowsAnyAsync<ETLException>(() => ScalarAsync($"SELECT CAST({value} AS {type});"));
        await Assert.ThrowsAnyAsync<ETLException>(() => ScalarAsync($"CREATE TABLE #c (v {type}); INSERT INTO #c VALUES ({value}); SELECT v FROM #c;"));
        await Assert.ThrowsAnyAsync<ETLException>(() => ScalarAsync($"DECLARE @v {type} = {value}; SELECT @v;"));
        Assert.Null(await ScalarAsync($"SELECT TRY_CAST({value} AS {type});"));
    }

    [Theory]
    [InlineData("CAST('1,234' AS INT)", "1234")]
    [InlineData("CAST('-1,234,567.8' AS FLOAT)", "-1234567.8")]
    [InlineData("CAST(' 12,345.67 ' AS DECIMAL(10,2))", "12345.67")]
    [InlineData("CAST('1e308' AS FLOAT)", "1E+308")]
    [InlineData("CAST('Infinity' AS FLOAT)", "Infinity")]
    [InlineData("CAST(CAST('1.02:03:04' AS TIME) AS VARCHAR(20))", "1.02:03:04")]
    [InlineData("CAST(CAST('23:59' AS TIME) AS VARCHAR(20))", "23:59:00")]
    [InlineData("CAST(CAST('03:04:05.9999' AS TIME(0)) AS VARCHAR(20))", "03:04:05")]
    [InlineData("CAST(CAST('03:04:05.9999' AS TIME(2)) AS VARCHAR(20))", "03:04:05.9900000")]
    [InlineData("CASE WHEN '5,000' = 5000 THEN 1 ELSE 0 END", "1")]
    [InlineData("CASE WHEN '1,5' = 15 THEN 1 ELSE 0 END", "0")]
    [InlineData("CASE WHEN 15 IN ('1,5') THEN 1 ELSE 0 END", "0")]
    [InlineData("CASE WHEN '1,5' = '1,5' THEN 1 ELSE 0 END", "1")]
    [InlineData("ROUND('1,234.56', 1)", "1234.6")]
    [InlineData("ROUND(1250, -2)", "1300")]
    [InlineData("ROUND(-15, -1)", "-20")]
    [InlineData("ROUND(15, -29)", "0")]
    [InlineData("ROUND(1.5, 40)", "1.5")]
    public async Task Value_IsRead(string expression, string expected) =>
        Assert.Equal(expected, Text(await ScalarAsync($"SELECT {expression};")));

    [Theory]
    [InlineData("ROUND('1,5', 0)")]
    [InlineData("ABS('1,5')")]
    public async Task Function_GivesNull_ForTextThatIsNotANumber(string expression) =>
        Assert.Null(await ScalarAsync($"SELECT {expression};"));

    [Fact]
    public async Task Multiply_RefusesTextThatIsNotANumber() =>
        await Assert.ThrowsAnyAsync<ETLException>(() => ScalarAsync("SELECT '1,5' * 2;"));

    [Theory]
    [InlineData("ABS(f)", "0.00005")]
    [InlineData("ABS(-f)", "0.00005")]
    [InlineData("ROUND(f, 6)", "0.00005")]
    [InlineData("ROUND(f, 2)", "0")]
    [InlineData("FLOOR(f)", "0")]
    [InlineData("FLOOR(-f)", "-1")]
    [InlineData("CEILING(f)", "1")]
    [InlineData("MOD(f, 3)", "0.00005")]
    [InlineData("SAFE_DIVIDE(f, 2)", "0.000025")]
    [InlineData("TRUNCATE(f, 5)", "0.00005")]
    [InlineData("AGE_BUCKET(f)", "0-30")]
    [InlineData("VALUE_BUCKET(f, '1,5', 'a,b,c')", "a")]
    [InlineData("CASE WHEN f = 0.00005 THEN 1 ELSE 0 END", "1")]
    [InlineData("CASE WHEN f <> 0.00005 THEN 1 ELSE 0 END", "0")]
    [InlineData("CASE WHEN f = '0.00005' THEN 1 ELSE 0 END", "1")]
    [InlineData("CASE WHEN f IN (1, 0.00005) THEN 1 ELSE 0 END", "1")]
    [InlineData("COALESCE(NULLIF(f, 0.00005), -1)", "-1")]
    [InlineData("(SELECT COUNT(*) FROM #t WHERE f IN (SELECT CAST(0.00005 AS DECIMAL(9,6))))", "1")]
    public async Task SmallFloat_KeepsItsValue(string expression, string expected)
    {
        var actual = Text(await ScalarAsync($"{Small}SELECT {expression} FROM #t;"));
        if (decimal.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && decimal.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var wanted))
            Assert.Equal(wanted, number);
        else
            Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("ABS(-1e300)", 1e300)]
    [InlineData("ROUND(1e300, 2)", 1e300)]
    [InlineData("FLOOR(1e300)", 1e300)]
    [InlineData("CEILING(-1e300)", -1e300)]
    [InlineData("ABS(-1e-40)", 1e-40)]
    [InlineData("ROUND(1e-40, 2)", 0d)]
    [InlineData("FLOOR(-1e-40)", -1d)]
    [InlineData("CEILING(1e-40)", 1d)]
    [InlineData("TRUNCATE(1e300, 2)", 1e300)]
    [InlineData("1e-30 * 1e20", 1e-10)]
    [InlineData("-(1e-40)", -1e-40)]
    [InlineData("1 + 1e-40", 1d)]
    public async Task Function_TakesAFloatOutsideTheRangeOfDecimal(string expression, double expected) =>
        Assert.Equal(expected, Convert.ToDouble(await ScalarAsync($"SELECT {expression};"), CultureInfo.InvariantCulture));

    [Theory]
    [InlineData("ABS('1.5')", "1.5")]
    [InlineData("ROUND('1234.56', 1)", "1234.6")]
    [InlineData("SQRT('2.25')", "1.5")]
    [InlineData("MOD('7.5', 2)", "1.5")]
    [InlineData("SAFE_DIVIDE('1.5', 3)", "0.5")]
    [InlineData("SIGN('0.5')", "1")]
    [InlineData("STR('1.5', 5, 1)", "  1.5")]
    [InlineData("VALUE_BUCKET('1.7', '1.5,2.5', 'a,b,c')", "b")]
    public async Task Function_ReadsTextTheSameOnEachComputer(string expression, string expected)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try { Assert.Equal(expected, Text(await ScalarAsync($"SELECT {expression};"))); }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("VARBINARY(2)", "'AQID'", false)]
    [InlineData("BINARY(2)", "'AQID'", false)]
    [InlineData("VARBINARY(2)", "'AQID'", true)]
    [InlineData("BLOB(2)", "'AQID'", true)]
    public async Task BinaryColumn_RefusesALongerValue(string type, string value, bool byColumn) =>
        await Assert.ThrowsAnyAsync<ETLException>(() => ScalarAsync($"CREATE TABLE #c (v {type}); INSERT INTO #c VALUES ({value}); SELECT v FROM #c;", byColumn));

    [Theory]
    [InlineData("VARBINARY(3)", false)]
    [InlineData("VARBINARY(MAX)", false)]
    [InlineData("VARBINARY", false)]
    [InlineData("VARBINARY(3)", true)]
    [InlineData("VARBINARY(MAX)", true)]
    public async Task BinaryColumn_TakesAValueThatFits(string type, bool byColumn) =>
        Assert.Equal(new byte[] { 1, 2, 3 }, await ScalarAsync($"CREATE TABLE #c (v {type}); INSERT INTO #c VALUES ('AQID'); SELECT v FROM #c;", byColumn));

    [Theory]
    [InlineData("f * 2", 2e300)]
    [InlineData("-f", -1e300)]
    [InlineData("g * 1e20", 1e-10)]
    [InlineData("g * 2", 2e-30)]
    [InlineData("-g", -1e-30)]
    [InlineData("ABS(g)", 1e-30)]
    [InlineData("MAX(f * 2)", 2e300)]
    public async Task FloatOutsideTheRangeOfDecimal_IsTheSameWithEachStorage(string expression, double expected)
    {
        foreach (var byColumn in new[] { false, true })
        {
            var actual = await ScalarAsync($"CREATE TABLE #c (f FLOAT, g FLOAT); INSERT INTO #c VALUES (1e300, 1e-30); SELECT {expression} AS r FROM #c;", byColumn);
            Assert.True(actual != null && Math.Abs(Convert.ToDouble(actual, CultureInfo.InvariantCulture) / expected - 1) < 1e-9, $"byColumn {byColumn}: {actual}");
        }
    }

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("1.23456", 1.2346)]
    [InlineData("1.00005", 1.0001)]
    [InlineData("-1.00005", -1.0001)]
    [InlineData("'2.00004'", 2)]
    [InlineData("CAST(3.14159 AS FLOAT)", 3.1416)]
    [InlineData("7", 7)]
    public async Task Money_HasFourDecimals(string value, double expected)
    {
        foreach (var sql in new[]
        {
            $"SELECT CAST({value} AS MONEY);", $"SELECT TRY_CAST({value} AS MONEY);", $"DECLARE @v MONEY = {value}; SELECT @v;",
            $"CREATE TABLE #c (v MONEY); INSERT INTO #c VALUES ({value}); SELECT v FROM #c;",
            $"CREATE TABLE #c (v MONEY); INSERT INTO #c VALUES (0); UPDATE #c SET v = {value}; SELECT v FROM #c;"
        })
            foreach (var byColumn in new[] { false, true })
                Assert.Equal((decimal)expected, await ScalarAsync(sql, byColumn));
    }

    private static string? Text(object? value) => TypeConverter.ToInvariantText(value);

    private static async Task<object?> ScalarAsync(string sql, bool byColumn = false)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        if (byColumn) evaluator.IsPersistentSession = false;
        await evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
        var row = Assert.Single(evaluator.LastResult!.Rows);
        return row[evaluator.LastResult.ColumnNames.First()];
    }
}
