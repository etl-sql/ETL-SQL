using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>Errors go to logs and the job history, so a TRANSFORM names the column of a bad row, never its values.</summary>
public sealed class TransformErrorTextTests
{
    private const string Marker = "SYNTH7Q";

    private const string Dim = "CREATE TABLE #dim (id VARCHAR(20), tier VARCHAR(20), amt INT, effective_from DATE, effective_to DATE, is_current INT); ";
    private const string Snap = "CREATE TABLE #src (id VARCHAR(20), tier VARCHAR(20), amt VARCHAR(20)); ";
    private const string Scd2 = "TRANSFORM #dim FROM #src USING SCD2 (KEY_COLS='id', TRACK_COLS='tier', EFFECTIVE_DATE='2026-01-01');";
    private const string Bad = "CREATE TABLE #src (g INT, c VARCHAR(20), v INT); INSERT INTO #src VALUES (1,'" + Marker + "',1),(1,'2',2); ";

    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("IMPUTE (COLS='id', METHOD='MEAN', VALUE=5)", "VALUE")]
    [InlineData("OUTLIERS (VALUE_COL='id', METHOD='IQR', LOWER_PCT=10, UPPER_PCT=90)", "LOWER_PCT")]
    [InlineData("CLEAN (COLS='id', RULES='UPPER')", "id")]
    public async Task IneffectiveTransformSettingsWarnAndKeepRows(string algorithm, string option)
    {
        var services = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = services as IAsyncDisposable;
        var evaluator = services.GetRequiredService<Evaluator>();
        var messages = new List<string>();
        services.GetRequiredService<ETL_SQL.Common.ILogger>().OnMessage += (text, _, _) => messages.Add(text);
        var sql = $"CREATE TABLE #src (id INT); INSERT INTO #src VALUES (1),(2); TRANSFORM #dest FROM #src USING {algorithm}; DECLARE @n = (SELECT COUNT(*) FROM #dest);";
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.Empty(script.Diagnostics);
        await evaluator.Evaluate(script);
        Assert.Equal(2, Convert.ToInt32(evaluator.GetVariable("@n")));
        Assert.Single(messages, message => message.Contains(option) && message.Contains("has no effect"));
    }

    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData(true, "2 duplicate keys")]
    [InlineData(false, "KEY_COLS")]
    public async Task Scd2ErrorsLocateTheStatementWithoutExposingKeyValues(bool duplicates, string expected)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var rows = $"INSERT INTO #src VALUES ('{Marker}','A','1'),('{Marker}','B','2'),('{Marker}','C','3'),('2','D','4'),('2','E','5');";
        var sql = Snap + rows + "\n" + (duplicates ? Scd2 : Scd2.Replace("KEY_COLS='id'", "KEY_COLS=@key"));
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.Empty(script.Diagnostics);
        var error = await Assert.ThrowsAsync<ExecutionException>(() => evaluator.Evaluate(script));
        Assert.Contains(expected, error.Message);
        if (duplicates) Assert.Contains("id", error.Message);
        Assert.DoesNotContain(Marker, error.ToString());
        Assert.Equal((2, 1), (error.Line, error.Column));
    }

    [Theory]
    [InlineData("c", Bad + "TRANSFORM #out FROM #src USING FILL_DATES (DATE_COL='c', INTERVAL='DAY', GAPS_FILL=0);")]
    [InlineData("c", Bad + "TRANSFORM #out FROM #src USING PERIOD_COMPARISON (DATE_COL='c', VALUE_COL='v', PERIOD='MONTH');")]
    [InlineData("c", Bad + "TRANSFORM #out FROM #src USING INTERPOLATE (ORDER_COL='c', VALUE_COL='v');")]
    [InlineData("c", Bad + "TRANSFORM #out FROM #src USING NORMALIZE (VALUE_COLS='c', METHOD='MIN_MAX');")]
    [InlineData("amt", Dim + "INSERT INTO #dim VALUES ('1','A',1,'2025-01-01',NULL,1); " + Snap + "INSERT INTO #src VALUES ('1','B','" + Marker + "'); " + Scd2)]
    [InlineData("id", Snap + "INSERT INTO #src VALUES ('" + Marker + "','A','1'),('" + Marker + "','B','1'); " + Scd2)]
    [InlineData("id", Dim + "INSERT INTO #dim VALUES ('" + Marker + "','A',1,'2025-01-01',NULL,1),('" + Marker + "','B',1,'2025-01-01',NULL,1); " + Snap + "INSERT INTO #src VALUES ('2','B','1'); " + Scd2)]
    [InlineData("id", Dim + "INSERT INTO #dim VALUES ('" + Marker + "','A',1,'2026-06-01',NULL,1); " + Snap + "INSERT INTO #src VALUES ('" + Marker + "','B','1'); " + Scd2)]
    [Trait("CompatBreak", "0.24")]
    public async Task ABadRow_IsDescribedWithoutItsValues(string column, string sql)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.True(script.Diagnostics.Count == 0, string.Join("; ", script.Diagnostics.Select(d => d.Message)));
        var error = await Assert.ThrowsAnyAsync<ETLException>(() => evaluator.Evaluate(script));
        Assert.Matches($@"\b{column}\b", error.Message);
        // With the inner errors, as a log with details shows it.
        Assert.DoesNotContain(Marker, error.ToString());
    }
}
