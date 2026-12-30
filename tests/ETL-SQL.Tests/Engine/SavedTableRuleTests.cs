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

    /// <summary>COUNT(*) of a whole table compares the stored count with the rows, and the count did not come back.</summary>
    [Theory]
    [InlineData("id INT, v INT", false)]
    [InlineData("id INT, v INT", true)] // a session that an older version saved
    [InlineData("id INT PRIMARY KEY, v INT", false)]
    public async Task A_restored_table_counts_its_rows(string columns, bool withoutCount)
    {
        await RunAsync($"CREATE TABLE #t ({columns}); INSERT INTO #t VALUES (1, 1), (2, 2), (3, 3); CREATE TABLE #none (id INT);");
        Assert.Equal("3", await RunAsync("SELECT COUNT(*) FROM #t;", withoutCount));
        Assert.Equal("0", await RunAsync("SELECT COUNT(*) FROM #none;", withoutCount));
        Assert.Equal("3", await RunAsync("DELETE FROM #t WHERE id = 1; INSERT INTO #t VALUES (4, 4); SELECT COUNT(*) FROM #t;", withoutCount));
        Assert.Equal("3", await RunAsync("SELECT COUNT(*) FROM #t;", withoutCount));
    }

    /// <summary>GitHub #634: the columns of SELECT INTO have no type in the table itself.</summary>
    [Fact]
    public async Task A_copied_table_keeps_the_types_that_its_rows_came_with()
    {
        await RunAsync("CREATE TABLE #t (id INT, amount DECIMAL(10,2)); INSERT INTO #t VALUES (1, 1.5); SELECT id, amount INTO #copy FROM #t;");
        for (var i = 0; i < 2; i++)
        {
            await RunAsync("SELECT * FROM #copy;");
            Assert.Equal("INT|DECIMAL(10,2)", _lastTypes);
        }
        await RunAsync("INSERT INTO #copy VALUES (CAST(2 AS INT), 1.2345); SELECT * FROM #copy;");
        Assert.Equal("INT|-", _lastTypes);
    }

    [Fact]
    public async Task A_quarantine_table_keeps_its_rows()
    {
        await RunAsync("CREATE TABLE #p (id INT, name VARCHAR(9)); INSERT INTO #p VALUES (1, 'ann'), (2, NULL), (3, NULL); "
            + "SELECT id, name EXPECT NOT NULL ON FAILURE QUARANTINE INTO #g FROM #p ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);");
        Assert.Equal("2,3", await RunAsync("SELECT id FROM #q;"));
        Assert.Equal("2,3", await RunAsync("SELECT id FROM #q;"));
    }

    [Fact]
    public async Task Truncate_starts_the_identity_numbers_again()
    {
        await RunAsync("CREATE TABLE #t (id INT IDENTITY(5, 2), v INT); INSERT INTO #t (v) VALUES (1), (2);");
        Assert.Equal("5,7,9", await RunAsync("INSERT INTO #t (v) VALUES (3); SELECT id FROM #t;"));
        Assert.Equal("5", await RunAsync("TRUNCATE TABLE #t; INSERT INTO #t (v) VALUES (4); SELECT id FROM #t;"));
    }

    [Theory]
    [InlineData("CREATE UNIQUE INDEX ix ON #t (id);")]
    [InlineData("CREATE UNIQUE INDEX ix ON #t (n); ALTER TABLE #t RENAME COLUMN n TO id;")]
    public async Task A_unique_index_still_applies(string index)
    {
        var column = index.Contains("RENAME") ? "n" : "id";
        await RunAsync($"CREATE TABLE #t ({column} INT, v INT); INSERT INTO #t VALUES (1, 1), (2, 2); {index}");
        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAnyAsync<Exception>(() => RunAsync("INSERT INTO #t VALUES (1, 5);"));
        Assert.Equal("1,1,2", await RunAsync("DROP INDEX ix; INSERT INTO #t VALUES (1, 5); SELECT id FROM #t;"));
    }

    [Fact]
    public async Task An_index_of_a_dropped_column_is_not_saved()
    {
        await RunAsync("CREATE TABLE #t (id INT, v INT); INSERT INTO #t VALUES (1, 1); CREATE INDEX ix ON #t (v); ALTER TABLE #t DROP COLUMN v;");
        Assert.Equal("1", await RunAsync("SELECT id FROM #t;"));
    }

    [Fact]
    public async Task A_column_can_be_renamed()
    {
        await RunAsync("CREATE TABLE #t (id INT, v INT); INSERT INTO #t VALUES (1, 10), (2, 20);");
        Assert.Equal("10,20", await RunAsync("ALTER TABLE #t RENAME COLUMN v TO w; SELECT w FROM #t;"));
        Assert.Equal("10,20", await RunAsync("SELECT w FROM #t;"));
    }

    private string _lastTypes = "";

    private async Task<string> RunAsync(string sql, bool withoutCount = false)
    {
        const string session = "rules";
        var sessions = new SessionStateManager(ETL_SQL.Common.NullLogger.Instance, new ConfigurationBuilder().Build(),
            new SqliteSessionMetadataStoreFactory(), _root);
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        (evaluator.IsPersistentSession, evaluator.SessionId, evaluator.SessionRoot) = (true, session, _root);
        if (await sessions.LoadSession(session) is { } state)
        {
            if (withoutCount) state.TempTables.ForEach(table => table.RowCount = null);
            await evaluator.LoadSessionState(state);
        }
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        await sessions.SaveSession(session, evaluator, sql);
        _lastTypes = evaluator.LastResult is { } result ? string.Join('|', result.ColumnNames.Select(column => result.Schema.TypeOf(column)?.Text ?? "-")) : "";
        return evaluator.LastResult is { } table
            ? string.Join(",", table.Rows.Select(row => Convert.ToString(row[0])).Order(StringComparer.Ordinal)) : "";
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
