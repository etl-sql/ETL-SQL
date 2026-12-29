using ETL_SQL.Engine;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// NM01 on real servers: after a native block or <c>EXEC ... AT</c>, <c>@@ROWCOUNT</c> is the rows
/// loaded into the <c>INTO</c> target, otherwise the rows the database changed. It read 0 after a
/// DML-only block and after any <c>EXEC ... AT</c>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class NativeRowCountContractTests(DatabaseFixture fixture)
{
    private static async Task<long> RowCountAfter(Evaluator ev, string script, string variable)
    {
        await ExecuteParameterContractTests.Run(ev, $"{script}\nDECLARE {variable} = @@ROWCOUNT;");
        return Convert.ToInt64(ev.GetVariable(variable));
    }

    internal static async Task AssertContract(Evaluator ev, string createTable)
    {
        var table = "nm01_" + Guid.NewGuid().ToString("N")[..12];
        await ExecuteParameterContractTests.Run(ev, $"""
            EXECUTE db BEGIN
                {string.Format(createTable, table)}
                INSERT INTO {table} (id, v) VALUES (1, 0);
                INSERT INTO {table} (id, v) VALUES (2, 0);
                INSERT INTO {table} (id, v) VALUES (3, 0);
            END
            """);
        try
        {
            Assert.Equal(2, await RowCountAfter(ev,
                $"EXECUTE db BEGIN\n    UPDATE {table} SET v = 1 WHERE id <= 2;\nEND", "@dml"));
            Assert.Equal(3, await RowCountAfter(ev,
                $"EXECUTE db INTO #r BEGIN\n    SELECT id FROM {table};\nEND", "@into"));
            Assert.Equal(1, await RowCountAfter(ev,
                $"EXECUTE db INTO #r BEGIN\n    UPDATE {table} SET v = 2;\n    SELECT id FROM {table} WHERE id = 1;\nEND", "@mixed"));
            Assert.Equal(0, await RowCountAfter(ev,
                $"EXECUTE db BEGIN\n    SELECT id FROM {table};\nEND", "@selectonly"));
            Assert.Equal(3, await RowCountAfter(ev, $"EXEC ('UPDATE {table} SET v = 3') AT db;", "@exec"));
            Assert.Equal(2, await RowCountAfter(ev,
                $"EXEC ('SELECT id FROM {table} WHERE id >= 2') AT db INTO #s;", "@execinto"));
        }
        finally
        {
            await ExecuteParameterContractTests.Run(ev, $"EXECUTE db BEGIN\n    DROP TABLE {table};\nEND");
        }
    }

    [Fact]
    public async Task SqlServer_RowCountAfterNativeSql()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        await AssertContract(ev, "CREATE TABLE {0} (id INT, v INT);");
    }

    [Fact]
    public async Task Postgres_RowCountAfterNativeSql()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS POSTGRES('{fixture.PostgresConnectionString}');");
        await AssertContract(ev, "CREATE TABLE {0} (id INT, v INT);");
    }

    [Fact]
    public async Task Oracle_RowCountAfterNativeSql()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS ORACLE('{fixture.OracleConnectionString}');");
        await AssertContract(ev, "CREATE TABLE {0} (id NUMBER(10), v NUMBER(10));");
    }
}

[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public sealed class MySqlNativeRowCountContractTests(MySqlFixture fixture)
{
    [Fact]
    public async Task MySql_RowCountAfterNativeSql()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS MYSQL('{fixture.MySqlConnectionString}');");
        await NativeRowCountContractTests.AssertContract(ev, "CREATE TABLE {0} (id INT, v INT);");
    }
}
