using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// The query compiler left out clauses that it could not write: QUALIFY, TOP, LIMIT and others. The database then returned
/// too many rows without notice (#359). A clause is now sent, or the engine runs the query.
/// </summary>
public class PushdownClauseTests
{
    [Theory]
    [InlineData("MSSQL", "SELECT a FROM db.t LIMIT 5", "TOP (5) a")]
    [InlineData("MSSQL", "SELECT DISTINCT TOP 5 a FROM db.t", "DISTINCT TOP (5) a")]
    [InlineData("MSSQL", "SELECT TOP 5 WITH TIES a FROM db.t ORDER BY a", "TOP (5) WITH TIES a")]
    [InlineData("MSSQL", "SELECT a FROM db.t ORDER BY a FETCH FIRST 5 ROWS WITH TIES", "TOP (5) WITH TIES a")]
    [InlineData("MSSQL", "SELECT a FROM db.t ORDER BY a LIMIT 5 OFFSET 2", "FETCH NEXT")]
    [InlineData("POSTGRES", "SELECT TOP 5 a FROM db.t", "LIMIT 5")]
    [InlineData("MYSQL", "SELECT TOP 5 a FROM db.t ORDER BY a", "LIMIT 5")]
    [InlineData("POSTGRES", "SELECT a FROM db.t LIMIT 5", "LIMIT 5")]
    public void A_row_limit_is_sent_in_the_form_of_the_database(string dialect, string query, string expected)
        => Assert.Contains(expected, Compile(query, dialect));

    [Theory]
    [InlineData("MSSQL", "SELECT a FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY a) = 1", "QUALIFY")]
    [InlineData("POSTGRES", "SELECT a FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY a) = 1", "QUALIFY")]
    [InlineData("POSTGRES", "SELECT TOP 5 WITH TIES a FROM db.t ORDER BY a", "WITH TIES")]
    [InlineData("POSTGRES", "SELECT a FROM db.t ORDER BY a FETCH FIRST 5 ROWS WITH TIES", "WITH TIES")]
    [InlineData("MSSQL", "SELECT a FROM db.t ORDER BY a OFFSET 1 ROWS FETCH NEXT 5 ROWS WITH TIES", "WITH TIES")]
    [InlineData("MSSQL", "SELECT a FROM db.t EXCEPT ALL SELECT a FROM db.u", "EXCEPT ALL")]
    [InlineData("POSTGRES", "SELECT TOP 5 PERCENT a FROM db.t", "PERCENT")]
    [InlineData("ODBC", "SELECT TOP 5 a FROM db.t", "LIMIT")]
    [InlineData("ODBC", "SELECT a FROM db.t LIMIT 5", "LIMIT")]
    [InlineData("ORACLE", "SELECT i / 2 FROM db.t", "division")]
    [InlineData("MSSQL", "SELECT a FROM db.t WHERE a = ?", "?")]
    [InlineData("POSTGRES", "WITH RECURSIVE r AS (SELECT 1 AS a UNION ALL SELECT a + 1 FROM r WHERE a < 5) SELECT a FROM r", "RECURSIVE")]
    [InlineData("MSSQL", "SELECT a FROM db.t ORDER BY ALL", "ORDER BY ALL")]
    [InlineData("MSSQL", "SELECT a, COUNT(*) AS n FROM db.t GROUP BY ROLLUP (a)", "ROLLUP")]
    [InlineData("MSSQL", "SELECT a FROM db.t UNION BY NAME SELECT a FROM db.u", "BY NAME")]
    public void A_clause_that_cannot_be_sent_is_refused(string dialect, string query, string named)
        => Assert.Contains(named, Assert.Throws<NotSentException>(() => Compile(query, dialect)).Message);

    [Theory]
    [InlineData("MSSQL", "SELECT id FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY id DESC) = 1", "id: 3")]
    [InlineData("ODBC", "SELECT id FROM db.t ORDER BY id LIMIT 2", "id: 1 | 2")]
    [InlineData("ODBC", "SELECT TOP 1 id FROM db.t ORDER BY id DESC", "id: 3")]
    [InlineData("POSTGRES", "SELECT TOP 1 WITH TIES id FROM db.t ORDER BY id", "id: 1")]
    [InlineData("ORACLE", "SELECT id FROM db.t ORDER BY id FETCH FIRST 2 ROWS WITH TIES", "id: 1 | 2")]
    [InlineData("MSSQL", "SELECT id INTO #x FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY id DESC) = 1; SELECT * FROM #x", "id: 3")]
    [InlineData("MSSQL", "CREATE TABLE #x (n INT); FOREACH @r IN (SELECT id FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY id DESC) = 1) BEGIN INSERT INTO #x VALUES (@r.id); END; SELECT * FROM #x", "n: 3")]
    [InlineData("MSSQL", "SELECT MEDIAN(id) AS m FROM db.t", "m: 2.0")]
    [InlineData("ODBC", "SELECT LISTAGG(id, '-') AS s FROM db.t", "s: 1-2-3")]
    [InlineData("ODBC", "SELECT TRUNCATE(id, 0) AS n FROM db.t", "n: 1 | 2 | 3")]
    [InlineData("MYSQL", "SELECT RANDOM_INT(id, id) AS n FROM db.t", "n: 1 | 2 | 3")]
    [InlineData("MYSQL", "SELECT id FROM db.t WHERE RANDOM() < 2", "id: 1 | 2 | 3")]
    [InlineData("MSSQL", "INSERT INTO db.u SELECT id FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY id DESC) = 1; SELECT 1 AS done", "done: 1")]
    public async Task The_engine_runs_what_the_database_is_not_sent(string dialect, string script, string expected)
    {
        var database = new RecordingDatabase(dialect);
        Assert.Equal(expected, await RunAsync(script, database));
        Assert.Empty(database.Queries);
        if (script.StartsWith("INSERT", StringComparison.Ordinal)) Assert.Equal([3], database.Written);
    }

    [Theory]
    [InlineData("ORACLE", "SELECT MEDIAN(id) AS m FROM db.t")]
    [InlineData("MYSQL", "SELECT TRUNCATE(id, 0) AS n FROM db.t")]
    [InlineData("MSSQL", "SELECT CEIL(id) AS n FROM db.t")]
    [InlineData("ORACLE", "SELECT POW(id, 2) AS n FROM db.t")]
    [InlineData("POSTGRES", "SELECT LISTAGG(id, '-') AS s FROM db.t")]
    [InlineData("POSTGRES", "SELECT TRUNCATE(id, 0) AS n FROM db.t")]
    [InlineData("ORACLE", "SELECT TOP 1 id FROM db.t ORDER BY id DESC")]
    public async Task A_function_that_the_database_has_is_sent(string dialect, string script)
    {
        var database = new RecordingDatabase(dialect);
        await RunAsync(script, database);
        Assert.Single(database.Queries);
    }

    // The date part was sent as the name of a column (#594).
    [Theory]
    [InlineData("POSTGRES", "DATEADD(MONTH, 1, d)", "2026-04-04")]
    [InlineData("ODBC", "DATEPART(YEAR, d)", "2026")]
    [InlineData("MSSQL", "DATENAME(QUARTER, d)", "Q1")]
    [InlineData("MYSQL", "DATENAME(MONTH, d)", "March")]
    [InlineData("ORACLE", "DATEADD(MONTH, 1, d)", "2026-04-04")]
    public async Task The_engine_runs_a_date_part_that_the_database_does_not_read_the_same_way(string dialect, string call, string expected)
    {
        foreach (var query in new[] { $"SELECT {call} AS v FROM db.t", $"SELECT {call} AS v FROM db.t WHERE {call} IS NOT NULL ORDER BY {call}" })
        {
            var database = new RecordingDatabase(dialect) { HoldsDates = true };
            Assert.Equal($"v: {expected}", await RunAsync(query, database));
            Assert.Empty(database.Queries);
        }

        var both = new RecordingDatabase(dialect) { HoldsDates = true };
        await RunAsync($"CREATE TABLE #x (n INT); INSERT INTO db.u (d) SELECT {call} AS v FROM db.t; "
            + $"FOREACH @r IN (SELECT {call} AS v FROM db.t) BEGIN INSERT INTO #x VALUES (1); END", both);
        Assert.DoesNotContain(both.Queries, sql => sql.Contains("DATE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MSSQL", "DATEPART(YEAR, d)")]
    [InlineData("MSSQL", "DATEADD(WEEK, 1, d)")]
    [InlineData("MSSQL", "DATEDIFF(DAY, d, d)")]
    [InlineData("MYSQL", "DATEDIFF(d, d)")]
    [InlineData("SNOWFLAKE", "DATEDIFF(DAY, d, d)")]
    [InlineData("POSTGRES", "DATE_TRUNC('month', d)")]
    [InlineData("POSTGRES", "YEAR(d)")]
    [InlineData("POSTGRES", "DATEPART(YEAR, d)")]
    [InlineData("POSTGRES", "DATEPART(SECOND, x)")]
    [InlineData("POSTGRES", "DATEDIFF(DAY, d, '2026-03-10')")]
    [InlineData("POSTGRES", "DATENAME(MONTH, d)")]
    [InlineData("POSTGRES", "DATE_TRUNC(MONTH, d)")]
    [InlineData("POSTGRES", "DATE_PART(MONTH, d)")]
    [InlineData("MYSQL", "DATEDIFF(DAY, d, '2026-03-10')")]
    [InlineData("MYSQL", "DATEPART(YEAR, d)")]
    [InlineData("ORACLE", "DATEPART(YEAR, d)")]
    [InlineData("ORACLE", "DATEADD(DAY, 1, d)")]
    [InlineData("SNOWFLAKE", "DATEPART(YEAR, d)")]
    [InlineData("BIGQUERY", "DATEPART(YEAR, d)")]
    [InlineData("MSSQL", "DATE_TRUNC(MONTH, d)")]
    [InlineData("MSSQL", "DATEPART(WEEK, d)")]
    public async Task A_date_part_that_the_database_knows_is_sent(string dialect, string call)
    {
        var database = new RecordingDatabase(dialect) { HoldsDates = true };
        await RunAsync($"SELECT {call} AS v FROM db.t", database);
        Assert.Single(database.Queries);
    }

    // The parts of a function call after its arguments, and DISTINCT, were left out (#533).
    [Theory]
    [InlineData("MSSQL", "SELECT COUNT(DISTINCT id) AS n FROM db.t", "COUNT(DISTINCT id)")]
    [InlineData("ORACLE", "SELECT SUM(DISTINCT id + id) AS n FROM db.t", "SUM(DISTINCT (id + id))")]
    [InlineData("ORACLE", "SELECT id FROM db.t GROUP BY id HAVING AVG(DISTINCT id) > 1", "AVG(DISTINCT id)")]
    [InlineData("POSTGRES", "SELECT JSON_AGG(DISTINCT id) AS n FROM db.t", "JSON_AGG(DISTINCT id)")]
    [InlineData("POSTGRES", "SELECT COUNT(*) FILTER (WHERE id > 1) AS n FROM db.t", "COUNT(*) FILTER (WHERE (id > 1))")]
    [InlineData("POSTGRES", "SELECT JSON_AGG(id) FILTER (WHERE id > 1) AS n FROM db.t", "JSON_AGG(id) FILTER (WHERE (id > 1))")]
    public async Task Every_part_of_an_aggregate_is_sent(string dialect, string script, string expected)
    {
        var database = new RecordingDatabase(dialect);
        await RunAsync(script, database);
        Assert.Contains(expected, Assert.Single(database.Queries));
    }

    [Theory]
    [InlineData("MSSQL", "SELECT COUNT(id) FILTER (WHERE id > 1) AS n FROM db.t", "n: 2")]
    [InlineData("MYSQL", "SELECT id FROM db.t GROUP BY id HAVING COUNT(*) FILTER (WHERE id > 1) = 1", "id: 2 | 3")]
    [InlineData("POSTGRES", "CREATE TABLE #x (n INT); INSERT INTO #x VALUES (3); SELECT COUNT(*) FILTER (WHERE id IN (SELECT n FROM #x)) AS n FROM db.t", "n: 1")]
    [InlineData("MSSQL", "SELECT STRING_AGG(id, '-') WITHIN GROUP (ORDER BY id DESC) AS s FROM db.t", "s: 3-2-1")]
    [InlineData("POSTGRES", "SELECT PERCENTILE_DISC(0.5) WITHIN GROUP (ORDER BY id) AS p FROM db.t", "p: 2")]
    [InlineData("MSSQL", "SELECT id FROM db.t ORDER BY ROW_NUMBER() OVER (ORDER BY id DESC)", "id: 3 | 2 | 1")]
    public async Task The_engine_runs_an_aggregate_that_the_database_is_not_sent(string dialect, string script, string expected)
    {
        var database = new RecordingDatabase(dialect);
        Assert.Equal(expected, await RunAsync(script, database));
        Assert.Empty(database.Queries);
    }

    // A part of a loop variable was sent as the text @r.id.
    [Fact]
    public async Task A_part_of_a_variable_is_sent_as_its_value()
    {
        var database = new RecordingDatabase("MSSQL");
        await RunAsync("FOREACH @r IN (SELECT id FROM db.t) BEGIN UPDATE db.t SET a = @r.id + 1 WHERE id = @r.id; END", database);
        Assert.Contains("UPDATE [t] SET a = (@p0 + 1)\nWHERE (id = @p0)", database.Queries);
    }

    [Theory]
    [InlineData("EXEC (SELECT id FROM sales.t) AT db", "SELECT id FROM [sales].[t]")]
    [InlineData("EXEC (SELECT id FROM t) AT db", "SELECT id FROM [t]")]
    [InlineData("SELECT x.id FROM db.t x CROSS APPLY dbo.parts(x.id) p", "SELECT x.id FROM [t] AS x CROSS APPLY [dbo].parts(x.id) AS p")]
    [InlineData("SELECT db.s.t.id AS \"order\" FROM db.s.t", "SELECT s.t.id AS [order] FROM [s].[t]")]
    public async Task Names_keep_their_schema_and_their_quotes(string script, string expected)
    {
        var database = new RecordingDatabase("MSSQL");
        await RunAsync(script, database);
        Assert.Equal(expected, Assert.Single(database.Queries));
    }

    [Fact]
    public async Task Exec_at_says_which_part_the_database_does_not_have()
    {
        var database = new RecordingDatabase("MSSQL");
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync("EXEC (SELECT id FROM t QUALIFY ROW_NUMBER() OVER (ORDER BY id) = 1) AT db", database));
        Assert.Contains("QUALIFY cannot be sent to MSSQL", error.Message);
        Assert.Empty(database.Queries);
    }

    [Theory]
    [InlineData("CREATE TABLE s.x (n INT, \"order\" VARCHAR(9) DEFAULT 'a')", "CREATE TABLE [s].[x] (\n  n INT,\n  [order] VARCHAR(9) DEFAULT 'a'\n);")]
    [InlineData("CREATE TABLE x (n INT REFERENCES s.y (\"key\"))", "CREATE TABLE [x] (\n  n INT,\n  FOREIGN KEY (n) REFERENCES [s].[y] ([key])\n);")]
    [InlineData("INSERT INTO s.x (n, \"order\") VALUES (1, 'b'), (2, 'b')", "INSERT INTO [s].[x] (n, [order]) VALUES (1, @p0), (2, @p0)")]
    [InlineData("UPDATE x SET n = LENGTH('a') WHERE n IN (SELECT m FROM s.y)", "UPDATE [x] SET n = (LEN(@p0 + N'x') - 1)\nWHERE (n IN (SELECT m FROM [s].[y]))")]
    [InlineData("DELETE FROM x WHERE n = 2", "DELETE FROM [x]\nWHERE (n = 2)")]
    [InlineData("DROP TABLE IF EXISTS s.x", "DROP TABLE IF EXISTS [s].[x]")]
    public async Task Exec_at_translates_every_statement(string statement, string expected)
    {
        var database = new RecordingDatabase("MSSQL");
        await RunAsync($"EXECUTE db {statement};", database);
        Assert.Equal(expected, Assert.Single(database.Queries).ReplaceLineEndings("\n"));
    }

    // The loader does not know such a target, and said so after the database had run the block (#734).
    [Theory]
    [InlineData("EXECUTE db INTO db.t BEGIN DELETE FROM x; SELECT 1 AS id; END", "db.t")]
    [InlineData("EXEC ('DELETE FROM x') AT db INTO db.t", "db.t")]
    [InlineData("EXECUTE db INTO nowhere BEGIN DELETE FROM x; END", "nowhere")]
    public async Task A_result_with_an_unknown_target_stops_before_the_database_runs_it(string script, string target)
    {
        var database = new RecordingDatabase("MSSQL");
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(script, database));
        Assert.Contains($"into {target}. Nothing was sent.", error.Message);
        Assert.Empty(database.Queries);
    }

    [Theory]
    [InlineData("MSSQL", "ADD \"order\" INT DEFAULT 0", "ALTER TABLE [t] ADD [order] INT DEFAULT 0")]
    [InlineData("MSSQL", "DROP COLUMN \"order\"", "ALTER TABLE [t] DROP COLUMN [order]")]
    [InlineData("MSSQL", "RENAME COLUMN \"my col\" TO \"it's\"", "EXEC sp_rename '[t].[my col]', 'it''s', 'COLUMN'")]
    [InlineData("POSTGRES", "RENAME COLUMN a TO \"order\"", "ALTER TABLE t RENAME COLUMN a TO \"order\"")]
    public async Task Alter_table_quotes_the_names(string dialect, string change, string expected)
    {
        var database = new RecordingDatabase(dialect);
        await RunAsync($"ALTER TABLE db.t {change}", database);
        Assert.Equal(expected, Assert.Single(database.Queries));
    }

    [Fact]
    public async Task Exec_at_translates_truncate_in_a_block()
    {
        var database = new RecordingDatabase("MSSQL");
        await RunAsync("EXEC (DELETE FROM s.y; TRUNCATE TABLE s.x;) AT db", database);
        Assert.Equal(["DELETE FROM [s].[y]", "TRUNCATE TABLE [s].[x]"], database.Queries);
    }

    // The database does not know the temp tables of the script.
    [Fact]
    public async Task A_change_that_needs_a_table_of_the_script_is_not_sent()
    {
        var database = new RecordingDatabase("MSSQL");
        await RunAsync("CREATE TABLE #x (n INT); INSERT INTO #x VALUES (3); DELETE FROM db.t WHERE id IN (SELECT n FROM #x)", database);
        Assert.Empty(database.Queries);
        Assert.Equal([1, 2], database.Written);
    }

    // What docs/reference/connectors/databases says about each connector. Null: the database runs the query.
    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("MSSQL", "SELECT a + 1 FROM db.t", null)]
    [InlineData("MSSQL", "SELECT a FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY a) = 1", "QUALIFY")]
    [InlineData("MSSQL", "SELECT TRY_CAST(a AS INT) FROM db.t", "TRY_CAST")]
    [InlineData("MSSQL", "SELECT TRUNC(a) FROM db.t", "TRUNC")]
    [InlineData("MSSQL", "SELECT ROUND(a) FROM db.t", null)]
    [InlineData("MSSQL", "SELECT RAND() FROM db.t", "RAND")]
    [InlineData("MSSQL", "SELECT HASHBYTES('SHA2_256', a) FROM db.t", "HASHBYTES")]
    [InlineData("MSSQL", "SELECT JSON_VALUE(a, '$.x') FROM db.t", "JSON_VALUE")]
    [InlineData("MSSQL", "SELECT REGEXP_REPLACE(a, 'x', 'y') FROM db.t", "REGEXP_REPLACE")]
    [InlineData("POSTGRES", "SELECT a FROM db.t WHERE active <> 0", null)]
    [InlineData("POSTGRES", "SELECT DATEADD(day, -1, CAST(a AS DATETIME)) FROM db.t", null)]
    [InlineData("POSTGRES", "SELECT SUM(a) / COUNT(*) FROM db.t", "A division of numbers")]
    [InlineData("POSTGRES", "SELECT CAST(SUM(a) AS DECIMAL(18,4)) / COUNT(*) FROM db.t", null)]
    [InlineData("ORACLE", "SELECT a / b FROM db.t", "A division of these numbers")]
    [InlineData("ORACLE", "SELECT CAST(a AS DECIMAL(18,4)) / b FROM db.t", null)]
    [InlineData("ORACLE", "SELECT a FROM db.t WHERE order_date > '2024-01-31'", "A date written as text")]
    [InlineData("ORACLE", "SELECT a FROM db.t WHERE order_date > CAST('2024-01-31' AS DATE)", null)]
    [InlineData("MYSQL", "SELECT DATEADD(day, 1, a) FROM db.t", null)]
    [InlineData("MYSQL", "SELECT a / b FROM db.t", "A division of these numbers")]
    [InlineData("MYSQL", "SELECT a / 2.0 FROM db.t", null)]
    [InlineData("MYSQL", "SELECT a * 1.0 / NULLIF(b, 0) FROM db.t", null)]
    [InlineData("MYSQL", "SELECT CAST(a AS INT) FROM db.t", "CAST")]
    [InlineData("SNOWFLAKE", "SELECT a FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY a) = 1", "QUALIFY")]
    [InlineData("SNOWFLAKE", "SELECT TRY_CAST(a AS INT) FROM db.t", "TRY_CAST")]
    [InlineData("BIGQUERY", "SELECT a FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY a) = 1", "QUALIFY")]
    [InlineData("ODBC", "SELECT x.a, COALESCE(y.b, 0) FROM db.t x JOIN db.u y ON x.a = y.a WHERE NOT (x.a = 1 OR x.b < 2)", null)]
    [InlineData("ODBC", "SELECT a, COUNT(*), SUM(CASE WHEN b > 1 THEN b END) FROM db.t GROUP BY a", null)]
    [InlineData("ODBC", "SELECT a FROM db.t ORDER BY a", "ORDER BY")]
    [InlineData("ODBC", "SELECT TOP 3 a FROM db.t", "")]
    public async Task The_pages_of_the_connectors_are_right(string dialect, string query, string? keptBy)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        var database = new RecordingDatabase(dialect);
        evaluator.Connections["db"] = database;
        var refused = await Record.ExceptionAsync(() => PushdownEngine.TranslateAsync(Parse(query).Statements[0], database, "db", evaluator));
        var part = (refused as NotSentException)?.Part;
        if (keptBy == null) Assert.Null(part);
        else Assert.Contains(keptBy, part);
    }

    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("SELECT id FROM db.t WHERE id > 1", "db can run the query.")]
    [InlineData("SELECT id FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY id) = 1", "This part is not sent to db: QUALIFY.")]
    [InlineData("SELECT INITCAP(id) AS n FROM db.t", "This part is not sent to db: INITCAP.")]
    public async Task Explain_says_why_the_engine_runs_a_query(string query, string expected)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.Connections["db"] = new RecordingDatabase("MSSQL");
        await evaluator.Evaluate(Parse("EXPLAIN " + query));
        Assert.Contains(evaluator.LastResult!.Rows, row => row["Plan Notes"]?.ToString()?.Contains(expected) == true);
    }

    [Theory]
    [InlineData("MYSQL", @"'it''s a\\b @p1'")]
    [InlineData("POSTGRES", @"'it''s a\b @p1'")]
    [InlineData("MSSQL", @"'it''s a\b @p1'")]
    public void A_text_in_a_table_definition_stays_the_same(string dialect, string expected) => Assert.Equal(expected + " 'y'",
        new ETL_SQL.Core.Data.CompiledSql("@p0 @p1", new() { ["@p0"] = @"it's a\b @p1", ["@p1"] = "y" }).ToEscapedSql(TestDialects.Of(dialect)));

    [Theory]
    [InlineData("MSSQL", "1.5 CAST(1 AS BIT) '2024-02-29'")]
    [InlineData("ORACLE", "1.5 1 '2024-02-29'")]
    [InlineData("POSTGRES", "1.5 TRUE '2024-02-29'")]
    public void A_value_in_a_table_definition_does_not_depend_on_the_language_of_the_computer(string dialect, string expected)
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new("de-DE");
        try
        {
            Assert.Equal(expected, new ETL_SQL.Core.Data.CompiledSql("@p0 @p1 @p2",
                new() { ["@p0"] = 1.5d, ["@p1"] = true, ["@p2"] = new DateOnly(2024, 2, 29) }).ToEscapedSql(TestDialects.Of(dialect)));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public async Task Paged_foreach_keeps_the_limit_of_the_query()
    {
        var database = new RecordingDatabase("POSTGRES");
        Assert.Equal("n: 1 | 2", await RunAsync(
            "SET FOREACH_PAGE_SIZE = 1; CREATE TABLE #x (n INT); FOREACH @r IN (SELECT id FROM db.t QUALIFY id <= 2 ORDER BY id LIMIT 2) BEGIN INSERT INTO #x VALUES (@r.id); END; SELECT * FROM #x", database));
        Assert.Empty(database.Queries);
    }

    [Fact]
    public async Task A_refused_select_into_does_not_empty_the_destination()
    {
        var database = new RecordingDatabase("MSSQL");
        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync("CREATE TABLE #s (id INT, other INT); INSERT INTO #s VALUES (9, 9); SELECT id, other INTO db.t FROM #s", database));

        Assert.Contains("has no column 'other'", error.Message);
        Assert.False(database.Emptied);

        await RunAsync("CREATE TABLE #s (id INT); INSERT INTO #s VALUES (9); SELECT id INTO db.t FROM #s", database);
        Assert.True(database.Emptied);
        Assert.Equal([9], database.Written);

        database.Written.Clear();
        await RunAsync("CREATE TABLE #s (id INT); SELECT id INTO db.t FROM #s", database = new RecordingDatabase("MSSQL"));
        Assert.True(database.Emptied);
    }

    [Theory]
    [InlineData("db.f(a.id) f")]
    [InlineData("(SELECT * FROM db.f(a.id) x) f")]
    [InlineData("STRING_SPLIT(TOUCH(a.id), ',') f")]
    [InlineData("STRING_SPLIT(SET_JOB_STATE('k', 'v'), ',') f")]
    [InlineData("(SELECT TOUCH(a.id) AS t) s CROSS APPLY STRING_SPLIT('x', ',') f")]
    [InlineData("STRING_SPLIT('x', ',') s JOIN #a b ON TOUCH(b.id) = 'x' CROSS APPLY STRING_SPLIT('x', ',') f")]
    public async Task Star_never_runs_a_foreign_function_to_find_its_columns(string source)
    {
        var database = new RecordingDatabase("MSSQL");
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(
            "CREATE TABLE #a (id INT); INSERT INTO #a VALUES (1); CREATE TABLE #touched (n INT); "
            + "CREATE FUNCTION TOUCH(@n INT) RETURNS STRING AS BEGIN INSERT INTO #touched VALUES (@n); RETURN 'x'; END; "
            + $"SELECT * FROM #a a CROSS APPLY {source}", database));
        Assert.Contains("Name the columns instead of using *", error.Message);
        Assert.Equal(0, database.Reads);
    }

    [Fact]
    public async Task Star_reads_an_earlier_subquery_only_once()
        => Assert.Equal("n: 1", await RunAsync(
            "CREATE TABLE #a (id INT); INSERT INTO #a VALUES (1); CREATE TABLE #touched (n INT); "
            + "CREATE FUNCTION TOUCH(@n INT) RETURNS STRING AS BEGIN INSERT INTO #touched VALUES (@n); RETURN 'x'; END; "
            + "SELECT * INTO #out FROM #a a JOIN (SELECT id AS i, TOUCH(id) AS t FROM #a) s ON s.i = a.id CROSS APPLY STRING_SPLIT('x', ',') f; "
            + "SELECT COUNT(*) AS n FROM #touched", new RecordingDatabase("MSSQL")));

    [Theory]
    [InlineData("INSERT INTO db.u SELECT id EXPECT < 3 ON FAILURE THROW FROM db.t")]
    [InlineData("FOREACH @r IN (SELECT id EXPECT < 3 ON FAILURE THROW FROM db.t) BEGIN PRINT @r.id; END")]
    public async Task Expect_rules_hold_when_the_source_is_a_database(string script)
    {
        var database = new RecordingDatabase("MSSQL");
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(script, database));
        Assert.Empty(database.Queries);
        Assert.Empty(database.Written);
    }

    [Fact]
    public async Task A_tag_follows_the_value_to_the_column_that_receives_it()
    {
        const string script =
            "CREATE TABLE #t (ssn INT /* @pii: true */, v INT); INSERT INTO #t VALUES (1, 2); "
            + "CREATE TABLE #x (p INT, q INT); INSERT INTO #x SELECT ssn /* @pii: true */, v FROM #t";
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(Parse(script));
        Assert.Equal("true", evaluator.LineageTracker.GetColumnMetadata("#x", "p")?.GetValueOrDefault("pii"));
        Assert.Null(evaluator.LineageTracker.GetColumnMetadata("#x", "ssn")?.GetValueOrDefault("pii"));

        var analyzer = new ETL_SQL.Analysis.Lineage.LineageAnalyzer(new LineageTracker(ETL_SQL.Common.NullLogger.Instance));
        analyzer.Analyze(Parse(script));
        Assert.Equal("true", analyzer.Tracker.GetColumnMetadata("#x", "p")?.GetValueOrDefault("pii"));
        Assert.Null(analyzer.Tracker.GetColumnMetadata("#x", "ssn")?.GetValueOrDefault("pii"));
    }

    private static Script Parse(string script) => new Parser(new Lexer(script).Tokenize(), script).Parse();

    private static string Compile(string query, string dialect)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        return new QueryCompiler(evaluator).CompileQuery(Assert.Single(Parse(query + ";").Statements), TestDialects.Of(dialect)).Sql;
    }

    private static async Task<string> RunAsync(string script, IDataSource database)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = false;
        evaluator.Connections["db"] = database;
        await evaluator.Evaluate(Parse(script));
        var table = evaluator.LastResult;
        return table == null ? "" : $"{string.Join(",", table.ColumnNames)}: {string.Join(" | ", table.Rows.Select(row => row[0] is DateOnly or DateTime ? ETL_SQL.Core.Data.TypeConverter.ToInvariantText(row[0]) : row[0]))}";
    }

    /// <summary>A database with the rows 1, 2 and 3. It records the queries that it is sent.</summary>
    private sealed class RecordingDatabase(string dialect) : IDatabaseSource
    {
        public List<string> Queries { get; } = [];
        public List<object?> Written { get; } = [];
        public bool Emptied { get; private set; }
        public int Reads { get; private set; }

        /// <summary>One row with the date d and the time x, instead of the ids.</summary>
        public bool HoldsDates { get; init; }
        public WriteContract Writes { get; } = new(ReplaceMethod.EmptyThenFill, ChangeMethod.Rewrite);
        public string ConnectorType => "MOCK";
        public string Path => "mock";
        public Dictionary<string, string>? Options => null;
        public string ConnectionString => "mock";
        public string Dialect => dialect;
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect => TestDialects.Of(Dialect);
        public bool SupportsSqlPushdown => true;

        public async IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null)
        {
            if (sql.EndsWith(" WHERE 1 = 0", StringComparison.Ordinal))
            {
                // The question for the types of the columns. The numbers a and b are only for this.
                var empty = new DataTable();
                empty.SetColumns(HoldsDates ? ["d", "x"] : ["id", "a", "b"]);
                empty.Schema.SetTypes([.. (HoldsDates ? new[] { "DATE", "TIME" } : ["INT", "INT", "INT"]).Select(DeclaredType.Of)]);
                yield return empty;
                yield break;
            }
            Queries.Add(sql);
            await foreach (var batch in ReadBatches()) yield return batch;
        }

        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
        {
            Reads++;
            var table = new DataTable();
            if (HoldsDates)
            {
                table.SetColumns(["d", "x"]);
                table.Rows.Add(new Row(table.Schema, [new DateOnly(2026, 3, 4), new TimeSpan(10, 11, 12)]));
                yield return table;
                yield break;
            }
            table.SetColumns(["id"]);
            foreach (var id in new[] { 1, 2, 3 }) table.Rows.Add(new Row(table.Schema, [id]));
            yield return table;
            await Task.CompletedTask;
        }

        public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false)
        {
            await foreach (var batch in batches) Written.AddRange(batch.Rows.Select(row => row[0]));
        }

        public Task TruncateAsync() { Emptied = true; return Task.CompletedTask; }
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(HoldsDates ? ["d", "x"] : ["id"]);
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => GetColumnsAsync();
        public Task<IEnumerable<string>> GetTablesAsync() => Task.FromResult<IEnumerable<string>>([]);
        public Task<IEnumerable<string>> GetViewsAsync() => GetTablesAsync();
        public Task<string> GetVersionAsync() => Task.FromResult("1.0");
        public HashSet<string> GetSupportedFunctions() => [];
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
