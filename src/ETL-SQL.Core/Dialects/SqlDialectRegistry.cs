using System;
using System.Collections.Concurrent;

namespace ETL_SQL.Core.Dialects;

public static class SqlDialectRegistry
{
    private static readonly ConcurrentDictionary<string, SqlDialect> _dialects = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SqlDialect _defaultDialect = new StandardDialect();

    static SqlDialectRegistry()
    {
        Register(new MssqlDialect());
        Register(new PostgresDialect());
        Register(new OracleDialect());
        Register(new MySqlDialect());
        Register(new SqliteDialect());
        Register(new SnowflakeDialect());
        Register(new BigQueryDialect());
        Register(new OdbcDialect());
    }

    public static void Register(SqlDialect dialect)
    {
        _dialects[dialect.Name] = dialect;
    }

    public static SqlDialect GetDialect(string name)
    {
        if (string.IsNullOrEmpty(name)) return _defaultDialect;
        return _dialects.TryGetValue(name, out var dialect) ? dialect : _defaultDialect;
    }
}
