using ETL_SQL.App;
using ETL_SQL.Core;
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
    [InlineData("MSSQL", "SELECT a FROM db.t LIMIT 5", "TOP (@p0) a")]
    [InlineData("MSSQL", "SELECT DISTINCT TOP 5 a FROM db.t", "DISTINCT TOP (@p0) a")]
    [InlineData("MSSQL", "SELECT TOP 5 WITH TIES a FROM db.t ORDER BY a", "TOP (@p0) WITH TIES a")]
    [InlineData("MSSQL", "SELECT a FROM db.t ORDER BY a FETCH FIRST 5 ROWS WITH TIES", "TOP (@p0) WITH TIES a")]
    [InlineData("MSSQL", "SELECT a FROM db.t ORDER BY a LIMIT 5 OFFSET 2", "FETCH NEXT")]
    [InlineData("POSTGRES", "SELECT TOP 5 a FROM db.t", "LIMIT @p0")]
    [InlineData("MYSQL", "SELECT TOP 5 a FROM db.t ORDER BY a", "LIMIT @p0")]
    [InlineData("POSTGRES", "SELECT a FROM db.t LIMIT 5", "LIMIT @p0")]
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
    [InlineData("ORACLE", "SELECT TOP 5 a FROM db.t", "LIMIT")]
    [InlineData("ORACLE", "SELECT a FROM db.t LIMIT 5", "LIMIT")]
    [InlineData("MSSQL", "SELECT a FROM db.t ORDER BY ALL", "ORDER BY ALL")]
    [InlineData("MSSQL", "SELECT a, COUNT(*) AS n FROM db.t GROUP BY ROLLUP (a)", "ROLLUP")]
    [InlineData("MSSQL", "SELECT a FROM db.t UNION BY NAME SELECT a FROM db.u", "BY NAME")]
    public void A_clause_that_cannot_be_sent_is_refused(string dialect, string query, string named)
        => Assert.Contains(named, Assert.Throws<NotSupportedException>(() => Compile(query, dialect)).Message);

    [Theory]
    [InlineData("MSSQL", "SELECT id FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY id DESC) = 1", "id: 3")]
    [InlineData("ORACLE", "SELECT id FROM db.t ORDER BY id LIMIT 2", "id: 1 | 2")]
    [InlineData("ORACLE", "SELECT TOP 1 id FROM db.t ORDER BY id DESC", "id: 3")]
    [InlineData("POSTGRES", "SELECT TOP 1 WITH TIES id FROM db.t ORDER BY id", "id: 1")]
    [InlineData("ORACLE", "SELECT id FROM db.t ORDER BY id FETCH FIRST 2 ROWS WITH TIES", "id: 1 | 2")]
    [InlineData("MSSQL", "SELECT id INTO #x FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY id DESC) = 1; SELECT * FROM #x", "id: 3")]
    [InlineData("MSSQL", "CREATE TABLE #x (n INT); FOREACH @r IN (SELECT id FROM db.t QUALIFY ROW_NUMBER() OVER (ORDER BY id DESC) = 1) BEGIN INSERT INTO #x VALUES (@r.id); END; SELECT * FROM #x", "n: 3")]
    [InlineData("MSSQL", "SELECT MEDIAN(id) AS m FROM db.t", "m: 2.0")]
    [InlineData("POSTGRES", "SELECT LISTAGG(id, '-') AS s FROM db.t", "s: 1-2-3")]
    [InlineData("POSTGRES", "SELECT TRUNCATE(id, 0) AS n FROM db.t", "n: 1 | 2 | 3")]
    [InlineData("ORACLE", "SELECT POW(id, 2) AS n FROM db.t", "n: 1 | 4 | 9")]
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
    public async Task A_function_that_the_database_has_is_sent(string dialect, string script)
    {
        var database = new RecordingDatabase(dialect);
        await RunAsync(script, database);
        Assert.Single(database.Queries);
    }

    // The date part was sent as the name of a column (#594).
    [Theory]
    [InlineData("POSTGRES", "DATEPART(YEAR, d)", "2026")]
    [InlineData("POSTGRES", "DATEPART(SECOND, x)", "12")]
    [InlineData("POSTGRES", "DATEDIFF(DAY, d, '2026-03-10')", "6")]
    [InlineData("POSTGRES", "DATEADD(MONTH, 1, d)", "2026-04-04")]
    [InlineData("POSTGRES", "DATENAME(MONTH, d)", "March")]
    [InlineData("POSTGRES", "DATE_TRUNC(MONTH, d)", "2026-03-01")]
    [InlineData("POSTGRES", "DATE_PART(MONTH, d)", "3")]
    [InlineData("MYSQL", "DATEDIFF(DAY, d, '2026-03-10')", "6")]
    [InlineData("MYSQL", "DATEPART(YEAR, d)", "2026")]
    [InlineData("ORACLE", "DATEPART(YEAR, d)", "2026")]
    [InlineData("ORACLE", "DATEADD(DAY, 1, d)", "2026-03-05")]
    [InlineData("SNOWFLAKE", "DATEPART(YEAR, d)", "2026")]
    [InlineData("BIGQUERY", "DATEPART(YEAR, d)", "2026")]
    [InlineData("ODBC", "DATEPART(YEAR, d)", "2026")]
    [InlineData("MSSQL", "DATE_TRUNC(MONTH, d)", "2026-03-01")]
    [InlineData("MSSQL", "DATEPART(WEEK, d)", "10")]
    [InlineData("MSSQL", "DATENAME(QUARTER, d)", "Q1")]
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
    [InlineData("MYSQL", "SELECT id FROM db.t GROUP BY id HAVING AVG(DISTINCT id) > 1", "AVG(DISTINCT id)")]
    [InlineData("POSTGRES", "SELECT JSON_AGG(DISTINCT id) AS n FROM db.t", "JSON_AGG(DISTINCT id)")]
    [InlineData("POSTGRES", "SELECT COUNT(*) FILTER (WHERE id > 1) AS n FROM db.t", "COUNT(*) FILTER (WHERE (id > @p0))")]
    [InlineData("POSTGRES", "SELECT JSON_AGG(id) FILTER (WHERE id > 1) AS n FROM db.t", "JSON_AGG(id) FILTER (WHERE (id > @p0))")]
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
        return new QueryCompiler(evaluator).CompileQuery(Assert.Single(Parse(query + ";").Statements), dialect).Sql;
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
        public bool SupportsSqlPushdown => true;

        public async IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null)
        {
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
