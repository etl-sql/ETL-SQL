using ETL_SQL.Tests.Engine;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>DISTINCT, FILTER and WITHIN GROUP were left out when the query ran in the database (#533).</summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class PushedAggregateTests(DatabaseFixture fixture)
{
    [Theory]
    [InlineData("MSSQL")]
    [InlineData("POSTGRES")]
    [InlineData("ORACLE")]
    public async Task AnAggregateKeepsAllOfItsParts(string type)
    {
        var connection = type switch { "MSSQL" => fixture.SqlConnectionString, "ORACLE" => fixture.OracleConnectionString, _ => fixture.PostgresConnectionString };
        var setup = $"CREATE CONNECTION db AS {type}('{connection}'); EXECUTE db BEGIN CREATE TABLE pushed_parts (x INT, g VARCHAR(5)) END; "
            + "INSERT INTO db.pushed_parts SELECT x, g FROM (VALUES (1, 'a'), (1, 'a'), (2, 'a'), (3, 'b')) v(x, g); ";
        var ev = await ExecuteParameterContractTests.Connect(setup);
        async Task<string> Run(string query)
        {
            await ExecuteParameterContractTests.Run(ev, query + ";");
            return QueryResultText.Describe(ev.LastResult!).ToLowerInvariant();
        }
        try
        {
            Assert.Equal("n,s: 3,6", await Run("SELECT COUNT(DISTINCT x) AS n, SUM(DISTINCT x) AS s FROM db.pushed_parts"));
            Assert.Equal("g: a", await Run("SELECT g FROM db.pushed_parts GROUP BY g HAVING COUNT(DISTINCT x) = 2"));
            Assert.Equal("n: 2", await Run("SELECT COUNT(*) FILTER (WHERE x > 1) AS n FROM db.pushed_parts"));
            Assert.Equal("s: 3-2-1-1", await Run("SELECT STRING_AGG(x, '-') WITHIN GROUP (ORDER BY x DESC) AS s FROM db.pushed_parts"));
            // Only PostgreSQL has it, so this query runs there.
            if (type == "POSTGRES")
                Assert.Equal("a: [2, 3]", await Run("SELECT CAST(JSON_AGG(x) FILTER (WHERE x > 1) AS VARCHAR(20)) AS a FROM db.pushed_parts"));
        }
        finally
        {
            await ExecuteParameterContractTests.Run(ev, "EXECUTE db BEGIN DROP TABLE pushed_parts END;");
        }
    }
}
