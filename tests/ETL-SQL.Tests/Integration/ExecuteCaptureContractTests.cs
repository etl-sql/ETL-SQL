using ETL_SQL.Engine;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// EXECUTE ... INTO on real servers: the last result-producing rowset wins, an empty one with
/// columns included; statements without a rowset never replace it; and a failure later in the
/// block leaves the destination as it was. SQL Server dropped an empty rowset after the first,
/// and merged the rowset after one of exactly 10,000 rows into it. Oracle loaded every
/// statement's rows under the first statement's columns.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class ExecuteCaptureContractTests(DatabaseFixture fixture)
{
    internal static async Task<ETL_SQL.Data.DataTable> Capture(Evaluator ev, string body, int expected = 1)
    {
        await ExecuteParameterContractTests.Run(ev, $"EXECUTE db INTO #r\nBEGIN\n{body}\nEND;\nIF @@RESULTSETS != {expected} THROW 'Unexpected rowset count';");
        await ExecuteParameterContractTests.Run(ev, "SELECT * FROM #r;");
        return ev.LastResult!;
    }

    internal static async Task AssertMultiple(Evaluator ev, string fromDual)
    {
        Task Run(string sql) => ExecuteParameterContractTests.Run(ev, sql);
        string Select(int value) => $"SELECT {value} AS v{fromDual}";
        Task Block(string slots, string sql) => Run($"EXECUTE db INTO {slots}\nBEGIN\n{sql}\nEND;");
        async Task Check(string name, int value)
        {
            await Run($"SELECT * FROM {name};");
            Assert.Equal(value, Convert.ToInt32(Assert.Single(ev.LastResult!.Rows)["v"]));
        }

        await Block("#first, _, #last", $"{Select(1)}; {Select(2)}; {Select(3)};");
        await Check("#first", 1);
        await Check("#last", 3);
        Assert.False(ev.Connections.ContainsKey("_"));
        await Block("#first, #last", $"{Select(4)}; {Select(5)}; {Select(6)};");
        await Check("#first", 4);
        await Check("#last", 6);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => Block("#first, #new", $"{Select(7)};"));
        Assert.Contains("2 slots", error.Message);
        Assert.False(ev.Connections.ContainsKey("#new"));
        await Assert.ThrowsAnyAsync<Exception>(() => Block("#first, #last", $"{Select(8)}; SELECT * FROM missing_capture_table;"));
        await Check("#first", 4);
        await Check("#last", 6);
        await Block("_", $"{Select(9)};");
        Assert.False(ev.Connections.ContainsKey("_"));
    }

    internal static async Task AssertContract(Evaluator ev, string fromDual, string emptyFilter, string ddl, string missing)
    {
        await AssertMultiple(ev, fromDual);
        var r = await Capture(ev, $"SELECT 11 AS v{fromDual};\nSELECT 22 AS v{fromDual};", 2);
        Assert.Equal(22L, Convert.ToInt64(Assert.Single(r.Rows)["v"]));

        r = await Capture(ev, $"{ddl}SELECT 5 AS v{fromDual};\n");
        Assert.Equal(5L, Convert.ToInt64(Assert.Single(r.Rows)["v"]));

        await ExecuteParameterContractTests.Run(ev, "DROP TABLE IF EXISTS #r;");
        r = await Capture(ev, $"SELECT 1 AS a{fromDual};\nSELECT 2 AS b{fromDual} {emptyFilter};", 2);
        Assert.Empty(r.Rows);
        Assert.Contains(r.ColumnNames, c => c.Equals("b", StringComparison.OrdinalIgnoreCase));

        await ExecuteParameterContractTests.Run(ev, "DROP TABLE IF EXISTS #r;");
        await Capture(ev, $"SELECT 'before' AS v{fromDual};");
        await Assert.ThrowsAnyAsync<Exception>(() => ExecuteParameterContractTests.Run(ev,
            $"EXECUTE db INTO #r\nBEGIN\nSELECT 'after' AS v{fromDual};\nSELECT * FROM {missing};\nEND"));
        await ExecuteParameterContractTests.Run(ev, "SELECT * FROM #r;");
        Assert.Equal("before", Assert.Single(ev.LastResult!.Rows)["v"]);
    }

    [Fact]
    public async Task Postgres_LastRowsetWins()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS POSTGRES('{fixture.PostgresConnectionString}');");
        await VariableCaptureContract.Verify(ev, "", "TIMESTAMP '2025-01-02 03:04:05.123456'", 1234560, "CAST(?1 AS TIMESTAMP(6))");
        await AssertContract(ev, "", "WHERE 1 = 0",
            "CREATE TEMP TABLE capture_probe(x int);\nINSERT INTO capture_probe VALUES (1);\n", "missing_capture_table");
    }

    [Fact]
    public async Task SqlServer_LastRowsetWins()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        await VariableCaptureContract.Verify(ev, "", "CAST('2025-01-02T03:04:05.1234567' AS datetime2(7))", 1234567, "CAST(?1 AS datetime2(7))");
        await AssertContract(ev, "", "WHERE 1 = 0",
            "CREATE TABLE #capture_probe(x int);\nINSERT INTO #capture_probe VALUES (1);\n", "missing_capture_table");
    }

    [Fact]
    public async Task SqlServer_RowsetOfExactlyTenThousand_DoesNotAbsorbTheNext()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        // A first rowset advanced the index on its trailing empty batch; a later one did not.
        var r = await Capture(ev, """
            SELECT 1 AS x;
            SELECT TOP 10000 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            SELECT 7 AS v;
            """, 3);
        Assert.Equal(7L, Convert.ToInt64(Assert.Single(r.Rows)["v"]));
    }

    [Fact]
    public async Task Oracle_LastStatementWins()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS ORACLE('{fixture.OracleConnectionString}');");
        await VariableCaptureContract.Verify(ev, " FROM dual", "TIMESTAMP '2025-01-02 03:04:05.123456'", 1234560, "CAST(?1 AS TIMESTAMP(6))");
        await AssertContract(ev, " FROM dual", "WHERE 1 = 0", "", "missing_capture_table");
    }

    [Fact]
    public async Task Oracle_BareMarkersCountAcrossStatements()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS ORACLE('{fixture.OracleConnectionString}');");
        var row = await ExecuteParameterContractTests.Row(ev, """
            EXECUTE db INTO #out WITH (3, 4)
            BEGIN
                SELECT ? AS a FROM dual;
                SELECT ? AS b, ?1 AS c FROM dual;
            END
            """);
        Assert.Equal(4L, Convert.ToInt64(row["b"]));
        Assert.Equal(3L, Convert.ToInt64(row["c"]));
    }
}

[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public sealed class MySqlExecuteCaptureContractTests(MySqlFixture fixture)
{
    [Fact]
    public async Task MySql_LastRowsetWins()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS MYSQL('{fixture.MySqlConnectionString}');");
        await VariableCaptureContract.Verify(ev, "", "CAST('2025-01-02 03:04:05.123456' AS DATETIME(6))", 1234560, "CAST(?1 AS DATETIME(6))");
        await ExecuteCaptureContractTests.AssertContract(ev, "", "FROM DUAL WHERE 1 = 0",
            "CREATE TEMPORARY TABLE capture_probe(x int);\nINSERT INTO capture_probe VALUES (1);\n", "missing_capture_table");
    }
}
