using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Dialects;

public class MySqlDialect : DefaultSqlDialect
{
    public override string Name => "MYSQL";

    // COMPAT_BREAK: 0.25 — MySQL reads || as OR, so the joined text came back as 0 or 1 (#749).
    public override string FormatStringConcat(string left, string right) => $"CONCAT({left}, {right})";

    public override string FormatIdentity(ColumnDefinition column) =>
        column is { IdentitySeed: 1, IdentityStep: 1 }
            ? "AUTO_INCREMENT"
            : throw new ExecutionException("MYSQL supports IDENTITY only as IDENTITY(1, 1).", null, column.Line, column.Column);
}
