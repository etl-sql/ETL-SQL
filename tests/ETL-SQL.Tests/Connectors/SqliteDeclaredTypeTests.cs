using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// GitHub #350: SQLite lets a column hold a value that doesn't fit its declared type. Reading one keeps the value and
/// gives a notice that names the column, the kind of value and the number of values, but never the value.
/// </summary>
public sealed class SqliteDeclaredTypeTests
{
    private const string Code = "SQLITE_TYPE_MISMATCH";

    private const string MixedTable =
        "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER); INSERT INTO t VALUES (1, 5), (2, 'abc'), (3, 12.5);";

    private static async Task<(Evaluator Evaluator, string[] Notices)> Run(string setup, string sql)
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql-gh350-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = setup;
                command.ExecuteNonQuery();
            }
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var lifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            var script = $"CREATE CONNECTION a AS SQLITE(DATABASE='{path.Replace('\\', '/')}');\n{sql}";
            await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());
            return (evaluator, evaluator.Messages.Select(m => m.Message).Where(m => m.Contains(Code)).ToArray());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("INTEGER", "5", "'abc'", "text (1)")]
    [InlineData("INTEGER", "5", "12.5", "numbers with a fraction (1)")]
    [InlineData("BIGINT", "5", "99999999999999999999", "numbers beyond 64 bits (1)")]
    [InlineData("INT", "5", "x'00'", "binary data (1)")]
    [InlineData("UNSIGNED BIG INT", "5", "'abc'", "text (1)")]
    [InlineData("MEDIUMINT", "5", "'abc'", "text (1)")]
    [InlineData("TIMESTAMP WITH TIME ZONE", "'2026-01-02 03:04:05+02:00'", "'nope'", "text (1)")]
    [InlineData("REAL", "1.5", "'xyz'", "text (1)")]
    [InlineData("DOUBLE PRECISION", "2", "'xyz'", "text (1)")]
    [InlineData("DECIMAL(10,2)", "'3.10'", "'bad'", "text (1)")]
    [InlineData("DATE", "'2026-01-02'", "'not a date'", "text (1)")]
    [InlineData("DATE", "'2026-01-02'", "20260102", "numbers (1)")]
    [InlineData("DATETIME", "'2026-01-02 03:04:05'", "1767322800", "numbers (1)")]
    [InlineData("TIMESTAMP", "'2026-01-02T03:04:05Z'", "'nope'", "text (1)")]
    [InlineData("TIME", "'03:04:05'", "'late'", "text (1)")]
    [InlineData("BOOLEAN", "1", "7", "numbers (1)")]
    [InlineData("BIT", "0", "'maybe'", "text (1)")]
    [InlineData("VARCHAR(10)", "'x'", "x'00'", "binary data (1)")]
    public async Task A_value_that_does_not_fit_gives_one_notice(string type, string fits, string doesNot, string found)
    {
        var (_, notices) = await Run(
            $"CREATE TABLE t (id INTEGER, c {type}); INSERT INTO t VALUES (1, {fits}), (2, {doesNot}), (3, NULL);",
            "SELECT id, c FROM a.t;");

        var notice = Assert.Single(notices);
        Assert.Contains($"Table t holds values that don't fit their column. In 3 row(s) read: c ({type}) has {found}.", notice);
        Assert.Equal(found.StartsWith("numbers with a fraction"), notice.Contains("drops a fraction"));
    }

    [Fact]
    public async Task Values_that_fit_or_have_no_known_type_give_no_notice()
    {
        var (_, notices) = await Run("""
            CREATE TABLE t (i INTEGER, r REAL, d DATE, dt DATETIME, ts TIMESTAMP, tm TIME, m DECIMAL(20,4), b BOOLEAN,
                            s TEXT, u, g GUID, st STRING, bl BLOB, p POINT);
            INSERT INTO t VALUES (1, 2, '2026-01-02', '2026-01-02 03:04', '2026-01-02T03:04:05.1234567+02:00', '03:04', '123456789012.3456', 1,
                                  5, 'x', 'x', 12.5, 'x', 'x');
            INSERT INTO t (b, dt) VALUES ('true', '2026-01-02');
            INSERT INTO t DEFAULT VALUES;
            """, "SELECT * FROM a.t;");

        Assert.Empty(notices);
    }

    [Fact]
    public async Task The_notice_counts_each_kind_and_never_shows_a_value()
    {
        var (evaluator, notices) = await Run(MixedTable, "SELECT id, n FROM a.t ORDER BY id;");

        var notice = Assert.Single(notices);
        Assert.Contains("In 3 row(s) read: n (INTEGER) has text (1), numbers with a fraction (1).", notice);
        Assert.DoesNotContain("abc", notice);
        Assert.DoesNotContain("12.5", notice);
        Assert.Equal(new object?[] { 5L, "abc", 12.5 }, evaluator.LastResult!.Rows.Select(r => r["n"]).ToArray());
    }

    [Fact]
    public async Task One_notice_names_every_column_up_to_a_limit()
    {
        var columns = Enumerable.Range(1, 12).Select(i => $"c{i} INTEGER");
        var (_, notices) = await Run(
            $"CREATE TABLE t ({string.Join(", ", columns)}); INSERT INTO t VALUES ({string.Join(", ", Enumerable.Repeat("'x'", 12))});",
            "SELECT c1 FROM a.t;");

        var notice = Assert.Single(notices);
        Assert.Contains("c1 (INTEGER) has text (1); c2 (INTEGER) has text (1)", notice);
        Assert.Contains("c10 (INTEGER) has text (1); and 2 more columns.", notice);
        Assert.DoesNotContain("c11", notice);
    }

    [Fact]
    public async Task MIN_and_MAX_follow_ORDER_BY()
    {
        var (evaluator, notices) = await Run(MixedTable, "SELECT MIN(n) AS lo, MAX(n) AS hi FROM a.t;");

        Assert.Single(notices);
        Assert.Equal(5L, evaluator.LastResult!.Rows[0]["lo"]);
        Assert.Equal("abc", evaluator.LastResult!.Rows[0]["hi"]);
    }

    [Fact]
    public async Task A_fraction_that_an_INT_column_drops_was_reported()
    {
        var (evaluator, notices) = await Run(
            "CREATE TABLE t (id INTEGER, n INTEGER); INSERT INTO t VALUES (1, 5), (3, 12.5);",
            "CREATE TABLE #i (id INT, n INT); INSERT INTO #i SELECT id, n FROM a.t; SELECT n FROM #i ORDER BY id;");

        Assert.Contains("An INT column or CAST drops a fraction", Assert.Single(notices));
        Assert.Equal(new object?[] { 5, 12 }, evaluator.LastResult!.Rows.Select(r => r["n"]).ToArray());
    }

    [Theory]
    [InlineData("DECLARE @i INT = 0; WHILE @i < 5 BEGIN SELECT n FROM a.t; SET @i = @i + 1; END;", 1)]
    [InlineData("SELECT x.id FROM a.t x JOIN a.t y ON x.id = y.id;", 1)]
    [InlineData("SELECT x.id, (SELECT COUNT(*) FROM a.t y WHERE y.id <= x.id) AS c FROM a.t x;", 1)]
    [InlineData("FOREACH @o IN (SELECT id, n FROM a.t) BEGIN PRINT @o.id; END;", 1)]
    [InlineData("SELECT n FROM a.t; SELECT id FROM a.t;", 2)]
    public async Task Each_statement_reports_a_table_once(string sql, int expected) =>
        Assert.Equal(expected, (await Run(MixedTable, sql)).Notices.Length);

    [Fact]
    public async Task A_failed_query_still_names_the_column()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql-gh350-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = MixedTable;
                command.ExecuteNonQuery();
            }
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var lifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            var script = $"CREATE CONNECTION a AS SQLITE(DATABASE='{path.Replace('\\', '/')}');\nSELECT SUM(n) AS s FROM a.t;";

            await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse()));

            Assert.Contains("n (INTEGER) has text (1)", Assert.Single(evaluator.Messages, m => m.Message.Contains(Code)).Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("EXECUTE a INTO #r BEGIN SELECT id, n FROM t; END", 1)]
    [InlineData("EXECUTE a INTO #r BEGIN SELECT id, n + 0 AS n FROM t; END", 0)]
    [InlineData("EXECUTE a INTO #r BEGIN SELECT id, CAST(n AS INTEGER) AS n FROM t; END", 0)]
    public async Task An_EXECUTE_block_reports_a_column_that_it_returns_as_stored(string sql, int expected)
    {
        var (_, notices) = await Run(MixedTable, sql);

        Assert.Equal(expected, notices.Length);
        Assert.All(notices, n => Assert.Contains("The result holds values that don't fit their column. In 3 row(s) read: n (INTEGER) has", n));
    }
}
