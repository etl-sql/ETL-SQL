using System.Diagnostics;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Integration.Connectors;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// GitHub #314: SQL Server and ODBC raise an ordinary database error for a cancelled command, and the run
/// reported it as a connector failure. A run cancelled while the database works reports the cancellation.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class DatabaseCancelledBlockTests(DatabaseFixture fixture)
{
    [Fact]
    public Task SqlServer_ReportsTheCancellation() =>
        Check($"MSSQL('{fixture.SqlConnectionString}')", "WAITFOR DELAY '00:00:45'; SELECT 1 AS x;");

    [Fact]
    public Task Oracle_ReportsTheCancellation() =>
        Check($"ORACLE('{fixture.OracleConnectionString}')", "SELECT COUNT(*) AS x FROM all_objects a, all_objects b, all_objects c;");

    [SqlServerOdbcFact]
    public Task Odbc_ReportsTheCancellation()
    {
        var sql = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(fixture.SqlConnectionString);
        var odbc = new System.Data.Odbc.OdbcConnectionStringBuilder
        {
            ["Driver"] = SqlServerOdbcFactAttribute.Driver,
            ["Server"] = sql.DataSource,
            ["UID"] = sql.UserID,
            ["PWD"] = sql.Password,
            ["TrustServerCertificate"] = "yes"
        };
        return Check($"ODBC('{odbc.ConnectionString}')", "WAITFOR DELAY '00:00:45'; SELECT 1 AS x;");
    }

    private static async Task Check(string connector, string nativeSql)
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS {connector};");
        await ev.Evaluate(Parse($"EXECUTE db INTO #warm BEGIN SELECT 1 AS x{(connector.StartsWith("ORACLE", StringComparison.Ordinal) ? " FROM dual" : "")}; END;"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var elapsed = Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(() =>
            ev.Evaluate(Parse($"EXECUTE db INTO #t BEGIN {nativeSql} END;"), cts.Token));

        Assert.True(cts.IsCancellationRequested, $"The block ended before it was cancelled: {error?.Message}");
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(40), "The block ran on after the cancellation.");
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();
}
