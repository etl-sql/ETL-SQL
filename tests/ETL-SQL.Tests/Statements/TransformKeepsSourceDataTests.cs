using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>A TRANSFORM never replaces source data that the script did not name for that (#574, #580), and MASK_PII leaves no part of a name (#586).</summary>
public sealed class TransformKeepsSourceDataTests
{
    private const string Source = """
        CREATE TABLE #s (id INT, d DATE, v INT, v_Share INT, v_Rolling INT, v_Normalized INT, v_Diff INT, v_Pct INT, Bin_Start INT, Bin_End INT, Bin_Label INT, v_IsOutlier INT);
        INSERT INTO #s VALUES (1,'2026-01-01',10,7,7,7,7,7,7,7,7,7),(2,'2026-02-01',20,7,7,7,7,7,7,7,7,7);

        """;

    private static async Task<Evaluator> RunAsync(string sql, Evaluator? ev = null)
    {
        ev ??= DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await ev.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return ev;
    }

    [Theory]
    [InlineData("SHARE_OF_TOTAL (VALUE_COL='v')", "v_Share", "SHARE_COL")]
    [InlineData("SHARE_OF_TOTAL (VALUE_COL='v', SHARE_COL='ID')", "ID", "SHARE_COL")]
    [InlineData("ROLLING_AGGREGATE (VALUE_COL='v', ORDER_COL='d', WINDOW_SIZE=2)", "v_Rolling", "ROLLING_COL")]
    [InlineData("ROLLING_AGGREGATE (VALUE_COL='v', ORDER_COL='d', WINDOW_SIZE=2, ROLLING_COL='v')", "v", "ROLLING_COL")]
    [InlineData("NORMALIZE (VALUE_COL='v')", "v_Normalized", "NORM_COL")]
    [InlineData("NORMALIZE (VALUE_COL='v', NORM_COL='v')", "v", "NORM_COL")]
    [InlineData("PERIOD_COMPARISON (DATE_COL='d', VALUE_COL='v', PERIOD='MONTH')", "v_Diff", "DIFF_COL")]
    [InlineData("PERIOD_COMPARISON (DATE_COL='d', VALUE_COL='v', PERIOD='MONTH', DIFF_COL='x')", "v_Pct", "PCT_COL")]
    [InlineData("BIN (VALUE_COL='v', BINS=2)", "Bin_Start", "BIN_START_COL")]
    [InlineData("BUCKETIZE (VALUE_COL='v', BINS=2, BIN_START_COL='x', BIN_END_COL='y')", "Bin_Label", "BIN_LABEL_COL")]
    [InlineData("OUTLIERS (VALUE_COL='v', ACTION='FLAG')", "v_IsOutlier", "FLAG_COL")]
    [InlineData("OUTLIERS (VALUE_COL='v', ACTION='FLAG', FLAG_COL='id')", "id", "FLAG_COL")]
    [Trait("CompatBreak", "0.24")]
    public async Task AnOutputNameOfASourceColumn_IsRefused(string algorithm, string column, string option)
    {
        foreach (var target in new[] { "#t FROM #s", "#s" })
        {
            var ev = await RunAsync(Source);
            var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync($"TRANSFORM {target} USING {algorithm};", ev));
            Assert.Contains($"'{column}'", error.Message);
            Assert.Contains(option, error.Message);
            await RunAsync("SELECT SUM(id) + SUM(v) + SUM(v_Share) + SUM(v_IsOutlier) AS n FROM #s;", ev);
            Assert.Equal(61m, Convert.ToDecimal(Assert.Single(ev.LastResult!.Rows)["n"]));
        }
    }

    /// <summary>These options replace VALUE_COL on purpose.</summary>
    [Fact]
    public async Task AnAlgorithmThatReplacesItsOwnColumn_StillDoes()
    {
        var ev = await RunAsync("CREATE TABLE #s (id INT, v INT); INSERT INTO #s VALUES (1,10),(2,20); TRANSFORM #s USING OUTLIERS (VALUE_COL='v', ACTION='CLIP'); SELECT SUM(v) AS n FROM #s;");
        Assert.Equal(30m, Convert.ToDecimal(Assert.Single(ev.LastResult!.Rows)["n"]));
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task RejectedRows_CannotReplaceTheSource()
    {
        var ev = await RunAsync("CREATE TABLE #s (id INT, n INT); INSERT INTO #s VALUES (1,1),(1,2),(2,3),(3,4);");
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync("TRANSFORM #t FROM #s USING DEDUPLICATE (KEY_COLS='id', REJECT_INTO=#S);", ev));
        Assert.Contains("REJECT_INTO", error.Message);
        Assert.False(ev.Connections.ContainsKey("#t"));
        await RunAsync("SELECT COUNT(*) AS n FROM #s;", ev);
        Assert.Equal(4m, Convert.ToDecimal(Assert.Single(ev.LastResult!.Rows)["n"]));
    }

    [Theory]
    [InlineData("DEDUPLICATE (KEY_COLS='id', ORDER_BY='pri DESC', order_by='pri ASC')", "ORDER_BY")]
    [InlineData("SCD2 (KEY_COLS='id', TRACK_COLS='v', EFFECTIVE_DATE='2026-02-01', EFFECTIVE_DATE='2020-01-01')", "EFFECTIVE_DATE")]
    [Trait("CompatBreak", "0.24")]
    public void ARepeatedOption_IsASyntaxError(string algorithm, string option)
    {
        var sql = $"TRANSFORM #t FROM #s USING {algorithm};";
        var error = Assert.Single(new Parser(new Lexer(sql).Tokenize(), sql).Parse().Diagnostics, d => d.Severity == ETL_SQL.Core.Common.DiagnosticSeverity.Error);
        Assert.Contains($"option {option} more than once", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task RedactEmail_KeepsOnlyWhatFollowsTheLastAt()
    {
        var ev = await RunAsync("""
            CREATE TABLE #s (id INT, e VARCHAR(60));
            INSERT INTO #s VALUES (1,'alice@example.com'),(2,'x@y@z.com'),(3,'a@b@'),(4,'@b@z.com'),(5,'none');
            TRANSFORM #t FROM #s USING MASK_PII (COLS='e', METHOD='REDACT_EMAIL');
            SELECT e FROM #t ORDER BY id;
            """);
        Assert.Equal(["a***@example.com", "x***@z.com", "***", "@***@z.com", "***"], ev.LastResult!.Rows.Select(row => $"{row["e"]}"));
    }
}
