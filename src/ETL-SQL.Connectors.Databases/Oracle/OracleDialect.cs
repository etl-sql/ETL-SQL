using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Dialects;

namespace ETL_SQL.Connectors.Oracle;

/// <summary>Oracle. An empty text is NULL there, which no form can change.</summary>
public sealed class OracleDialect : SqlDialect
{
    public override string Name => "ORACLE";

    // Sent as BINARY_DOUBLE, because NUMBER has more digits than the engine's FLOAT.
    private const string Float = "CAST({0} AS BINARY_DOUBLE)";

    private static readonly SqlForms s_forms = Create();

    private static SqlForms Create()
    {
        var forms = new SqlForms(Standard)
        {
            "SIGN",
            { "CEILING CEIL", "CEIL({0})" },
            { "ROUND/2", "ROUND({0}, {1})" }, { "TRUNCATE/2", "TRUNC({0}, {1})" },
            { "TRUNC/2", call => call.Whole(1) != null ? $"TRUNC({call[0]}, {call[1]})" : null },
            { "POWER POW", "POWER({0}, {1})" },
            { "SQRT EXP LN SIN COS TAN ASIN ACOS ATAN", call => $"{call.Name}({Float.Replace("{0}", call[0])})" },
            { "LOG/1", $"LN({Float})" }, { "LOG/2", "LOG({1}, {0})" }, { "LOG10", "LOG(10, {0})" },
            // MOD(x, 0) is x here, and x % 0 is an error in ETL-SQL.
            { "MOD", call => call.IsNotZero(1) ? $"MOD({call[0]}, {call[1]})" : $"MOD({call[0]}, NULLIF({call[1]}, 0))" },
            { "%", call => call.IsNotZero(1) ? $"MOD({call[0]}, {call[1]})" : null },
            // NUMBER is one type for whole numbers and fractions, so a division never drops the fraction.
            { "/", call => call.Kind(0) == SqlKind.Fraction || call.Kind(1) == SqlKind.Fraction ? $"{call[0]} / {call[1]}"
                : call.Kind(0) == SqlKind.Whole && call.Kind(1) == SqlKind.Whole ? $"TRUNC({call[0]} / {call[1]})" : null },
            { "BITAND", "BITAND({0}, {1})" },

            // NULL counts as an empty text for || here.
            { "||", call =>
                {
                    var known = Enumerable.Range(0, call.Count).Where(i => string.IsNullOrEmpty(call.Text(i))).Select(i => call[i] + " IS NOT NULL").Distinct().ToList();
                    var joined = string.Join(" || ", call.Arguments);
                    return known.Count == 0 ? joined : $"CASE WHEN {string.Join(" AND ", known)} THEN {joined} END";
                } },
            { "CONCAT", call => $"({string.Join(" || ", call.Arguments)})" },
            { "LEN LENGTH", "LENGTH({0})" },
            { "TRIM/1", call => $"LTRIM(RTRIM({call[0]}, {call.Bind(WhiteSpace)}), {call.Bind(WhiteSpace)})" },
            { "LTRIM/1", call => $"LTRIM({call[0]}, {call.Bind(WhiteSpace)})" }, { "RTRIM/1", call => $"RTRIM({call[0]}, {call.Bind(WhiteSpace)})" },
            { "TRIM/2", "LTRIM(RTRIM({0}, {1}), {1})" }, { "LTRIM/2", "LTRIM({0}, {1})" }, { "RTRIM/2", "RTRIM({0}, {1})" },
            // SUBSTR counts from the end for a negative start, and takes 0 as 1.
            { "SUBSTRING", call => call.Whole(1) >= 1 ? $"SUBSTR({string.Join(", ", call.Arguments)})" : null },
            { "LEFT", call => call.Whole(1) >= 1 ? $"SUBSTR({call[0]}, 1, {call[1]})" : null },
            { "RIGHT", call => call.Whole(1) >= 1 ? $"CASE WHEN LENGTH({call[0]}) > {call[1]} THEN SUBSTR({call[0]}, -{call[1]}) ELSE {call[0]} END" : null },
            { "REPLACE", "REPLACE({0}, {1}, {2})" },
            { "LPAD RPAD", call => call.Whole(1) >= 1 ? $"{call.Name}({string.Join(", ", call.Arguments)})" : null },
            { "CHARINDEX/2", "INSTR({1}, {0})" }, { "INSTR/2", "INSTR({0}, {1})" }, { "POSITION", "INSTR({1}, {0})" },
            { "CHAR", call => call.Whole(0) is > 0 and < 128 ? $"CHR({call[0]})" : null },
            { "TRANSLATE", call => call.Text(1) is { } from && from.Length == call.Text(2)?.Length ? $"TRANSLATE({call[0]}, {call[1]}, {call[2]})" : null },
            { "LIKE", "{0} LIKE {1}" }, { "LIKE:ESCAPE", "{0} LIKE {1} ESCAPE {2}" }, { "ILIKE", "LOWER({0}) LIKE LOWER({1})" },
            { "SAME", "DECODE({0}, {1}, 1, 0) = 1" },
            { "ANY", "ANY {0}" }, { "ALL", "ALL {0}" },

            { "AVG", "AVG({0})" }, { "AVG:DISTINCT", "AVG(DISTINCT {0})" }, "MEDIAN",
            { "STDEV STDDEV", "STDDEV_SAMP({0})" }, { "STDEVP", "STDDEV_POP({0})" }, { "VAR", "VAR_SAMP({0})" }, { "VARP", "VAR_POP({0})" },
            { "STRING_AGG/2 LISTAGG/2", "LISTAGG({0}, {1}) WITHIN GROUP (ORDER BY NULL)" },

            { "GETDATE NOW SYSDATE CURRENT_TIMESTAMP", "SYSDATE" }, { "CURRENT_DATE", "TRUNC(SYSDATE)" },
            // TO_CHAR reads DATE and TIMESTAMP. EXTRACT finds no hour in a DATE.
            { "DATEPART:YEAR", "TO_NUMBER(TO_CHAR({0}, 'YYYY'))" }, { "DATEPART:QUARTER", "TO_NUMBER(TO_CHAR({0}, 'Q'))" },
            { "DATEPART:MONTH", "TO_NUMBER(TO_CHAR({0}, 'MM'))" }, { "DATEPART:WEEK", "TO_NUMBER(TO_CHAR({0}, 'IW'))" },
            { "DATEPART:DAYOFYEAR", "TO_NUMBER(TO_CHAR({0}, 'DDD'))" }, { "DATEPART:DAY", "TO_NUMBER(TO_CHAR({0}, 'DD'))" },
            { "DATEPART:HOUR", "TO_NUMBER(TO_CHAR({0}, 'HH24'))" }, { "DATEPART:MINUTE", "TO_NUMBER(TO_CHAR({0}, 'MI'))" },
            { "DATEPART:SECOND", "TO_NUMBER(TO_CHAR({0}, 'SS'))" },
            { "DATENAME:MONTH", "TO_CHAR({0}, 'fmMonth', 'NLS_DATE_LANGUAGE=ENGLISH')" },
            { "DATENAME:WEEKDAY", "TO_CHAR({0}, 'fmDay', 'NLS_DATE_LANGUAGE=ENGLISH')" },
            { "DATEDIFF:DAY", "(TRUNC(CAST({1} AS DATE)) - TRUNC(CAST({0} AS DATE)))" },
            { "DATEDIFF:MONTH", "((TO_CHAR({1}, 'YYYY') - TO_CHAR({0}, 'YYYY')) * 12 + TO_CHAR({1}, 'MM') - TO_CHAR({0}, 'MM'))" },
            { "DATEDIFF:YEAR", "(TO_CHAR({1}, 'YYYY') - TO_CHAR({0}, 'YYYY'))" },
            // A TIMESTAMP becomes a DATE here, which has no fraction of a second.
            { "DATEADD:DAY", call => call.Kind(0) is SqlKind.Whole or SqlKind.Column ? $"({call[1]} + NUMTODSINTERVAL({call[0]}, 'DAY'))" : null },
            { "DATETRUNC:YEAR", "TRUNC({0}, 'YYYY')" }, { "DATETRUNC:QUARTER", "TRUNC({0}, 'Q')" }, { "DATETRUNC:MONTH", "TRUNC({0}, 'MM')" },
            { "DATETRUNC:DAY", "TRUNC({0})" }, { "DATETRUNC:HOUR", "TRUNC(CAST({0} AS DATE), 'HH24')" },
            { "EOMONTH/1", "TRUNC(LAST_DAY({0}))" },
            { "TO_DATE/2", call => call.Text(1) is "YYYY-MM-DD" ? $"TO_DATE({call[0]}, 'YYYY-MM-DD')" : null },

            { "CAST:INT CAST:BIGINT", "TRUNC(CAST({0} AS NUMBER))" },
            { "CAST:DECIMAL/1", "CAST({0} AS NUMBER)" }, { "CAST:DECIMAL/2", "CAST({0} AS NUMBER({1}))" }, { "CAST:FLOAT", Float },
            { "CAST:DATE", call => call.Text(0) == null ? $"TRUNC(CAST({call[0]} AS DATE))" : IsDate(call.Text(0), "yyyy-MM-dd") ? $"TO_DATE({call[0]}, 'YYYY-MM-DD')" : null },
            { "CAST:DATETIME", call => call.Text(0) == null ? $"CAST({call[0]} AS TIMESTAMP)"
                : IsDate(call.Text(0), "yyyy-MM-dd HH:mm:ss") ? $"TO_TIMESTAMP({call[0]}, 'YYYY-MM-DD HH24:MI:SS')" : null },
            // Oracle writes 0.5 as .5, and a date in the format of the session.
            { "CAST:VARCHAR/2", call => call.Kind(0) is SqlKind.Whole or SqlKind.Text && int.TryParse(call[1], out var length) && length <= 4000
                ? $"CAST({call[0]} AS VARCHAR2({call[1]} CHAR))" : null },
        };
        return forms;
    }

    private static bool IsDate(string? text, string format) => DateTime.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public override SqlForms Forms => s_forms;

    // No column can be called ROWNUM or ROWID, so these are the values of the database. USER can be a column.
    protected override IReadOnlySet<string> ReservedWords => s_reserved;
    private static readonly HashSet<string> s_reserved = new(
        ("ACCESS ADD ALL ALTER AND ANY AS ASC AUDIT BETWEEN BY CHAR CHECK CLUSTER COLUMN COMMENT COMPRESS CONNECT CREATE CURRENT DATE DECIMAL DEFAULT "
        + "DELETE DESC DISTINCT DROP ELSE EXCLUSIVE EXISTS FILE FLOAT FOR FROM GRANT GROUP HAVING IDENTIFIED IMMEDIATE IN INCREMENT INDEX INITIAL INSERT "
        + "INTEGER INTERSECT INTO IS LEVEL LIKE LOCK LONG MAXEXTENTS MINUS MLSLABEL MODE MODIFY NOAUDIT NOCOMPRESS NOT NOWAIT NULL NUMBER OF OFFLINE ON "
        + "ONLINE OPTION OR ORDER PCTFREE PRIOR PUBLIC RAW RENAME RESOURCE REVOKE ROW ROWS SELECT SESSION SET SHARE SIZE SMALLINT START "
        + "SUCCESSFUL SYNONYM SYSDATE TABLE THEN TO TRIGGER UID UNION UNIQUE UPDATE USER VALIDATE VALUES VARCHAR VARCHAR2 VIEW WHENEVER WHERE "
        + "WITH").Split(' '), StringComparer.OrdinalIgnoreCase);

    public override string WriteTableName(string name) => WriteName(name.StartsWith('"') ? name : name.ToUpperInvariant());
    public override string WriteTableAlias(string alias) => $" {WriteName(alias)}";

    // Oracle has a Boolean type only from version 23.
    public override string? WriteBoolean(bool value, bool isResult) => isResult ? null : value ? "1" : "0";
    public override string? WriteConditionAsValue(string condition, bool isResult) =>
        isResult ? null : $"CASE WHEN {condition} THEN 1 WHEN NOT {condition} THEN 0 END";
    public override string? WriteValueAsCondition(string value) => $"({value} <> 0)";
    public override bool ReadsTextAsDate => false;

    public override bool? SortsNullFirst => false;
    public override bool HasNullsOrder => true;
    // Only version 23 takes a SELECT without FROM.
    public override string NoTable => " FROM DUAL";

    // From version 12c. The driver connects to 19c and later.
    public override string WriteLimit(string? limit, string? offset) =>
        (offset == null ? "" : $" OFFSET {offset} ROWS") + (limit == null ? "" : $" FETCH NEXT {limit} ROWS ONLY");

    public override string? WriteSetOperation(SetOpType operation) => operation == SetOpType.EXCEPT ? "MINUS" : base.WriteSetOperation(operation);

    public override string WriteIdentity(ColumnDefinition column) =>
        $"GENERATED BY DEFAULT AS IDENTITY (START WITH {column.IdentitySeed} INCREMENT BY {column.IdentityStep})";

    public override string WriteCreateTableIfNotExists(string name, string definition) => throw new ExecutionException(
        "CREATE TABLE IF NOT EXISTS is not supported for ORACLE. Use CREATE OR REPLACE TABLE, or CREATE TABLE in TRY ... CATCH.");
}
