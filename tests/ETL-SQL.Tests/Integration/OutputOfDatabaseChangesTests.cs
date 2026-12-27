using ETL_SQL.Core;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Engine;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>OUTPUT was ignored when the database ran the statement, so the audit table stayed empty (#537).</summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class OutputOfDatabaseChangesTests(DatabaseFixture fixture)
{
    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("MSSQL", "UPDATE db.out_t SET b = 'new' OUTPUT INSERTED.a INTO #audit WHERE a = 1;")]
    [InlineData("MSSQL", "DELETE FROM db.out_t OUTPUT DELETED.a INTO #audit WHERE a = 1;")]
    [InlineData("MSSQL", "MERGE INTO db.out_t AS T USING db.out_s AS S ON T.a = S.a WHEN MATCHED THEN UPDATE SET b = S.b OUTPUT INSERTED.a INTO #audit;")]
    [InlineData("POSTGRES", "UPDATE db.out_t SET b = 'new' OUTPUT INSERTED.a INTO #audit WHERE a = 1;")]
    [InlineData("POSTGRES", "DELETE FROM db.out_t OUTPUT DELETED.a INTO #audit WHERE a = 1;")]
    public async Task OutputIsRefusedWhenTheDatabaseMakesTheChange(string type, string change)
    {
        await using var ev = await Start(type);
        try
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => ExecuteParameterContractTests.Run(ev, change));
            Assert.Contains("OUTPUT", error.Message);
            Assert.Contains("Nothing was changed", error.Message);
            Assert.Equal("a,b: 1,old | 2,old", await Rows(ev, "SELECT a, b FROM db.out_t ORDER BY a"));
        }
        finally { await Drop(ev); }
    }

    /// <summary>The engine makes this change, because the source is not in the same database.</summary>
    [Theory]
    [InlineData("MSSQL")]
    [InlineData("POSTGRES")]
    public async Task AMergeFromATempTableReportsEachAction(string type)
    {
        await using var ev = await Start(type);
        try
        {
            await ExecuteParameterContractTests.Run(ev, """
                SELECT a, b INTO #s FROM (VALUES (1, 'new'), (3, 'added')) v(a, b);
                MERGE INTO db.out_t AS T USING #s AS S ON T.a = S.a
                WHEN MATCHED THEN UPDATE SET b = S.b
                WHEN NOT MATCHED THEN INSERT (a, b) VALUES (S.a, S.b)
                WHEN NOT MATCHED BY SOURCE THEN DELETE
                OUTPUT $action AS act, COALESCE(INSERTED.a, DELETED.a) AS id, DELETED.b AS old_b, INSERTED.b AS new_b INTO #log;
                """);
            Assert.Equal("act,id,old_b,new_b: delete,2,old,null | insert,3,null,added | update,1,old,new", await Rows(ev, "SELECT act, id, old_b, new_b FROM #log ORDER BY id"));
            Assert.Equal("a,b: 1,new | 3,added", await Rows(ev, "SELECT a, b FROM db.out_t ORDER BY a"));
        }
        finally { await Drop(ev); }
    }

    /// <summary>The compiled statement called the tables T and S, whatever the script called them.</summary>
    [Theory]
    [InlineData("MERGE INTO db.out_t AS tgt USING db.out_s AS src ON tgt.a = src.a WHEN MATCHED THEN UPDATE SET tgt.b = src.b;")]
    [InlineData("MERGE INTO db.out_t USING db.out_s ON out_t.a = out_s.a WHEN MATCHED THEN UPDATE SET b = out_s.b;")]
    [InlineData("MERGE INTO db.dbo.out_t USING db.dbo.out_s ON out_t.a = out_s.a WHEN MATCHED THEN UPDATE SET b = out_s.b;")]
    public async Task AMergeInTheDatabaseKeepsTheNamesOfTheScript(string merge)
    {
        await using var ev = await Start("MSSQL");
        try
        {
            await ExecuteParameterContractTests.Run(ev, merge);
            Assert.Equal("a,b: 1,new | 2,old", await Rows(ev, "SELECT a, b FROM db.out_t ORDER BY a"));
        }
        finally { await Drop(ev); }
    }

    private async Task<Evaluator> Start(string type) => await ExecuteParameterContractTests.Connect(
        $"CREATE CONNECTION db AS {type}('{(type == "MSSQL" ? fixture.SqlConnectionString : fixture.PostgresConnectionString)}'); "
        + "EXECUTE db BEGIN CREATE TABLE out_t (a INT, b VARCHAR(9)); CREATE TABLE out_s (a INT, b VARCHAR(9)) END; "
        + "INSERT INTO db.out_t SELECT a, b FROM (VALUES (1, 'old'), (2, 'old')) v(a, b); INSERT INTO db.out_s SELECT 1 AS a, 'new' AS b; "
        + "CREATE TABLE #audit (a INT); CREATE TABLE #log (act VARCHAR(9), id INT, old_b VARCHAR(9), new_b VARCHAR(9)); ");

    private static async Task<string> Rows(Evaluator ev, string query)
    {
        await ExecuteParameterContractTests.Run(ev, query + ";");
        return QueryResultText.Describe(ev.LastResult!).ToLowerInvariant();
    }

    private static Task Drop(Evaluator ev) =>
        ExecuteParameterContractTests.Run(ev, "EXECUTE db BEGIN DROP TABLE out_t; DROP TABLE out_s END;");
}
