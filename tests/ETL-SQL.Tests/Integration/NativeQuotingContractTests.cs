using Xunit;
using static ETL_SQL.Tests.Integration.ExecuteParameterContractTests;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// Native quoting inside EXECUTE blocks on real databases. Before v0.24.0 each of these scripts
/// failed in the lexer ("Unterminated string") or left its block unclosed, before any SQL ran.
/// The ? inside each quoted text must stay text while the real markers bind.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class NativeQuotingContractTests(DatabaseFixture fixture)
{
    [Fact]
    public async Task Postgres_EscapeStringsAndDollarQuoting()
    {
        var ev = await Connect($"CREATE CONNECTION db AS POSTGRES('{fixture.PostgresConnectionString}');");
        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (5)
            BEGIN
                SELECT E'it\'s ?' AS s, E'END\'' AS e, $$ it's END $$ AS d, ?1::int AS v;
            END
            """);
        Assert.Equal("it's ?", row["s"]);
        Assert.Equal("END'", row["e"]);
        Assert.Equal(" it's END ", row["d"]);
        Assert.Equal(5, Convert.ToInt32(row["v"]));
    }

    [Fact]
    public async Task SqlServer_TransactionAndTryCatchInsideABlock()
    {
        var ev = await Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (2)
            BEGIN
                IF OBJECT_ID('tempdb..#nq') IS NOT NULL DROP TABLE #nq;
                CREATE TABLE #nq (x INT);
                BEGIN TRANSACTION;
                INSERT INTO #nq VALUES (?1);
                COMMIT TRANSACTION;
                BEGIN TRY
                    SELECT 1 / 0;
                END TRY
                BEGIN CATCH
                    INSERT INTO #nq VALUES (?1 + 1);
                END CATCH
                SELECT SUM(x) AS total, [it's] = 'a' FROM #nq;
            END
            """);
        Assert.Equal(5, Convert.ToInt32(row["total"]));
        Assert.Equal("a", row["it's"]);
    }

    [Fact]
    public async Task Oracle_AlternativeQuoting()
    {
        var ev = await Connect($"CREATE CONNECTION db AS ORACLE('{fixture.OracleConnectionString}');");
        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (7)
            BEGIN
                SELECT q'[it's ?]' AS s, Q'{END's}' AS e, ? AS v FROM dual
            END
            """);
        Assert.Equal("it's ?", row["s"]);
        Assert.Equal("END's", row["e"]);
        Assert.Equal(7, Convert.ToInt32(row["v"]));
    }
}

[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public sealed class MySqlNativeQuotingContractTests(MySqlFixture fixture)
{
    [Fact]
    public async Task MySql_BackslashEscapes()
    {
        var ev = await Connect($"CREATE CONNECTION db AS MYSQL('{fixture.MySqlConnectionString}');");
        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (9)
            BEGIN
                SELECT 'it\'s ?' AS s, 'END\'' AS e, ?1 AS v; # it's a comment
            END
            """);
        Assert.Equal("it's ?", row["s"]);
        Assert.Equal("END'", row["e"]);
        Assert.Equal(9, Convert.ToInt32(row["v"]));
    }
}
