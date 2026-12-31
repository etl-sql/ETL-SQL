using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #751: MySQL reads a date in a calculation as a number, so <c>d + 1</c> was 20240132 there. The translator now
/// asks for the types of the columns. The database has a table t with the date d, the moment m, the time x and the numbers
/// n and i, and a table u with the number d and the date e.
/// </summary>
[Trait("CompatBreak", "0.25")]
public class PushedDateCalculationTests
{
    [Theory]
    // A date
    [InlineData("SELECT d + 1 AS v FROM db.t", "DATE_ADD(d, INTERVAL 1 DAY)")]
    [InlineData("SELECT d - 1 AS v FROM db.t", "DATE_ADD(d, INTERVAL (0 - 1) DAY)")]
    [InlineData("SELECT m + 1 AS v FROM db.t", "DATE_ADD(m, INTERVAL 1 DAY)")]
    [InlineData("SELECT 1 AS v FROM db.t WHERE d + 1 > CURRENT_DATE", "DATE_ADD(d, INTERVAL 1 DAY)")]
    [InlineData("SELECT MAX(d) + 1 AS v FROM db.t", "DATE_ADD(MAX(d), INTERVAL 1 DAY)")]
    [InlineData("SELECT d + 1 + 1 AS v FROM db.t", "DATE_ADD(DATE_ADD(d, INTERVAL 1 DAY), INTERVAL 1 DAY)")]
    [InlineData("SELECT CASE WHEN i > 1 THEN d END + 1 AS v FROM db.t", "DATE_ADD(CASE")]
    [InlineData("SELECT db.t.d + 1 AS v FROM db.t", "DATE_ADD(t.d, INTERVAL 1 DAY)")]
    // Numbers
    [InlineData("SELECT n + 1 AS v FROM db.t", "(n + 1)")]
    [InlineData("SELECT n - i AS v FROM db.t", "(n - i)")]
    [InlineData("SELECT SUM(n) + 1 AS v FROM db.t", "(SUM(n) + 1)")]
    [InlineData("SELECT ROUND(n, 1) + 1 AS v FROM db.t", "(ROUND(n, 1) + 1)")]
    [InlineData("SELECT COALESCE(n, 0) + i AS v FROM db.t", "(COALESCE(n, 0) + i)")]
    [InlineData("SELECT YEAR(d) + 1 AS v FROM db.t", "(YEAR(d) + 1)")]
    [InlineData("SELECT DATEDIFF(day, d, m) + 1 AS v FROM db.t", "+ 1)")]
    [InlineData("SELECT own_function(d) + 1 AS v FROM db.t", "(own_function(d) + 1)")]
    // Where the column comes from
    [InlineData("SELECT b.e + 1 AS v FROM db.t a JOIN db.u b ON a.i = b.d", "DATE_ADD(b.e, INTERVAL 1 DAY)")]
    [InlineData("SELECT b.d + 1 AS v FROM db.t a JOIN db.u b ON a.i = b.d", "(b.d + 1)")]
    [InlineData("SELECT e + n AS v FROM db.t a JOIN db.u b ON a.i = b.d", null)]
    [InlineData("SELECT d + 1 AS v FROM db.t a JOIN db.u b ON a.i = b.d", null)]
    [InlineData("SELECT s.k + 1 AS v FROM db.u b JOIN (SELECT d AS k FROM db.t) s ON s.k = b.d", "DATE_ADD(s.k, INTERVAL 1 DAY)")]
    [InlineData("SELECT s.k + 1 AS v FROM db.u b JOIN (SELECT n AS k FROM db.t) s ON s.k = b.d", "(s.k + 1)")]
    [InlineData("SELECT s.d + 1 AS v FROM db.u b JOIN (SELECT * FROM db.t) s ON s.i = b.d", "DATE_ADD(s.d, INTERVAL 1 DAY)")]
    [InlineData("SELECT s.n + 1 AS v FROM db.u b JOIN (SELECT * FROM db.t) s ON s.i = b.d", "(s.n + 1)")]
    [InlineData("SELECT n AS k FROM db.t ORDER BY k + 1", "(k + 1)")]
    [InlineData("SELECT d AS k FROM db.t ORDER BY k + 1", "DATE_ADD(k, INTERVAL 1 DAY)")]
    // The name is a column and also another selected item
    [InlineData("SELECT d AS n FROM db.t ORDER BY n + 1", null)]
    // Not sent: the engine has another answer, or an error
    [InlineData("SELECT d - m AS v FROM db.t", null)]
    [InlineData("SELECT d + i AS v FROM db.t", null)]
    [InlineData("SELECT x + 1 AS v FROM db.t", null)]
    [InlineData("SELECT EOMONTH(d) + 1 AS v FROM db.t", null)]
    [InlineData("SELECT COALESCE(d, m) + 1 AS v FROM db.t", null)]
    [InlineData("SELECT unknown + 1 AS v FROM db.t", null)]
    [InlineData("SELECT s.k + 1 AS v FROM db.u b JOIN (SELECT s.k FROM db.t) s ON s.k = b.d", null)]
    public async Task Mysql_adds_days_to_a_date(string query, string? sent)
    {
        var database = new TypedDatabase("MYSQL");
        if (sent == null)
        {
            // The engine then calculates. This database has no rows, and for some of these queries that is an error.
            await Record.ExceptionAsync(() => RunAsync(query, database));
            Assert.DoesNotContain(database.Queries, asked => asked.Contains(" + ") || asked.Contains(" - "));
            return;
        }
        await RunAsync(query, database);
        Assert.Contains(sent, Assert.Single(database.Queries));
    }

    [Theory]
    [InlineData("UPDATE db.t SET d = d + 1, n = n + 1 WHERE d - 1 > m", "UPDATE t SET d = DATE_ADD(d, INTERVAL 1 DAY), n = (n + 1)\nWHERE (DATE_ADD(d, INTERVAL (0 - 1) DAY) > m)")]
    [InlineData("UPDATE db.t SET n = (SELECT MAX(d) FROM db.u) + 1", "UPDATE t SET n = ((SELECT MAX(d) FROM u) + 1)")]
    [InlineData("UPDATE db.t SET d = (SELECT MAX(e) FROM db.u) + 1", "UPDATE t SET d = DATE_ADD((SELECT MAX(e) FROM u), INTERVAL 1 DAY)")]
    [InlineData("UPDATE db.t SET n = 1 WHERE EXISTS (SELECT 1 FROM db.u y WHERE y.e > t.d + 1)", "UPDATE t SET n = 1\nWHERE (EXISTS (SELECT 1 FROM u AS y WHERE (y.e > DATE_ADD(t.d, INTERVAL 1 DAY))))")]
    [InlineData("DELETE FROM db.t WHERE d + 1 < m", "DELETE FROM t\nWHERE (DATE_ADD(d, INTERVAL 1 DAY) < m)")]
    [InlineData("INSERT INTO db.t (d) SELECT e + 1 FROM db.u", "INSERT INTO t (d)\nSELECT DATE_ADD(e, INTERVAL 1 DAY) FROM u")]
    [InlineData("FOREACH @r IN (SELECT d + 1 AS v FROM db.t) BEGIN PRINT 'x'; END", "SELECT DATE_ADD(d, INTERVAL 1 DAY) AS v FROM t")]
    [InlineData("EXEC (UPDATE t SET d = d + 1) AT db", "UPDATE t SET d = DATE_ADD(d, INTERVAL 1 DAY)")]
    [InlineData("EXEC (WITH c (k) AS (SELECT d FROM t) SELECT k + 1 AS v FROM c) AT db", "WITH c (k) AS (SELECT d FROM t) SELECT DATE_ADD(k, INTERVAL 1 DAY) AS v FROM c")]
    public async Task Each_statement_adds_days_to_a_date(string script, string sent)
    {
        var database = new TypedDatabase("MYSQL");
        await RunAsync(script, database);
        Assert.Equal(sent, Assert.Single(database.Queries));
    }

    [Fact]
    public async Task A_rule_of_a_new_table_adds_days_to_a_date()
    {
        var database = new TypedDatabase("MYSQL");
        await RunAsync("CREATE TABLE db.w (a DATE, b DATE, n INT, CHECK (b > a + 1), CHECK (n + 1 > 0))", database);
        var sent = Assert.Single(database.Queries);
        Assert.Contains("CHECK ((b > DATE_ADD(a, INTERVAL 1 DAY)))", sent);
        Assert.Contains("CHECK (((n + 1) > 0))", sent);
        Assert.Empty(database.Questions);
    }

    [Theory]
    [InlineData("MYSQL", "SELECT n * 2, d FROM db.t WHERE n > 1", 0)]
    [InlineData("MYSQL", "SELECT DATEADD(day, 1, d) FROM db.t", 0)]
    [InlineData("MYSQL", "SELECT n + 1, d - 1 FROM db.t", 1)]
    [InlineData("MYSQL", "SELECT a.n + 1 FROM db.t a JOIN db.u b ON a.i = b.d", 1)]
    [InlineData("MYSQL", "SELECT n + 1 FROM db.t a JOIN db.u b ON a.i = b.d", 2)]
    [InlineData("MSSQL", "SELECT n + 1 FROM db.t", 0)]
    [InlineData("POSTGRES", "SELECT n + 1 FROM db.t", 0)]
    [InlineData("ORACLE", "SELECT n + 1 FROM db.t", 0)]
    // This connection may lead to MySQL.
    [InlineData("ODBC", "SELECT n + 1 FROM db.t", 1)]
    public async Task The_database_is_asked_for_types_only_when_they_matter(string dialect, string query, int questions)
    {
        var database = new TypedDatabase(dialect);
        await RunAsync(query, database);
        Assert.Single(database.Queries);
        Assert.Equal(questions, database.Questions.Count);
    }

    [Fact]
    public async Task An_odbc_connection_does_not_get_a_calculation_with_a_date()
    {
        var database = new TypedDatabase("ODBC");
        await RunAsync("SELECT d + 1 AS v FROM db.t", database);
        Assert.Empty(database.Queries);
    }

    // Another session, or an EXEC of the script, can change the type at any time.
    [Fact]
    public async Task The_types_are_read_again_for_each_statement()
    {
        var database = new TypedDatabase("MYSQL");
        await RunAsync("SELECT n + 1 AS v FROM db.t; SELECT n + 1 AS v FROM db.t", database);
        Assert.Equal(2, database.Questions.Count);
    }

    private static async Task RunAsync(string script, TypedDatabase database)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.Connections["db"] = database;
        await evaluator.Evaluate(new Parser(new Lexer(script + ";").Tokenize(), script + ";").Parse());
    }

    private sealed class TypedDatabase(string dialect, string table = "t") : IDatabaseSource
    {
        private static readonly Dictionary<string, (string Name, string Type)[]> s_tables = new()
        {
            ["t"] = [("d", "DATE"), ("m", "DATETIME"), ("x", "TIME"), ("n", "DECIMAL(10,2)"), ("i", "INT")],
            ["u"] = [("d", "INT"), ("e", "DATE")],
        };

        /// <summary>What it was asked to run, without the questions for the types.</summary>
        public List<string> Queries { get; private init; } = [];
        public List<string> Questions { get; private init; } = [];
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
            if (!sql.EndsWith(" WHERE 1 = 0", StringComparison.Ordinal))
            {
                Queries.Add(sql);
                yield break;
            }
            Questions.Add(sql);
            yield return Empty(sql.Split(' ')[3]);
            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
        {
            yield return Empty(table);
            await Task.CompletedTask;
        }

        private static DataTable Empty(string name)
        {
            var result = new DataTable();
            result.SetColumns(s_tables[name].Select(column => column.Name).ToList());
            result.Schema.SetTypes([.. s_tables[name].Select(column => DeclaredType.Of(column.Type))]);
            return result;
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => Task.CompletedTask;
        public Task TruncateAsync() => Task.CompletedTask;
        public Task<IEnumerable<string>> GetColumnsAsync() => GetColumnsAsync(table);
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) =>
            Task.FromResult(s_tables.GetValueOrDefault(tableName, []).Select(column => column.Name));
        public Task<IEnumerable<string>> GetTablesAsync() => Task.FromResult<IEnumerable<string>>(s_tables.Keys);
        public Task<IEnumerable<string>> GetViewsAsync() => Task.FromResult<IEnumerable<string>>([]);
        public Task<string> GetVersionAsync() => Task.FromResult("1.0");
        public HashSet<string> GetSupportedFunctions() => [];
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => new TypedDatabase(dialect, tableName.Split('.')[^1]) { Queries = Queries, Questions = Questions };
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
