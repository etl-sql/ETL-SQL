using System.Runtime.CompilerServices;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>
/// The dimension is the only copy of its history. A load that can't keep it exact changes nothing
/// (#567, #568, #569), and a load into a database table never undoes another session's change (#587).
/// </summary>
public sealed class TransformScd2HistoryTests
{
    private const string Dimension = """
        CREATE TABLE #dim (id INT, tier VARCHAR(10), amt DECIMAL(18,4), seen DATETIME, effective_from DATE, effective_to DATE, is_current INT);
        INSERT INTO #dim VALUES
          (1,'A',12.3456,'2025-01-01 13:45:10','2025-01-01','2025-06-01',0),
          (1,'B',45.6789,'2025-01-01 13:45:10','2025-06-01',NULL,1),
          (2,'C',99.9999,'2025-01-01 13:45:10','2025-01-01',NULL,1);

        """;

    private const string DimensionRows =
        "1|A|12.3456|2025-01-01 13:45:10|2025-01-01|2025-06-01|0; 1|B|45.6789|2025-01-01 13:45:10|2025-06-01||1; 2|C|99.9999|2025-01-01 13:45:10|2025-01-01||1";

    private static string Load(string date, string source = "#snap", string more = "") =>
        $"TRANSFORM #dim FROM {source} USING SCD2 (KEY_COLS='id', TRACK_COLS='tier', EFFECTIVE_DATE='{date}'{more});\n";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyHistory_UsesExistingTrioOnlyWhenComplete(bool complete)
    {
        await using var ev = NewEvaluator(true);
        var legacy = Dimension.Replace("effective_from", "EffectiveFrom").Replace("effective_to", "EffectiveTo");
        if (complete) legacy = legacy.Replace("is_current", "IsCurrent");
        await RunAsync(ev, legacy + "CREATE TABLE #snap (id INT, tier VARCHAR(10), amt DECIMAL(18,4), seen DATETIME); INSERT INTO #snap VALUES (1,'D',10,'2026-01-01');");
        if (complete)
            await RunAsync(ev, Load("2026-01-01"));
        else
            Assert.Contains("EFFECTIVE_FROM_COL", (await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(ev, Load("2026-01-01")))).Message);

        await RunAsync(ev, "SELECT * FROM #dim ORDER BY id, EffectiveFrom;");
        Assert.Equal(complete ? 4 : 3, ev.LastResult!.Rows.Count);
        Assert.Equal("EffectiveFrom", ev.LastResult.ColumnNames[4]);
        Assert.Equal(complete ? "D" : "C", ev.LastResult.Rows[2]["tier"]);
    }

    private static Evaluator NewEvaluator(bool byRow)
    {
        var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.IsPersistentSession = byRow;
        return ev;
    }

    private static Task RunAsync(Evaluator ev, string sql) => ev.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());

    private static async Task<string> RowsAsync(Evaluator ev, string table = "#dim")
    {
        await RunAsync(ev, $"SELECT * FROM {table} ORDER BY id, effective_from, is_current;");
        var result = ev.LastResult!;
        return string.Join("; ", result.Rows.Select(row =>
            string.Join("|", result.ColumnNames.Select(c => TypeConverter.ToInvariantText(row[c])))));
    }

    /// <summary>A temp table is stored by row or by column. Both must behave the same.</summary>
    [Theory]
    [InlineData(true, "(1,'B',45,'2025-01-01')")]
    [InlineData(false, "(1,'B',45,'2025-01-01')")]
    [InlineData(true, "")]
    [InlineData(false, "")]
    [Trait("CompatBreak", "0.24")]
    public async Task ANarrowerSnapshot_KeepsTheHistoryExact(bool byRow, string row)
    {
        await using var ev = NewEvaluator(byRow);
        await RunAsync(ev, Dimension + "CREATE TABLE #snap (id INT, tier VARCHAR(10), amt INT, seen DATE);"
            + (row.Length == 0 ? "" : $"INSERT INTO #snap VALUES {row};") + Load("2026-01-01"));
        Assert.Equal(DimensionRows, await RowsAsync(ev));

        // The next load meets the same column types.
        await RunAsync(ev, "INSERT INTO #dim VALUES (3,'D',1.2345,'2025-01-01 13:45:10','2025-01-01',NULL,1);");
        Assert.EndsWith("3|D|1.2345|2025-01-01 13:45:10|2025-01-01||1", await RowsAsync(ev));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("CompatBreak", "0.24")]
    public async Task ASnapshotValue_TakesTheTypeOfTheDimension_AndIsNotAChangeEachTime(bool byRow)
    {
        await using var ev = NewEvaluator(byRow);
        await RunAsync(ev, """
            CREATE TABLE #dim (id INT, amt DECIMAL(10,2), effective_from DATE, effective_to DATE, is_current BOOLEAN);
            INSERT INTO #dim VALUES (1, 1.50, '2025-01-01', NULL, TRUE);
            CREATE TABLE #snap (id VARCHAR(5), amt DECIMAL(18,6));
            INSERT INTO #snap VALUES ('01', 2.123456);
            TRANSFORM #dim FROM #snap USING SCD2 (KEY_COLS='id', TRACK_COLS='amt', EFFECTIVE_DATE='2026-01-01');
            """);
        const string loaded = "1|1.50|2025-01-01|2026-01-01|False; 1|2.12|2026-01-01||True";
        Assert.Equal(loaded, await RowsAsync(ev));
        await RunAsync(ev, "TRANSFORM #dim FROM #snap USING SCD2 (KEY_COLS='id', TRACK_COLS='amt', EFFECTIVE_DATE='2026-02-01');");
        Assert.Equal(loaded, await RowsAsync(ev));
    }

    [Theory]
    [InlineData(true, "")]
    [InlineData(false, "")]
    [InlineData(true, "SET SKIP_ERROR ON;")]
    [InlineData(false, "SET SKIP_ERROR ON;")]
    [Trait("CompatBreak", "0.24")]
    public async Task ASnapshotValueThatDoesNotFit_NamesTheColumn_AndChangesNothing(bool byRow, string setting)
    {
        foreach (var (columns, values, column) in new[]
        {
            ("amt VARCHAR(20), seen DATE", "'many', '2025-01-01'", "amt"),
            ("amt INT, seen VARCHAR(20)", "1, 'yesterday-ish'", "seen"),
        })
        {
            await using var ev = NewEvaluator(byRow);
            await RunAsync(ev, Dimension + $"CREATE TABLE #snap (id INT, tier VARCHAR(10), {columns}); INSERT INTO #snap VALUES (1,'Z',{values});" + setting);
            var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(ev, Load("2026-01-01")));
            Assert.Contains($"'{column}'", error.Message);
            Assert.Equal(DimensionRows, await RowsAsync(ev));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TextLongerThanTheDimensionsColumn_NamesTheColumn_AndChangesNothing(bool byRow)
    {
        await using var ev = NewEvaluator(byRow);
        await RunAsync(ev, Dimension + "CREATE TABLE #snap (id INT, tier VARCHAR(50), amt INT, seen DATE); INSERT INTO #snap VALUES (1,'a tier with a long name',1,'2025-01-01');");
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(ev, Load("2026-01-01")));
        Assert.Contains("'tier'", error.Message);
        Assert.Equal(DimensionRows, await RowsAsync(ev));
    }

    [Theory]
    [InlineData("(1,'C',1,'2025-01-01')", "2025-05-31")]
    [InlineData("(3,'new',1,'2025-01-01')", "2024-12-31")]
    [Trait("CompatBreak", "0.24")]
    public async Task ALateDate_IsRefused_AndChangesNothing(string row, string date)
    {
        await using var ev = NewEvaluator(byRow: false);
        // Key 3 has closed versions only.
        await RunAsync(ev, Dimension + "INSERT INTO #dim VALUES (3,'old',1,'2025-01-01','2024-06-01','2025-01-01',0);"
            + $"CREATE TABLE #snap (id INT, tier VARCHAR(10), amt INT, seen DATE); INSERT INTO #snap VALUES {row};");
        var before = await RowsAsync(ev);
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(ev, Load(date)));
        Assert.Contains("EFFECTIVE_DATE", error.Message);
        Assert.Contains("a changed key (id)", error.Message);
        Assert.Equal(before, await RowsAsync(ev));
    }

    [Fact]
    public async Task ALateDate_IsAccepted_WhenNoKeyChanges()
    {
        await using var ev = NewEvaluator(byRow: false);
        await RunAsync(ev, Dimension + "CREATE TABLE #snap (id INT, tier VARCHAR(10), amt INT, seen DATE); INSERT INTO #snap VALUES (1,'B',1,'2025-01-01');" + Load("2024-01-01"));
        Assert.Equal(DimensionRows, await RowsAsync(ev));
    }

    /// <summary>The documented rule: the first version of the day stays, with an end equal to its start.</summary>
    [Fact]
    public async Task ASecondChangeOnTheSameDay_KeepsTheFirstOneWithZeroLength()
    {
        await using var ev = NewEvaluator(byRow: false);
        await RunAsync(ev, """
            CREATE TABLE #a (id INT, tier VARCHAR(10)); INSERT INTO #a VALUES (1,'A');
            CREATE TABLE #b (id INT, tier VARCHAR(10)); INSERT INTO #b VALUES (1,'B');
            """ + Load("2026-01-01", "#a") + Load("2026-01-01", "#b"));
        Assert.Equal("1|A|2026-01-01|2026-01-01|0; 1|B|2026-01-01||1", await RowsAsync(ev));
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task ATimeInTheDate_IsKeptOrRefused()
    {
        await using var ev = NewEvaluator(byRow: false);
        await RunAsync(ev, "CREATE TABLE #snap (id INT, tier VARCHAR(10)); INSERT INTO #snap VALUES (1,'A');");
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(ev, Load("2026-02-01 13:45:00")));
        Assert.Contains("'effective_from'", error.Message);
        Assert.False(ev.Connections.ContainsKey("#dim"));

        await RunAsync(ev, "CREATE TABLE #dim (id INT, tier VARCHAR(10), effective_from DATETIME, effective_to DATETIME, is_current INT);"
            + Load("2026-02-01 13:45:00") + "UPDATE #snap SET tier = 'B';" + Load("2026-02-01 14:00:00"));
        Assert.Equal("1|A|2026-02-01 13:45:00|2026-02-01 14:00:00|0; 1|B|2026-02-01 14:00:00||1", await RowsAsync(ev));
    }

    [Theory]
    [InlineData("(1,'platinum')")]
    [InlineData("(2,'other key')")]
    [Trait("CompatBreak", "0.24")]
    public async Task SeveralCurrentRowsForAKey_AreRefused(string row)
    {
        await using var ev = NewEvaluator(byRow: false);
        await RunAsync(ev, $"""
            CREATE TABLE #dim (id INT, tier VARCHAR(20), effective_from DATE, effective_to DATE, is_current INT);
            INSERT INTO #dim VALUES (1,'gold','2025-01-01',NULL,1),(1,'silver','2025-06-01',NULL,1);
            CREATE TABLE #snap (id INT, tier VARCHAR(20)); INSERT INTO #snap VALUES {row};
            """);
        var before = await RowsAsync(ev);
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(ev, Load("2026-02-01")));
        Assert.Contains("more than one current row for a key (id)", error.Message);
        Assert.Equal(before, await RowsAsync(ev));
    }

    [Fact]
    public async Task ADimensionWithOtherColumnNames_SaysWhichOptionsToSet()
    {
        await using var ev = NewEvaluator(byRow: false);
        await RunAsync(ev, Dimension + "CREATE TABLE #snap (id INT, tier VARCHAR(10), amt INT, seen DATE);");
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(ev, Load("2026-01-01", more: ", IS_CURRENT_COL='active'")));
        Assert.Contains("IS_CURRENT_COL", error.Message);
        Assert.Equal(DimensionRows, await RowsAsync(ev));
    }

    [Theory]
    [InlineData("TRANSFORM db.dim FROM #snap USING SCD2 (KEY_COLS='id', TRACK_COLS='tier', EFFECTIVE_DATE='2026-01-01');", "1|A|2025-01-01|2026-01-01|0; 1|B|2026-01-01||1; 2|C|2025-01-01||1")]
    [InlineData("TRANSFORM db.dim USING DEDUPLICATE (KEY_COLS='id');", "1|A|2025-01-01||1; 2|C|2025-01-01||1")]
    [InlineData("TRANSFORM db.dim FROM db.DIM USING DEDUPLICATE (KEY_COLS='id');", "1|A|2025-01-01||1; 2|C|2025-01-01||1")]
    [Trait("CompatBreak", "0.24")]
    public async Task ATableThatAnotherSessionChanged_IsNotWrittenBack(string statement, string expected)
    {
        foreach (var changes in new[] { true, false })
        {
            await using var ev = NewEvaluator(byRow: true);
            await RunAsync(ev, """
                CREATE TABLE #snap (id INT, tier VARCHAR(10)); INSERT INTO #snap VALUES (1,'B');
                CREATE TABLE #store (id INT, tier VARCHAR(10), effective_from DATE, effective_to DATE, is_current INT);
                INSERT INTO #store VALUES (1,'A','2025-01-01',NULL,1),(2,'C','2025-01-01',NULL,1);
                """);
            var store = (InMemoryDataSource)ev.Connections["#store"];
            ev.Connections["db"] = new SharedTable(store, changes);
            var error = await Record.ExceptionAsync(() => RunAsync(ev, statement));
            if (changes) Assert.Contains("DESTINATION_CHANGED", $"{error}");
            else Assert.Null(error);
            Assert.Equal(changes ? "1|A|2025-01-01||1; 2|C|2025-01-01||1; 9|other|2025-01-01||1" : expected, await RowsAsync(ev, "#store"));
        }
    }

    /// <summary>A database table that another session adds a row to, right after a statement has read it.</summary>
    private sealed class SharedTable(InMemoryDataSource rows, bool changes) : ICheckedReplacement
    {
        private bool _changed = !changes;
        public string Path => "db";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "SHARED";
        public WriteContract Writes => new(ReplaceMethod.Transaction, ChangeMethod.CheckedRewrite);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => ReadBatches(batchSize, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var batch in rows.ReadBatches(batchSize).WithCancellation(cancellationToken)) yield return batch;
            if (_changed) yield break;
            _changed = true;
            var added = new DataTable();
            added.SetColumns(await rows.GetColumnsAsync());
            added.Rows.Add(new Row(added.Schema, [9, "other", new DateOnly(2025, 1, 1), null, 1]));
            await rows.WriteBatches(new[] { added }.ToAsyncEnumerable(), append: true);
        }

        public async Task<WriteResult> ReplaceAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck check, CancellationToken cancellationToken)
        {
            await check(rows.ReadBatches(), cancellationToken);
            await rows.WriteBatches(batches, append: false);
            return WriteResult.NotStated;
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => rows.WriteBatches(batches, append);
        public Task<IEnumerable<string>> GetColumnsAsync() => rows.GetColumnsAsync();
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
