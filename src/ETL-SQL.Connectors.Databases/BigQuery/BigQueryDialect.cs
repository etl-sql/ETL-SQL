using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Dialects;

namespace ETL_SQL.Connectors.BigQuery;

/// <summary>BigQuery. Its forms come from the documentation: there is no server to test them with.</summary>
public sealed class BigQueryDialect : SqlDialect
{
    public override string Name => "BIGQUERY";

    // A backslash in a text starts an escape there.
    public override string WriteText(string text) => $"'{text.Replace("\\", "\\\\").Replace("'", "\\'")}'";

    private static readonly SqlForms s_forms = Create();

    private static SqlForms Create()
    {
        var forms = new SqlForms(Standard)
        {
            "SIGN", "SQRT", "EXP", "LN", "SIN", "COS", "TAN", "ASIN", "ACOS", "ATAN", "LOG10",
            { "CEILING CEIL", "CEIL({0})" }, { "ROUND/2", "ROUND({0}, {1})" }, { "TRUNCATE/2", "TRUNC({0}, {1})" },
            { "TRUNC/2", call => call.Whole(1) != null ? $"TRUNC({call[0]}, {call[1]})" : null },
            { "POWER POW", "POW({0}, {1})" }, { "LOG", "LOG({*})" },
            // A division of two whole numbers keeps the fraction.
            { "/", call => call.Kind(0) == SqlKind.Fraction || call.Kind(1) == SqlKind.Fraction ? $"{call[0]} / {call[1]}"
                : call.Kind(0) == SqlKind.Whole && call.Kind(1) == SqlKind.Whole ? $"DIV({call[0]}, {call[1]})" : null },
            { "||", call => string.Join(" || ", Enumerable.Range(0, call.Count).Select(i => $"CAST({call[i]} AS STRING)")) },
            { "LEN LENGTH", "CHAR_LENGTH({0})" },
            { "TRIM/1", "TRIM({0})" }, { "LTRIM/1", "LTRIM({0})" }, { "RTRIM/1", "RTRIM({0})" },
            { "TRIM/2", "TRIM({0}, {1})" }, { "LTRIM/2", "LTRIM({0}, {1})" }, { "RTRIM/2", "RTRIM({0}, {1})" },
            { "SUBSTRING", call => call.Whole(1) >= 1 ? $"SUBSTR({string.Join(", ", call.Arguments)})" : null },
            { "LEFT RIGHT", call => call.Whole(1) >= 0 ? $"{call.Name}({call[0]}, {call[1]})" : null }, "REPLACE", "REVERSE",
            { "CHARINDEX/2", "STRPOS({1}, {0})" }, { "INSTR/2", "STRPOS({0}, {1})" }, { "POSITION", "STRPOS({1}, {0})" },
            // A backslash is an ordinary character in ETL-SQL.
            { "LIKE", call => call.Text(1) is { } pattern && !pattern.Contains('\\') ? $"{call[0]} LIKE {call[1]}" : null },
            // The part comes last here.
            { "DATE_TRUNC/2", "DATE_TRUNC({0}, {1})" },
            { "SAME", "{0} IS NOT DISTINCT FROM {1}" },
            { "AVG", "AVG({0})" }, { "AVG:DISTINCT", "AVG(DISTINCT {0})" },
            { "STDEV STDDEV", "STDDEV_SAMP({0})" }, { "STDEVP", "STDDEV_POP({0})" }, { "VAR", "VAR_SAMP({0})" }, { "VARP", "VAR_POP({0})" },
            { "GETDATE NOW SYSDATE CURRENT_TIMESTAMP", "CURRENT_DATETIME()" }, { "CURRENT_DATE", "CURRENT_DATE()" },
            { "DATEPART:WEEK", "EXTRACT(ISOWEEK FROM {0})" },
            { "CAST:BIGINT", "CAST(TRUNC(CAST({0} AS NUMERIC)) AS INT64)" },
            { "CAST:FLOAT", "CAST({0} AS FLOAT64)" }, { "CAST:DATE", "CAST({0} AS DATE)" }, { "CAST:DATETIME", "CAST({0} AS DATETIME)" },
            { "CAST:VARCHAR/1", "CAST({0} AS STRING)" }, { "CAST:VARCHAR/2", "SUBSTR(CAST({0} AS STRING), 1, {1})" },
        };
        foreach (var part in new[] { "YEAR", "QUARTER", "MONTH", "DAYOFYEAR", "DAY", "HOUR", "MINUTE", "SECOND" })
            forms.Add("DATEPART:" + part, $"EXTRACT({part} FROM {{0}})");
        return forms;
    }

    public override SqlForms Forms => s_forms;

    protected override string Quote(string name) => $"`{name.Replace("`", "\\`")}`";

    public override bool? SortsNullFirst => true;
    public override bool HasNullsOrder => true;
    public override bool GroupsBySelectItem => true;

    public override string? WriteSetOperation(SetOpType operation) =>
        operation == SetOpType.UNION_ALL ? "UNION ALL" : base.WriteSetOperation(operation) is { } words ? words + " DISTINCT" : null;

    // OFFSET needs LIMIT here.
    public override string WriteLimit(string? limit, string? offset) =>
        limit == null && offset == null ? "" : $" LIMIT {limit ?? "9223372036854775807"}" + (offset == null ? "" : $" OFFSET {offset}");
}
