using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Connectors.Sqlite;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// Two defects that made the shipped SQLite sample unrunnable. Both were found by trying to run it
/// rather than by reading it, which is the argument for keeping an executable recipe.
/// </summary>
public class SqliteConnectionDeclarationTests : IDisposable
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"etlsql_sqlite_{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearPool(new SqliteConnection($"Data Source={_dbPath}"));
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
    }

    private SqliteDataSource Source(string? table = null) =>
        new(SystemExecutionContext.Instance, $"Data Source={_dbPath}", table);

    /// <summary>
    /// Declaring a connection probes it for schema. A connection-level source has no table bound,
    /// and throwing here made CREATE CONNECTION ... AS SQLITE(...) fail outright on a database with
    /// no table — including a brand-new file, which is the normal way to start. SQL Server and
    /// PostgreSQL both return nothing in this position.
    /// </summary>
    [Fact]
    public async Task ColumnsOnATablelessConnectionReturnNothingRatherThanThrowing()
    {
        var columns = await Source().GetColumnsAsync();

        Assert.Empty(columns);
    }

    [Fact]
    public async Task ColumnsStillResolveWhenATableIsBound()
    {
        var source = Source();
        await foreach (var _ in source.ExecuteRawSql("CREATE TABLE widget (id INTEGER, name TEXT);")) { }

        var columns = (await Source("widget").GetColumnsAsync()).ToList();

        Assert.Equal(["id", "name"], columns);
    }

    /// <summary>
    /// The query compiler emits @p0, @p1…; parameters were registered as $p0, $p1…
    /// Microsoft.Data.Sqlite accepts either prefix but binds by name, so the values never bound and
    /// the provider rejected the command. Any pushdown carrying a literal hit this — a WHERE with a
    /// constant is enough.
    /// </summary>
    [Fact]
    public async Task PushdownParametersBindAgainstTheCompilersNames()
    {
        var source = Source();
        await foreach (var _ in source.ExecuteRawSql("CREATE TABLE widget (id INTEGER, name TEXT);")) { }
        await foreach (var _ in source.ExecuteRawSql(
            "INSERT INTO widget (id, name) VALUES (1, 'gear'), (2, 'shaft');")) { }

        var rows = 0;
        await foreach (var batch in source.ExecuteRawSql(
            "SELECT id, name FROM widget WHERE id > @p0;", new object?[] { 1 }))
        {
            rows += batch.Rows.Count;
        }

        Assert.Equal(1, rows);
    }

    [Fact]
    public async Task SeveralPushdownParametersBindPositionally()
    {
        var source = Source();
        await foreach (var _ in source.ExecuteRawSql("CREATE TABLE widget (id INTEGER, name TEXT);")) { }
        await foreach (var _ in source.ExecuteRawSql(
            "INSERT INTO widget (id, name) VALUES (1, 'gear'), (2, 'shaft'), (3, 'bushing');")) { }

        var names = "";
        await foreach (var batch in source.ExecuteRawSql(
            "SELECT name FROM widget WHERE id >= @p0 AND id <= @p1 ORDER BY id;",
            new object?[] { 2, 3 }))
        {
            names += string.Join(",", batch.Rows.Select(r => r[0]?.ToString()));
        }

        Assert.Equal("shaft,bushing", names);
    }

    [Fact]
    public async Task NativeBlockBindsIndexedInputsAcrossStatementsAndPreservesSqlText()
    {
        await using var source = Source();
        const string sql = """
            CREATE TEMP TABLE staged (n INTEGER);
            INSERT INTO staged VALUES (?3);
            SELECT n + ?1 + ?3, ?2 IS NULL, date(?4), time(?5),
                CAST(?6 AS REAL), ?7, 'quoted ?10' AS "value?", @p0
            FROM staged /* ?9 */;
            DROP TABLE staged;
            """;
        var verified = false;
        await foreach (var batch in source.ExecuteRawSql(sql,
            [2, null, 5, new DateOnly(2026, 2, 1), new TimeOnly(13, 15, 0), 12.50m, "O'Brien?"]))
        {
            var row = Assert.Single(batch.Rows);
            Assert.Equal(12, Convert.ToInt32(row[0]));
            Assert.Equal(1, Convert.ToInt32(row[1]));
            Assert.Equal("2026-02-01", row[2]);
            Assert.Equal("13:15:00", row[3]);
            Assert.Equal(12.5, Convert.ToDouble(row[4]));
            Assert.Equal("O'Brien?", row[5]);
            Assert.Equal("quoted ?10", row[6]);
            Assert.Equal(2, Convert.ToInt32(row[7]));
            Assert.Contains("value?", batch.ColumnNames);
            verified = true;
        }
        Assert.True(verified);
    }

    [Theory]
    [InlineData("SELECT ? AS value", 7, new[] { 7 })]
    [InlineData("SELECT ?2 + ? + ? AS value", 27, new[] { 7, 10 })]
    public async Task NativeSequentialMarkersUseArgumentOrder(string sql, int value, int[] arguments)
    {
        await using var source = Source();
        var found = false;
        await foreach (var batch in source.ExecuteRawSql(sql, arguments.Cast<object?>()))
        {
            Assert.Equal(value, Convert.ToInt32(Assert.Single(batch.Rows)[0]));
            found = true;
        }
        Assert.True(found);
    }

    [Fact]
    public async Task InteractiveSqliteDeclarationRebuildsNamedTargetsAndRetainsExplicitTargets()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.WorkingDirectory = Path.GetDirectoryName(_dbPath)!;
        var context = (IExecutionContext)evaluator;
        string relative = Path.GetFileName(_dbPath);
        string replacement = Path.ChangeExtension(relative, ".second.db");
        string replacementPath = Path.Combine(evaluator.WorkingDirectory, replacement);
        Task Run(string sql) => evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize()).Parse());
        string FileOnConnection() => new SqliteConnectionStringBuilder(
            Assert.IsType<SqliteDataSource>(context.Connections["sales_lab"]).ConnectionString).DataSource;

        try
        {
            string structured = $"SET INTERACTIVE_MODE ON; CREATE CONNECTION sales_lab AS SQLITE(DATABASE = '{relative}');";
            await Run(structured);
            var initial = context.Connections["sales_lab"];
            Assert.Equal(_dbPath, FileOnConnection());
            await Run(structured);
            Assert.NotSame(initial, context.Connections["sales_lab"]);
            Assert.Equal(_dbPath, FileOnConnection());

            await Run($"CREATE OR ALTER CONNECTION sales_lab AS SQLITE(DATABASE = '{replacement}');");
            Assert.Equal(replacementPath, FileOnConnection());
            var valid = context.Connections["sales_lab"];
            var exception = await Record.ExceptionAsync(() =>
                Run($"CREATE OR ALTER CONNECTION sales_lab AS SQLITE(DATABASE = '{relative}', BUSY_TIMEOUT_MS = '-1');"));
            Assert.IsType<ExecutionException>(exception);
            Assert.Same(valid, context.Connections["sales_lab"]);

            string explicitString = $"CREATE CONNECTION sales_lab AS SQLITE('Data Source={relative}');";
            await Run(explicitString);
            await Run(explicitString);
            await Run("CREATE OR ALTER CONNECTION sales_lab AS SQLITE(BUSY_TIMEOUT_MS = 50);");
            Assert.Equal(_dbPath, FileOnConnection());
            Assert.Equal("50", context.Connections["sales_lab"].Options!["BUSY_TIMEOUT_MS"]);
        }
        finally
        {
            await Run("DROP CONNECTION IF EXISTS sales_lab;");
            SqliteConnection.ClearPool(new SqliteConnection($"Data Source={replacementPath}"));
            if (File.Exists(replacementPath)) File.Delete(replacementPath);
        }

        Assert.False(context.Connections.ContainsKey("sales_lab"));
    }
}
