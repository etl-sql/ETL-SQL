using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Parser;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// GitHub #254: SELECT INTO (and the other replacing statements) an EXCEL or AVRO destination failed with
/// "TRUNCATE is not supported", because the destination was emptied before it was written. Both connectors
/// write a non-append result to a staging file and publish it only after the last row, so they replace by
/// staging like FLATFILE and JSON: the statement replaces the file, and a failure or cancellation leaves the
/// previous file as it was. GitHub #260: PARQUET and XML, which used to be emptied first, behave the same way.
/// </summary>
public sealed class StagedFileDestinationReplacementTests : IDisposable
{
    private readonly string _root;

    public StagedFileDestinationReplacementTests()
    {
        _root = Path.GetFullPath($"xar_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        File.WriteAllText(P("src.csv"), "a,b\n1,x\n2,y\n3,z\n");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    public static TheoryData<string> Formats => new() { "EXCEL", "AVRO", "PARQUET", "XML" };

    private string P(string name) => Path.Combine(_root, name).Replace('\\', '/');

    private static string Extension(string format) => format == "EXCEL" ? "xlsx" : format.ToLowerInvariant();

    private string Connections(string format) => $"""
        CREATE CONNECTION s AS FLATFILE(PATH='{P("src.csv")}');
        CREATE CONNECTION m AS FLATFILE(PATH='{P("missing.csv")}');
        CREATE CONNECTION d AS {format}(PATH='{P("dest." + Extension(format))}');
        CREATE CONNECTION lite AS SQLITE(DATABASE='{P("lite.db")}');
        CREATE TABLE #a (a VARCHAR(10), b VARCHAR(10));
        INSERT INTO #a VALUES ('1', 'x'), ('9', 'w');
        """;

    /// <summary>Writes the previous contents (two "keep" rows) through the connector and returns the file's bytes.</summary>
    private async Task<byte[]> Seed(string format)
    {
        File.Delete(P("dest." + Extension(format)));
        var (_, error) = await Run(Connections(format) +
            "CREATE TABLE #old (a VARCHAR(10), b VARCHAR(10));\nINSERT INTO #old VALUES ('7', 'keep'), ('8', 'keep');\nINSERT INTO d SELECT a, b FROM #old;");
        Assert.Null(error);
        return File.ReadAllBytes(P("dest." + Extension(format)));
    }

    // ---- replacing routes ---------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Formats))]
    [Trait("CompatBreak", "0.25")]
    public async Task CalendarReplacesLegacyHeadersWithCanonicalColumns(string format)
    {
        await Seed(format);
        var (_, seedError) = await Run(Connections(format) + "SELECT a AS DateKey, b AS DayName INTO d FROM s;");
        Assert.Null(seedError);
        var (ev, error) = await Run(Connections(format) + "GENERATE CALENDAR FROM '2026-01-01' TO '2026-01-04' INTO d;", batchSize: 2);
        Assert.Null(error);
        var batches = await ev.Connections["d"].ReadBatches().ToListAsync();
        Assert.Equal(4, batches.Sum(b => b.Rows.Count));
        var expected = ETL_SQL.Tests.Statements.ProductivityStatementTests.CalendarColumns;
        if (format == "XML")
        {
            // XML discovery sorts names. Check physical order separately.
            var xml = System.Xml.Linq.XDocument.Load(P("dest." + Extension(format)));
            Assert.Equal(expected, xml.Descendants("row").First().Elements().Select(e => e.Name.LocalName));
            Assert.Equal(expected.Order(StringComparer.OrdinalIgnoreCase), batches.First().ColumnNames);
        }
        else Assert.Equal(expected, batches.First().ColumnNames);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    [Trait("CompatBreak", "0.24")]
    public async Task SelectInto_ReplacesTheFile_WithTheQuerysRowsAndColumns(string format)
    {
        await Seed(format);

        var (ev, error) = await Run(Connections(format) + "SELECT a, b INTO d FROM s;");
        Assert.Null(error);
        Assert.Equal(new[] { "1:x", "2:y", "3:z" }, await Rows(ev, "SELECT a, b FROM d ORDER BY a;", "a", "b"));

        // A different column set replaces the old one, as for FLATFILE (#181 F-1).
        (ev, error) = await Run(Connections(format) + "SELECT b AS z INTO d FROM s;");
        Assert.Null(error);
        Assert.Equal(new[] { "x", "y", "z" }, await Rows(ev, "SELECT z FROM d ORDER BY z;", "z"));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task EveryReplacingRoute_ReplacesTheFile(string format)
    {
        foreach (var (statement, expected) in new[]
        {
            ("GENERATE 3 ROWS INTO d AS (id = 'SEQUENCE(1,1)');", 3),
            ("GENERATE CALENDAR FROM '2026-01-01' TO '2026-01-04' INTO d;", 4),
            ("COMPARE DATASETS s WITH #a KEY (a) INTO d;", 3),
            ("TRANSFORM d FROM s USING CLEAN (COLS = 'b', RULES = 'TRIM');", 3),
            ("EXEC ('SELECT 1 AS a, ''x'' AS b UNION ALL SELECT 2, ''y''') AT lite INTO d;", 2),
            ("EXECUTE lite INTO d BEGIN SELECT 1 AS a, 'x' AS b UNION ALL SELECT 2, 'y'; END;", 2),
            ("DELETE FROM #a OUTPUT DELETED.a, DELETED.b INTO d;", 2),
        })
        {
            await Seed(format);

            var (ev, error) = await Run(Connections(format) + statement);

            Assert.True(error is null, $"{statement}: {error}");
            Assert.Equal(expected, await Count(ev));
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task AnEmptyResult_ReplacesTheFileWithNoRows(string format)
    {
        await Seed(format);

        var (ev, error) = await Run(Connections(format) + "SELECT a, b INTO d FROM s WHERE a = 'none';");

        Assert.Null(error);
        Assert.Equal(0, await Count(ev));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task AQueryCanReadTheFileItReplaces(string format)
    {
        await Seed(format);

        var (ev, error) = await Run(Connections(format) + "SELECT a, b INTO d FROM d WHERE a = '8';", batchSize: 1);

        Assert.Null(error);
        Assert.Equal(new[] { "8:keep" }, await Rows(ev, "SELECT a, b FROM d;", "a", "b"));
    }

    [Theory]
    [InlineData("(1, NULL), (2, 2.5)", null)] // the first batch holds no value to take a type from
    [InlineData("(1, 1), (2, 2.5)", "1")]   // a whole number first, then a fraction
    public async Task AReplacedParquetColumn_KeepsItsNumericType_WhenTheFirstBatchCannotSettleIt(string values, string? first)
    {
        var setup = $"""
            CREATE CONNECTION d AS PARQUET(PATH='{P("dest.parquet")}');
            CREATE TABLE #old (id INT, v DECIMAL(10,2));
            INSERT INTO #old VALUES (1, 1.5);
            INSERT INTO d SELECT id, v FROM #old;
            """;
        var source = new TypedSource(values);

        var (ev, error) = await Run(setup + "SELECT id, v INTO d FROM typed;", batchSize: 1, e => e.Connections["typed"] = source);

        Assert.Null(error);
        var stored = (await ev.ExecuteQuery(Parse("SELECT v FROM d ORDER BY id;").Statements[0]).ToListAsync())
            .SelectMany(t => t.Rows).Select(r => r["v"]).ToArray();
        Assert.Equal(first is null ? null : (object)decimal.Parse(first, System.Globalization.CultureInfo.InvariantCulture), stored[0]);
        Assert.Equal(2.5m, stored[1]); // a decimal, not the text "2.5"
    }

    public static TheoryData<object?[], object[]?> ReplacementsOfADoubleColumn => new()
    {
        // The new rows, and what the file must hold afterwards; null when the write must be refused.
        { [9007199254740993L], [9007199254740993L] },         // no DOUBLE holds this whole number
        { [0.12345678901234567m], [0.12345678901234567m] },   // nor this many digits
        { [5L, 2.5m], [5.0, 2.5] },                           // these fit, so the column stays DOUBLE
        { [null, 2.5m], [2.5] },
        { [5L, 9007199254740993L], null },                    // the column is settled before the second batch arrives
        { [null, 9007199254740993L], null },
        { [null, 0.12345678901234567m], null },
    };

    [Theory]
    [MemberData(nameof(ReplacementsOfADoubleColumn))]
    public async Task ReplacingAParquetDoubleColumn_NeverRoundsAValue(object?[] values, object[]? expected)
    {
        var (ev, _) = await Run($"CREATE CONNECTION d AS PARQUET(PATH='{P("dest.parquet")}');");
        async Task Write(object?[] rows) => await ev.Connections["d"].WriteBatches(rows.Select(v =>
        {
            var batch = new ETL_SQL.Data.DataTable();
            batch.SetColumns(["id"]);
            batch.Rows.Add(new ETL_SQL.Data.Row(batch.Schema, [v]));
            return batch;
        }).ToAsyncEnumerable());
        async Task<object?[]> Read() => (await ev.Connections["d"].ReadBatches().ToListAsync()).SelectMany(t => t.Rows).Select(r => r["id"]).ToArray();

        // A new file has no old type to follow.
        await Write([9007199254740993L]);
        Assert.Equal(9007199254740993L, Assert.Single(await Read()));

        File.Delete(P("dest.parquet"));
        await Write([1.25]);
        var before = File.ReadAllBytes(P("dest.parquet"));

        var error = await Record.ExceptionAsync(() => Write(values));

        if (expected is null)
        {
            Assert.Contains("'id'", Assert.IsAssignableFrom<Exception>(error).Message);
            Assert.Equal(before, File.ReadAllBytes(P("dest.parquet")));
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(expected, (await Read()).Where(v => v is not null));
        }
    }

    [Fact]
    public async Task AnUnreadableParquetFile_CanStillBeOverwritten()
    {
        File.WriteAllText(P("dest.parquet"), "not a parquet file");

        var (ev, error) = await Run(Connections("PARQUET") + "SELECT a, b INTO d FROM s;");

        Assert.Null(error);
        Assert.Equal(3, await Count(ev));
    }

    [Theory]
    [InlineData("PARQUET")]
    [InlineData("AVRO")] // it used to keep the old rows
    public async Task AWriteWithNoBatches_PublishesAnEmptyFile_AndAnAppendLeavesTheRows(string format)
    {
        await Seed(format);
        var (ev, error) = await Run(Connections(format));
        Assert.Null(error);

        await ev.Connections["d"].WriteBatches(AsyncEnumerable.Empty<ETL_SQL.Data.DataTable>(), append: true);
        Assert.Equal(2, await Count(ev));

        await ev.Connections["d"].WriteBatches(AsyncEnumerable.Empty<ETL_SQL.Data.DataTable>());
        Assert.Equal(0, await Count(ev));
        Assert.Equal(new[] { "a", "b" }, await ev.Connections["d"].GetColumnsAsync());
    }

    // ---- where the new file is built ---------------------------------------------------------------

    /// <summary>
    /// In another folder the final move can be a copy, which a crash leaves half done. The plain content of an
    /// encrypted file must not lie beside it, not even while it is written.
    /// </summary>
    [Theory]
    [InlineData("FLATFILE", false)]
    [InlineData("JSON", false)]
    [InlineData("XML", false)]
    [InlineData("AVRO", false)]
    [InlineData("PARQUET", false)]
    [InlineData("FLATFILE", true)]
    [InlineData("JSON", true)]
    [InlineData("XML", true)]
    [InlineData("AVRO", true)]
    [InlineData("PARQUET", true)]
    [Trait("CompatBreak", "0.24")]
    public async Task TheNewFileIsBuiltBesideTheTarget_ButItsPlainContentIsNot_WhenItIsEncrypted(string format, bool encrypted)
    {
        var extension = format == "FLATFILE" ? "csv" : format.ToLowerInvariant();
        var options = (encrypted ? ", ENCRYPT='PASSWORD', PASSWORD='pw'" : "")
            + (format == "AVRO" ? "" : $", TRANSACTIONAL={(encrypted ? "ON" : "OFF")}"); // ON used to put the plain content beside the target
        var (ev, error) = await Run($"CREATE CONNECTION d AS {format}(PATH='{P("out." + extension)}'{options});");
        Assert.Null(error);
        List<string?> during = [];
        async IAsyncEnumerable<ETL_SQL.Data.DataTable> LookAfterTheFirstBatch()
        {
            await foreach (var batch in new ScriptedSource(fail: true).ReadBatches().Take(2))
            {
                during = Directory.EnumerateFiles(_root).Select(Path.GetFileName).Where(n => n != "src.csv").ToList();
                yield return batch;
            }
        }

        await ev.Connections["d"].WriteBatches(LookAfterTheFirstBatch(), append: false);

        if (encrypted) Assert.Empty(during);
        else Assert.Contains(".etl-stage-", Assert.Single(during));
        Assert.Equal(2, Directory.EnumerateFiles(_root).Count()); // the source and the result; no staging file left
        Assert.Equal(2, await Count(ev));
    }

    // ---- a failed or cancelled replacement leaves the previous file -------------------------------

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task AMissingSource_LeavesTheFileUnchanged(string format)
    {
        var before = await Seed(format);

        var (_, error) = await Run(Connections(format) + "SELECT a, b INTO d FROM m;");

        Assert.Contains("missing.csv", Assert.IsAssignableFrom<Exception>(error).Message);
        Assert.Equal(before, File.ReadAllBytes(P("dest." + Extension(format))));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task ASourceThatFailsAfterRows_LeavesTheFileUnchanged(string format)
    {
        var before = await Seed(format);

        var (_, error) = await Run(Connections(format) + "SELECT a, b INTO d FROM scripted;", batchSize: 1,
            ev => ev.Connections["scripted"] = new ScriptedSource(fail: true));

        Assert.Contains(ScriptedSource.FailureMessage, Assert.IsAssignableFrom<Exception>(error).ToString());
        Assert.Equal(before, File.ReadAllBytes(P("dest." + Extension(format))));
        Assert.Equal(new[] { "dest." + Extension(format), "src.csv" }, Directory.EnumerateFiles(_root).Select(Path.GetFileName).Order()); // no staging file left
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task ACancelledReplacement_LeavesTheFileUnchanged(string format)
    {
        var before = await Seed(format);
        var source = new ScriptedSource(fail: false);
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<ETL_SQL.Engine.Evaluator>();
        evaluator.BatchSize = 1;
        await evaluator.Evaluate(Parse(Connections(format)));
        evaluator.Connections["scripted"] = source;
        using var cts = new CancellationTokenSource();

        var run = Record.ExceptionAsync(() => evaluator.Evaluate(Parse("SELECT a, b INTO d FROM scripted;"), cts.Token));
        await source.Waiting.Task.WaitAsync(TimeSpan.FromMinutes(1));
        await cts.CancelAsync();

        Assert.IsAssignableFrom<OperationCanceledException>(await run);
        Assert.Equal(before, File.ReadAllBytes(P("dest." + Extension(format))));
    }

    [Fact]
    public async Task Excel_ReplacingOneSheet_KeepsTheWorkbooksOtherSheets()
    {
        var sql = $"""
            CREATE CONNECTION s AS FLATFILE(PATH='{P("src.csv")}');
            CREATE CONNECTION other AS EXCEL(PATH='{P("book.xlsx")}', SHEET='other');
            CREATE CONNECTION data AS EXCEL(PATH='{P("book.xlsx")}', SHEET='data');
            CREATE TABLE #o (k VARCHAR(10));
            INSERT INTO #o VALUES ('kept');
            INSERT INTO other SELECT k FROM #o;
            SELECT a, b INTO data FROM s;
            SELECT b AS z INTO data FROM s;
            """;

        var (ev, error) = await Run(sql);

        Assert.Null(error);
        Assert.Equal(new[] { "kept" }, await Rows(ev, "SELECT k FROM other;", "k"));
        Assert.Equal(new[] { "x", "y", "z" }, await Rows(ev, "SELECT z FROM data ORDER BY z;", "z"));
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task<int> Count(ETL_SQL.Engine.Evaluator ev)
    {
        var rows = await ev.ExecuteQuery(Parse("SELECT COUNT(*) AS n FROM d;").Statements[0]).ToListAsync();
        return Convert.ToInt32(rows.SelectMany(t => t.Rows).Single()["n"]);
    }

    private static async Task<string[]> Rows(ETL_SQL.Engine.Evaluator ev, string query, params string[] columns)
    {
        var tables = await ev.ExecuteQuery(Parse(query).Statements[0]).ToListAsync();
        return tables.SelectMany(t => t.Rows)
            .Select(r => string.Join(":", columns.Select(c => Convert.ToString(r[c], System.Globalization.CultureInfo.InvariantCulture))))
            .ToArray();
    }

    private static async Task<(ETL_SQL.Engine.Evaluator Evaluator, Exception? Error)> Run(
        string sql, int batchSize = 10000, Action<ETL_SQL.Engine.Evaluator>? setup = null)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<ETL_SQL.Engine.Evaluator>();
        evaluator.BatchSize = batchSize;
        setup?.Invoke(evaluator);
        try
        {
            await evaluator.Evaluate(Parse(sql));
            return (evaluator, null);
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            return (evaluator, ex);
        }
    }

    /// <summary>Yields each "(id, v)" pair as its own batch; v is a CLR int, decimal or null.</summary>
    private sealed class TypedSource(string values) : ETL_SQL.Data.IDataSource
    {
        public string Path => "";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "TYPED_TEST";

        public async IAsyncEnumerable<ETL_SQL.Data.DataTable> ReadBatches(int batchSize = 10000)
        {
            foreach (var pair in values.Trim('(', ')').Split("), ("))
            {
                var parts = pair.Split(", ");
                var batch = new ETL_SQL.Data.DataTable();
                batch.SetColumns(["id", "v"]);
                var row = batch.NewRow();
                row["id"] = int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
                row["v"] = parts[1] == "NULL" ? null
                    : parts[1].Contains('.') ? decimal.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)
                    : int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
                await batch.AddRowAsync(row);
                yield return batch;
            }
        }

        public Task WriteBatches(IAsyncEnumerable<ETL_SQL.Data.DataTable> batches, bool append = false) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["id", "v"]);
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public ETL_SQL.Data.IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Yields two one-row batches, then fails or signals <see cref="Waiting"/> and waits until cancelled.</summary>
    private sealed class ScriptedSource(bool fail) : ETL_SQL.Data.IDataSource
    {
        public const string FailureMessage = "scripted source broke after two rows";

        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Path => "";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "SCRIPTED_TEST";

        public IAsyncEnumerable<ETL_SQL.Data.DataTable> ReadBatches(int batchSize = 10000) => ReadBatches(batchSize, CancellationToken.None);

        public async IAsyncEnumerable<ETL_SQL.Data.DataTable> ReadBatches(int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var (a, b) in new[] { ("1", "x"), ("2", "y") })
            {
                var batch = new ETL_SQL.Data.DataTable();
                batch.SetColumns(["a", "b"]);
                var row = batch.NewRow();
                row["a"] = a;
                row["b"] = b;
                await batch.AddRowAsync(row);
                yield return batch;
            }
            if (fail) throw new InvalidOperationException(FailureMessage);
            Waiting.TrySetResult();
            await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
        }

        public Task WriteBatches(IAsyncEnumerable<ETL_SQL.Data.DataTable> batches, bool append = false) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["a", "b"]);
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public ETL_SQL.Data.IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
