using System;
using System.Globalization;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>#443: WATERMARK never moves past rows that were not loaded, and never stays where it is without an error.</summary>
public class WatermarkSafetyTests
{
    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("WATERMARK='ts', watermark='id'")]
    [InlineData("WATERMARK='ts', KEY='k', Key='other'")]
    [InlineData("WATERMARK='ts', INITIAL=0, INITIAL=10")]
    [InlineData("BATCH_SIZE=10, batch_size=20")]
    public void DuplicateTableOptionsFailBeforeExecution(string options)
    {
        var error = Assert.Single(TestHelpers.Parse($"SELECT * FROM #s WITH ({options});").Diagnostics);
        Assert.Contains("Duplicate", error.Message);
    }

    private const string Rows = @"
        CREATE TABLE #s (id INT, u DATETIME2, o DATETIMEOFFSET, f FLOAT, k VARCHAR(10));
        INSERT INTO #s VALUES
            (1, '2026-01-01 10:00:00.1234567', '2026-01-01 10:00:00.1234567 +02:00', 0.5, 'a'),
            (2, '2026-01-02 10:00:00.1234567', '2026-01-02 10:00:00.1234567 +02:00', 1.25, 'b'),
            (3, '2026-01-03 10:00:00.1234567', '2026-01-03 10:00:00.1234567 +02:00', 2.5, 'c');";

    private static async Task<Evaluator> RunAsync(string sql, Evaluator? eval = null)
    {
        eval ??= DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await eval.Evaluate(TestHelpers.Parse(sql));
        return eval;
    }

    private static async Task<int> CountAsync(Evaluator eval, string table)
    {
        await RunAsync($"SELECT COUNT(*) AS n FROM {table};", eval);
        return Convert.ToInt32(eval.LastResult!.Rows[0]["n"], CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData("SELECT id AS x INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w')")]
    [InlineData("SELECT k, s.ID AS id2, id * 100 AS id INTO #out FROM #s s WITH (WATERMARK = 'id', KEY = 'w')")]
    [InlineData("SELECT * INTO #out FROM #s WITH (WATERMARK = 'ID', KEY = 'w')")]
    [InlineData("SELECT * RENAME (id AS x) INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w')")]
    [InlineData("SELECT k, MAX(id) AS last INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w') GROUP BY k")]
    [InlineData("SELECT TOP 3 id INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w') ORDER BY id")]
    public async Task TheWatermark_ComesFromTheSourceColumn(string load)
    {
        var eval = await RunAsync(Rows + load);
        Assert.Equal(3, await CountAsync(eval, "#out"));
        Assert.Equal("3", eval.SessionJobState["w"]);
    }

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("SELECT k INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w')", "select list")]
    [InlineData("SELECT id * 100 AS id INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w')", "select list")]
    [InlineData("SELECT * EXCLUDE (id) INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w')", "select list")]
    [InlineData("SELECT MIN(id) AS id INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w')", "select list")]
    [InlineData("SELECT TOP 1 id INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w')", "ORDER BY")]
    [InlineData("SELECT id INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w') ORDER BY id DESC LIMIT 1", "ORDER BY")]
    [InlineData("SELECT a.id INTO #out FROM #s a JOIN #s b WITH (WATERMARK = 'id', KEY = 'w') ON a.id = b.id", "first table")]
    [InlineData("SELECT id INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w', INITIAL = NULL)", "INITIAL")]
    [InlineData("SELECT id INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w', INCLUSIVE = 'maybe')", "INCLUSIVE")]
    public async Task AQueryThatWouldLoseOrRepeatRows_IsAnError(string load, string message)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Rows + load));
        Assert.Contains("WATERMARK", error.Message);
        Assert.Contains(message, error.Message);
    }

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("MERGE INTO #out AS t USING #s WITH (WATERMARK = 'id', KEY = 'w') AS s ON t.id = s.id WHEN NOT MATCHED THEN INSERT (id) VALUES (s.id)")]
    [InlineData("UPDATE #out SET id = 9 FROM #out JOIN #s s WITH (WATERMARK = 'id', KEY = 'w') ON #out.id = s.id")]
    public async Task AStatementWithoutAQuery_RefusesAWatermark(string statement)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"{Rows} CREATE TABLE #out (id INT); {statement}"));
        Assert.Contains("can't use a WATERMARK", error.Message);
    }

    [Fact]
    public async Task AMergeFromAQuery_UsesTheWatermark()
    {
        var eval = await RunAsync(Rows + @"CREATE TABLE #out (id INT);
            MERGE INTO #out AS t USING (SELECT id FROM #s WITH (WATERMARK = 'id', INITIAL = 1, KEY = 'w')) AS s
            ON t.id = s.id WHEN NOT MATCHED THEN INSERT (id) VALUES (s.id);");
        Assert.Equal(2, await CountAsync(eval, "#out"));
        Assert.Equal("3", eval.SessionJobState["w"]);
    }

    [Theory]
    [InlineData("u")]
    [InlineData("o")]
    [InlineData("f")]
    public async Task ASecondRun_LoadsOnlyTheNewRow(string column)
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            var eval = await RunAsync($"{Rows} SELECT * INTO #one FROM #s WITH (WATERMARK = '{column}', KEY = 'w');");
            await RunAsync($@"INSERT INTO #s VALUES (4, '2026-01-03 10:00:00.1234568', '2026-01-03 10:00:00.1234568 +02:00', 2.75, 'd');
                SELECT * INTO #two FROM #s WITH (WATERMARK = '{column}', KEY = 'w');", eval);
            Assert.Equal(3, await CountAsync(eval, "#one"));
            Assert.Equal(1, await CountAsync(eval, "#two"));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    // The name goes into the SQL that a database runs, and values go as parameters. So data must not choose the name.
    [Theory]
    [InlineData("@c")]
    [InlineData("'i' + 'd'")]
    [InlineData("NULL")]
    public async Task TheColumnName_IsNeverAValueFromTheScript(string name)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(
            $"{Rows} DECLARE @c VARCHAR(50) = 'id'; SELECT * INTO #out FROM #s WITH (WATERMARK = {name}, KEY = 'w');"));
        Assert.Contains("column name", error.Message);
    }

    [Fact]
    public async Task Initial_CanBeAVariableOrAnExpression()
    {
        var eval = await RunAsync(Rows + @"
            DECLARE @i INT = 1; DECLARE @d DATETIME = '2026-01-01';
            SELECT id INTO #a FROM #s WITH (WATERMARK = 'id', KEY = 'a', INITIAL = @i);
            SELECT u INTO #b FROM #s WITH (WATERMARK = 'u', KEY = 'b', INITIAL = DATEADD(DAY, 1, @d));");
        Assert.Equal(2, await CountAsync(eval, "#a"));
        Assert.Equal(2, await CountAsync(eval, "#b"));
    }

    [Theory]
    [InlineData("BEGIN TRANSACTION; SELECT id INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w'); ROLLBACK;")]
    [InlineData("BEGIN TRANSACTION; SELECT id INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w');")]
    [InlineData(@"CREATE TABLE #out (id INT CHECK (id < 3));
        BEGIN TRY INSERT INTO #out SELECT id FROM #s WITH (WATERMARK = 'id', KEY = 'w'); END TRY
        BEGIN CATCH PRINT 'logged only'; END CATCH;")]
    public async Task ALoadThatDidNotStay_DoesNotMoveTheWatermark(string load)
    {
        var eval = await RunAsync(Rows + load);
        Assert.False(eval.SessionJobState.ContainsKey("w"));
        Assert.False(eval.PendingJobStateUpdates.ContainsKey("w"));
    }

    [Fact]
    public async Task ARollback_KeepsTheWatermarkFromBeforeTheTransaction_AndOtherJobState()
    {
        var eval = await RunAsync(Rows + @"
            SELECT id INTO #a FROM #s WITH (WATERMARK = 'id', KEY = 'w') WHERE id < 2;
            BEGIN TRANSACTION;
            SELECT id INTO #b FROM #s WITH (WATERMARK = 'id', KEY = 'w');
            SELECT SET_JOB_STATE('other', 'x') AS s;
            ROLLBACK;");
        Assert.Equal("1", eval.SessionJobState["w"]);
        Assert.Equal("x", eval.SessionJobState["other"]);
    }

    [Fact]
    public async Task ACommittedTransaction_MovesTheWatermark()
    {
        var eval = await RunAsync(Rows + "BEGIN TRANSACTION; SELECT id INTO #out FROM #s WITH (WATERMARK = 'id', KEY = 'w'); COMMIT;");
        Assert.Equal("3", eval.SessionJobState["w"]);
    }
}
