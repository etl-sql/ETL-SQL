using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #233, C1-a: CAST and TRY_CAST to TINYINT, SMALLINT, INT/INTEGER and BIGINT enforce the
/// documented ranges (docs/reference/data-types.md). CAST raises an error for a value outside the range;
/// TRY_CAST returns NULL. Fractional input truncates toward zero before the check
/// (docs/architecture/expression-evaluation.md §15).
///
/// <para>Expected values are written by hand. The type's limits are spelled out as literals; nothing
/// is computed through TypeConverter.</para>
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class IntegerCastRangeTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task<T> WithEvaluator<T>(Func<Evaluator, Task<T>> test)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = provider as IAsyncDisposable;
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        return await test(provider.GetRequiredService<Evaluator>());
    }

    private static Task<object?> Scalar(string expression) => WithEvaluator(async ev =>
    {
        await ev.Evaluate(Parse($"SELECT {expression} AS r;"));
        return ev.LastResult!.Rows[0]["r"];
    });

    private static Task<Exception?> Failure(string expression) => WithEvaluator(ev =>
        Record.ExceptionAsync(() => ev.Evaluate(Parse($"SELECT {expression} AS r;"))));

    // ---- in range: exact value, integer-valued decimal --------------------------------------------------

    [Theory]
    [InlineData("TINYINT", "0", "0")]
    [InlineData("TINYINT", "255", "255")]
    [InlineData("TINYINT", "255.9", "255")]
    [InlineData("TINYINT", "-0.9", "0")]
    [InlineData("TINYINT", "'255'", "255")]
    [InlineData("SMALLINT", "-32768", "-32768")]
    [InlineData("SMALLINT", "32767", "32767")]
    [InlineData("SMALLINT", "'-32768'", "-32768")]
    [InlineData("INT", "-2147483648", "-2147483648")]
    [InlineData("INT", "2147483647", "2147483647")]
    [InlineData("INT", "2147483647.99", "2147483647")]
    [InlineData("INTEGER", "-2147483648.5", "-2147483648")]
    [InlineData("INT", "3.9", "3")]
    [InlineData("INT", "-3.9", "-3")]
    [InlineData("INT", "'42'", "42")]
    [InlineData("BIGINT", "-9223372036854775808", "-9223372036854775808")]
    [InlineData("BIGINT", "9223372036854775807", "9223372036854775807")]
    [InlineData("BIGINT", "'9223372036854775807'", "9223372036854775807")]
    [InlineData("BIGINT", "9007199254740993", "9007199254740993")]
    public async Task InRange_ReturnsTheTruncatedValue_ForCastAndTryCast(string type, string input, string expected)
    {
        foreach (var function in new[] { "CAST", "TRY_CAST" })
        {
            var value = await Scalar($"{function}({input} AS {type})");
            // #233 item 3: the result is the target's own integer type (IntegerCastTypeFidelityTests).
            var clrType = type switch
            {
                "TINYINT" => typeof(byte),
                "SMALLINT" => typeof(short),
                "BIGINT" => typeof(long),
                _ => typeof(int)
            };
            Assert.IsType(clrType, value);
            Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Convert.ToDecimal(value));
        }
    }

    // ---- one beyond each limit, and far beyond ---------------------------------------------------------

    public static TheoryData<string, string> OutOfRange => new()
    {
        { "TINYINT", "256" },
        { "TINYINT", "-1" },
        { "TINYINT", "256.5" },
        { "TINYINT", "-1.5" },
        { "TINYINT", "'300'" },
        { "SMALLINT", "32768" },
        { "SMALLINT", "-32769" },
        { "INT", "2147483648" },
        { "INT", "-2147483649" },
        { "INTEGER", "2147483648" },
        { "INT", "'2147483648'" },
        { "BIGINT", "9223372036854775808" },
        { "BIGINT", "-9223372036854775809" },
        { "BIGINT", "'9223372036854775808'" },
        { "BIGINT", "9223372036854775807 + 1" },
    };

    [Theory]
    [MemberData(nameof(OutOfRange))]
    public async Task OutOfRange_CastRaisesAnError(string type, string input)
    {
        var error = await Failure($"CAST({input} AS {type})");
        Assert.NotNull(error);
        Assert.Contains($"outside the {type} range", error!.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(OutOfRange))]
    public async Task OutOfRange_TryCastReturnsNull(string type, string input)
        => Assert.Null(await Scalar($"TRY_CAST({input} AS {type})"));

    // ---- invalid input and NULL are unchanged ------------------------------------------------------------

    [Theory]
    [InlineData("'abc'")]
    [InlineData("''")]
    [InlineData("'1e3'")]
    public async Task InvalidText_CastErrors_TryCastIsNull(string input)
    {
        Assert.NotNull(await Failure($"CAST({input} AS INT)"));
        Assert.Null(await Scalar($"TRY_CAST({input} AS INT)"));
    }

    [Theory]
    [InlineData("TINYINT")]
    [InlineData("SMALLINT")]
    [InlineData("INT")]
    [InlineData("BIGINT")]
    public async Task Null_StaysNull(string type)
    {
        Assert.Null(await Scalar($"CAST(NULL AS {type})"));
        Assert.Null(await Scalar($"TRY_CAST(NULL AS {type})"));
    }

    // ---- sources other than literals ------------------------------------------------------------------

    [Fact]
    public async Task ColumnValues_AreCheckedPerRow() => await WithEvaluator<object?>(async ev =>
    {
        await ev.Evaluate(Parse("SELECT 1 AS k, 255 AS v INTO #s;\nINSERT INTO #s VALUES (2, 256);\nINSERT INTO #s VALUES (3, NULL);"));
        await ev.Evaluate(Parse("SELECT k, TRY_CAST(v AS TINYINT) AS r FROM #s ORDER BY k;"));
        Assert.Equal(new object?[] { (byte)255, null, null }, ev.LastResult!.Rows.Select(r => r["r"]).ToArray());
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("SELECT CAST(v AS TINYINT) AS r FROM #s ORDER BY k;")));
        Assert.Contains("outside the TINYINT range", error?.ToString() ?? "", StringComparison.Ordinal);
        return null;
    });

    [Fact]
    public async Task CsvText_IsChecked() => await WithEvaluator<object?>(async ev =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-gh233-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var csv = Path.Combine(directory, "v.csv").Replace('\\', '/');
            File.WriteAllText(csv, "v\n2147483647\n2147483648\n");
            await ev.Evaluate(Parse($"CREATE CONNECTION f AS FLATFILE(PATH='{csv}');\nSELECT TRY_CAST(v AS INT) AS r FROM f;"));
            Assert.Equal(new object?[] { 2147483647, null }, ev.LastResult!.Rows.Select(r => r["r"]).ToArray());
        }
        finally { Directory.Delete(directory, recursive: true); }
        return null;
    });

    [Fact]
    public async Task DeclaredTempColumn_RejectsAValueOutsideItsType() => await WithEvaluator<object?>(async ev =>
    {
        // A declared integer column converts through the same conversion (data-types.md ranges).
        await ev.Evaluate(Parse("CREATE TABLE #d (x TINYINT);\nINSERT INTO #d VALUES (255);"));
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("INSERT INTO #d VALUES (256);")));
        Assert.NotNull(error);
        await ev.Evaluate(Parse("SELECT x FROM #d;"));
        Assert.Equal(new[] { 255m }, ev.LastResult!.Rows.Select(r => Convert.ToDecimal(r["x"])).ToArray());
        return null;
    });
}
