using ETL_SQL.Connectors.Odbc;
using ETL_SQL.Core.Common;
using ETL_SQL.Data;
using Testcontainers.MsSql;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors;

internal sealed class SqlServerOdbcFactAttribute() : OdbcDriverFactAttribute(Driver)
{
    internal static string Driver =>
        Environment.GetEnvironmentVariable("ETLSQL_ODBC_SQLSERVER_DRIVER") ?? "ODBC Driver 18 for SQL Server";
}

internal sealed class SqlServerOdbcTheoryAttribute : TheoryAttribute
{
    public SqlServerOdbcTheoryAttribute() => Skip = new SqlServerOdbcFactAttribute().Skip;
}

/// <summary>Skips the test when the named ODBC driver is not installed.</summary>
internal class OdbcDriverFactAttribute : FactAttribute
{
    public OdbcDriverFactAttribute(string driver)
    {
        if (OperatingSystem.IsWindows())
        {
            using var drivers = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ODBC\ODBCINST.INI\ODBC Drivers");
            if (drivers?.GetValue(driver) != null) return;
        }
        else
        {
            // Ask unixODBC so custom configuration directories are honored. If discovery
            // is unavailable, run the test and let the driver manager report the problem.
            var start = new System.Diagnostics.ProcessStartInfo("odbcinst", "-q -d")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            try
            {
                using var query = System.Diagnostics.Process.Start(start);
                if (query == null) return;
                var output = query.StandardOutput.ReadToEndAsync();
                if (!query.WaitForExit(3000))
                {
                    query.Kill();
                    return;
                }
                if (query.ExitCode != 0 || !output.Wait(1000) || output.Result.Split('\n').Any(line =>
                    line.Trim().Equals($"[{driver}]", StringComparison.OrdinalIgnoreCase))) return;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return;
            }
        }

        Skip = $"Missing ODBC driver '{driver}'. For SQL Server, ETLSQL_ODBC_SQLSERVER_DRIVER can name another installed one.";
    }
}

[Trait("Category", "Integration")]
[Trait("Connector", "ODBC")]
[Trait("CompatBreak", "0.21.0")]
public sealed class OdbcTransactionCloneTests
{
    [SqlServerOdbcFact]
    public async Task WriteThroughTableCloneRollsBackWithItsOwner()
    {
        // Requires Microsoft's ODBC Driver 18 for SQL Server (CI installs it) and a Docker runtime.
        // ETLSQL_ODBC_SQLSERVER_DRIVER names another installed driver, such as Driver 17.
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
        await source.ExecuteRawSql("CREATE TABLE clone_audit (id INT NOT NULL)").ToListAsync();
        await source.BeginTransactionAsync();
        await using var clone = source.WithTable("clone_audit");
        await clone.WriteBatches(Batches(), append: true);
        await source.RollbackAsync();
        var results = await source.ExecuteRawSql("SELECT COUNT(*) AS total FROM clone_audit").ToListAsync();
        Assert.Equal(0m, Convert.ToDecimal(Assert.Single(results.SelectMany(b => b.Rows))["total"]));
        // The same view sees later transactions and disposing another view cannot end one.
        await source.BeginTransactionAsync();
        await clone.WriteBatches(Batches(), append: true);
        await source.WithTable("clone_audit").DisposeAsync();
        await source.CommitAsync();
        results = await source.ExecuteRawSql("SELECT COUNT(*) AS total FROM clone_audit").ToListAsync();
        Assert.Equal(1m, Convert.ToDecimal(Assert.Single(results.SelectMany(b => b.Rows))["total"]));
    }

    private static async IAsyncEnumerable<DataTable> Batches()
    {
        var batch = new DataTable();
        batch.SetColumns(["id"]);
        var row = batch.NewRow();
        row["id"] = 1m;
        await batch.AddRowAsync(row);
        yield return batch;
    }
}
