using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// An open ETL-SQL BEGIN TRANSACTION covers native SQL. A block or EXEC ... AT used to join the
/// transaction only when an earlier ETL-SQL write had enlisted its connection; on its own it
/// committed as it ran and ROLLBACK left it in place. COMPAT_BREAK 0.24.0.
/// </summary>
[Trait("CompatBreak", "0.24.0")]
public sealed class SqliteExecuteTransactionTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithSqlite(Func<Evaluator, Func<Task<long>>, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-exec-tx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "t.db");
        try
        {
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            await evaluator.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE='{path.Replace('\\', '/')}');"));
            await evaluator.Evaluate(Parse("EXECUTE db\nBEGIN\n    CREATE TABLE t(x INTEGER);\nEND"));

            // Counted on a separate connection, so only committed rows show.
            async Task<long> Committed()
            {
                await using var check = new SqliteConnection($"Data Source={path};Pooling=False");
                await check.OpenAsync();
                using var cmd = check.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM t";
                return (long)(await cmd.ExecuteScalarAsync())!;
            }

            await test(evaluator, Committed);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("EXECUTE db\nBEGIN\n    INSERT INTO t VALUES (1);\nEND")]
    [InlineData("EXECUTE db WITH (1)\nBEGIN\n    INSERT INTO t VALUES (?1);\nEND")]
    [InlineData("EXEC ('INSERT INTO t VALUES (1)') AT db;")]
    public async Task Rollback_UndoesNativeSql(string native) => await WithSqlite(async (ev, committed) =>
    {
        await ev.Evaluate(Parse($"BEGIN TRANSACTION;\n{native}\nROLLBACK;"));
        Assert.Equal(0L, await committed());
    });

    [Theory]
    [InlineData("EXECUTE db\nBEGIN\n    INSERT INTO t VALUES (1);\nEND")]
    [InlineData("EXEC ('INSERT INTO t VALUES (1)') AT db;")]
    public async Task Commit_KeepsNativeSql(string native) => await WithSqlite(async (ev, committed) =>
    {
        // One script: a transaction still open when a script ends is rolled back.
        await ev.Evaluate(Parse($"BEGIN TRANSACTION;\n{native}\nCOMMIT;"));
        Assert.Equal(1L, await committed());
    });

    [Fact]
    public async Task BlockAndETLSqlWrite_ShareOneTransaction() => await WithSqlite(async (ev, committed) =>
    {
        await ev.Evaluate(Parse("""
            BEGIN TRANSACTION;
            EXECUTE db
            BEGIN
                INSERT INTO t VALUES (1);
            END
            INSERT INTO db.t (x) VALUES (2);
            EXECUTE db INTO #n
            BEGIN
                SELECT COUNT(*) AS n FROM t;
            END
            SELECT * FROM #n;
            """));
        Assert.Equal(2m, Convert.ToDecimal(Assert.Single(ev.LastResult!.Rows)["n"]));
        await ev.Evaluate(Parse("ROLLBACK;"));
        Assert.Equal(0L, await committed());
        await ev.Evaluate(Parse("SELECT * FROM #n;"));
        Assert.Empty(ev.LastResult!.Rows);
    });

    // sends inside a transaction are cleared by its confirmed rollback and
    // kept by its commit; a send before the transaction began is never cleared.
    [Theory]
    [InlineData("ROLLBACK", EffectOutcome.RolledBack)]
    [InlineData("COMMIT", EffectOutcome.Completed)]
    public async Task SendsInsideATransactionFollowItsEnd(string end, EffectOutcome expected) => await WithSqlite(async (ev, committed) =>
    {
        var register = new EffectRegister();
        using (MutationGuard.Attach(register))
        {
            await ev.Evaluate(Parse("INSERT INTO db.t (x) VALUES (0);"));
            await ev.Evaluate(Parse($"""
                BEGIN TRANSACTION;
                EXECUTE db
                BEGIN
                    INSERT INTO t VALUES (1);
                END
                INSERT INTO db.t (x) VALUES (2);
                {end};
                """));
        }

        var entries = register.Entries();
        Assert.Equal(3, entries.Count);
        Assert.Equal(EffectOutcome.Completed, entries[0].Outcome);
        Assert.All(entries.Skip(1), entry => Assert.Equal(expected, entry.Outcome));
        Assert.Equal(expected == EffectOutcome.RolledBack ? 1L : 3L, await committed());
    });

    [Theory]
    [InlineData("EXECUTE db\nBEGIN\n    INSERT INTO t VALUES (1);\n    COMMIT;\nEND", "COMMIT")]
    [InlineData("EXECUTE db\nBEGIN\n    ROLLBACK;\nEND", "ROLLBACK")]
    [InlineData("EXEC ('INSERT INTO t VALUES (1); COMMIT') AT db;", "COMMIT")]
    public async Task NativeCommitOrRollback_InsideATransaction_IsAnError(string native, string word) => await WithSqlite(async (ev, committed) =>
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ev.Evaluate(Parse($"BEGIN TRANSACTION;\n{native}")));
        Assert.Contains($"runs {word} while an ETL-SQL transaction is open", ex.ToString());
        await ev.Evaluate(Parse("ROLLBACK;"));
        Assert.Equal(0L, await committed());
    });

    [Fact]
    public async Task NativeTransaction_OutsideAnETLSqlTransaction_StillRuns() => await WithSqlite(async (ev, committed) =>
    {
        await ev.Evaluate(Parse("EXECUTE db\nBEGIN\n    BEGIN TRANSACTION;\n    INSERT INTO t VALUES (1);\n    COMMIT;\nEND"));
        Assert.Equal(1L, await committed());
    });

    [Fact]
    public async Task SavepointRollback_IsAllowedInsideATransaction() => await WithSqlite(async (ev, committed) =>
    {
        await ev.Evaluate(Parse("""
            BEGIN TRANSACTION;
            EXECUTE db
            BEGIN
                INSERT INTO t VALUES (1);
                SAVEPOINT s;
                INSERT INTO t VALUES (2);
                ROLLBACK TO s;
            END
            COMMIT;
            """));
        Assert.Equal(1L, await committed());
    });

    [Fact]
    public async Task CommitInAStringOrComment_IsNotTransactionControl() => await WithSqlite(async (ev, committed) =>
    {
        await ev.Evaluate(Parse("""
            BEGIN TRANSACTION;
            EXECUTE db
            BEGIN
                -- COMMIT later
                INSERT INTO t SELECT 1 WHERE 'COMMIT' <> 'ROLLBACK';
            END
            COMMIT;
            """));
        Assert.Equal(1L, await committed());
    });
}
