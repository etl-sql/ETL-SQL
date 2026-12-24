using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Engine;

/// <summary>A temp table keeps its rules when a saved session is opened again.</summary>
public sealed class SavedTableRuleTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "saved-rules-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("id INT PRIMARY KEY, v INT", "(1, 5)")]
    [InlineData("id INT UNIQUE, v INT", "(1, 5)")]
    [InlineData("id INT NOT NULL, v INT", "(NULL, 5)")]
    [InlineData("id INT, v INT CHECK (v > 0)", "(3, -1)")]
    [InlineData("id INT, v VARCHAR(3)", "(3, 'abcd')")]
    [InlineData("id INT, v INT, PRIMARY KEY (id)", "(1, 5)")]
    [InlineData("id INT, v INT, UNIQUE (id, v)", "(1, 1)")]
    [InlineData("id INT, v INT, CONSTRAINT positive CHECK (v > 0)", "(3, -1)")]
    [InlineData("[my id] INT, [order] INT CHECK ([order] > 0 AND [my id] IS NOT NULL)", "(3, -1)", "[my id]")]
    [InlineData("[my id] INT, v INT, CONSTRAINT [my key] UNIQUE ([my id])", "(1, 5)", "[my id]")]
    [InlineData("id INT, v INT CHECK (v IN (1, 2, 7) OR LEN('a''b' || v) > 9)", "(3, 3)")]
    public async Task A_rule_still_applies(string columns, string broken, string key = "id")
    {
        await RunAsync($"CREATE TABLE #t ({columns}); INSERT INTO #t VALUES (1, 1), (2, 2);");
        // Twice, because the second session saves what it restored.
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"INSERT INTO #t VALUES {broken};"));
            Assert.Equal("1,2", await RunAsync($"SELECT {key} FROM #t;"));
        }
        Assert.Equal("1,2,7", await RunAsync($"INSERT INTO #t VALUES (7, 7); SELECT {key} FROM #t;"));
    }

    [Fact]
    public async Task A_default_still_applies()
    {
        await RunAsync("CREATE TABLE #t (id INT DEFAULT 3 + 4, v INT); INSERT INTO #t VALUES (1, 1);");
        Assert.Equal("1,7", await RunAsync("INSERT INTO #t (v) VALUES (2); SELECT id FROM #t;"));
    }

    [Fact]
    public async Task A_default_in_the_middle_keeps_its_value_and_type()
    {
        await RunAsync("CREATE TABLE #t (id INT, a DATE DEFAULT '2024-01-02', b VARCHAR(9) DEFAULT 'it''s', c DECIMAL(5,2) DEFAULT -1.5 NOT NULL); INSERT INTO #t (id) VALUES (1);");
        await RunAsync("INSERT INTO #t (id) VALUES (2);");
        Assert.Equal("2", await RunAsync("SELECT COUNT(*) FROM #t WHERE a = '2024-01-02' AND b = 'it''s' AND c = -1.5;"));
    }

    private async Task<string> RunAsync(string sql)
    {
        const string session = "rules";
        var security = new SecurityService(ETL_SQL.Common.NullLogger.Instance) { IsTestMode = true };
        var sessions = new SessionStateManager(ETL_SQL.Common.NullLogger.Instance, security, new ConfigurationBuilder().Build(),
            new SqliteSessionMetadataStoreFactory(), _root);
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        (evaluator.IsPersistentSession, evaluator.SessionId, evaluator.SessionRoot) = (true, session, _root);
        if (await sessions.LoadSession(session) is { } state) await evaluator.LoadSessionState(state);
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        await sessions.SaveSession(session, evaluator, sql);
        return evaluator.LastResult is { } table
            ? string.Join(",", table.Rows.Select(row => Convert.ToString(row[0])).Order(StringComparer.Ordinal)) : "";
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
