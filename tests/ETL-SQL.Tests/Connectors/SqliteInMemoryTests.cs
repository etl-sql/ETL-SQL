using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Connectors;

/// <summary>An in-memory database lives as long as its ETL-SQL connection, not as long as one statement (#733).</summary>
public sealed class SqliteInMemoryTests
{
    private const string Create = "CREATE CONNECTION db AS SQLITE(DATABASE=':memory:');\nCREATE TABLE db.t (id INT, name VARCHAR(20));\n";

    private static async Task<string> RunAsync(string sql)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = provider as IAsyncDisposable;
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return string.Join(";", evaluator.LastResult!.Rows.Select(r => string.Join(",", r.Columns.Values.Select(v => $"{v}"))));
    }

    [Theory]
    [InlineData("SQLITE(DATABASE=':memory:')")]
    [InlineData("SQLITE(DATABASE='scratch', MODE='Memory')")]
    [InlineData("SQLITE('Data Source=:memory:')")]
    [InlineData("SQLITE('Data Source=:memory:;Cache=Shared')")]
    [InlineData("SQLITE('Data Source=scratch;Mode=Memory')")]
    public async Task Tables_stay_between_statements(string connector) => Assert.Equal("1,Ada;2,Bo", await RunAsync(
        $"CREATE CONNECTION db AS {connector};\nEXECUTE db BEGIN CREATE TABLE t (id INTEGER, name TEXT); END\n"
        + "INSERT INTO db.t VALUES (1, 'Ada');\nINSERT INTO db.t (id, name) SELECT id + 1, 'Bo' FROM db.t;\nSELECT id, name FROM db.t ORDER BY id;"));

    [Fact]
    public async Task Tables_stay_after_a_transaction() => Assert.Equal("1", await RunAsync(Create
        + "BEGIN TRANSACTION;\nINSERT INTO db.t VALUES (1, 'Ada');\nCOMMIT;\n"
        + "BEGIN TRANSACTION;\nINSERT INTO db.t VALUES (2, 'Bo');\nROLLBACK;\nSELECT COUNT(*) AS n FROM db.t;"));

    [Fact]
    public async Task Two_connections_do_not_share_their_tables() => Assert.Equal("0", await RunAsync(Create
        + "INSERT INTO db.t VALUES (1, 'Ada');\nCREATE CONNECTION other AS SQLITE(DATABASE=':memory:');\n"
        + "CREATE TABLE other.t (id INT, name VARCHAR(20));\nSELECT COUNT(*) AS n FROM other.t;"));

    [Fact]
    public async Task Two_sessions_do_not_share_their_tables()
    {
        const string script = Create + "INSERT INTO db.t VALUES (1, 'Ada');\nSELECT COUNT(*) AS n FROM db.t;";
        Assert.Equal(["1", "1"], await Task.WhenAll(RunAsync(script), RunAsync(script)));
    }

    [Fact]
    public async Task A_new_connection_starts_empty()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Create
            + "DROP CONNECTION db;\nCREATE CONNECTION db AS SQLITE(DATABASE=':memory:');\nSELECT id FROM db.t;"));
        Assert.Contains("no such table: t", error.Message);
    }
}
