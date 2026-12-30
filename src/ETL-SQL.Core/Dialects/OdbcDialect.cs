using System;

namespace ETL_SQL.Core.Dialects;

/// <summary>The database behind the driver is not known, so a form that databases read differently is not sent.</summary>
public class OdbcDialect : DefaultSqlDialect
{
    public override string Name => "ODBC";

    // COMPAT_BREAK: 0.25 — MySQL reads || as OR (#749). The engine joins the text instead.
    public override string FormatStringConcat(string left, string right) =>
        throw new NotSupportedException("|| cannot be sent to an ODBC database. The engine has to run it.");
}
