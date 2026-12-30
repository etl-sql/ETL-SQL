using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Statements;

[Trait("CompatBreak", "0.23")]
[Trait("CompatBreak", "0.25")]
public class TransformCorrectnessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedRowsRemainReservedUntilOutputCompletes(bool failWrite)
    {
        var evaluator = await RunScriptAsync("CREATE TABLE #src (Id INT); INSERT INTO #src VALUES (1), (1), (2);");
        var arbiter = new ETL_SQL.Core.MemoryGrantArbiter(1024 * 1024);
        evaluator.MemoryArbiter = arbiter;
        // A generic connector target is not truncated (CR-P2-5: file and NoSQL sources throw on
        // TRUNCATE); the first write replaces it with append: false instead.
        var target = new Mock<IDataSource>();
        bool wrote = false;
        target.Setup(t => t.Writes).Returns(new WriteContract(ReplaceMethod.EmptyThenFill, ChangeMethod.Rewrite));
        var appendFlags = new List<bool>();
        target.Setup(t => t.CheckAsync(It.IsAny<WritePlan>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        target.Setup(t => t.WriteAsync(It.IsAny<IAsyncEnumerable<DataTable>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(async (IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            {
                appendFlags.Add(append);
                Assert.True(arbiter.ReservedBytes > 0, "Staged source rows must remain reserved during output.");
                var rows = (await batches.ToListAsync()).SelectMany(batch => batch.Rows).ToList();
                Assert.Equal([1m, 2m], rows.Select(row => Convert.ToDecimal(row["Id"])));
                wrote = true;
                if (failWrite) throw new ExecutionException("Output failed.");
                return new WriteResult(rows.Count);
            });
        evaluator.Connections["#out"] = target.Object;
        const string sql = "TRANSFORM #out FROM #src USING DEDUPLICATE (KEY_COLS = 'Id');";
        var ast = new Parser(new Lexer(sql).Tokenize()).Parse();
        if (failWrite)
            await Assert.ThrowsAsync<ExecutionException>(() => evaluator.Evaluate(ast));
        else
            await evaluator.Evaluate(ast);
        Assert.True(wrote);
        Assert.Equal([false], appendFlags);
        target.Verify(t => t.TruncateAsync(), Times.Never);
        Assert.Equal(0, arbiter.ReservedBytes);
    }

    [Theory]
    [InlineData("HOUR")]
    [InlineData("DAY")]
    [InlineData("WEEK")]
    [InlineData("MONTH")]
    [InlineData("QUARTER")]
    [InlineData("YEAR")]
    public async Task FillDates_StopsWithinTheRepresentableDateRange(string interval)
    {
        var evaluator = await RunScriptAsync($"""
            CREATE TABLE #src (Dt DATE, Val INT);
            INSERT INTO #src VALUES ('9999-12-31', 42);
            TRANSFORM #out FROM #src USING FILL_DATES (DATE_COL = 'Dt', INTERVAL = '{interval}');
            """);
        var row = Assert.Single(await ReadRowsAsync(evaluator, "#out"));
        Assert.Equal(new DateOnly(9999, 12, 31), row["Dt"]);
        Assert.Equal(42, row["Val"]);
    }

    [Theory]
    [InlineData("('a', 'Region', 10)")]
    [InlineData("('a', NULL, 10), ('a', 'NULL', 20)")]
    public async Task Pivot_RejectsAmbiguousOutputColumnsBeforeChangingTheTarget(string values)
    {
        var evaluator = await RunScriptAsync($"""
            CREATE TABLE #src (Region VARCHAR, Category VARCHAR, Val INT);
            INSERT INTO #src VALUES {values};
            CREATE TABLE #out (Sentinel INT);
            INSERT INTO #out VALUES (99);
            """);
        const string transform = "TRANSFORM #out FROM #src USING PIVOT (ROW_FIELDS = 'Region', PIVOT_FIELD = 'Category', VALUE_FIELD = 'Val');";
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            evaluator.Evaluate(new Parser(new Lexer(transform).Tokenize()).Parse()));
        Assert.Contains("output column", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(99, Assert.Single(await ReadRowsAsync(evaluator, "#out"))["Sentinel"]);
    }

    [Fact]
    public async Task PeriodComparison_RejectsDuplicateDatesWithinGroup()
    {
        const string script = @"
CREATE TABLE #t (Grp VARCHAR(10), Dt DATE, Val INT);
INSERT INTO #t VALUES ('A','2026-01-01',60), ('B','2026-01-01',40);
TRANSFORM #out FROM #t USING PERIOD_COMPARISON (DATE_COL='Dt', VALUE_COL='Val', PERIOD='DAY', BY_GROUP='Grp');";
        await RunScriptAsync(script);
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(script.Replace("'B'", "'A'")));
        Assert.Contains("2026-01-01", error.Message);
        Assert.Contains("Grp=A", error.Message);
    }

    [Fact]
    public async Task FillDates_PreservesOriginalsAndSkipsOccupiedMonths()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #s(d DATE,q INT);
INSERT INTO #s VALUES ('2026-01-01',100),('2026-02-20',300),('2026-04-05',500);
TRANSFORM #x FROM #s USING FILL_DATES(DATE_COL='d',INTERVAL='MONTH',START_DATE='2026-02-01',END_DATE='2026-03-31');");
        var rows = await ReadRowsAsync(evaluator, "#x");
        Assert.Equal(900m, rows.Sum(r => Convert.ToDecimal(r["q"])));
        Assert.Equal(4, rows.Count);
        Assert.Equal(new DateOnly(2026, 3, 1), rows[2]["d"]);
    }

    [Fact]
    public async Task TopNOthers_RejectsAmbiguousLabel()
    {
        const string script = @"
CREATE TABLE #s(c VARCHAR(10),v INT);
INSERT INTO #s VALUES ('A',10),('OTHERS',8),('B',2);
TRANSFORM #x FROM #s USING TOP_N_OTHERS(N=2,VALUE_COL='v',CATEGORY_COL='c');";
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(script));
        Assert.Contains("OTHERS_LABEL", error.Message);
        var evaluator = await RunScriptAsync(script.Replace("N=2", "N=2,OTHERS_LABEL='Rest'"));
        Assert.Contains(await ReadRowsAsync(evaluator, "#x"), row => Equals(row["c"], "Rest"));
    }

    [Fact]
    public async Task Split_KeepEmptyControlsEmptyParentsOnly()
    {
        const string script = @"
CREATE TABLE #s(id INT,lst VARCHAR(50));
INSERT INTO #s VALUES (1,'a,,c'),(2,''),(3,NULL);
TRANSFORM #x FROM #s USING SPLIT(SOURCE_COL='lst',DELIMITER=',',KEEP_EMPTY='OFF');";
        var rows = await ReadRowsAsync(await RunScriptAsync(script), "#x");
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal(1m, Convert.ToDecimal(row["id"])));
        var kept = await ReadRowsAsync(await RunScriptAsync(script.Replace("OFF", "ON")), "#x");
        Assert.Equal(5, kept.Count);
        Assert.Null(kept.Single(row => Convert.ToDecimal(row["id"]) == 2m)["lst"]);
    }

    [Fact]
    public async Task Phone_PreservesUnrecognizedValues()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #p (ph VARCHAR(50));
INSERT INTO #p VALUES ('555-123-4567 x89'),('555-123-4567 ext. 12'),('555-123-4567 / 555-987-6543'),('1/2/2025'),('call me'),('555-123-4567 89');
TRANSFORM #clean FROM #p USING CLEAN (COLS='ph', RULES='PHONE');
SELECT STANDARDIZE(ph,'PHONE') AS ph INTO #standard FROM #p;");
        var original = (await ReadRowsAsync(evaluator, "#p")).Select(r => r["ph"]).ToArray();
        foreach (var name in new[] { "#clean", "#standard" })
            Assert.Equal(original, (await ReadRowsAsync(evaluator, name)).Select(r => r["ph"]));
    }

    private static async Task<Evaluator> RunScriptAsync(string script)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);
        return evaluator;
    }

    private static async Task<List<Row>> ReadRowsAsync(Evaluator evaluator, string tableName)
    {
        var table = evaluator.Connections[tableName] as InMemoryDataSource;
        Assert.NotNull(table);
        var batches = await table.ReadBatches().ToListAsync();
        return batches.SelectMany(b => b.Rows).ToList();
    }

    [Fact]
    public async Task Normalize_MinMaxAndZScore_PreserveNullAndExcludeFromGroupStats()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #src (Id INT, Val DECIMAL(18, 2));
INSERT INTO #src VALUES (1, 10), (2, NULL), (3, 30);

TRANSFORM #minmax
FROM #src
USING NORMALIZE (
  VALUE_COL = 'Val',
  METHOD = 'MIN_MAX'
);

TRANSFORM #zscore
FROM #src
USING NORMALIZE (
  VALUE_COL = 'Val',
  METHOD = 'Z_SCORE'
);
");
        var minmaxRows = await ReadRowsAsync(evaluator, "#minmax");
        Assert.Equal(3, minmaxRows.Count);
        Assert.Equal(0m, Convert.ToDecimal(minmaxRows.Single(r => Convert.ToInt32(r["Id"]) == 1)["Val_normalized"]));
        Assert.Null(minmaxRows.Single(r => Convert.ToInt32(r["Id"]) == 2)["Val_normalized"]);
        Assert.Equal(1m, Convert.ToDecimal(minmaxRows.Single(r => Convert.ToInt32(r["Id"]) == 3)["Val_normalized"]));

        var zscoreRows = await ReadRowsAsync(evaluator, "#zscore");
        Assert.Equal(3, zscoreRows.Count);
        Assert.Equal(-1m, Convert.ToDecimal(zscoreRows.Single(r => Convert.ToInt32(r["Id"]) == 1)["Val_normalized"]));
        Assert.Null(zscoreRows.Single(r => Convert.ToInt32(r["Id"]) == 2)["Val_normalized"]);
        Assert.Equal(1m, Convert.ToDecimal(zscoreRows.Single(r => Convert.ToInt32(r["Id"]) == 3)["Val_normalized"]));
    }

    [Fact]
    public async Task ShareOfTotal_PreservesNullAndExcludesNullFromTotal()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #src (Item VARCHAR(10), Val DECIMAL(18, 2));
INSERT INTO #src VALUES ('A', 10), ('B', NULL), ('C', 30);

TRANSFORM #shares
FROM #src
USING SHARE_OF_TOTAL (
  VALUE_COL = 'Val'
);
");
        var rows = await ReadRowsAsync(evaluator, "#shares");
        Assert.Equal(3, rows.Count);
        Assert.Equal(0.25m, Convert.ToDecimal(rows.Single(r => r["Item"]?.ToString() == "A")["Val_share"]));
        Assert.Null(rows.Single(r => r["Item"]?.ToString() == "B")["Val_share"]);
        Assert.Equal(0.75m, Convert.ToDecimal(rows.Single(r => r["Item"]?.ToString() == "C")["Val_share"]));
    }

    [Fact]
    public async Task PeriodComparison_HandlesNullDatesAndMonthEnd()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #monthly (Dt DATE, Val DECIMAL(18, 2));
INSERT INTO #monthly VALUES
  ('2026-01-31', 100),
  ('2026-02-28', 150),
  ('2026-03-31', NULL),
  ('2026-04-30', 200);

TRANSFORM #mom
FROM #monthly
USING PERIOD_COMPARISON (
  DATE_COL = 'Dt',
  VALUE_COL = 'Val',
  PERIOD = 'MONTH'
);

");

        var momRows = await ReadRowsAsync(evaluator, "#mom");
        Assert.Equal(4, momRows.Count);
        var feb = momRows.Single(r => r["Dt"] is DateOnly d && d == new DateOnly(2026, 2, 28));
        Assert.Equal(50m, Convert.ToDecimal(feb["Val_diff"]));
        Assert.Equal(50m, Convert.ToDecimal(feb["Val_pct"]));

        var mar = momRows.Single(r => r["Dt"] is DateOnly d && d == new DateOnly(2026, 3, 31));
        Assert.Null(mar["Val_diff"]);
        Assert.Null(mar["Val_pct"]);

        var apr = momRows.Single(r => r["Dt"] is DateOnly d && d == new DateOnly(2026, 4, 30));
        Assert.Null(apr["Val_diff"]);
        Assert.Null(apr["Val_pct"]);
    }

    [Fact]
    public async Task TopNOthers_WidensShortCategoryForLabel()
    {
        var evaluator = await RunScriptAsync("""
            CREATE TABLE #sales (Cat CHAR(2), Val INT);
            INSERT INTO #sales VALUES ('US', 10), ('CA', 20);
            TRANSFORM #top FROM #sales USING TOP_N_OTHERS (N=1, VALUE_COL='Val', CATEGORY_COL='Cat');
            """);
        var rows = await ReadRowsAsync(evaluator, "#top");
        Assert.Contains(rows, row => Equals(row["Cat"], "Others"));
        Assert.Contains(rows, row => Equals(row["Cat"], "CA"));
    }

    [Fact]
    public async Task TopNOthers_AlignsGrainAndHandlesNullCategoriesAndValues()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #sales (Cat VARCHAR(20), Detail VARCHAR(20), Val DECIMAL(18, 2));
INSERT INTO #sales VALUES
  ('A', 'd1', 10),
  ('A', 'd2', 20),
  ('B', 'd3', -5),
  ('C', 'd4', 2),
  ('D', 'd5', NULL);

TRANSFORM #top
FROM #sales
USING TOP_N_OTHERS (
  N = 2,
  VALUE_COL = 'Val',
  CATEGORY_COL = 'Cat'
);
");
        var rows = await ReadRowsAsync(evaluator, "#top");
        // Aggregated grain: A (30), C (2) are top 2; B (-5) + D (NULL) -> Others (-5).
        Assert.Equal(3, rows.Count);
        var aRow = rows.Single(r => r["Cat"]?.ToString() == "A");
        Assert.Equal(30m, Convert.ToDecimal(aRow["Val"]));
        Assert.DoesNotContain("Detail", await evaluator.Connections["#top"].GetColumnsAsync());

        var cRow = rows.Single(r => r["Cat"]?.ToString() == "C");
        Assert.Equal(2m, Convert.ToDecimal(cRow["Val"]));

        var othersRow = rows.Single(r => r["Cat"]?.ToString() == "Others");
        Assert.Equal(-5m, Convert.ToDecimal(othersRow["Val"]));
    }

    [Fact]
    public async Task FillDates_PreservesDuplicateDateRowsWithoutDataLoss()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #src (Grp VARCHAR(10), Dt DATE, Val INT);
INSERT INTO #src VALUES
  ('A', '2026-01-01', 10),
  ('A', '2026-01-01', 15),
  ('A', '2026-01-03', 30);

TRANSFORM #filled
FROM #src
USING FILL_DATES (
  DATE_COL = 'Dt',
  BY_GROUP = 'Grp',
  GAPS_FILL = 0
);
");
        var rows = await ReadRowsAsync(evaluator, "#filled");
        Assert.Equal(4, rows.Count);
        var jan1Vals = rows
            .Where(r => r["Dt"] is DateOnly d && d == new DateOnly(2026, 1, 1))
            .Select(r => Convert.ToInt32(r["Val"]))
            .ToList();
        Assert.Equal([10, 15], jan1Vals);

        var jan2 = rows.Single(r => r["Dt"] is DateOnly d && d == new DateOnly(2026, 1, 2));
        Assert.Equal(0, Convert.ToInt32(jan2["Val"]));
    }

    [Fact]
    public async Task InterpolateAndRolling_AcceptIsoDateStringsAndRejectNullOrderOrInvalidWindow()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #src (DtStr VARCHAR(20), Val DECIMAL(18, 2));
INSERT INTO #src VALUES
  ('2026-01-01', 10),
  ('2026-01-02', NULL),
  ('2026-01-03', 30);

TRANSFORM #interp
FROM #src
USING INTERPOLATE (
  VALUE_COL = 'Val',
  ORDER_COL = 'DtStr',
  METHOD = 'LINEAR'
);

TRANSFORM #roll
FROM #interp
USING ROLLING_AGGREGATE (
  VALUE_COL = 'Val',
  ORDER_COL = 'DtStr',
  WINDOW_SIZE = 2,
  AGGREGATE = 'AVG'
);
");
        var interpRows = await ReadRowsAsync(evaluator, "#interp");
        Assert.Equal(20m, Convert.ToDecimal(interpRows.Single(r => r["DtStr"]?.ToString() == "2026-01-02")["Val"]));

        var rollRows = await ReadRowsAsync(evaluator, "#roll");
        Assert.Equal(25m, Convert.ToDecimal(rollRows.Single(r => r["DtStr"]?.ToString() == "2026-01-03")["Val_rolling"]));

        await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(@"
CREATE TABLE #bad_order (Seq INT, Val INT);
INSERT INTO #bad_order VALUES (NULL, 10), (2, 20);
TRANSFORM #out FROM #bad_order USING INTERPOLATE (VALUE_COL = 'Val', ORDER_COL = 'Seq');
"));

        await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(@"
CREATE TABLE #bad_win (Seq INT, Val INT);
INSERT INTO #bad_win VALUES (1, 10);
TRANSFORM #out FROM #bad_win USING ROLLING_AGGREGATE (VALUE_COL = 'Val', ORDER_COL = 'Seq', WINDOW_SIZE = 0);
"));
    }

    [Fact]
    public async Task WhatIf_DoesNotTruncateOrWriteTargetTable()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #src (Id INT, Val INT);
INSERT INTO #src VALUES (1, 10), (2, 20);

CREATE TABLE #target (Id INT, Val INT);
INSERT INTO #target VALUES (99, 999);

SET WHAT_IF ON;
TRANSFORM #target
FROM #src
USING NORMALIZE (VALUE_COL = 'Val');
TRANSFORM #new_target
FROM #src
USING NORMALIZE (VALUE_COL = 'Val');
SET WHAT_IF OFF;
");
        var targetRows = await ReadRowsAsync(evaluator, "#target");
        Assert.Single(targetRows);
        Assert.Equal(99, Convert.ToInt32(targetRows[0]["Id"]));
        Assert.False(evaluator.Connections.ContainsKey("#new_target"));
    }

    [Fact]
    public async Task InPlaceTransform_DefaultsSourceToTarget()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #t (Item VARCHAR(10), Val INT);
INSERT INTO #t VALUES ('A', 10), ('B', 30);

TRANSFORM #t
USING SHARE_OF_TOTAL (
  VALUE_COL = 'Val'
);
");
        var rows = await ReadRowsAsync(evaluator, "#t");
        Assert.Equal(2, rows.Count);
        Assert.Equal(0.25m, Convert.ToDecimal(rows.Single(r => r["Item"]?.ToString() == "A")["Val_share"]));
        Assert.Equal(0.75m, Convert.ToDecimal(rows.Single(r => r["Item"]?.ToString() == "B")["Val_share"]));
    }

    [Fact]
    public async Task Validation_RejectsUnknownOptionsAndInvalidByGroupColumns()
    {
        await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(@"
CREATE TABLE #t (Id INT, Val INT);
INSERT INTO #t VALUES (1, 10);
TRANSFORM #out FROM #t USING NORMALIZE (VALUE_COL = 'Val', BOGUS = 'X');
"));

        await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(@"
CREATE TABLE #t (Id INT, Val INT);
INSERT INTO #t VALUES (1, 10);
TRANSFORM #out FROM #t USING SHARE_OF_TOTAL (VALUE_COL = 'Val', BY_GROUP = 'MissingCol');
"));

        await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(@"
CREATE TABLE #t (Cat VARCHAR(10), Val INT);
INSERT INTO #t VALUES ('A', 10);
TRANSFORM #out FROM #t USING TOP_N_OTHERS (VALUE_COL = 'Val', CATEGORY_COL = 'Cat', BY_GROUP = 'MissingCol');
"));
    }

    [Fact]
    public async Task GroupKey_DistinguishesNullFromEmptyString_AndDeduplicateTieOrderIsStable()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #t (Grp VARCHAR(10), Seq INT, Val INT);
INSERT INTO #t VALUES
  (NULL, 1, 100),
  ('', 1, 200),
  ('X', 1, 10),
  ('X', 1, 20),
  ('X', 1, 30);

TRANSFORM #dedup_first
FROM #t
USING DEDUPLICATE (
  KEY_COLS = 'Grp',
  ORDER_BY = 'Seq ASC',
  KEEP = 'FIRST'
);

TRANSFORM #dedup_last
FROM #t
USING DEDUPLICATE (
  KEY_COLS = 'Grp',
  ORDER_BY = 'Seq ASC',
  KEEP = 'LAST'
);
");
        var firstRows = await ReadRowsAsync(evaluator, "#dedup_first");
        Assert.Equal(3, firstRows.Count);
        Assert.Equal(100, Convert.ToInt32(firstRows.Single(r => r["Grp"] == null || r["Grp"] == DBNull.Value)["Val"]));
        Assert.Equal(200, Convert.ToInt32(firstRows.Single(r => r["Grp"] is string s && s == "")["Val"]));
        Assert.Equal(10, Convert.ToInt32(firstRows.Single(r => r["Grp"]?.ToString() == "X")["Val"]));

        var lastRows = await ReadRowsAsync(evaluator, "#dedup_last");
        Assert.Equal(3, lastRows.Count);
        Assert.Equal(30, Convert.ToInt32(lastRows.Single(r => r["Grp"]?.ToString() == "X")["Val"]));
    }

    [Fact]
    public async Task OutputSchema_PreservesSourceColumnTypesAndTypedComputedColumns()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #src (Id INT, Dt DATE, Label VARCHAR(20), Val DECIMAL(18, 2));
INSERT INTO #src VALUES
  (1, '2026-01-01', 'A', 10.00),
  (2, '2026-01-03', 'B', 30.00);

TRANSFORM #filled
FROM #src
USING FILL_DATES (
  DATE_COL = 'Dt',
  GAPS_FILL = 0
);

TRANSFORM #period
FROM #src
USING PERIOD_COMPARISON (
  DATE_COL = 'Dt',
  VALUE_COL = 'Val',
  PERIOD = 'DAY'
);

TRANSFORM #pivoted
FROM #src
USING PIVOT (
  ROW_FIELDS = 'Id',
  PIVOT_FIELD = 'Label',
  VALUE_FIELD = 'Val',
  AGGREGATE = 'COUNT'
);
");
        var filled = Assert.IsType<InMemoryDataSource>(evaluator.Connections["#filled"]);
        Assert.Equal("INT", filled.Schema["Id"].DataType);
        Assert.Equal("DATE", filled.Schema["Dt"].DataType);
        Assert.Equal("VARCHAR(20)", filled.Schema["Label"].DataType);
        Assert.Equal("DECIMAL(18,2)", filled.Schema["Val"].DataType);

        var period = Assert.IsType<InMemoryDataSource>(evaluator.Connections["#period"]);
        Assert.Equal("INT", period.Schema["Id"].DataType);
        Assert.Equal("DECIMAL(18,2)", period.Schema["Val"].DataType);
        Assert.Equal("DECIMAL", period.Schema["Val_diff"].DataType);
        Assert.Equal("DECIMAL", period.Schema["Val_pct"].DataType);

        var pivoted = Assert.IsType<InMemoryDataSource>(evaluator.Connections["#pivoted"]);
        Assert.Equal("INT", pivoted.Schema["Id"].DataType);
        Assert.Equal("INT", pivoted.Schema["A"].DataType);
        Assert.Equal("INT", pivoted.Schema["B"].DataType);
    }

    [Fact]
    public async Task FillDates_SupportsIntervalsStartEndAndForwardFill()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #hourly (Ts DATETIME, Reading DECIMAL(18, 2));
INSERT INTO #hourly VALUES
  ('2026-01-01 09:00:00', 10),
  ('2026-01-01 11:00:00', 30);

TRANSFORM #hourly_filled
FROM #hourly
USING FILL_DATES (
  DATE_COL = 'Ts',
  INTERVAL = 'HOUR',
  START_DATE = '2026-01-01 08:00:00',
  END_DATE = '2026-01-01 12:00:00',
  GAPS_FILL = 'FORWARD'
);

CREATE TABLE #monthly (Dt DATE, Val DECIMAL(18, 2));
INSERT INTO #monthly VALUES
  ('2026-01-31', 100),
  ('2026-03-31', 300);

TRANSFORM #monthly_filled
FROM #monthly
USING FILL_DATES (
  DATE_COL = 'Dt',
  INTERVAL = 'MONTH',
  GAPS_FILL = 'FORWARD'
);

CREATE TABLE #quarterly (Dt DATE, Val INT);
INSERT INTO #quarterly VALUES
  ('2026-01-01', 1),
  ('2026-07-01', 3);

TRANSFORM #quarterly_filled
FROM #quarterly
USING FILL_DATES (
  DATE_COL = 'Dt',
  INTERVAL = 'QUARTER',
  END_DATE = '2026-10-01',
  GAPS_FILL = -1
);
");
        var hourlyRows = await ReadRowsAsync(evaluator, "#hourly_filled");
        Assert.Equal(5, hourlyRows.Count);
        Assert.Null(hourlyRows[0]["Reading"]); // 08:00 leading gap
        Assert.Equal(10m, Convert.ToDecimal(hourlyRows[1]["Reading"])); // 09:00
        Assert.Equal(10m, Convert.ToDecimal(hourlyRows[2]["Reading"])); // 10:00 forward-filled
        Assert.Equal(new DateTime(2026, 1, 1, 10, 0, 0), Assert.IsType<DateTime>(hourlyRows[2]["Ts"]));
        Assert.Equal(30m, Convert.ToDecimal(hourlyRows[3]["Reading"])); // 11:00
        Assert.Equal(30m, Convert.ToDecimal(hourlyRows[4]["Reading"])); // 12:00 forward-filled

        var monthlyRows = await ReadRowsAsync(evaluator, "#monthly_filled");
        Assert.Equal(3, monthlyRows.Count);
        Assert.Equal(new DateOnly(2026, 2, 28), Assert.IsType<DateOnly>(monthlyRows[1]["Dt"]));
        Assert.Equal(100m, Convert.ToDecimal(monthlyRows[1]["Val"]));

        var quarterlyRows = await ReadRowsAsync(evaluator, "#quarterly_filled");
        Assert.Equal(4, quarterlyRows.Count);
        Assert.Equal(new DateOnly(2026, 4, 1), Assert.IsType<DateOnly>(quarterlyRows[1]["Dt"]));
        Assert.Equal(-1m, Convert.ToDecimal(quarterlyRows[1]["Val"]));
        Assert.Equal(new DateOnly(2026, 10, 1), Assert.IsType<DateOnly>(quarterlyRows[3]["Dt"]));
        Assert.Equal(-1m, Convert.ToDecimal(quarterlyRows[3]["Val"]));

        await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(@"
CREATE TABLE #bad (Dt DATE, Val INT);
INSERT INTO #bad VALUES ('2026-01-05', 1);
TRANSFORM #bad_out FROM #bad USING FILL_DATES (
  DATE_COL = 'Dt',
  START_DATE = '2026-02-01',
  END_DATE = '2026-01-01'
);
"));
    }

    [Fact]
    public async Task InterpolateAndNormalize_SupportCommaSeparatedValueCols()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #series (Seq INT, Temp DECIMAL(18, 2), Humidity DECIMAL(18, 2));
INSERT INTO #series VALUES
  (1, 10, 40),
  (2, NULL, NULL),
  (3, 30, 80);

TRANSFORM #interp_multi
FROM #series
USING INTERPOLATE (
  VALUE_COLS = 'Temp, Humidity',
  ORDER_COL = 'Seq',
  METHOD = 'LINEAR'
);

TRANSFORM #norm_multi
FROM #interp_multi
USING NORMALIZE (
  VALUE_COLS = 'Temp, Humidity',
  METHOD = 'MIN_MAX'
);
");
        var interpRows = await ReadRowsAsync(evaluator, "#interp_multi");
        var mid = interpRows.Single(r => Convert.ToDecimal(r["Seq"]) == 2m);
        Assert.Equal(20m, Convert.ToDecimal(mid["Temp"]));
        Assert.Equal(60m, Convert.ToDecimal(mid["Humidity"]));

        var normRows = await ReadRowsAsync(evaluator, "#norm_multi");
        var midNorm = normRows.Single(r => Convert.ToDecimal(r["Seq"]) == 2m);
        Assert.Equal(0.5m, Convert.ToDecimal(midNorm["Temp_normalized"]));
        Assert.Equal(0.5m, Convert.ToDecimal(midNorm["Humidity_normalized"]));

        await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(@"
CREATE TABLE #t (Id INT, A INT, B INT);
INSERT INTO #t VALUES (1, 10, 20);
TRANSFORM #out FROM #t USING NORMALIZE (VALUE_COL = 'A', VALUE_COLS = 'A, B');
"));
    }

    [Fact]
    public async Task PeriodComparison_SupportsWeekAndQuarter()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #weekly (Dt DATE, Val DECIMAL(18, 2));
INSERT INTO #weekly VALUES
  ('2026-01-05', 100),
  ('2026-01-12', 125);

TRANSFORM #wow
FROM #weekly
USING PERIOD_COMPARISON (
  DATE_COL = 'Dt',
  VALUE_COL = 'Val',
  PERIOD = 'WEEK'
);

CREATE TABLE #qtr (Dt DATE, Val DECIMAL(18, 2));
INSERT INTO #qtr VALUES
  ('2025-11-30', 200),
  ('2026-02-28', 250);

TRANSFORM #qoq
FROM #qtr
USING PERIOD_COMPARISON (
  DATE_COL = 'Dt',
  VALUE_COL = 'Val',
  PERIOD = 'QUARTER'
);
");
        var wowRows = await ReadRowsAsync(evaluator, "#wow");
        var jan12 = wowRows.Single(r => r["Dt"] is DateOnly d && d == new DateOnly(2026, 1, 12));
        Assert.Equal(25m, Convert.ToDecimal(jan12["Val_diff"]));
        Assert.Equal(25m, Convert.ToDecimal(jan12["Val_pct"]));

        var qoqRows = await ReadRowsAsync(evaluator, "#qoq");
        var feb28 = qoqRows.Single(r => r["Dt"] is DateOnly d && d == new DateOnly(2026, 2, 28));
        Assert.Equal(50m, Convert.ToDecimal(feb28["Val_diff"]));
        Assert.Equal(25m, Convert.ToDecimal(feb28["Val_pct"]));
    }

    [Fact]
    public async Task Deduplicate_SupportsRejectIntoAndKeepUniqueOnly()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #src (Id INT, Seq INT, Tag VARCHAR(10));
INSERT INTO #src VALUES
  (1, 1, 'a1'),
  (2, 1, 'b1'),
  (2, 2, 'b2'),
  (3, 1, 'c1'),
  (3, 2, 'c2');

TRANSFORM #kept_first
FROM #src
USING DEDUPLICATE (
  KEY_COLS = 'Id',
  ORDER_BY = 'Seq ASC',
  KEEP = 'FIRST',
  REJECT_INTO = #rejected_first
);

TRANSFORM #kept_unique
FROM #src
USING DEDUPLICATE (
  KEY_COLS = 'Id',
  KEEP = 'UNIQUE_ONLY',
  REJECT_INTO = #rejected_unique
);
");
        var keptFirst = await ReadRowsAsync(evaluator, "#kept_first");
        Assert.Equal(3, keptFirst.Count);
        var rejectedFirst = await ReadRowsAsync(evaluator, "#rejected_first");
        Assert.Equal(2, rejectedFirst.Count);
        Assert.Equal(["b2", "c2"], rejectedFirst.Select(r => r["Tag"]?.ToString()).OrderBy(x => x));

        var keptUnique = await ReadRowsAsync(evaluator, "#kept_unique");
        var onlyUnique = Assert.Single(keptUnique);
        Assert.Equal(1m, Convert.ToDecimal(onlyUnique["Id"]));

        var rejectedUnique = await ReadRowsAsync(evaluator, "#rejected_unique");
        Assert.Equal(4, rejectedUnique.Count);
        Assert.Equal(["b1", "b2", "c1", "c2"], rejectedUnique.Select(r => r["Tag"]?.ToString()).OrderBy(x => x));
    }

    [Fact]
    public async Task Unpivot_ReshapesWideToLong_PreservesSchemaTypes_SupportsMeltAndIncludeNulls()
    {
        var evaluator = await RunScriptAsync(@"
CREATE TABLE #wide (Id INT, Region VARCHAR(20), Q1 INT, Q2 INT, Q3 INT);
INSERT INTO #wide VALUES
  (1, 'North', 100, NULL, 300),
  (2, 'South', 200, 250, NULL);

TRANSFORM #long_nonull
FROM #wide
USING UNPIVOT (
  ID_COLS = 'Id, Region',
  VALUE_COLS = 'Q1, Q2, Q3',
  NAME_COL = 'Quarter',
  VALUE_COL = 'Sales',
  INCLUDE_NULLS = OFF
);

TRANSFORM #long_withnull
FROM #wide
USING MELT (
  ID_COLS = 'Id, Region',
  VALUE_COLS = 'Q1, Q2, Q3',
  NAME_COL = 'Quarter',
  VALUE_COL = 'Sales',
  INCLUDE_NULLS = ON
);
");
        var noNullRows = await ReadRowsAsync(evaluator, "#long_nonull");
        Assert.Equal(4, noNullRows.Count);
        Assert.Equal(1m, Convert.ToDecimal(noNullRows[0]["Id"]));
        Assert.Equal("North", noNullRows[0]["Region"]);
        Assert.Equal("Q1", noNullRows[0]["Quarter"]);
        Assert.Equal(100m, Convert.ToDecimal(noNullRows[0]["Sales"]));
        Assert.Equal("Q3", noNullRows[1]["Quarter"]);
        Assert.Equal(300m, Convert.ToDecimal(noNullRows[1]["Sales"]));

        var withNullRows = await ReadRowsAsync(evaluator, "#long_withnull");
        Assert.Equal(6, withNullRows.Count);
        Assert.Null(withNullRows[1]["Sales"]);
        Assert.Null(withNullRows[5]["Sales"]);

        var unpivoted = Assert.IsType<InMemoryDataSource>(evaluator.Connections["#long_nonull"]);
        Assert.Equal("INT", unpivoted.Schema["Id"].DataType, ignoreCase: true);
        Assert.Equal("VARCHAR(20)", unpivoted.Schema["Region"].DataType, ignoreCase: true);
        Assert.Equal("VARCHAR", unpivoted.Schema["Quarter"].DataType, ignoreCase: true);
        Assert.Equal("INT", unpivoted.Schema["Sales"].DataType, ignoreCase: true);

        // Verify WHAT_IF non-mutation
        var wiEval = await RunScriptAsync(@"
CREATE TABLE #wi_src (Id INT, A INT, B INT);
INSERT INTO #wi_src VALUES (1, 10, 20);
CREATE TABLE #wi_tgt (Sentinel INT);
INSERT INTO #wi_tgt VALUES (99);
SET WHAT_IF ON;
TRANSFORM #wi_tgt
FROM #wi_src
USING UNPIVOT (
  ID_COLS = 'Id',
  VALUE_COLS = 'A, B'
);
SET WHAT_IF OFF;
");
        var wiRows = await ReadRowsAsync(wiEval, "#wi_tgt");
        var wiRow = Assert.Single(wiRows);
        Assert.Equal(99m, Convert.ToDecimal(wiRow["Sentinel"]));
    }

    [Fact]
    public async Task Unpivot_ValidationAndSchemaProjection()
    {
        // Unknown option rejected
        await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(@"
CREATE TABLE #s (Id INT, A INT, B INT);
INSERT INTO #s VALUES (1, 10, 20);
TRANSFORM #t FROM #s USING UNPIVOT (ID_COLS = 'Id', VALUE_COLS = 'A, B', BOGUS = 1);
"));

        // Invalid INCLUDE_NULLS rejected
        await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(@"
CREATE TABLE #s (Id INT, A INT, B INT);
INSERT INTO #s VALUES (1, 10, 20);
TRANSFORM #t FROM #s USING UNPIVOT (ID_COLS = 'Id', VALUE_COLS = 'A, B', INCLUDE_NULLS = 'MAYBE');
"));

        // Output column collision with ID_COLS rejected
        await Assert.ThrowsAsync<ExecutionException>(() => RunScriptAsync(@"
CREATE TABLE #s (Id INT, A INT, B INT);
INSERT INTO #s VALUES (1, 10, 20);
TRANSFORM #t FROM #s USING UNPIVOT (ID_COLS = 'Id', VALUE_COLS = 'A, B', NAME_COL = 'Id');
"));

        // Schema projection preserves types and widens INT + DECIMAL -> DECIMAL
        const string sql = @"
CREATE TABLE #w (Id INT, A INT, B DECIMAL(10,2));
TRANSFORM #out FROM #w USING UNPIVOT (ID_COLS = 'Id', VALUE_COLS = 'A, B', NAME_COL = 'Metric', VALUE_COL = 'Amt');
";
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        var transformStmt = Assert.IsType<TransformStatement>(script.Statements[1]);
        var projected = ETL_SQL.Core.Services.TransformSchemaProjection.ProjectColumns(
            transformStmt,
            [new ColumnMetadata("Id", "INT"), new ColumnMetadata("A", "INT"), new ColumnMetadata("B", "DECIMAL(10,2)")]);
        Assert.Equal(3, projected.Count);
        Assert.Equal(("Id", "INT"), (projected[0].Name, projected[0].DataType));
        Assert.Equal(("Metric", "VARCHAR"), (projected[1].Name, projected[1].DataType));
        Assert.Equal(("Amt", "DECIMAL"), (projected[2].Name, projected[2].DataType));
    }
}
