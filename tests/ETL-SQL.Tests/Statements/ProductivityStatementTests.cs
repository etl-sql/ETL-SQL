using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

public class ProductivityStatementTests
{
    internal static readonly string[] CalendarColumns = "date_key date full_date_iso year quarter year_quarter month month_name month_short_name year_month day day_of_week day_name day_short_name day_of_year iso_week is_weekend is_weekday is_month_start is_month_end is_quarter_start is_quarter_end is_year_start is_year_end fiscal_year fiscal_quarter relative_days".Split(' ');

    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task CalendarColumnsAcrossBatches()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        const string sql = "SET BATCHSIZE = 2; GENERATE CALENDAR FROM '2026-05-01' TO '2026-05-05' INTO #calendar;";
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        var batches = await evaluator.Connections["#calendar"].ReadBatches(2).ToListAsync();
        Assert.True(batches.Count >= 3);
        foreach (var batch in batches)
        {
            Assert.Equal(CalendarColumns, batch.ColumnNames);
            foreach (var row in batch.Rows)
                Assert.Equal(CalendarColumns, row.Columns.Keys);
        }
    }

    [Fact]
    public async Task CalendarLegacyLookupDoesNotRequireExtraColumns()
    {
        Assert.Equal("k: 20260501", await ETL_SQL.Tests.Engine.QueryResultText.RunAsync(
            "GENERATE CALENDAR FROM '2026-05-01' TO '2026-05-01' INTO #c; SELECT DateKey AS k FROM #c;"));
    }

    [Fact]
    public async Task TestGenerateCalendarStatement()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
GENERATE CALENDAR FROM '2026-05-01' TO '2026-05-05' INTO #calendar;
SELECT COUNT(*) AS TotalDays FROM #calendar;
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var table = evaluator.Connections["#calendar"] as InMemoryDataSource;
        Assert.NotNull(table);

        var batches = await table.ReadBatches().ToListAsync();
        Assert.Single(batches);
        Assert.Equal(5, batches[0].Rows.Count);

        var firstRow = batches[0].Rows[0];
        Assert.Equal(20260501, Convert.ToInt32(firstRow["date_key"]));
        Assert.Equal(2026, Convert.ToInt32(firstRow["year"]));
        Assert.Equal(5, Convert.ToInt32(firstRow["month"]));
        Assert.Equal("May", firstRow["month_name"]?.ToString());
    }

    [Fact]
    public async Task TestCompareDatasetsStatement()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
-- Baseline dataset
CREATE TABLE #yesterday (Id INT, Name VARCHAR(50), Email VARCHAR(50));
INSERT INTO #yesterday VALUES (1, 'Alice', 'alice@old.com');
INSERT INTO #yesterday VALUES (2, 'Bob', 'bob@test.com');
INSERT INTO #yesterday VALUES (3, 'Charlie', 'charlie@test.com');

-- Today dataset
CREATE TABLE #today (Id INT, Name VARCHAR(50), Email VARCHAR(50));
INSERT INTO #today VALUES (1, 'Alice', 'alice@new.com'); -- UPDATE
INSERT INTO #today VALUES (2, 'Bob', 'bob@test.com');    -- UNCHANGED
INSERT INTO #today VALUES (4, 'David', 'david@test.com'); -- INSERT
-- (3, Charlie) is DELETED

COMPARE DATASETS #today WITH #yesterday KEY (Id) INTO #diff;
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var diffDs = evaluator.Connections["#diff"] as InMemoryDataSource;
        Assert.NotNull(diffDs);

        var batches = await diffDs.ReadBatches().ToListAsync();
        Assert.Single(batches);

        var rows = batches[0].Rows;
        Assert.Equal(3, rows.Count); // 1 INSERT, 1 UPDATE, 1 DELETE

        var updateRow = rows.FirstOrDefault(r => r["Id"]?.ToString() == "1");
        Assert.NotNull(updateRow);
        Assert.Equal("UPDATE", updateRow["_change_type"]?.ToString());
        Assert.Equal("Email", updateRow["_changed_columns"]?.ToString());
        Assert.Equal("alice@old.com", updateRow["Email_old"]?.ToString());
        Assert.Equal("alice@new.com", updateRow["Email_new"]?.ToString());

        var insertRow = rows.FirstOrDefault(r => r["Id"]?.ToString() == "4");
        Assert.NotNull(insertRow);
        Assert.Equal("INSERT", insertRow["_change_type"]?.ToString());
        Assert.Null(insertRow["Email_old"]);
        Assert.Equal("david@test.com", insertRow["Email_new"]?.ToString());

        var deleteRow = rows.FirstOrDefault(r => r["Id"]?.ToString() == "3");
        Assert.NotNull(deleteRow);
        Assert.Equal("DELETE", deleteRow["_change_type"]?.ToString());
        Assert.Equal("charlie@test.com", deleteRow["Email_old"]?.ToString());
        Assert.Null(deleteRow["Email_new"]);
    }



    [Fact]
    public async Task TestTransformFillDates()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
CREATE TABLE #sales (Region VARCHAR(20), OrderDate DATE, Quantity INT);
INSERT INTO #sales VALUES ('East', '2026-05-01', 10);
INSERT INTO #sales VALUES ('East', '2026-05-03', 30);
INSERT INTO #sales VALUES ('West', '2026-05-02', 5);
INSERT INTO #sales VALUES ('West', '2026-05-04', 15);

TRANSFORM #filled
FROM #sales
USING FILL_DATES (
  DATE_COL = 'OrderDate',
  GAPS_FILL = 0,
  BY_GROUP = 'Region'
);
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var filled = evaluator.Connections["#filled"] as InMemoryDataSource;
        Assert.NotNull(filled);

        var batches = await filled.ReadBatches().ToListAsync();
        var rows = batches.SelectMany(b => b.Rows).ToList();

        Assert.Equal(6, rows.Count);
        // A DATE column stays DATE: gap rows carry DateOnly like the source rows.
        Assert.All(rows, r => Assert.IsType<DateOnly>(r["OrderDate"]));

        var eastGap = rows.Single(r =>
            r["Region"]?.ToString() == "East"
            && AsDate(r["OrderDate"]) == new DateTime(2026, 5, 2));
        Assert.Equal(0, Convert.ToInt32(eastGap["Quantity"]));

        var westGap = rows.Single(r =>
            r["Region"]?.ToString() == "West"
            && AsDate(r["OrderDate"]) == new DateTime(2026, 5, 3));
        Assert.Equal(0, Convert.ToInt32(westGap["Quantity"]));
    }

    [Fact]
    public async Task TestTransformInterpolate()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
CREATE TABLE #data (Seq INT, Val DECIMAL(18,2));
INSERT INTO #data VALUES (1, 10.0);
INSERT INTO #data VALUES (2, NULL);
INSERT INTO #data VALUES (3, NULL);
INSERT INTO #data VALUES (4, 40.0);

TRANSFORM #interpolated
FROM #data
USING INTERPOLATE (
  VALUE_COL = 'Val',
  ORDER_COL = 'Seq',
  METHOD = 'LINEAR'
);
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var interpolated = evaluator.Connections["#interpolated"] as InMemoryDataSource;
        Assert.NotNull(interpolated);

        var batches = await interpolated.ReadBatches().ToListAsync();
        var rows = batches.SelectMany(b => b.Rows).ToList();

        Assert.Equal(4, rows.Count);
        Assert.Equal(10.0m, Convert.ToDecimal(rows.Single(r => Convert.ToInt32(r["Seq"]) == 1)["Val"]));
        Assert.Equal(20.0m, Convert.ToDecimal(rows.Single(r => Convert.ToInt32(r["Seq"]) == 2)["Val"]));
        Assert.Equal(30.0m, Convert.ToDecimal(rows.Single(r => Convert.ToInt32(r["Seq"]) == 3)["Val"]));
        Assert.Equal(40.0m, Convert.ToDecimal(rows.Single(r => Convert.ToInt32(r["Seq"]) == 4)["Val"]));
    }

    [Fact]
    public async Task TestTransformDeduplicate()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
CREATE TABLE #customers (Id INT, Name VARCHAR(50), Priority INT);
INSERT INTO #customers VALUES (1, 'Acme', 10);
INSERT INTO #customers VALUES (1, 'Acme Corp', 20);
INSERT INTO #customers VALUES (2, 'Globex', 5);

TRANSFORM #deduped
FROM #customers
USING DEDUPLICATE (
  KEY_COLS = 'Id',
  ORDER_BY = 'Priority DESC',
  KEEP = 'FIRST'
);
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var deduped = evaluator.Connections["#deduped"] as InMemoryDataSource;
        Assert.NotNull(deduped);

        var batches = await deduped.ReadBatches().ToListAsync();
        var rows = batches.SelectMany(b => b.Rows).ToList();

        Assert.Equal(2, rows.Count);
        var acme = rows.Single(r => Convert.ToInt32(r["Id"]) == 1);
        Assert.Equal("Acme Corp", acme["Name"]?.ToString());
        Assert.Equal(20, Convert.ToInt32(acme["Priority"]));
    }

    [Fact]
    public async Task TestTransformPivot()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
CREATE TABLE #sales (Region VARCHAR(20), Year INT, Sales INT);
INSERT INTO #sales VALUES ('East', 2024, 100);
INSERT INTO #sales VALUES ('East', 2025, 150);
INSERT INTO #sales VALUES ('West', 2024, 200);

TRANSFORM #pivoted
FROM #sales
USING PIVOT (
  ROW_FIELDS = 'Region',
  PIVOT_FIELD = 'Year',
  VALUE_FIELD = 'Sales',
  AGGREGATE = 'SUM'
);
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var pivoted = evaluator.Connections["#pivoted"] as InMemoryDataSource;
        Assert.NotNull(pivoted);

        var batches = await pivoted.ReadBatches().ToListAsync();
        var rows = batches.SelectMany(b => b.Rows).ToList();

        Assert.Equal(2, rows.Count);

        var east = rows.Single(r => r["Region"]?.ToString() == "East");
        Assert.Equal(100m, Convert.ToDecimal(east["2024"]));
        Assert.Equal(150m, Convert.ToDecimal(east["2025"]));

        var west = rows.Single(r => r["Region"]?.ToString() == "West");
        Assert.Equal(200m, Convert.ToDecimal(west["2024"]));
        Assert.Null(west["2025"]);
    }

    [Fact]
    public async Task TestTransformTopNOthers()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
CREATE TABLE #cats (Category VARCHAR(20), Val INT);
INSERT INTO #cats VALUES ('A', 10);
INSERT INTO #cats VALUES ('B', 20);
INSERT INTO #cats VALUES ('C', 5);
INSERT INTO #cats VALUES ('D', 2);
INSERT INTO #cats VALUES ('E', 1);

TRANSFORM #top3
FROM #cats
USING TOP_N_OTHERS (
  N = 2,
  VALUE_COL = 'Val',
  CATEGORY_COL = 'Category',
  OTHERS_LABEL = 'All Others'
);
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var top3 = evaluator.Connections["#top3"] as InMemoryDataSource;
        Assert.NotNull(top3);

        var batches = await top3.ReadBatches().ToListAsync();
        var rows = batches.SelectMany(b => b.Rows).ToList();

        // Top 2 are 'B' (20) and 'A' (10). Others are C (5) + D (2) + E (1) = 8.
        Assert.Equal(3, rows.Count);
        Assert.Equal(20m, Convert.ToDecimal(rows.Single(r => r["Category"]?.ToString() == "B")["Val"]));
        Assert.Equal(10m, Convert.ToDecimal(rows.Single(r => r["Category"]?.ToString() == "A")["Val"]));
        Assert.Equal(8m, Convert.ToDecimal(rows.Single(r => r["Category"]?.ToString() == "All Others")["Val"]));
    }

    [Fact]
    public async Task TestTransformPeriodComparison()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
CREATE TABLE #ts (Dt DATE, Val INT);
INSERT INTO #ts VALUES ('2026-01-01', 100);
INSERT INTO #ts VALUES ('2026-01-02', 150);
INSERT INTO #ts VALUES ('2026-01-03', 120);

TRANSFORM #compared
FROM #ts
USING PERIOD_COMPARISON (
  DATE_COL = 'Dt',
  VALUE_COL = 'Val',
  PERIOD = 'DAY'
);
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var compared = evaluator.Connections["#compared"] as InMemoryDataSource;
        Assert.NotNull(compared);

        var batches = await compared.ReadBatches().ToListAsync();
        var rows = batches.SelectMany(b => b.Rows).ToList();

        Assert.Equal(3, rows.Count);

        var r1 = rows.Single(r => AsDate(r["Dt"]) == new DateTime(2026, 1, 1));
        Assert.Null(r1["Val_diff"]);
        Assert.Null(r1["Val_pct"]);

        var r2 = rows.Single(r => AsDate(r["Dt"]) == new DateTime(2026, 1, 2));
        Assert.Equal(50m, Convert.ToDecimal(r2["Val_diff"]));
        Assert.Equal(50m, Convert.ToDecimal(r2["Val_pct"]));

        var r3 = rows.Single(r => AsDate(r["Dt"]) == new DateTime(2026, 1, 3));
        Assert.Equal(-30m, Convert.ToDecimal(r3["Val_diff"]));
        Assert.Equal(-20m, Convert.ToDecimal(r3["Val_pct"]));
    }

    [Fact]
    public async Task TestTransformShareOfTotal()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
CREATE TABLE #items (Item VARCHAR(10), Val INT);
INSERT INTO #items VALUES ('A', 10);
INSERT INTO #items VALUES ('B', 30);

TRANSFORM #shares
FROM #items
USING SHARE_OF_TOTAL (
  VALUE_COL = 'Val'
);
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var shares = evaluator.Connections["#shares"] as InMemoryDataSource;
        Assert.NotNull(shares);

        var batches = await shares.ReadBatches().ToListAsync();
        var rows = batches.SelectMany(b => b.Rows).ToList();

        // Total = 40. A = 10 / 40 = 0.25. B = 30 / 40 = 0.75.
        Assert.Equal(2, rows.Count);
        Assert.Equal(0.25m, Convert.ToDecimal(rows.Single(r => r["Item"]?.ToString() == "A")["Val_share"]));
        Assert.Equal(0.75m, Convert.ToDecimal(rows.Single(r => r["Item"]?.ToString() == "B")["Val_share"]));
    }

    [Fact]
    public async Task TestTransformNormalize()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
CREATE TABLE #metrics (Id INT, Val INT);
INSERT INTO #metrics VALUES (1, 10);
INSERT INTO #metrics VALUES (2, 20);
INSERT INTO #metrics VALUES (3, 30);

TRANSFORM #norm
FROM #metrics
USING NORMALIZE (
  VALUE_COL = 'Val',
  METHOD = 'MIN_MAX'
);
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var norm = evaluator.Connections["#norm"] as InMemoryDataSource;
        Assert.NotNull(norm);

        var batches = await norm.ReadBatches().ToListAsync();
        var rows = batches.SelectMany(b => b.Rows).ToList();

        // Min = 10, Max = 30. range = 20.
        // 10 -> 0.0. 20 -> 0.5. 30 -> 1.0.
        Assert.Equal(3, rows.Count);
        Assert.Equal(0m, Convert.ToDecimal(rows.Single(r => Convert.ToInt32(r["Id"]) == 1)["Val_normalized"]));
        Assert.Equal(0.5m, Convert.ToDecimal(rows.Single(r => Convert.ToInt32(r["Id"]) == 2)["Val_normalized"]));
        Assert.Equal(1m, Convert.ToDecimal(rows.Single(r => Convert.ToInt32(r["Id"]) == 3)["Val_normalized"]));
    }

    [Fact]
    public async Task TestTransformRollingAggregate()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        string script = @"
CREATE TABLE #ts (Seq INT, Val INT);
INSERT INTO #ts VALUES (1, 10);
INSERT INTO #ts VALUES (2, 20);
INSERT INTO #ts VALUES (3, 30);

TRANSFORM #rolling
FROM #ts
USING ROLLING_AGGREGATE (
  VALUE_COL = 'Val',
  ORDER_COL = 'Seq',
  WINDOW_SIZE = 2,
  AGGREGATE = 'AVG'
);
";
        var parsed = new Parser(new Lexer(script).Tokenize()).Parse();
        await evaluator.Evaluate(parsed);

        var rolling = evaluator.Connections["#rolling"] as InMemoryDataSource;
        Assert.NotNull(rolling);

        var batches = await rolling.ReadBatches().ToListAsync();
        var rows = batches.SelectMany(b => b.Rows).ToList();

        // Window size 2 trailing average.
        // Row 1: [10] -> 10.
        // Row 2: [10, 20] -> 15.
        // Row 3: [20, 30] -> 25.
        Assert.Equal(3, rows.Count);
        Assert.Equal(10m, Convert.ToDecimal(rows.Single(r => Convert.ToInt32(r["Seq"]) == 1)["Val_rolling"]));
        Assert.Equal(15m, Convert.ToDecimal(rows.Single(r => Convert.ToInt32(r["Seq"]) == 2)["Val_rolling"]));
        Assert.Equal(25m, Convert.ToDecimal(rows.Single(r => Convert.ToInt32(r["Seq"]) == 3)["Val_rolling"]));
    }

    // A DATE column holds DateOnly; DATETIME holds DateTime.
    private static DateTime AsDate(object? value) => value switch
    {
        DateOnly date => date.ToDateTime(TimeOnly.MinValue),
        _ => Convert.ToDateTime(value).Date
    };

    private static async Task<List<Row>> RunAsync(string script, string table)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());
        return (await evaluator.Connections[table].ReadBatches().ToListAsync()).SelectMany(b => b.Rows).ToList();
    }

    // #417. The page describes 16 August 2026, a Sunday. Each example on it must be the value that the engine returns.
    [Trait("CompatBreak", "0.24")]
    [Fact]
    public async Task Generate_calendar_returns_what_its_page_shows()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "AGENTS.md"))) root = root.Parent;
        var page = await File.ReadAllLinesAsync(Path.Combine(root.FullName, "docs", "reference", "statements", "data-prep.md"));
        var documented = page.SkipWhile(l => !l.StartsWith("### Generated Table Schema")).TakeWhile(l => !l.StartsWith("### Example"))
            .Where(l => l.StartsWith("| `")).Select(l => l.Split('|').Select(c => c.Trim().Trim('`')).ToArray()).ToList();

        var row = Assert.Single(await RunAsync("GENERATE CALENDAR FROM '2026-08-16' TO '2026-08-16' INTO #c;", "#c"));

        Assert.Equal(row.Columns.Keys, documented.Select(d => d[1]));
        foreach (var d in documented.Where(d => d[1] != "relative_days"))
        {
            var actual = row[d[1]] switch
            {
                string text => ("VARCHAR", $"'{text}'"),
                bool bit => ("BIT", bit ? "1" : "0"),
                DateTime date => ("DATE", date.ToString("yyyy-MM-dd")),
                var number => ("INT", number?.ToString()),
            };
            Assert.Equal((d[1], d[2], d[3]), (d[1], actual.Item1, actual.Item2));
        }
    }

    // #415
    [Trait("CompatBreak", "0.24")]
    [Fact]
    public async Task Compare_datasets_reports_a_change_of_case()
    {
        var row = Assert.Single(await RunAsync(@"
            CREATE TABLE #a (id INT, s VARCHAR(5)); INSERT INTO #a VALUES (1, 'b');
            CREATE TABLE #b (id INT, s VARCHAR(5)); INSERT INTO #b VALUES (1, 'B');
            COMPARE DATASETS #a WITH #b KEY (id) INTO #diff;", "#diff"));

        Assert.Equal(("UPDATE", "s", "B", "b"), (row["_change_type"], row["_changed_columns"], row["s_old"], row["s_new"]));
    }

    [Trait("CompatBreak", "0.24")]
    [Theory]
    [InlineData("#a WITH #b")]
    [InlineData("#b WITH #a")]
    public async Task Compare_datasets_refuses_a_key_that_is_there_twice(string datasets)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($@"
            CREATE TABLE #a (id INT, s VARCHAR(5)); INSERT INTO #a VALUES (1, 'x'), (7, 'y'), (7, 'z');
            CREATE TABLE #b (id INT, s VARCHAR(5)); INSERT INTO #b VALUES (1, 'x'), (7, 'y');
            COMPARE DATASETS {datasets} KEY (id) INTO #diff;", "#diff"));

        Assert.Contains("#a has more than one row with the same key (id)", error.Message);
    }

    // The keys of the source stay in memory to find a duplicate, so they count against the limit too.
    [Fact]
    public async Task Compare_datasets_counts_the_keys_of_the_source_against_its_memory_limit()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        const string setup = @"
            SET MAX_GENERATE_ROWS = 40000;
            GENERATE 40000 ROWS INTO #a AS (id = 'SEQUENCE(1,1)');
            CREATE TABLE #b (id INT); INSERT INTO #b VALUES (1);";
        const string script = "COMPARE DATASETS #a WITH #b KEY (id) INTO #diff;";
        await evaluator.Evaluate(new Parser(new Lexer(setup).Tokenize(), setup).Parse());
        evaluator.OperatorMemoryGrantMB = 1;

        var error = await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse()));

        Assert.Contains("while indexing the source dataset", error.Message);
    }
}
