namespace ETL_SQL.Core.Dialects;

public class SnowflakeDialect : DefaultSqlDialect
{
    public override string Name => "SNOWFLAKE";

    public override string FormatIdentity(ColumnDefinition column) =>
        $"IDENTITY({column.IdentitySeed}, {column.IdentityStep})";
}
