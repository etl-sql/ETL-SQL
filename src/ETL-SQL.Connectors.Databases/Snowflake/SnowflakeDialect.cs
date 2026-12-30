using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Dialects;

namespace ETL_SQL.Connectors.Snowflake;

/// <summary>Snowflake. Its forms come from the documentation: there is no server to test them with.</summary>
public sealed class SnowflakeDialect : SqlDialect
{
    public override string Name => "SNOWFLAKE";

    // A backslash in a text starts an escape there.
    public override string WriteText(string text) => $"'{text.Replace("\\", "\\\\").Replace("'", "''")}'";

    private static readonly SqlForms s_forms = Create();

    private static SqlForms Create()
    {
        var forms = new SqlForms(Standard)
        {
            "SIGN", "SQRT", "EXP", "LN", "PI", "SIN", "COS", "TAN", "ASIN", "ACOS", "ATAN",
            { "CEILING CEIL", "CEIL({0})" }, { "ROUND/2", "ROUND({0}, {1})" }, { "TRUNCATE/2", "TRUNC({0}, {1})" },
            { "TRUNC/2", call => call.Whole(1) != null ? $"TRUNC({call[0]}, {call[1]})" : null },
            { "POWER POW", "POWER({0}, {1})" }, { "LOG/1", "LN({0})" }, { "LOG/2", "LOG({1}, {0})" }, { "LOG10", "LOG(10, {0})" },
            { "MOD", "({0} % NULLIF({1}, 0))" }, { "%", "{0} % {1}" },
            // A division of two whole numbers keeps the fraction.
            { "/", call => call.Kind(0) == SqlKind.Fraction || call.Kind(1) == SqlKind.Fraction ? $"{call[0]} / {call[1]}"
                : call.Kind(0) == SqlKind.Whole && call.Kind(1) == SqlKind.Whole ? $"TRUNC({call[0]} / {call[1]})" : null },
            { "||", call => string.Join(" || ", Enumerable.Range(0, call.Count).Select(i => $"CAST({call[i]} AS VARCHAR)")) },
            { "LEN LENGTH", "LENGTH({0})" },
            { "TRIM/1", call => $"TRIM({call[0]}, {call.Bind(WhiteSpace)})" }, { "LTRIM/1", call => $"LTRIM({call[0]}, {call.Bind(WhiteSpace)})" },
            { "RTRIM/1", call => $"RTRIM({call[0]}, {call.Bind(WhiteSpace)})" },
            { "TRIM/2", "TRIM({0}, {1})" }, { "LTRIM/2", "LTRIM({0}, {1})" }, { "RTRIM/2", "RTRIM({0}, {1})" },
            { "SUBSTRING", call => call.Whole(1) >= 1 ? $"SUBSTR({string.Join(", ", call.Arguments)})" : null },
            "LEFT", "RIGHT", "REPLACE", "REVERSE", { "REPLICATE REPEAT", "REPEAT({0}, {1})" },
            { "LPAD RPAD", call => call.Whole(1) >= 0 ? $"{call.Name}({string.Join(", ", call.Arguments)})" : null },
            { "CHARINDEX/2", "CHARINDEX({0}, {1})" }, { "INSTR/2", "CHARINDEX({1}, {0})" }, { "POSITION", "CHARINDEX({0}, {1})" },
            { "LIKE", "{0} LIKE {1}" }, { "LIKE:ESCAPE", "{0} LIKE {1} ESCAPE {2}" }, { "ILIKE", "{0} ILIKE {1}" }, { "ILIKE:ESCAPE", "{0} ILIKE {1} ESCAPE {2}" },
            { "SAME", "{0} IS NOT DISTINCT FROM {1}" }, { "ANY", "ANY {0}" }, { "ALL", "ALL {0}" },
            { "AVG", "AVG({0})" }, { "AVG:DISTINCT", "AVG(DISTINCT {0})" }, "MEDIAN",
            { "STDEV STDDEV", "STDDEV_SAMP({0})" }, { "STDEVP", "STDDEV_POP({0})" }, { "VAR", "VAR_SAMP({0})" }, { "VARP", "VAR_POP({0})" },
            { "STRING_AGG/2 LISTAGG/2", "LISTAGG({0}, {1})" },
            { "GETDATE NOW SYSDATE CURRENT_TIMESTAMP", "LOCALTIMESTAMP()" }, { "CURRENT_DATE", "CURRENT_DATE()" },
            { "DATEPART:WEEK", "WEEKISO({0})" }, { "DATEPART:DAYOFYEAR", "DAYOFYEAR({0})" },
            { "CAST:BIT", "CAST({0} AS BOOLEAN)" },
            { "CAST:SMALLINT CAST:INT CAST:BIGINT", "CAST(TRUNC(CAST({0} AS DOUBLE)) AS INTEGER)" },
            { "CAST:DECIMAL/2", "CAST({0} AS NUMBER({1}))" }, { "CAST:FLOAT", "CAST({0} AS DOUBLE)" },
            { "CAST:DATE", "CAST({0} AS DATE)" }, { "CAST:TIME", "CAST({0} AS TIME)" }, { "CAST:DATETIME", "CAST({0} AS TIMESTAMP_NTZ)" },
            { "CAST:VARCHAR/1", "CAST({0} AS VARCHAR)" }, { "CAST:VARCHAR/2", "LEFT(CAST({0} AS VARCHAR), {1})" },
        };
        foreach (var part in new[] { "YEAR", "QUARTER", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND" })
        {
            forms.Add("DATEPART:" + part, $"{part}({{0}})");
            forms.Add("DATETRUNC:" + part, $"DATE_TRUNC('{part}', {{0}})");
            forms.Add("DATEDIFF:" + part, $"DATEDIFF({part}, {{0}}, {{1}})");
            forms.Add("DATEADD:" + part, call => call.Kind(0) is SqlKind.Whole or SqlKind.Column ? $"DATEADD({part}, {call[0]}, {call[1]})" : null);
        }
        return forms;
    }

    public override SqlForms Forms => s_forms;

    public override bool? SortsNullFirst => false;
    public override bool HasNullsOrder => true;
    public override bool GroupsBySelectItem => true;

    public override string WriteIdentity(ColumnDefinition column) => $"IDENTITY({column.IdentitySeed}, {column.IdentityStep})";
}
