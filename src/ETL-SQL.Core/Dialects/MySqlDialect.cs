using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Dialects;

public class MySqlDialect : DefaultSqlDialect
{
    public override string Name => "MYSQL";

    public override string FormatIdentity(ColumnDefinition column) =>
        column is { IdentitySeed: 1, IdentityStep: 1 }
            ? "AUTO_INCREMENT"
            : throw new ExecutionException("MYSQL supports IDENTITY only as IDENTITY(1, 1).", null, column.Line, column.Column);
}
