using System.Globalization;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// Two result columns with the same name both showed the value of the first one, and DISTINCT and UNION dropped rows
/// (#351). Each column now has its own name (v, v_1) and its own value. A stored table must get its names from the author.
/// </summary>
public class RepeatedColumnNameTests
{
    private const string Setup =
        "CREATE TABLE #t (id INT, v INT); INSERT INTO #t VALUES (1, 5), (2, 6), (3, 7); "
        + "CREATE TABLE #u (id INT, v INT); INSERT INTO #u VALUES (1, 50), (2, 60), (3, 70); ";

    private const string Spill =
        "SET TEMP_TABLE_SPILL_THRESHOLD = 1; SET EXTERNAL_SORT_CHUNK_SIZE = 1; SET JOIN_SPILL_THRESHOLD = 1; SET WINDOW_SPILL_THRESHOLD = 1; ";

    public static TheoryData<string, string> Queries() => new()
    {
        { "SELECT 10 AS c, v AS c FROM #t", "c,c_1: 10,5 | 10,6 | 10,7" },
        { "SELECT v AS c, 10 AS c, id AS C FROM #t", "c,c_1,C_2: 5,10,1 | 6,10,2 | 7,10,3" },
        { "SELECT 10 AS c, v AS c, 1 AS c_1 FROM #t", "c,c_2,c_1: 10,5,1 | 10,6,1 | 10,7,1" },
        { "SELECT DISTINCT 10 AS c, v AS c FROM #t", "c,c_1: 10,5 | 10,6 | 10,7" },
        { "SELECT 10 AS c, v AS c FROM #t UNION SELECT 10 AS c, v AS c FROM #t", "c,c_1: 10,5 | 10,6 | 10,7" },
        { "SELECT 10 AS c, v AS c FROM #t UNION ALL SELECT 1 AS c, 2 AS c", "c,c_1: 1,2 | 10,5 | 10,6 | 10,7" },
        { "SELECT 10 AS c, v AS c FROM #t EXCEPT SELECT 10 AS c, 6 AS c", "c,c_1: 10,5 | 10,7" },
        { "SELECT 10 AS c, v AS c FROM #t INTERSECT SELECT 10 AS c, 6 AS c", "c,c_1: 10,6" },
        { "SELECT 10 AS c, v AS c, COUNT(*) AS n FROM #t GROUP BY v", "c,c_1,n: 10,5,1 | 10,6,1 | 10,7,1" },
        { "SELECT id AS c, v AS c, SUM(v) AS c FROM #t GROUP BY id, v", "c,c_1,c_2: 1,5,5 | 2,6,6 | 3,7,7" },
        { "SELECT MIN(v) AS c, MAX(v) AS c FROM #t", "c,c_1: 5,7" },
        { "SELECT v AS c, SUM(id) AS c, MAX(id) AS c FROM #t GROUP BY v", "c,c_1,c_2: 5,1,1 | 6,2,2 | 7,3,3" },
        { "SELECT v AS c, SUM(id) AS c FROM #t GROUP BY v HAVING SUM(id) > 1", "c,c_1: 6,2 | 7,3" },
        { "SELECT id AS c, v AS c, ROW_NUMBER() OVER (ORDER BY v DESC) AS c FROM #t", "c,c_1,c_2: 1,5,3 | 2,6,2 | 3,7,1" },
        { "SELECT 10 AS c, v AS c FROM #t ORDER BY v DESC", "c,c_1: 10,7 | 10,6 | 10,5" },
        { "SELECT TOP 2 10 AS c, v AS c FROM #t ORDER BY v DESC", "c,c_1: 10,7 | 10,6" },
        { "SELECT a.v, b.v FROM #t a JOIN #u b ON a.id = b.id", "v,v_1: 5,50 | 6,60 | 7,70" },
        { "SELECT DISTINCT a.v, b.v FROM #t a CROSS JOIN #u b WHERE a.id = 1", "v,v_1: 5,50 | 5,60 | 5,70" },
        { "SELECT a.v, b.v FROM #t a JOIN #u b ON a.id = b.id ORDER BY b.v DESC", "v,v_1: 7,70 | 6,60 | 5,50" },
        { "SELECT a.v, b.v FROM #t a LEFT JOIN #u b ON a.id = b.id + 1", "v,v_1: 5,null | 6,50 | 7,60" },
        { "SELECT * FROM (SELECT 10 AS c, v AS c FROM #t) s", "c,c_1: 10,5 | 10,6 | 10,7" },
        { "WITH q AS (SELECT 10 AS c, v AS c FROM #t) SELECT * FROM q", "c,c_1: 10,5 | 10,6 | 10,7" },
        { "WITH q(x, y) AS (SELECT 10 AS c, v AS c FROM #t) SELECT x, y FROM q", "x,y: 10,5 | 10,6 | 10,7" },
        { "WITH q(v, id) AS (SELECT id, v FROM #t) SELECT id, v FROM q", "id,v: 5,1 | 6,2 | 7,3" },
        { "CREATE TABLE #x (p INT, q INT); INSERT INTO #x SELECT 10 AS c, v AS c FROM #t; SELECT p, q FROM #x", "p,q: 10,5 | 10,6 | 10,7" },
        { "CREATE TABLE #x (id INT, v INT); INSERT INTO #x SELECT id AS v, v AS v FROM #u; SELECT * FROM #x", "id,v: 1,50 | 2,60 | 3,70" },
        { "SELECT id AS k, v FROM #t UNION ALL SELECT id AS v, v AS v FROM #u", "k,v: 1,5 | 1,50 | 2,6 | 2,60 | 3,7 | 3,70" },
        { "SELECT 10 AS c, id AS c FROM #t ORDER BY 2 DESC", "c,c_1: 10,1 | 10,2 | 10,3" },
        { "EXEC('SELECT 10 AS c, v AS c FROM #t')", "c,c_1: 10,5 | 10,6 | 10,7" },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public async Task Each_column_has_its_own_value(string query, string expected)
    {
        Assert.Equal(expected, await RunAsync(Setup + query, sorted: !query.Contains(" ORDER BY v DESC", StringComparison.Ordinal) && !query.Contains("ORDER BY b.v")));
        Assert.Equal(expected, await RunAsync(Spill + Setup + query, sorted: !query.Contains(" ORDER BY v DESC", StringComparison.Ordinal) && !query.Contains("ORDER BY b.v")));
    }

    [Fact]
    public async Task For_json_keeps_both_values()
    {
        var result = await RunAsync(Setup + "SELECT 10 AS c, v AS c FROM #t WHERE id = 1 FOR JSON PATH", sorted: false);
        Assert.Contains("\"c\":10", result.Replace(" ", ""));
        Assert.Contains("\"c_1\":5", result.Replace(" ", ""));
    }

    [Theory]
    [InlineData("SELECT 10 AS c, v AS c INTO #x FROM #t")]
    [InlineData("SELECT a.v, b.v INTO #x FROM #t a JOIN #u b ON a.id = b.id")]
    [InlineData("SELECT a.*, b.* INTO #x FROM #t a JOIN #u b ON a.id = b.id")]
    [InlineData("SELECT a.v, b.v INTO f FROM #t a JOIN #u b ON a.id = b.id")]
    public async Task A_stored_table_needs_names_from_the_author(string statement)
    {
        var path = Path.Combine(Path.GetTempPath(), $"repeated-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(path, "kept\r\n1\r\n");
        try
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(
                $"CREATE CONNECTION f AS FLATFILE(PATH='{path}'); " + Setup + statement, sorted: false));

            var name = statement.Contains(" AS c") ? "c" : statement.Contains('*') ? "id" : "v";
            Assert.Contains($"more than one column named '{name}'", error.Message);
            Assert.Equal("kept\r\n1\r\n", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Insert_refuses_repeated_names_for_another_number_of_columns()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync(Setup + "INSERT INTO #t SELECT 1 AS c, 2 AS c, 3 AS c", sorted: false));
        Assert.Contains("returns 3 column(s), but 2 are needed", error.Message);
    }

    [Fact]
    public async Task Native_sql_results_have_unique_names()
    {
        const string native = "BEGIN SELECT 1 AS c, 2 AS c END";
        await WithSqliteAsync(async connection =>
        {
            Assert.Equal("c,c_1: 1,2", await RunAsync($"{connection} EXECUTE db {native}", sorted: false));
            Assert.Equal("c,c_1: 1,2", await RunAsync($"{connection} EXEC('SELECT 1 AS c, 2 AS c') AT db", sorted: false));

            foreach (var into in new[] { $"EXECUTE db INTO #x {native}", "EXEC('SELECT 1 AS c, 2 AS c') AT db INTO #x" })
            {
                var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"{connection} {into}", sorted: false));
                Assert.Contains("INTO #x: the query returns more than one column named 'c'", error.Message);
            }
        });
    }

    [Theory]
    [InlineData("SELECT Id AS c, Amount AS c FROM db.Orders", "c,c_1: 1,50")]
    [InlineData("SELECT * FROM (SELECT Id AS c, Amount AS c FROM db.Orders) s", "c,c_1: 1,50")]
    [InlineData("CREATE TABLE #r (a INT, b INT); FOREACH @row IN (SELECT Id AS c, Amount AS c FROM db.Orders) BEGIN INSERT INTO #r VALUES (@row.c, @row.c_1); END; SELECT * FROM #r", "a,b: 1,50")]
    public async Task A_query_that_the_database_runs_has_unique_names(string query, string expected)
    {
        var database = new RepeatedNameDatabase();
        Assert.Equal(expected, await RunAsync(query, sorted: false, database));
        Assert.NotEmpty(database.Queries);
    }

    [Fact]
    public async Task Select_into_refuses_repeated_names_from_a_database()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync("SELECT * INTO #x FROM db.Orders", sorted: false, new RepeatedNameDatabase()));
        Assert.Contains("more than one column named 'c'", error.Message);
    }

    [Fact]
    public void Names_that_are_unique_are_not_copied()
    {
        string[] names = ["a", "b"];
        Assert.Same(names, TableSchema.MakeUnique(names));
        Assert.Equal(["a", "A_2", "b"], TableSchema.MakeUnique(["a", "A", "b"], reserved: ["a_1"]));
    }

    private static async Task WithSqliteAsync(Func<string, Task> test)
    {
        var path = Path.Combine(Path.GetTempPath(), $"repeated-{Guid.NewGuid():N}.db");
        try
        {
            await test($"CREATE CONNECTION db AS SQLITE(DATABASE='{path.Replace('\\', '/')}');");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static async Task<string> RunAsync(string script, bool sorted, IDataSource? database = null)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = false;
        if (database != null) evaluator.Connections["db"] = database;
        await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());
        var table = evaluator.LastResult!;
        // Read by name, as the hosts do.
        var rows = table.Rows.Select(row => string.Join(",", table.ColumnNames.Select(name =>
            Convert.ToString(row[name] ?? "null", CultureInfo.InvariantCulture))));
        if (sorted) rows = rows.Order(StringComparer.Ordinal);
        return $"{string.Join(",", table.ColumnNames)}: {string.Join(" | ", rows)}";
    }

    /// <summary>A database that runs the query itself and returns two columns named c.</summary>
    private sealed class RepeatedNameDatabase : IDatabaseSource
    {
        public List<string> Queries { get; } = [];
        public string ConnectorType => "MOCK";
        public string Path => "mock";
        public Dictionary<string, string>? Options => null;
        public string ConnectionString => "mock";
        public string Dialect => "MSSQL";
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect => TestDialects.Of(Dialect);
        public bool SupportsSqlPushdown => true;

        public async IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null)
        {
            Queries.Add(sql);
            var table = new DataTable();
            table.SetColumns(["c", "c"]);
            table.Rows.Add(new Row(table.Schema, [1, 50]));
            yield return table;
            await Task.CompletedTask;
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => throw new NotSupportedException();
        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>([]);
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => GetColumnsAsync();
        public Task<IEnumerable<string>> GetTablesAsync() => GetColumnsAsync();
        public Task<IEnumerable<string>> GetViewsAsync() => GetColumnsAsync();
        public Task<string> GetVersionAsync() => Task.FromResult("1.0");
        public HashSet<string> GetSupportedFunctions() => [];
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
