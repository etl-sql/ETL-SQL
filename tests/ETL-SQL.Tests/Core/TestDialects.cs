using ETL_SQL.Connectors.BigQuery;
using ETL_SQL.Connectors.MySql;
using ETL_SQL.Connectors.Oracle;
using ETL_SQL.Connectors.Postgres;
using ETL_SQL.Connectors.Snowflake;
using ETL_SQL.Connectors.Sqlite;
using ETL_SQL.Connectors.SqlServer;
using ETL_SQL.Core.Dialects;

namespace ETL_SQL.Tests;

/// <summary>The dialects of the connectors by name, for tests that have no connection.</summary>
internal static class TestDialects
{
    public static SqlDialect Of(string name) => name switch
    {
        "MSSQL" => new MssqlDialect(),
        "POSTGRES" => new PostgresDialect(),
        "ORACLE" => new OracleDialect(),
        "MYSQL" => new MySqlDialect(),
        "SNOWFLAKE" => new SnowflakeDialect(),
        "BIGQUERY" => new BigQueryDialect(),
        "SQLITE" => new SqliteDialect(),
        _ => new StandardDialect(name),
    };
}
