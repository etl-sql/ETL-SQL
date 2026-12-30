using ETL_SQL.Connectors.Odbc;
using ETL_SQL.Core.Common;
using Testcontainers.MsSql;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors;

[Trait("Category", "Integration")]
[Trait("CompatBreak", "0.25")]
[Trait("Connector", "ODBC")]
public sealed class OdbcSqlServerTimeTests
{
    [SqlServerOdbcFact]
    public async Task TimeRetainsSixFractionalDigitsInQueriesAndTableReads()
    {
        var driver = SqlServerOdbcFactAttribute.Driver;
        await using var server = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await server.StartAsync();
        var sql = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(server.GetConnectionString());
        var connection = new System.Data.Odbc.OdbcConnectionStringBuilder
        {
            ["Driver"] = driver,
            ["Server"] = sql.DataSource,
            ["Database"] = sql.InitialCatalog,
            ["UID"] = sql.UserID,
            ["PWD"] = sql.Password,
            ["TrustServerCertificate"] = "yes"
        };
        await using var source = new OdbcDataSource(SystemExecutionContext.Instance, connection.ConnectionString, null, null);
        await source.ExecuteRawSql("CREATE TABLE clock_values (observed TIME(6) NULL)").ToListAsync();
        await source.ExecuteRawSql("INSERT INTO clock_values VALUES ('13:45:30.123456'), (NULL)").ToListAsync();
        await using var table = source.WithTable("clock_values");
        foreach (var batches in new[] { source.ExecuteRawSql("SELECT observed FROM clock_values"), table.ReadBatches() })
        {
            var rows = (await batches.ToListAsync()).SelectMany(batch => batch.Rows).ToList();
            Assert.Equal(2, rows.Count);
            Assert.Single(rows, row => row["observed"] == null);
            var value = rows.Single(row => row["observed"] != null)["observed"];
            var time = value is TimeSpan span ? TimeOnly.FromTimeSpan(span) : Assert.IsType<TimeOnly>(value);
            Assert.Equal(new TimeOnly(13, 45, 30).Add(TimeSpan.FromTicks(1234560)), time);
        }
    }
}
