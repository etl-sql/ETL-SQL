using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

[Trait("CompatBreak", "0.20.0")]
public sealed class DatabaseTransactionRegressionTests
{
    [Theory]
    [InlineData(false, 1L)]
    [InlineData(true, 2L)]
    public async Task NestedCommit_DefersProviderCommitUntilTheRootCompletes(bool commitRoot, long expectedRows)
    {
        await WithDatabase(async (evaluator, connectionString) =>
        {
            await evaluator.Evaluate(Parse($"""
                BEGIN TRANSACTION;
                BEGIN TRANSACTION;
                INSERT INTO transaction_db.items (id, amount) VALUES (2, 20);
                COMMIT;
                {(commitRoot ? "COMMIT;" : "ROLLBACK;")}
                """));
            Assert.Equal(expectedRows, await Scalar(connectionString, "SELECT COUNT(*) FROM items"));
        });
    }

    [Theory]
    [InlineData(false, 1L)]
    [InlineData(true, 2L)]
    public async Task FirstWrite_EnlistsBeforeExecuting(bool commit, long expected)
    {
        await WithDatabase(async (evaluator, connectionString) =>
        {
            await evaluator.Evaluate(Parse($"BEGIN TRANSACTION; INSERT INTO transaction_db.items (id, amount) VALUES (3, 30); {(commit ? "COMMIT;" : "ROLLBACK;")}"));
            Assert.Equal(expected, await Scalar(connectionString, "SELECT COUNT(*) FROM items"));
        });
    }

    // #188 amendment 11: SQLite takes no UPDATE or DELETE from ETL-SQL; inside a transaction the
    // refusal leaves the table as it was. (Amendment 10 ran these natively.)
    [Theory]
    [InlineData("UPDATE transaction_db.items SET amount = id;")]
    [InlineData("DELETE FROM transaction_db.items WHERE id = 1;")]
    [InlineData("UPDATE transaction_db.items SET amount = 20 WHERE id = 1;")]
    [InlineData("UPDATE transaction_db.items SET id = 1, amount = 66 WHERE id = 1 AND amount NOT IN (2, 3, 4, 5, 6, 7, 8, 9, 11, 12, 13);")]
    public async Task SqliteMutation_InATransaction_IsRefused_AndChangesNothing(string mutation)
    {
        await WithDatabase(async (evaluator, connectionString) =>
        {
            var error = await Record.ExceptionAsync(() => evaluator.Evaluate(Parse($"BEGIN TRANSACTION; {mutation} COMMIT;")));
            Assert.Contains("ETLSQL-SQLITE-PROFILE-Mutation", error?.Message);
            Assert.Equal(10L, await Scalar(connectionString, "SELECT amount FROM items WHERE id = 1"));
            Assert.Equal(1L, await Scalar(connectionString, "SELECT COUNT(*) FROM items"));
        });
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize()).Parse();

    private static async Task WithDatabase(Func<Evaluator, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"etlsql-transaction-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "transaction.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        try
        {
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE items(id INTEGER, amount INTEGER) STRICT; INSERT INTO items VALUES(1, 10);";
                await command.ExecuteNonQueryAsync();
            }
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            await evaluator.Evaluate(Parse($"CREATE CONNECTION transaction_db AS SQLITE(DATABASE='{path.Replace('\\', '/')}');"));
            await test(evaluator, connectionString);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<long> Scalar(string connectionString, string query)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
