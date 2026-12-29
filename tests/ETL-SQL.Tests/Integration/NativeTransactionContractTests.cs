using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static ETL_SQL.Tests.Integration.ExecuteParameterContractTests;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// An ETL-SQL BEGIN TRANSACTION covers EXECUTE blocks and EXEC ... AT on real databases: ROLLBACK
/// undoes them and COMMIT keeps them. Oracle does not take part in ETL-SQL transactions, so its
/// native SQL commits as it runs and the script is warned.
/// </summary>
internal static class NativeTransactionScenario
{
    public static async Task<(Evaluator Evaluator, List<string> Messages)> Connect(string connection)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger>();
        logger.SuppressConsole = true;
        var messages = new List<string>();
        logger.OnMessage += (message, _, _) => { lock (messages) messages.Add(message); };
        var evaluator = provider.GetRequiredService<Evaluator>();
        await Run(evaluator, connection);
        return (evaluator, messages);
    }

    public static async Task<long> Count(Evaluator ev, string table)
    {
        var row = await Row(ev, $"EXECUTE db INTO #out\nBEGIN\n    SELECT COUNT(*) AS n FROM {table}\nEND");
        return Convert.ToInt64(row["n"]);
    }

    /// <summary>Rollback undoes a block and a dynamic EXEC; commit keeps both.</summary>
    public static async Task RollbackUndoes_CommitKeeps(Evaluator ev, string table, string create, string drop)
    {
        await Run(ev, $"EXECUTE db\nBEGIN\n    {create}\nEND");
        try
        {
            await Run(ev, $"""
                BEGIN TRANSACTION;
                EXECUTE db WITH (1)
                BEGIN
                    INSERT INTO {table} (x) VALUES (?1)
                END
                EXEC ('INSERT INTO {table} (x) VALUES (2)') AT db;
                ROLLBACK;
                """);
            Assert.Equal(0L, await Count(ev, table));

            await Run(ev, $"""
                BEGIN TRANSACTION;
                EXECUTE db WITH (1)
                BEGIN
                    INSERT INTO {table} (x) VALUES (?1)
                END
                EXEC ('INSERT INTO {table} (x) VALUES (2)') AT db;
                COMMIT;
                """);
            Assert.Equal(2L, await Count(ev, table));
        }
        finally
        {
            await Run(ev, $"EXECUTE db\nBEGIN\n    {drop}\nEND");
        }
    }

    public static string Table() => "etl_tx_" + Guid.NewGuid().ToString("N")[..12];
}

[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class NativeTransactionContractTests(DatabaseFixture fixture)
{
    [Fact]
    public async Task Postgres_RollbackUndoesNativeSql()
    {
        var (ev, _) = await NativeTransactionScenario.Connect($"CREATE CONNECTION db AS POSTGRES('{fixture.PostgresConnectionString}');");
        var t = NativeTransactionScenario.Table();
        await NativeTransactionScenario.RollbackUndoes_CommitKeeps(ev, t, $"CREATE TABLE {t} (x INT);", $"DROP TABLE {t};");
    }

    [Fact]
    public async Task SqlServer_RollbackUndoesNativeSql()
    {
        var (ev, _) = await NativeTransactionScenario.Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        var t = NativeTransactionScenario.Table();
        await NativeTransactionScenario.RollbackUndoes_CommitKeeps(ev, t, $"CREATE TABLE {t} (x INT);", $"DROP TABLE {t};");
    }

    [Fact]
    public async Task SqlServer_NativeCommitInsideATransaction_IsRefused()
    {
        var (ev, _) = await NativeTransactionScenario.Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Run(ev, """
            BEGIN TRANSACTION;
            EXECUTE db
            BEGIN
                BEGIN TRANSACTION;
                SELECT 1 AS x;
                COMMIT TRANSACTION;
            END
            """));
        Assert.Contains("runs COMMIT while an ETL-SQL transaction is open", ex.ToString());
    }

    [Fact]
    public async Task Oracle_DoesNotJoin_AndSaysSo()
    {
        var (ev, messages) = await NativeTransactionScenario.Connect($"CREATE CONNECTION db AS ORACLE('{fixture.OracleConnectionString}');");
        var t = NativeTransactionScenario.Table();
        await Run(ev, $"EXECUTE db\nBEGIN\n    CREATE TABLE {t} (x NUMBER)\nEND");
        try
        {
            await Run(ev, $"BEGIN TRANSACTION;\nEXEC ('INSERT INTO {t} (x) VALUES (1)') AT db;\nROLLBACK;");
            Assert.Equal(1L, await NativeTransactionScenario.Count(ev, t));
            Assert.Contains(messages, m => m.Contains("does not take part in transactions"));
        }
        finally
        {
            await Run(ev, $"EXECUTE db\nBEGIN\n    DROP TABLE {t}\nEND");
        }
    }
}

[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public sealed class MySqlNativeTransactionContractTests(MySqlFixture fixture)
{
    [Fact]
    public async Task MySql_RollbackUndoesNativeSql()
    {
        var (ev, _) = await NativeTransactionScenario.Connect($"CREATE CONNECTION db AS MYSQL('{fixture.MySqlConnectionString}');");
        var t = NativeTransactionScenario.Table();
        await NativeTransactionScenario.RollbackUndoes_CommitKeeps(ev, t, $"CREATE TABLE {t} (x INT);", $"DROP TABLE {t};");
    }
}
