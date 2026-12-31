using System.Data.Odbc;
using ETL_SQL.App;
using ETL_SQL.Core.Common;
using ETL_SQL.Data;
using ETL_SQL.Tests.Integration.Connectors;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>GitHub #634: a column from a database has the type that the database declared, and its values are of that type.</summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class DeclaredColumnTests(DatabaseFixture databases)
{
    [Fact]
    [Trait("Connector", "MSSQL")]
    public async Task SqlServer() => await Check("MSSQL", databases.SqlConnectionString,
        "a INT, b DECIMAL(10,2), c NVARCHAR(20), d DATE, e TIME(3), f DATETIME2(3), g DATETIMEOFFSET(0), h BIT, i TINYINT, j REAL, k UNIQUEIDENTIFIER, l VARBINARY(4), m ROWVERSION, n VARCHAR(MAX), o SQL_VARIANT",
        "1, 12.34, N'x', '2026-01-02', '01:02:03.123', '2026-01-02T03:04:05.678', '2026-01-02T03:04:05+02:00', 1, 7, 1.5, NEWID(), 0x0102, DEFAULT, 'long', 5",
        "INT,DECIMAL(10,2),NVARCHAR(20),DATE,TIME(3),DATETIME2(3),DATETIMEOFFSET(0),BIT,TINYINT,REAL,UNIQUEIDENTIFIER,VARBINARY(4),BINARY(8),VARCHAR,-");

    [SqlServerOdbcFact]
    [Trait("Connector", "ODBC")]
    public async Task Odbc()
    {
        var sql = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(databases.SqlConnectionString);
        var connection = new OdbcConnectionStringBuilder
        {
            ["Driver"] = SqlServerOdbcFactAttribute.Driver,
            ["Server"] = sql.DataSource,
            ["Database"] = sql.InitialCatalog,
            ["UID"] = sql.UserID,
            ["PWD"] = sql.Password,
            ["TrustServerCertificate"] = "yes"
        };
        // Driver 17 can't describe a result that has a TIME column, so there the sizes are missing.
        await Check("ODBC", connection.ConnectionString, "a INT, b DECIMAL(10,2), e TIME(3)", "1, 12.34, '01:02:03.123'", "INT,DECIMAL,TIME");
        await Check("ODBC", connection.ConnectionString,
            "a INT, b DECIMAL(10,2), c NVARCHAR(20), d DATE, f DATETIME2(3), h BIT, i TINYINT, j REAL, l VARBINARY(4)",
            "1, 12.34, N'x', '2026-01-02', '2026-01-02T03:04:05.678', 1, 7, 1.5, 0x0102",
            "INT,DECIMAL(10,2),NVARCHAR(20),DATE,DATETIME2(3),BIT,TINYINT,REAL,VARBINARY(4)");
    }

    [Fact]
    [Trait("Connector", "POSTGRES")]
    public async Task Postgres() => await Check("POSTGRES", databases.PostgresConnectionString,
        "a INTEGER, b NUMERIC(10,2), c VARCHAR(20), d DATE, e TIME(3), f TIMESTAMP(3), g TIMESTAMPTZ, h BOOLEAN, i SMALLINT, j REAL, k UUID, l BYTEA, m INTERVAL, n TEXT, o NUMERIC, p CHAR(3), q JSONB",
        "1, 12.34, 'x', '2026-01-02', '01:02:03.123', '2026-01-02 03:04:05.678', '2026-01-02 03:04:05+02', true, 7, 1.5, gen_random_uuid(), '\\x0102', '1 hour', 'long', 1.234567, 'abc', '{}'",
        "INTEGER,DECIMAL(10,2),VARCHAR(20),DATE,TIME,DATETIME,DATETIMEOFFSET,BOOLEAN,SMALLINT,REAL,UUID,BYTEA,-,TEXT,DECIMAL,CHAR(3),VARCHAR");

    /// <summary>The driver returns NUMBER(10,2) as a double, so that is what the column holds in the engine.</summary>
    [Fact]
    [Trait("Connector", "ORACLE")]
    public async Task Oracle() => await Check("ORACLE", databases.OracleConnectionString,
        "a NUMBER(9), b NUMBER(10,2), c VARCHAR2(20), d DATE, f TIMESTAMP(3), g TIMESTAMP WITH TIME ZONE, j BINARY_FLOAT, k BINARY_DOUBLE, l RAW(4), m INTERVAL DAY TO SECOND, o NUMBER, p CHAR(3)",
        "1, 12.34, 'x', TO_DATE('2026-01-02 03:04:05', 'YYYY-MM-DD HH24:MI:SS'), TIMESTAMP '2026-01-02 03:04:05.678', TIMESTAMP '2026-01-02 03:04:05 +02:00', 1.5, 2.5, HEXTORAW('0102'), INTERVAL '1' HOUR, 1.25, 'abc'",
        "INT,DECIMAL(10,2),VARCHAR2(20),DATETIME,TIMESTAMP,DATETIMEOFFSET,REAL,FLOAT,VARBINARY,-,DECIMAL,CHAR(3)");

    /// <summary>Reads the row as a table and as a query, then through a temporary table.</summary>
    internal static async Task Check(string connector, string target, string columns, string values, string expected)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        await using var source = (IDatabaseSource)services.GetRequiredService<IConnectorRegistry>().GetConnector(connector)!
            .CreateDataSource(SystemExecutionContext.Instance, target, null);
        var name = connector == "ORACLE" ? "DECLARED_COLUMNS" : "declared_columns";
        await source.ExecuteRawSql($"CREATE TABLE {name} ({columns})").ToListAsync();
        try
        {
            await source.ExecuteRawSql($"INSERT INTO {name} VALUES ({values})").ToListAsync();
            await using var table = source.WithTable(name);
            var copy = new InMemoryDataSource();
            await copy.WriteBatches(table.ReadBatches());
            foreach (var (place, batches) in new[] { ("table", table.ReadBatches()), ("query", source.ExecuteRawSql($"SELECT * FROM {name}")), ("copy", copy.ReadBatches()) })
            {
                var batch = Assert.Single(await batches.ToListAsync(), b => b.Rows.Count > 0);
                var found = batch.ColumnNames.Select((_, i) => batch.Schema.TypeAt(i)).ToList();
                var types = string.Join(",", found.Select(type => type?.Text ?? "-"));
                Assert.True(expected == types, $"{place}: {types}");
                for (var i = 0; i < found.Count; i++)
                    Assert.True(found[i]?.Holds(batch.Rows[0][i]) != false, $"{place}: {batch.ColumnNames[i]} {found[i]} holds {batch.Rows[0][i]?.GetType()}");
            }
        }
        finally
        {
            await source.ExecuteRawSql($"DROP TABLE {name}").ToListAsync();
        }
    }
}

[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public sealed class MySqlDeclaredColumnTests(MySqlFixture mysql)
{
    [Fact]
    [Trait("Connector", "MYSQL")]
    public async Task MySql() => await DeclaredColumnTests.Check("MYSQL", mysql.MySqlConnectionString,
        "a INT, b DECIMAL(10,2), c VARCHAR(20), d DATE, e TIME, f DATETIME(3), g TIMESTAMP, h BOOLEAN, i TINYINT, j FLOAT, k DOUBLE, l VARBINARY(4), m BIT(4), n TEXT, o BIGINT UNSIGNED, p CHAR(3), q JSON",
        "1, 12.34, 'x', '2026-01-02', '01:02:03', '2026-01-02 03:04:05.678', '2026-01-02 03:04:05', 1, 7, 1.5, 2.5, 0x0102, 5, 'long', 9, 'abc', '{}'",
        "INT,DECIMAL(10,2),VARCHAR(20),DATE,TIME(0),DATETIME,TIMESTAMP,BOOL,-,REAL,DOUBLE,BLOB,-,VARCHAR(65535),-,CHAR(3),JSON");
}
