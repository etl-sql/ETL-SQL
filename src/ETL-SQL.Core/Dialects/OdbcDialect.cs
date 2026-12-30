namespace ETL_SQL.Core.Dialects;

/// <summary>ODBC doesn't say which database is behind the driver.</summary>
public sealed class OdbcDialect : StandardDialect
{
    public override string Name => "ODBC";
}
