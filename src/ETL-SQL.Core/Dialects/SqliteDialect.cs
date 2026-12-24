using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Dialects;

public class SqliteDialect : DefaultSqlDialect
{
    public override string Name => "SQLITE";

    public override string FormatIdentity(ColumnDefinition column) =>
        throw new ExecutionException(
            "SQLITE does not support IDENTITY. A column with the type INTEGER PRIMARY KEY gets numbers without it.", null, column.Line, column.Column);
}
