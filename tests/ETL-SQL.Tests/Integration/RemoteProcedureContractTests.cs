using Xunit;
using static ETL_SQL.Tests.Integration.ExecuteParameterContractTests;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// EXECUTE conn.schema.proc on real databases. It used to fail with "Procedure not found" because
/// only session procedures were looked up, although the docs showed the remote form.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class RemoteProcedureContractTests(DatabaseFixture fixture)
{
    private static string Name() => "etl_proc_" + Guid.NewGuid().ToString("N")[..10];

    private static async Task<object?> Variable(ETL_SQL.Engine.Evaluator ev, string name)
    {
        await Run(ev, $"SELECT {name} AS v;");
        return Assert.Single(ev.LastResult!.Rows)["v"];
    }

    [Fact]
    public async Task SqlServer_NamedPositionalOutputAndInto()
    {
        var ev = await Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        var proc = Name();
        await Run(ev, $"""
            EXECUTE db
            BEGIN
                CREATE PROCEDURE dbo.{proc} @Status NVARCHAR(20), @Count INT OUTPUT, @Label NVARCHAR(50) = N'default'
                AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT 1 AS first_rowset;
                    SELECT @Status AS status, @Label AS label, @Count AS count_in;
                    SET @Count = @Count + 41;
                END
            END
            """);
        try
        {
            await Run(ev, $"""
                DROP TABLE IF EXISTS #out;
                DECLARE @n INT = 1;
                EXECUTE db.dbo.{proc} @Status = 'Active', @Count = @n OUTPUT INTO #out;
                """);
            Assert.Equal(42, Convert.ToInt32(await Variable(ev, "@n")));
            await Run(ev, "SELECT * FROM #out;");
            var row = Assert.Single(ev.LastResult!.Rows);
            Assert.Equal("Active", row["status"]);
            Assert.Equal("default", row["label"]);
            Assert.Equal(1, Convert.ToInt32(row["count_in"]));

            // Positional, with the optional parameter named.
            await Run(ev, $"""
                DECLARE @m INT = 0;
                DECLARE @first INT;
                DECLARE @statusText STRING;
                DECLARE @labelText STRING;
                DECLARE @initial INT;
                EXEC db.dbo.{proc} 'Closed', @m OUTPUT, @Label = 'x' INTO #header (@first), #details (@statusText, @labelText, @initial);
                IF @@RESULTSETS != 2 THROW 'Expected two procedure rowsets';
                """);
            Assert.Equal(2, ev.LastResultSets.Count);
            Assert.Equal(1, Convert.ToInt32(ev.GetVariable("@first")));
            Assert.Equal("Closed", ev.GetVariable("@statusText"));
            Assert.Equal("x", ev.GetVariable("@labelText"));
            Assert.Equal(0, Convert.ToInt32(ev.GetVariable("@initial")));
            Assert.True(ev.Connections.ContainsKey("#header"));
            Assert.True(ev.Connections.ContainsKey("#details"));
            Assert.Equal(41, Convert.ToInt32(await Variable(ev, "@m")));

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => Run(ev, $"EXECUTE db.dbo.{proc} @Nope = 1;"));
            Assert.Contains("has no parameter @Nope", ex.ToString());
            ex = await Assert.ThrowsAnyAsync<Exception>(() => Run(ev, $"DECLARE @s VARCHAR(10) = 'a'; EXECUTE db.dbo.{proc} @Status = @s OUTPUT, @Count = 1;"));
            Assert.Contains("is not an OUTPUT parameter", ex.ToString());
        }
        finally
        {
            await Run(ev, $"EXECUTE db\nBEGIN\n    DROP PROCEDURE dbo.{proc};\nEND");
        }
    }

    [Fact]
    public async Task Postgres_ProcedureInoutFunctionRowsAndTransaction()
    {
        var ev = await Connect($"CREATE CONNECTION db AS POSTGRES('{fixture.PostgresConnectionString}');");
        var proc = Name();
        await Run(ev, $"""
            EXECUTE db
            BEGIN
                CREATE TABLE {proc}_t (x integer);
                CREATE PROCEDURE public.{proc}(p_status text, INOUT p_count integer, p_label text DEFAULT 'default')
                LANGUAGE plpgsql AS $$
                BEGIN
                    INSERT INTO {proc}_t VALUES (p_count);
                    p_count := p_count + 41;
                END $$;
                CREATE FUNCTION public.{proc}_f(p_min integer) RETURNS TABLE (x integer)
                LANGUAGE sql AS $$ SELECT g FROM generate_series(p_min, 5) AS g $$;
            END
            """);
        try
        {
            await Run(ev, $"""
                DECLARE @n INT = 1;
                EXECUTE db.public.{proc} @p_status = 'Active', @p_count = @n OUTPUT;
                """);
            Assert.Equal(42, Convert.ToInt32(await Variable(ev, "@n")));

            var mismatch = await Assert.ThrowsAnyAsync<Exception>(() => Run(ev,
                $"DECLARE @p INT = 2; EXECUTE db.{proc} 'Closed', @p OUTPUT INTO #one, #two;"));
            Assert.Contains("2 slots", mismatch.Message);
            Assert.Contains("1 rowset", mismatch.Message);
            Assert.False(ev.Connections.ContainsKey("#one"));

            // Positional, without a schema; the INOUT row is the call's rowset.
            await Run(ev, $"""
                DROP TABLE IF EXISTS #out;
                DECLARE @m INT = 2;
                EXECUTE db.{proc} 'Closed', @m OUTPUT INTO #out;
                """);
            Assert.Equal(43, Convert.ToInt32(await Variable(ev, "@m")));
            await Run(ev, "SELECT * FROM #out;");
            Assert.Equal(43, Convert.ToInt32(Assert.Single(ev.LastResult!.Rows)["p_count"]));

            // A set-returning function is selected from, so its rows load.
            await Run(ev, $"DROP TABLE IF EXISTS #out;\nEXECUTE db.public.{proc}_f @p_min = 3 INTO #out;\nSELECT * FROM #out;");
            Assert.Equal([3, 4, 5], ev.LastResult!.Rows.Select(r => Convert.ToInt32(r["x"])));

            await Run(ev, $"BEGIN TRANSACTION;\nDECLARE @k INT = 7;\nEXECUTE db.public.{proc} 'Tx', @k OUTPUT;\nROLLBACK;");
            var row = await Row(ev, $"EXECUTE db INTO #out\nBEGIN\n    SELECT COUNT(*) AS n FROM {proc}_t WHERE x = 7;\nEND");
            Assert.Equal(0, Convert.ToInt32(row["n"]));
        }
        finally
        {
            await Run(ev, $"EXECUTE db\nBEGIN\n    DROP PROCEDURE public.{proc}; DROP FUNCTION public.{proc}_f; DROP TABLE {proc}_t;\nEND");
        }
    }

    [Fact]
    public async Task Oracle_InOutAndCommitsOnItsOwn()
    {
        var ev = await Connect($"CREATE CONNECTION db AS ORACLE('{fixture.OracleConnectionString}');");
        var proc = Name().ToUpperInvariant();
        await Run(ev, $"""
            EXECUTE db
            BEGIN
                CREATE TABLE {proc}_T (x NUMBER);
                CREATE OR REPLACE PROCEDURE {proc}(p_status IN VARCHAR2, p_count IN OUT NUMBER) AS
                BEGIN
                    INSERT INTO {proc}_T VALUES (p_count);
                    p_count := p_count + LENGTH(p_status) + 35;
                END;
            END
            """);
        try
        {
            await Run(ev, $"""
                DECLARE @n INT = 1;
                EXECUTE db.{proc} @p_status = 'Active', @p_count = @n OUTPUT;
                """);
            Assert.Equal(42, Convert.ToInt32(await Variable(ev, "@n")));

            await Run(ev, $"DECLARE @m INT = 7;\nEXECUTE db.{proc} 'Closed', @m OUTPUT;");
            Assert.Equal(48, Convert.ToInt32(await Variable(ev, "@m")));

            var mismatch = await Assert.ThrowsAnyAsync<Exception>(() => Run(ev,
                $"DECLARE @p INT = 2; EXECUTE db.{proc} 'Closed', @p OUTPUT INTO #one, #two;"));
            Assert.Contains("2 slots", mismatch.Message);
            Assert.Contains("0 rowsets", mismatch.Message);
            Assert.False(ev.Connections.ContainsKey("#two"));

            // Oracle does not join ETL-SQL transactions: the call stays after ROLLBACK.
            await Run(ev, $"BEGIN TRANSACTION;\nDECLARE @k INT = 9;\nEXECUTE db.{proc} 'Tx', @k OUTPUT;\nROLLBACK;");
            var row = await Row(ev, $"EXECUTE db INTO #out\nBEGIN\n    SELECT COUNT(*) AS n FROM {proc}_T WHERE x = 9\nEND");
            Assert.Equal(1, Convert.ToInt32(row["n"]));
        }
        finally
        {
            await Run(ev, $"EXECUTE db\nBEGIN\n    DROP PROCEDURE {proc}; DROP TABLE {proc}_T\nEND");
        }
    }

    [Fact]
    public async Task SqlServer_CallJoinsTheTransaction()
    {
        var ev = await Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        var proc = Name();
        await Run(ev, $"""
            EXECUTE db
            BEGIN
                CREATE TABLE dbo.{proc}_t (x INT);
            END
            EXECUTE db
            BEGIN
                CREATE PROCEDURE dbo.{proc} @x INT AS INSERT INTO dbo.{proc}_t VALUES (@x);
            END
            """);
        try
        {
            await Run(ev, $"BEGIN TRANSACTION;\nEXECUTE db.dbo.{proc} @x = 5;\nROLLBACK;");
            var row = await Row(ev, $"EXECUTE db INTO #out\nBEGIN\n    SELECT COUNT(*) AS n FROM dbo.{proc}_t;\nEND");
            Assert.Equal(0, Convert.ToInt32(row["n"]));

            await Run(ev, $"BEGIN TRANSACTION;\nEXECUTE db.dbo.{proc} 6;\nCOMMIT;");
            row = await Row(ev, $"EXECUTE db INTO #out\nBEGIN\n    SELECT COUNT(*) AS n FROM dbo.{proc}_t;\nEND");
            Assert.Equal(1, Convert.ToInt32(row["n"]));
        }
        finally
        {
            await Run(ev, $"EXECUTE db\nBEGIN\n    DROP PROCEDURE dbo.{proc}; DROP TABLE dbo.{proc}_t;\nEND");
        }
    }
}

[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public sealed class MySqlRemoteProcedureContractTests(MySqlFixture fixture)
{
    [Fact]
    public async Task MySql_InOutRowsetAndTransaction()
    {
        var ev = await Connect($"CREATE CONNECTION db AS MYSQL('{fixture.MySqlConnectionString}');");
        var proc = "etl_proc_" + Guid.NewGuid().ToString("N")[..10];
        await Run(ev, $"""
            EXECUTE db
            BEGIN
                CREATE TABLE {proc}_t (x INT);
            END
            EXECUTE db
            BEGIN
                CREATE PROCEDURE {proc}(IN p_status VARCHAR(20), INOUT p_count INT)
                BEGIN
                    INSERT INTO {proc}_t VALUES (p_count);
                    SELECT p_count AS before_count;
                    SELECT p_status AS status;
                    SET p_count = p_count + 41;
                END
            END
            """);
        try
        {
            await Run(ev, $"""
                DROP TABLE IF EXISTS #out;
                DECLARE @n INT = 1;
                EXECUTE db.{proc} @p_status = 'Active', @p_count = @n OUTPUT INTO #out;
                """);
            await Run(ev, "SELECT @n AS v;");
            Assert.Equal(42, Convert.ToInt32(Assert.Single(ev.LastResult!.Rows)["v"]));
            await Run(ev, "SELECT * FROM #out;");
            Assert.Equal("Active", Assert.Single(ev.LastResult!.Rows)["status"]);
            await Run(ev, $"DECLARE @p INT = 2; EXECUTE db.{proc} 'Closed', @p OUTPUT INTO #one, #two;");
            await Run(ev, "SELECT * FROM #one;");
            Assert.Equal(2, Convert.ToInt32(Assert.Single(ev.LastResult!.Rows)["before_count"]));
            await Run(ev, "SELECT * FROM #two;");
            Assert.Equal("Closed", Assert.Single(ev.LastResult!.Rows)["status"]);

            await Run(ev, $"BEGIN TRANSACTION;\nDECLARE @k INT = 9;\nEXECUTE db.{proc} 'Tx', @k OUTPUT;\nROLLBACK;");
            var row = await Row(ev, $"EXECUTE db INTO #out\nBEGIN\n    SELECT COUNT(*) AS n FROM {proc}_t WHERE x = 9;\nEND");
            Assert.Equal(0, Convert.ToInt32(row["n"]));
        }
        finally
        {
            await Run(ev, $"EXECUTE db\nBEGIN\n    DROP PROCEDURE {proc}; DROP TABLE {proc}_t;\nEND");
        }
    }
}
