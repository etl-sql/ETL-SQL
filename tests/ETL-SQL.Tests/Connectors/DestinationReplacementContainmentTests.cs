using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// #234 v0.24.0 containment. C-1: a staged file destination (FLATFILE, JSON) keeps its old contents until a
/// replacing statement has written its whole result, on every replacement route. C-2: a source file is acquired before
/// any destination is emptied. SELECT INTO is covered by <see cref="FileSourceAcquisitionTests"/>.
/// </summary>
public sealed class DestinationReplacementContainmentTests : IDisposable
{
    private const string Old = "a,b\n7,keep\n8,keep\n";
    private readonly string _root;

    public DestinationReplacementContainmentTests()
    {
        _root = Path.GetFullPath($"drc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        File.WriteAllText(P("src.csv"), "a,b\n1,x\n2,y\n3,z\n");
        File.WriteAllText(P("bad.json"), "");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools(); // the EXEC tests' database stays open in the pool
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string P(string name) => Path.Combine(_root, name);

    private string Connections => $"""
        CREATE CONNECTION s AS FLATFILE(PATH='{P("src.csv")}');
        CREATE CONNECTION m AS FLATFILE(PATH='{P("missing.csv")}');
        CREATE CONNECTION bad AS JSON(PATH='{P("bad.json")}');
        CREATE CONNECTION d AS FLATFILE(PATH='{P("dest.csv")}');
        CREATE TABLE #a (a VARCHAR(10), b VARCHAR(10));
        INSERT INTO #a VALUES ('1', 'x'), ('9', 'w');
        """;

    // ---- C-1/C-2: a failing source leaves a staged destination as it was --------------------------------------

    [Theory]
    [InlineData("COMPARE DATASETS m WITH #a KEY (a) INTO d;", "missing.csv")]
    [InlineData("COMPARE DATASETS #a WITH m KEY (a) INTO d;", "missing.csv")]
    [InlineData("COMPARE DATASETS bad WITH #a KEY (a) INTO d;", null)]
    [InlineData("TRANSFORM d FROM m USING CLEAN (COLS = 'b', RULES = 'TRIM');", "missing.csv")]
    [InlineData("TRANSFORM d FROM bad USING CLEAN (COLS = 'b', RULES = 'TRIM');", null)]
    [InlineData("TRANSFORM d FROM m USING DEDUPLICATE (KEY_COLS = 'a');", "missing.csv")]
    public async Task AFailingSourceLeavesAStagedDestinationUntouched(string statement, string? named)
    {
        File.WriteAllText(P("dest.csv"), Old);

        var (_, error) = await Run(Connections + statement);

        Assert.NotNull(error);
        if (named != null) Assert.Contains(named, error!.Message);
        Assert.Equal(Old, Read("dest.csv"));
    }

    [Theory]
    [InlineData("TRANSFORM d FROM torn USING CLEAN (COLS = 'b', RULES = 'TRIM');")]
    [InlineData("COMPARE DATASETS torn WITH #a KEY (a) INTO d;")]
    public async Task ASourceThatFailsAfterRowsWereWrittenLeavesAStagedDestinationUntouched(string statement)
    {
        // Batch size 1: the first rows are written before the torn tail fails. Writing batch by batch would have
        // published them and lost the old rows; the staged write is abandoned instead.
        File.WriteAllText(P("dest.csv"), Old);

        var (_, error) = await Run(Connections + statement, batchSize: 1, ev => ev.Connections["torn"] = new TornSource());

        Assert.NotNull(error);
        Assert.Equal(Old, Read("dest.csv"));
    }

    [Theory]
    [InlineData("COMPARE DATASETS m WITH #a KEY (a) INTO #t;")]
    [InlineData("TRANSFORM #t FROM m USING CLEAN (COLS = 'b', RULES = 'TRIM');")]
    public async Task AMissingSourceLeavesAnExistingTempTableUntouched(string statement)
    {
        // #t is emptied before it is written, so only acquiring the source first keeps its rows (C-2).
        var (evaluator, error) = await Run(Connections +
            "CREATE TABLE #t (a VARCHAR(10), b VARCHAR(10)); INSERT INTO #t VALUES ('7', 'keep');" + statement);

        Assert.Contains("missing.csv", Assert.IsAssignableFrom<ExecutionException>(error).Message);
        var rows = 0;
        await foreach (var batch in evaluator.Connections["#t"].ReadBatches(100)) rows += batch.Rows.Count;
        Assert.Equal(1, rows);
    }

    // ---- C-1: a successful replacement still replaces, in one or many batches ---------------------------------

    [Theory]
    [InlineData(10000)]
    [InlineData(1)]
    public async Task EveryRouteStillReplacesAStagedDestination(int batchSize)
    {
        foreach (var (statement, expectedRows) in new[]
        {
            ("GENERATE 3 ROWS INTO d AS (id = 'SEQUENCE(1,1)');", 3),
            ("GENERATE CALENDAR FROM '2026-01-01' TO '2026-01-04' INTO d;", 4),
            ("COMPARE DATASETS s WITH #a KEY (a) INTO d;", 3),
            ("TRANSFORM d FROM s USING CLEAN (COLS = 'b', RULES = 'TRIM');", 3),
        })
        {
            File.WriteAllText(P("dest.csv"), Old);

            var (_, error) = await Run(Connections + statement, batchSize);

            Assert.Null(error);
            var lines = Read("dest.csv").TrimEnd('\n').Split('\n');
            Assert.DoesNotContain(lines, l => l.Contains("keep"));
            Assert.Equal(expectedRows, lines.Length - 1);
        }
    }

    [Fact]
    public async Task ATransformCancelledWhileWritingLeavesAStagedDestinationUntouched()
    {
        // TRANSFORM reads its whole source before writing, so the window C-1 closes is the output phase: here a
        // cancellation once more than 2 KB of output exists. Written batch by batch, that output would already be
        // in dest.csv; streamed into one staged write, it is discarded and dest.csv keeps its old rows.
        File.WriteAllText(P("big.csv"), "a,b\n" + string.Concat(Enumerable.Range(0, 200_000).Select(i => $"{i},v{i}\n")));
        File.WriteAllText(P("dest.csv"), Old);
        var sql = $"""
            CREATE CONNECTION big AS FLATFILE(PATH='{P("big.csv")}');
            CREATE CONNECTION d AS FLATFILE(PATH='{P("dest.csv")}', TRANSACTIONAL=ON);
            TRANSFORM d FROM big USING CLEAN (COLS = 'b', RULES = 'TRIM');
            """;
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<ETL_SQL.Engine.Evaluator>();
        evaluator.BatchSize = 1;
        using var cts = new System.Threading.CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                if (Directory.EnumerateFiles(_root).Any(f => !f.EndsWith("big.csv", StringComparison.Ordinal) && new FileInfo(f).Length > 2048))
                {
                    cts.Cancel();
                    return;
                }
                await Task.Delay(2);
            }
        });

        var error = await Record.ExceptionAsync(() => evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse(), cts.Token));
        cts.Cancel();
        await watcher;

        Assert.NotNull(error); // cancelled during output, not completed
        Assert.Equal(Old, Read("dest.csv"));
        Assert.Equal(new[] { "bad.json", "big.csv", "dest.csv", "src.csv" }, Directory.EnumerateFiles(_root).Select(Path.GetFileName).Order()); // no staging file left
    }

    [Theory]
    [InlineData("EXEC ('SELECT 1 AS a, ''x'' AS b UNION ALL SELECT 2, ''y''') AT lite INTO d;")]
    [InlineData("EXECUTE lite INTO d BEGIN SELECT 1 AS a, 'x' AS b UNION ALL SELECT 2, 'y'; END;")]
    public async Task ANativeExecuteIntoReplacesAStagedDestination(string statement)
    {
        // The EXEC routes no longer empty a staged file first; their write must still replace it, not append.
        File.WriteAllText(P("dest.csv"), Old);

        var (_, error) = await Run(Connections + $"CREATE CONNECTION lite AS SQLITE(DATABASE='{P("lite.db")}');\n" + statement);

        Assert.Null(error);
        Assert.Equal("a,b\n1,x\n2,y\n", Read("dest.csv"));
    }

    [Fact]
    public async Task ARemoteBlockIntoReplacesAStagedDestination()
    {
        // No script syntax gives a remote block an INTO target today; the handler supports one, so the route is
        // exercised on the statement itself.
        File.WriteAllText(P("dest.csv"), Old);
        var setup = Connections + $"CREATE CONNECTION lite AS SQLITE(DATABASE='{P("lite.db")}');\n"
            + "EXEC ('CREATE TABLE t (a INTEGER, b TEXT); INSERT INTO t VALUES (1, ''x''), (2, ''y'');') AT lite;";
        const string block = "EXEC (SELECT a, b FROM t;) AT lite;";
        var (evaluator, error) = await Run(setup);
        Assert.Null(error);
        var parsed = Assert.IsType<ETL_SQL.Core.ExecuteRemoteBlockStatement>(
            Assert.Single(new Parser(new Lexer(block).Tokenize(), block).Parse().Statements));

        await evaluator.EvaluateStatement(new ETL_SQL.Core.ExecuteRemoteBlockStatement(
            parsed.ConnectionName, parsed.Body, new ETL_SQL.Core.TableReference("d")));

        Assert.Equal("a,b\n1,x\n2,y\n", Read("dest.csv"));
    }

    // ---- C-5: WHAT_IF has no destination effect on the replacement routes ----------------------------------

    [Theory]
    [InlineData("SELECT a, b INTO d FROM s;")]
    [InlineData("GENERATE 3 ROWS INTO d AS (id = 'SEQUENCE(1,1)');")]
    [InlineData("GENERATE CALENDAR FROM '2026-01-01' TO '2026-01-04' INTO d;")]
    [InlineData("COMPARE DATASETS s WITH #a KEY (a) INTO d;")]
    [InlineData("TRANSFORM d FROM s USING CLEAN (COLS = 'b', RULES = 'TRIM');")]
    [InlineData("EXEC ('SELECT 1 AS a, ''x'' AS b') AT lite INTO d;")]
    [InlineData("EXECUTE lite INTO d BEGIN SELECT 1 AS a, 'x' AS b; END;")]
    [InlineData("SELECT a, b INTO #t FROM s;")]
    [InlineData("GENERATE 3 ROWS INTO #t AS (id = 'SEQUENCE(1,1)');")]
    [InlineData("GENERATE CALENDAR FROM '2026-01-01' TO '2026-01-04' INTO #t;")]
    [InlineData("COMPARE DATASETS s WITH #a KEY (a) INTO #t;")]
    [InlineData("TRANSFORM #t FROM s USING CLEAN (COLS = 'b', RULES = 'TRIM');")]
    public async Task WhatIfLeavesTheDestinationUntouched(string statement)
    {
        File.WriteAllText(P("dest.csv"), Old);
        var sql = Connections
            + $"CREATE CONNECTION lite AS SQLITE(DATABASE='{P("lite.db")}');\n"
            + "CREATE TABLE #t (a VARCHAR(10), b VARCHAR(10));\nINSERT INTO #t VALUES ('7', 'keep');\n"
            + "SET WHAT_IF ON;\n" + statement + "\nSET WHAT_IF OFF;";

        var (evaluator, error) = await Run(sql);

        Assert.Null(error);
        Assert.Equal(Old, Read("dest.csv"));
        var rows = await evaluator.ExecuteQuery(new Parser(new Lexer("SELECT a, b FROM #t;").Tokenize(), "SELECT a, b FROM #t;").Parse().Statements[0]).ToListAsync();
        var row = Assert.Single(rows.SelectMany(t => t.Rows));
        Assert.Equal("keep", Convert.ToString(row["b"]));
    }

    [Theory]
    [InlineData("SELECT a, b INTO #new FROM s;")]
    [InlineData("GENERATE 3 ROWS INTO #new AS (id = 'SEQUENCE(1,1)');")]
    [InlineData("GENERATE CALENDAR FROM '2026-01-01' TO '2026-01-04' INTO #new;")]
    [InlineData("COMPARE DATASETS s WITH #a KEY (a) INTO #new;")]
    [InlineData("TRANSFORM #new FROM s USING CLEAN (COLS = 'b', RULES = 'TRIM');")]
    public async Task WhatIfCreatesNoNewTempTable(string statement)
    {
        var (evaluator, error) = await Run(Connections + "SET WHAT_IF ON;\n" + statement + "\nSET WHAT_IF OFF;");

        Assert.Null(error);
        Assert.False(evaluator.Connections.ContainsKey("#new"));
    }

    [Fact]
    public async Task AnEmptyResultReplacesAStagedDestinationWithItsColumns()
    {
        File.WriteAllText(P("dest.csv"), Old);

        var (_, error) = await Run(Connections + "COMPARE DATASETS #a WITH #a KEY (a) INTO d;");

        Assert.Null(error);
        var lines = Read("dest.csv").TrimEnd('\n').Split('\n');
        Assert.Single(lines);
        Assert.StartsWith("a,_change_type,_changed_columns", lines[0]);
    }

    [Fact]
    public async Task AJsonDestinationIsReplacedThroughStagingToo()
    {
        File.WriteAllText(P("dest.json"), "[{\"a\":\"7\",\"b\":\"keep\"}]");

        var (_, failure) = await Run(Connections +
            $"CREATE CONNECTION j AS JSON(PATH='{P("dest.json")}'); TRANSFORM j FROM bad USING CLEAN (COLS = 'b', RULES = 'TRIM');");
        Assert.NotNull(failure);
        Assert.Equal("[{\"a\":\"7\",\"b\":\"keep\"}]", File.ReadAllText(P("dest.json")));

        var (_, error) = await Run(Connections +
            $"CREATE CONNECTION j AS JSON(PATH='{P("dest.json")}'); TRANSFORM j FROM s USING CLEAN (COLS = 'b', RULES = 'TRIM');", batchSize: 1);
        Assert.Null(error);
        var text = File.ReadAllText(P("dest.json"));
        Assert.DoesNotContain("keep", text);
        Assert.Contains("\"z\"", text);
    }

    private string Read(string name) => File.ReadAllText(P(name)).Replace("\r", "");

    private static async Task<(ETL_SQL.Engine.Evaluator Evaluator, Exception? Error)> Run(
        string sql, int batchSize = 10000, Action<ETL_SQL.Engine.Evaluator>? setup = null)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<ETL_SQL.Engine.Evaluator>();
        evaluator.BatchSize = batchSize;
        setup?.Invoke(evaluator);
        try
        {
            await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
            return (evaluator, null);
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            return (evaluator, ex);
        }
    }

    /// <summary>Yields two one-row batches, then fails: a source that breaks after the destination has rows.</summary>
    private sealed class TornSource : ETL_SQL.Data.IDataSource
    {
        public string Path => "";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "TORN_TEST";

        public async IAsyncEnumerable<ETL_SQL.Data.DataTable> ReadBatches(int batchSize = 10000)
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
            throw new InvalidOperationException("source broke after two rows");
        }

        public Task WriteBatches(IAsyncEnumerable<ETL_SQL.Data.DataTable> batches, bool append = false) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["a", "b"]);
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public ETL_SQL.Data.IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
