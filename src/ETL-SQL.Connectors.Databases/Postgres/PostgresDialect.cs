using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Dialects;

namespace ETL_SQL.Connectors.Postgres;

public sealed class PostgresDialect : SqlDialect
{
    public override string Name => "POSTGRES";

    // CONCAT and || need a type for a text of the script.
    private static string Text(SqlCall call, int i) => $"CAST({call[i]} AS TEXT)";
    private static string Whole(SqlCall call, int i) => call.Whole(i) != null ? call[i] : $"CAST({call[i]} AS INTEGER)";
    private static string NotNegative(SqlCall call, int i) => call.Whole(i) >= 0 ? call[i] : $"CASE WHEN {call[i]} < 0 THEN 0 ELSE {Whole(call, i)} END";
    private static string All(SqlCall call, string separator) => string.Join(separator, Enumerable.Range(0, call.Count).Select(i => Text(call, i)));

    private static readonly SqlForms s_forms = Create();

    private static SqlForms Create()
    {
        var forms = new SqlForms(Standard)
        {
            "PI", "SIGN", "GREATEST", "LEAST",
            { "CEILING CEIL", "CEILING({0})" },
            { "ROUND/2", call => $"ROUND(CAST({call[0]} AS NUMERIC), {Whole(call, 1)})" },
            { "TRUNCATE/2", call => $"TRUNC(CAST({call[0]} AS NUMERIC), {Whole(call, 1)})" },
            { "TRUNC/2", call => call.Whole(1) != null ? $"TRUNC(CAST({call[0]} AS NUMERIC), {call[1]})" : null },
            { "POWER POW", "POWER({0}, {1})" },
            { "SQRT EXP LN SIN COS TAN ASIN ACOS ATAN", call => $"{call.Name}(CAST({call[0]} AS DOUBLE PRECISION))" },
            { "LOG/1", "LN(CAST({0} AS DOUBLE PRECISION))" },
            { "LOG/2", "(LN(CAST({0} AS DOUBLE PRECISION)) / LN(CAST({1} AS DOUBLE PRECISION)))" },
            { "LOG10", "LOG(CAST({0} AS DOUBLE PRECISION))" },
            { "MOD", call => call.IsNotZero(1) ? $"({call[0]} % {call[1]})" : $"({call[0]} % NULLIF({call[1]}, 0))" },
            { "%", "{0} % {1}" }, { "/", "{0} / {1}" }, { "<<", "{0} << {1}" }, { ">>", "{0} >> {1}" },
            { "BITAND", "({0} & {1})" }, { "BITOR", "({0} | {1})" }, { "BITXOR", "({0} # {1})" },

            { "||", call => All(call, " || ") },
            { "CONCAT", call => $"CONCAT({All(call, ", ")})" },
            { "CONCAT_WS", call => $"CONCAT_WS({All(call, ", ")})" },
            { "LEN LENGTH", call => $"LENGTH({Text(call, 0)})" },
            { "TRIM/1", call => $"BTRIM({call[0]}, {call.Bind(WhiteSpace)})" }, { "LTRIM/1", call => $"LTRIM({call[0]}, {call.Bind(WhiteSpace)})" },
            { "RTRIM/1", call => $"RTRIM({call[0]}, {call.Bind(WhiteSpace)})" },
            { "TRIM/2", "BTRIM({0}, {1})" }, { "LTRIM/2", "LTRIM({0}, {1})" }, { "RTRIM/2", "RTRIM({0}, {1})" },
            { "SUBSTRING/2", call => $"SUBSTRING({call[0]}, {Whole(call, 1)})" },
            { "SUBSTRING/3", call => $"SUBSTRING({call[0]}, {Whole(call, 1)}, {NotNegative(call, 2)})" },
            { "LEFT RIGHT", call => $"{call.Name}({call[0]}, {NotNegative(call, 1)})" },
            { "REPLACE", "REPLACE({0}, {1}, {2})" }, "REVERSE",
            { "REPLICATE REPEAT", call => $"REPEAT({Text(call, 0)}, {Whole(call, 1)})" },
            { "LPAD RPAD", call => call.Whole(1) >= 0 ? $"{call.Name}({call[0]}, {string.Join(", ", call.Arguments.Skip(1))})" : null },
            { "CHARINDEX/2", "POSITION({0} IN {1})" },
            { "INSTR/2", "POSITION({1} IN {0})" },
            { "POSITION", "POSITION({0} IN {1})" },
            { "ASCII", "ASCII({0})" }, { "CHAR", call => $"CHR({Whole(call, 0)})" },
            { "TRANSLATE", call => call.Text(1) is { } from && from.Length == call.Text(2)?.Length ? $"TRANSLATE({call[0]}, {call[1]}, {call[2]})" : null },
            { "SPLIT_PART", call => call.Whole(2) >= 1 ? $"SPLIT_PART({call[0]}, {call[1]}, {call[2]})" : null },
            { "OVERLAY/4", call => $"OVERLAY({call[0]} PLACING {call[1]} FROM {Whole(call, 2)} FOR {Whole(call, 3)})" },
            // A backslash is an ordinary character in ETL-SQL.
            { "LIKE", "{0} LIKE {1} ESCAPE ''" }, { "ILIKE", "{0} ILIKE {1} ESCAPE ''" },
            { "LIKE:ESCAPE", "{0} LIKE {1} ESCAPE {2}" }, { "ILIKE:ESCAPE", "{0} ILIKE {1} ESCAPE {2}" },
            { "SAME", "{0} IS NOT DISTINCT FROM {1}" },
            { "ANY", "ANY {0}" }, { "ALL", "ALL {0}" },

            { "AVG", "AVG({0})" }, { "AVG:DISTINCT", "AVG(DISTINCT {0})" },
            { "STDEV STDDEV", "STDDEV_SAMP({0})" }, { "STDEVP", "STDDEV_POP({0})" }, { "VAR", "VAR_SAMP({0})" }, { "VARP", "VAR_POP({0})" },
            { "STRING_AGG/2 LISTAGG/2", call => $"STRING_AGG({Text(call, 0)}, {call[1]})" },

            { "GETDATE NOW SYSDATE CURRENT_TIMESTAMP", "LOCALTIMESTAMP" },
            { "CURRENT_DATE", "CURRENT_DATE" },
            // EXTRACT gives the second with its fraction.
            { "DATEPART:SECOND", "CAST(FLOOR(EXTRACT(SECOND FROM {0})) AS INTEGER)" },
            { "DATEPART:DAYOFYEAR", "CAST(EXTRACT(DOY FROM {0}) AS INTEGER)" },
            { "DATEPART:DOW", "CAST(EXTRACT(DOW FROM {0}) AS INTEGER)" },
            { "DATEPART:WEEKDAY", "(CAST(EXTRACT(DOW FROM {0}) AS INTEGER) + 1)" },
            { "DATENAME:MONTH", "TO_CHAR({0}, 'FMMonth')" }, { "DATENAME:WEEKDAY", "TO_CHAR({0}, 'FMDay')" },
            { "DATEDIFF:DAY", "(CAST({1} AS DATE) - CAST({0} AS DATE))" },
            { "DATEDIFF:MONTH", "CAST((EXTRACT(YEAR FROM {1}) - EXTRACT(YEAR FROM {0})) * 12 + EXTRACT(MONTH FROM {1}) - EXTRACT(MONTH FROM {0}) AS INTEGER)" },
            { "DATEDIFF:YEAR", "CAST(EXTRACT(YEAR FROM {1}) - EXTRACT(YEAR FROM {0}) AS INTEGER)" },
            { "TO_DATE/2", call => call.Text(1) is "YYYY-MM-DD" ? $"TO_DATE({call[0]}, {call[1]})" : null },

            { "CAST:BIT", "CAST({0} AS BOOLEAN)" },
            // A CAST to a whole number rounds here, and cuts in ETL-SQL.
            { "CAST:SMALLINT", "CAST(TRUNC(CAST({0} AS NUMERIC)) AS SMALLINT)" }, { "CAST:INT", "CAST(TRUNC(CAST({0} AS NUMERIC)) AS INTEGER)" },
            { "CAST:BIGINT", "CAST(TRUNC(CAST({0} AS NUMERIC)) AS BIGINT)" },
            { "CAST:DECIMAL/1", "CAST({0} AS NUMERIC)" }, { "CAST:DECIMAL/2", "CAST({0} AS NUMERIC({1}))" },
            { "CAST:FLOAT", "CAST({0} AS DOUBLE PRECISION)" }, { "CAST:REAL", "CAST({0} AS REAL)" },
            { "CAST:DATE", "CAST({0} AS DATE)" }, { "CAST:TIME", "CAST({0} AS TIME)" }, { "CAST:DATETIME", "CAST({0} AS TIMESTAMP)" },
            { "CAST:DATETIMEOFFSET", "CAST({0} AS TIMESTAMPTZ)" }, { "CAST:UNIQUEIDENTIFIER", "CAST({0} AS UUID)" },
            { "CAST:VARCHAR/1", "CAST({0} AS TEXT)" }, { "CAST:VARCHAR/2", "CAST({0} AS VARCHAR({1}))" },
        };
        foreach (var part in new[] { "YEAR", "QUARTER", "MONTH", "WEEK", "DAY", "HOUR", "MINUTE" })
            forms.Add("DATEPART:" + part, $"CAST(EXTRACT({part} FROM {{0}}) AS INTEGER)");
        foreach (var part in new[] { "YEAR", "QUARTER", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND" })
            forms.Add("DATETRUNC:" + part, $"DATE_TRUNC('{part.ToLowerInvariant()}', CAST({{0}} AS TIMESTAMP))");
        foreach (var part in new[] { "YEAR", "MONTH", "WEEK", "DAY", "HOUR", "MINUTE", "SECOND" })
            // The sum is a timestamp, also for a date. That shows only where the value is part of the result.
            forms.Add("DATEADD:" + part, call => call.Kind(0) is SqlKind.Whole or SqlKind.Column && (call.IsOnlyCompared || call.Kind(1) == SqlKind.DateTime)
                ? $"({call[1]} + {call[0]} * INTERVAL '1 {part}')" : null);
        return forms;
    }

    public override SqlForms Forms => s_forms;

    protected override IReadOnlySet<string> ReservedWords => s_reserved;
    private static readonly HashSet<string> s_reserved = new(
        ("ALL ANALYSE ANALYZE AND ANY ARRAY AS ASC ASYMMETRIC BOTH CASE CAST CHECK COLLATE COLUMN CONSTRAINT CREATE CURRENT_CATALOG CURRENT_DATE "
        + "CURRENT_ROLE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER DEFAULT DEFERRABLE DESC DISTINCT DO ELSE END EXCEPT FALSE FETCH FOR FOREIGN FROM "
        + "GRANT GROUP HAVING IN INITIALLY INTERSECT INTO LATERAL LEADING LIMIT LOCALTIME LOCALTIMESTAMP NOT NULL OFFSET ON ONLY OR ORDER PLACING "
        + "PRIMARY REFERENCES RETURNING SELECT SESSION_USER SOME SYMMETRIC TABLE THEN TO TRAILING TRUE UNION UNIQUE USER USING VARIADIC WHEN WHERE "
        + "WINDOW WITH").Split(' '), StringComparer.OrdinalIgnoreCase);

    public override bool? SortsNullFirst => false;
    public override bool HasNullsOrder => true;
    public override bool HasFilter => true;
    public override bool GroupsBySelectItem => true;

    public override string WriteIdentity(ColumnDefinition column) =>
        $"GENERATED BY DEFAULT AS IDENTITY (START WITH {column.IdentitySeed} INCREMENT BY {column.IdentityStep})";
}
