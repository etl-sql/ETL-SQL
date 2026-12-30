using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Dialects;

/// <summary>SQLite. No query is translated for it: its values have no fixed type, so the engine runs every query (#188).</summary>
public sealed class SqliteDialect : StandardDialect
{
    public override string Name => "SQLITE";

    public override string? WriteBoolean(bool value, bool isResult) => value ? "1" : "0";

    public override string WriteIdentity(ColumnDefinition column) =>
        throw new ExecutionException(
            "SQLITE does not support IDENTITY. A column with the type INTEGER PRIMARY KEY gets numbers without it.", null, column.Line, column.Column);
}
