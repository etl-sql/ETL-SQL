using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// EXECUTE ... INTO on a real SQLite file: the last result-producing rowset wins. SQLite read only
/// the first rowset, so SELECT 11; SELECT 22; captured 11.
/// </summary>
public sealed class SqliteExecuteCaptureTests
{
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task NativeSyntaxErrorPointsToExecute()
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = provider as IAsyncDisposable;
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        var script = Parse("CREATE CONNECTION demo AS SQLITE(DATABASE = ':memory:');\n  EXECUTE demo BEGIN SELECT TOP 1 1; END;");
        var error = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() => evaluator.Evaluate(script));
        Assert.Contains("syntax", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((2, 3), (error.Line, error.Column));
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithSqlite(Func<Evaluator, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-exec-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "c.db");
        try
        {
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            await evaluator.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE='{path.Replace('\\', '/')}');"));
            await test(evaluator, path);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<ETL_SQL.Data.DataTable> Capture(Evaluator ev, string body)
    {
        await ev.Evaluate(Parse($"EXECUTE db INTO #r\nBEGIN\n{body}\nEND"));
        await ev.Evaluate(Parse("SELECT * FROM #r;"));
        return ev.LastResult!;
    }

    private static long Num(object? value) => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("EXECUTE db INTO #a, warehouse.b BEGIN SELECT 1; END")]
    [InlineData("EXECUTE db INTO warehouse.a, warehouse.b BEGIN SELECT 1; END")]
    [InlineData("EXECUTE db.dbo.GetRows @id = 1 INTO #a, warehouse.b;")]
    [InlineData("EXEC ('SELECT 1') AT db INTO db.#a, _;")]
    public void PermanentTargetsAreRejectedBeforeExecution(string sql)
    {
        var script = Parse(sql);
        Assert.Contains(script.Diagnostics, d => d.Code == "SYNTAX" && d.Message.Contains("#temp"));
    }

    [Theory]
    [InlineData("(@v)")]
    [InlineData("#a, (@v)")]
    [InlineData("warehouse.rows (@v)")]
    [InlineData("db.#a (@v)")]
    [InlineData("_ (@@ROWCOUNT)")]
    [InlineData("_ (@v), #b (@V)")]
    [InlineData("#a ()")]
    public void InvalidVariableDestinationsAreRejected(string target)
    {
        var script = Parse($"EXECUTE db INTO {target} BEGIN SELECT 1 AS v; END;");
        Assert.Contains(script.Diagnostics, d => d.Code == "SYNTAX");
    }

    [Fact]
    public async Task MissingCaptureVariablePreventsDispatch() => await WithSqlite(async (ev, _) =>
    {
        var error = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() =>
            ev.Evaluate(Parse("EXECUTE db INTO _ (@missing) BEGIN SELECT * FROM nonexistent_table; END;")));
        Assert.Contains("@missing", error.Message);
    });

    [Fact]
    public async Task CaptureDoesNotPublishAfterALateFailure() => await WithSqlite(async (ev, _) =>
    {
        await ev.Evaluate(Parse("DECLARE @n INT = 4; CREATE TABLE #required (v INT NOT NULL);"));
        await Assert.ThrowsAnyAsync<Exception>(() => ev.Evaluate(Parse(
            "EXECUTE db INTO _ (@n), #required BEGIN SELECT 7 AS v; SELECT NULL AS v; END;")));
        Assert.Equal(4L, Num(ev.GetVariable("@n")));

        await ev.Evaluate(Parse("EXECUTE db INTO _, _ (@n) BEGIN SELECT 1 AS v; SELECT 7 AS v; END;"));
        Assert.Equal(7L, Num(ev.GetVariable("@n")));
        await ev.Evaluate(Parse("SET WHAT_IF ON; EXECUTE db INTO #preview (@n) BEGIN SELECT 8 AS v; END;"));
        Assert.Equal(7L, Num(ev.GetVariable("@n")));
        Assert.False(ev.Connections.ContainsKey("#preview"));
    });

    [Fact]
    public async Task CaptureRejectsSubTickPrecisionAndRedactsConversionErrors() => await WithSqlite(async (ev, _) =>
    {
        await ev.Evaluate(Parse("DECLARE @wm DATETIME; DECLARE @n INT = 1;"));
        await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() => ev.Evaluate(Parse(
            "EXECUTE db INTO _ (@wm) BEGIN SELECT '2025-01-02 03:04:05.12345678' AS v; END;")));
        Assert.Null(ev.GetVariable("@wm"));
        var error = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() => ev.Evaluate(Parse(
            "EXECUTE db INTO _ (@n) BEGIN SELECT 'invalid_number_test' AS v; END;")));
        Assert.DoesNotContain("invalid_number_test", error.Message);
        Assert.Equal(1L, Num(ev.GetVariable("@n")));
    });

    [Fact]
    public Task VariableCapture() => WithSqlite((ev, _) =>
        Integration.VariableCaptureContract.Verify(ev, "", "'2025-01-02 03:04:05.1234567'", 1234567));

    [Fact]
    public async Task RollbackRestoresOriginalAndRemovesNewCapture() => await WithSqlite(async (ev, _) =>
    {
        await ev.Evaluate(Parse("SELECT 5 AS v INTO #a;"));
        var original = ev.Connections["#a"];
        await ev.Evaluate(Parse("""
            BEGIN TRANSACTION;
            EXECUTE db INTO #a, #b BEGIN SELECT 1 AS v; SELECT 2 AS v; END;
            ROLLBACK;
            """));
        Assert.Same(original, ev.Connections["#a"]);
        Assert.False(ev.Connections.ContainsKey("#b"));
    });

    [Fact]
    public async Task FailedSecondWritePreservesBothTargets() => await WithSqlite(async (ev, _) =>
    {
        await ev.Evaluate(Parse("SELECT 5 AS v INTO #a; CREATE TABLE #b (v INT NOT NULL); INSERT INTO #b VALUES (9);"));
        var first = ev.Connections["#a"];
        var second = ev.Connections["#b"];
        await Assert.ThrowsAnyAsync<Exception>(() => ev.Evaluate(Parse(
            "EXECUTE db INTO #a, #b BEGIN SELECT 1 AS v; SELECT NULL AS v; END;")));
        Assert.Same(first, ev.Connections["#a"]);
        Assert.Same(second, ev.Connections["#b"]);
    });

    [Fact]
    public async Task CaptureListsAndDynamicExecution() => await WithSqlite(async (ev, _) =>
    {
        await Integration.ExecuteCaptureContractTests.AssertMultiple(ev, "");
        await ev.Evaluate(Parse("EXEC ('SELECT 10 AS v; SELECT 20 AS v;') AT db INTO _, #last;"));
        await ev.Evaluate(Parse("SELECT * FROM #last;"));
        Assert.Equal(20L, Num(Assert.Single(ev.LastResult!.Rows)["v"]));
    });

    [Theory]
    [InlineData("EXECUTE db INTO #a, #A BEGIN SELECT 1; END")]
    [InlineData("EXECUTE db INTO _, _ BEGIN SELECT 1; END")]
    [InlineData("EXECUTE db INTO #a, (@x) BEGIN SELECT 1; END")]
    [InlineData("EXEC ('SELECT 1') INTO #a, #b;")]
    public void InvalidListsAreRejected(string sql) =>
        Assert.Contains(Parse(sql).Diagnostics, d => d.Code == "SYNTAX");

    [Fact]
    public async Task CountUsesOnlyTheLatestStatement() => await WithSqlite(async (ev, _) =>
    {
        await ev.Evaluate(Parse("""
            SELECT 1 AS a;
            SELECT 2 AS b;
            IF @@RESULTSETS != 1 THROW 'Previous statement was counted';
            """));
        Assert.Equal(2, ev.LastResultSets.Count);
    });

    [Fact]
    public async Task RowCountIsNotARowsetButAnEmptySelectIs() => await WithSqlite(async (ev, _) =>
    {
        await ev.Evaluate(Parse("""
            EXECUTE db INTO #counts BEGIN
                CREATE TABLE probe(x INTEGER);
                INSERT INTO probe VALUES (1);
            END;
            IF @@RESULTSETS != 0 THROW 'Synthetic count was a rowset';
            FOREACH @rs IN @@RESULTSETS
            BEGIN
                THROW 'Synthetic count was iterable';
            END;
            EXEC ('INSERT INTO probe VALUES (2)') AT db;
            IF @@RESULTSETS != 0 THROW 'EXEC AT counted an update';
            EXEC ('SELECT x AS RowsAffected FROM probe WHERE 1 = 0; SELECT x FROM probe') AT db;
            IF @@RESULTSETS != 2 THROW 'Missing real rowset';
            """));
    });

    [Fact]
    public async Task LastRowset_Wins() => await WithSqlite(async (ev, _) =>
    {
        var r = await Capture(ev, "SELECT 11 AS v; SELECT 22 AS v;");
        Assert.Equal(22L, Num(Assert.Single(r.Rows)["v"]));
    });

    [Fact]
    public async Task LastRowset_BringsItsOwnColumns() => await WithSqlite(async (ev, _) =>
    {
        var r = await Capture(ev, "SELECT 1 AS a, 2 AS b; SELECT 'x' AS name;");
        Assert.Equal(["name"], r.ColumnNames);
        Assert.Equal("x", Assert.Single(r.Rows)["name"]);
    });

    [Fact]
    public async Task StatementsWithoutRowsets_DoNotReplaceIt() => await WithSqlite(async (ev, _) =>
    {
        var r = await Capture(ev, "CREATE TABLE t(x INTEGER); SELECT 5 AS v; INSERT INTO t VALUES (1); DROP TABLE t;");
        Assert.Equal(5L, Num(Assert.Single(r.Rows)["v"]));
    });

    [Fact]
    public async Task EmptyFinalRowset_IsCapturedWithItsSchema() => await WithSqlite(async (ev, _) =>
    {
        var r = await Capture(ev, "SELECT 1 AS a; SELECT 2 AS b WHERE 1 = 0;");
        Assert.Empty(r.Rows);
        Assert.Equal(["b"], r.ColumnNames);
    });

    [Fact]
    public async Task NoRowsetAtAll_KeepsTheRowCountResult() => await WithSqlite(async (ev, _) =>
    {
        var r = await Capture(ev, "CREATE TABLE t(x INTEGER); INSERT INTO t VALUES (1), (2);");
        Assert.Equal(["rows_affected"], r.ColumnNames);
        Assert.Equal(2L, Num(Assert.Single(r.Rows)["rows_affected"]));
    });

    [Fact]
    public async Task LargeRowset_StaysOneResultSet() => await WithSqlite(async (ev, _) =>
    {
        await ev.Evaluate(Parse("""
            EXECUTE db INTO #r
            BEGIN
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10000) SELECT i FROM n;
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10001) SELECT i AS j FROM n;
            END
            """));
        Assert.Equal(2, ev.LastResultSets.Count);
        await ev.Evaluate(Parse("SELECT COUNT(*) AS n FROM #r;"));
        Assert.Equal(10001L, Num(Assert.Single(ev.LastResult!.Rows)["n"]));
    });

    [Fact]
    public async Task LaterFailure_LeavesTheDestinationAsItWas() => await WithSqlite(async (ev, path) =>
    {
        await Capture(ev, "SELECT 'before' AS v;");

        await Assert.ThrowsAnyAsync<Exception>(() => ev.Evaluate(Parse(
            "EXECUTE db INTO #r\nBEGIN\nCREATE TABLE side(x INTEGER); INSERT INTO side VALUES (1); SELECT 'after' AS v; SELECT * FROM missing_table;\nEND")));

        await ev.Evaluate(Parse("SELECT * FROM #r;"));
        Assert.Equal("before", Assert.Single(ev.LastResult!.Rows)["v"]);

        // A raw block is not wrapped in a transaction: statements before the failure stay done.
        await using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        await check.OpenAsync();
        using var cmd = check.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM side";
        Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
    });

    [Fact]
    public async Task NativeTransactionAndBackslashText_InsideABlock() => await WithSqlite(async (ev, _) =>
    {
        // BEGIN TRANSACTION used to open a level that nothing closed, so the block never ended.
        // A string ending in a backslash ('C:\') is still read with standard quoting.
        var r = await Capture(ev, """
            BEGIN TRANSACTION;
            CREATE TABLE tx(x INTEGER); INSERT INTO tx VALUES (4);
            COMMIT;
            SELECT SUM(x) AS total, 'C:\' AS path FROM tx;
            """);
        var row = Assert.Single(r.Rows);
        Assert.Equal(4L, Num(row["total"]));
        Assert.Equal("C:\\", row["path"]);
    });
}
