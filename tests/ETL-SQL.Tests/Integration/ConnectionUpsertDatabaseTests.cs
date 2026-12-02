using ETL_SQL.Data;
using Npgsql;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// The connection upsert on a real PostgreSQL server: POSTGRES reports the label "POSTGRES" as its
/// path, which an interactive re-run of a structured connection and ALTER CONNECTION on an
/// explicit one both used as the connection string.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class ConnectionUpsertDatabaseTests(DatabaseFixture fixture)
{
    private async Task<long> SelectOne(ETL_SQL.Engine.Evaluator ev)
    {
        await ExecuteParameterContractTests.Run(ev, "DROP TABLE IF EXISTS #v;\nEXECUTE pg INTO #v\nBEGIN\n    SELECT 1 AS one;\nEND\nSELECT * FROM #v;");
        return Convert.ToInt64(Assert.Single(ev.LastResult!.Rows)["one"]);
    }

    [Fact]
    public async Task InteractiveRerun_OfStructuredPostgres_Reconnects()
    {
        var b = new NpgsqlConnectionStringBuilder(fixture.PostgresConnectionString);
        var create = $"CREATE CONNECTION pg AS POSTGRES(HOST = '{b.Host}', PORT = '{b.Port}', DATABASE = '{b.Database}', USER = '{b.Username}', PASSWORD = '{b.Password}');";
        var ev = await ExecuteParameterContractTests.Connect("SELECT 1 AS warmup;");
        ev.InteractiveMode = true;

        await ExecuteParameterContractTests.Run(ev, create);
        await ExecuteParameterContractTests.Run(ev, create);

        Assert.Contains(b.Database!, Assert.IsAssignableFrom<IDatabaseSource>(ev.Connections["pg"]).ConnectionString);
        Assert.Equal(1L, await SelectOne(ev));
    }

    [Fact]
    public async Task AlterConnection_OfAnExplicitPostgresString_KeepsIt()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION pg AS POSTGRES('{fixture.PostgresConnectionString}');");
        await ExecuteParameterContractTests.Run(ev, "ALTER CONNECTION pg WITH (COMMAND_TIMEOUT = '60');");
        Assert.Equal(1L, await SelectOne(ev));
    }
}
