using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Dialects;

namespace ETL_SQL.Connectors.MySql;

/// <summary>
/// MySQL 8. It gives a value where other databases, and ETL-SQL, report an error: NULL for a division by zero, and 0 for
/// a text that is no number. Those parts are sent only when that can't happen.
/// </summary>
public sealed class MySqlDialect : SqlDialect
{
    public override string Name => "MYSQL";

    private static bool IsNumber(SqlCall call) => call.Kind(0) is SqlKind.Whole or SqlKind.Fraction;

    private static readonly SqlForms s_forms = Create();

    private static SqlForms Create()
    {
        var forms = new SqlForms(Standard)
        {
            "SIGN", "EXP", "PI", "SIN", "COS", "TAN", "ATAN",
            { "CEILING CEIL", "CEILING({0})" }, { "ROUND/2", "ROUND({0}, {1})" }, { "TRUNCATE/2", "TRUNCATE({0}, {1})" },
            { "TRUNC/2", call => call.Whole(1) != null ? $"TRUNCATE({call[0]}, {call[1]})" : null },
            { "POWER POW", "POWER({0}, {1})" },
            { "MOD", "({0} % {1})" }, { "%", call => call.IsNotZero(1) ? $"{call[0]} % {call[1]}" : null },
            // A division never drops the fraction, and keeps only four more places than its first number has.
            { "/", call => !call.IsNotZero(1) ? null
                : call.Kind(0) == SqlKind.Fraction || call.Kind(1) == SqlKind.Fraction ? $"{call[0]} * 1.0000000000 / {call[1]}"
                : call.Kind(0) == SqlKind.Whole && call.Kind(1) == SqlKind.Whole ? $"{call[0]} DIV {call[1]}" : null },

            // MySQL reads || as OR.
            { "||", "CONCAT({*})" }, { "CONCAT", "CONCAT_WS('', {*})" }, "CONCAT_WS",
            { "LEN LENGTH", "CHAR_LENGTH({0})" },
            { "TRIM/1", "REGEXP_REPLACE({0}, '^[[:space:]]+|[[:space:]]+$', '')" },
            { "LTRIM/1", "REGEXP_REPLACE({0}, '^[[:space:]]+', '')" }, { "RTRIM/1", "REGEXP_REPLACE({0}, '[[:space:]]+$', '')" },
            { "SUBSTRING", call => call.Whole(1) >= 1 ? $"SUBSTRING({string.Join(", ", call.Arguments)})" : null },
            "LEFT", "RIGHT", "REPLACE", "REVERSE",
            { "REPLICATE REPEAT", "REPEAT({0}, {1})" }, { "LPAD/3 RPAD/3", call => $"{call.Name}({string.Join(", ", call.Arguments)})" },
            { "CHARINDEX/2", "LOCATE({0}, {1})" }, { "INSTR/2", "LOCATE({1}, {0})" }, { "POSITION", "LOCATE({0}, {1})" },
            { "CHAR", call => call.Whole(0) is > 0 and < 128 ? $"CHAR({call[0]} USING utf8mb4)" : null },
            // A backslash is an ordinary character in ETL-SQL.
            { "LIKE", "{0} LIKE {1} ESCAPE ''" }, { "LIKE:ESCAPE", "{0} LIKE {1} ESCAPE {2}" }, { "ILIKE", "LOWER({0}) LIKE LOWER({1}) ESCAPE ''" },
            { "SAME", "{0} <=> {1}" }, { "ANY", "ANY {0}" }, { "ALL", "ALL {0}" },

            { "AVG", "AVG({0} * 1.0000000000)" }, { "AVG:DISTINCT", "AVG(DISTINCT {0} * 1.0000000000)" },
            { "STDEV STDDEV", "STDDEV_SAMP({0})" }, { "STDEVP", "STDDEV_POP({0})" }, { "VAR", "VAR_SAMP({0})" }, { "VARP", "VAR_POP({0})" },

            { "GETDATE NOW SYSDATE CURRENT_TIMESTAMP", "NOW()" }, { "CURRENT_DATE", "CURRENT_DATE" },
            { "DATEPART:WEEK", "WEEK({0}, 3)" }, { "DATEPART:DAYOFYEAR", "DAYOFYEAR({0})" },
            { "DATEPART:WEEKDAY", "DAYOFWEEK({0})" }, { "DATEPART:DOW", "(DAYOFWEEK({0}) - 1)" },
            { "DATEDIFF/2", "DATEDIFF({0}, {1})" },
            { "DATEDIFF:DAY", "DATEDIFF({1}, {0})" }, { "DATEDIFF:YEAR", "(YEAR({1}) - YEAR({0}))" },
            { "DATEDIFF:MONTH", "((YEAR({1}) - YEAR({0})) * 12 + MONTH({1}) - MONTH({0}))" },
            { "DATETRUNC:YEAR", "CAST(DATE_FORMAT({0}, '%Y-01-01') AS DATETIME)" }, { "DATETRUNC:MONTH", "CAST(DATE_FORMAT({0}, '%Y-%m-01') AS DATETIME)" },
            { "DATETRUNC:DAY", "CAST(DATE({0}) AS DATETIME)" }, { "EOMONTH/1", "LAST_DAY({0})" },

            { "CAST:INT CAST:BIGINT", call => IsNumber(call) ? $"CAST(TRUNCATE({call[0]}, 0) AS SIGNED)" : null },
            { "CAST:DECIMAL/2", call => IsNumber(call) ? $"CAST({call[0]} AS DECIMAL({call[1]}))" : null },
            { "CAST:FLOAT", call => IsNumber(call) ? $"CAST({call[0]} AS DOUBLE)" : null },
            { "CAST:DATE", call => DateTime.TryParse(call.Text(0), out _) || call.Kind(0) is SqlKind.Date or SqlKind.DateTime ? $"CAST({call[0]} AS DATE)" : null },
            { "CAST:DATETIME", call => DateTime.TryParse(call.Text(0), out _) || call.Kind(0) is SqlKind.Date or SqlKind.DateTime ? $"CAST({call[0]} AS DATETIME)" : null },
            { "CAST:VARCHAR/1", "CAST({0} AS CHAR)" }, { "CAST:VARCHAR/2", "CAST({0} AS CHAR({1}))" },
        };
        foreach (var part in new[] { "YEAR", "QUARTER", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND" })
        {
            forms.Add("DATEPART:" + part, $"{part}({{0}})");
            forms.Add("DATEADD:" + part, call => call.Kind(0) is SqlKind.Whole or SqlKind.Column ? $"DATE_ADD({call[1]}, INTERVAL {call[0]} {part})" : null);
        }
        return forms;
    }

    public override SqlForms Forms => s_forms;

    protected override string Quote(string name) => $"`{name.Replace("`", "``")}`";

    // Names with and without quotes are the same here, so a word too many does no harm.
    // A backslash in a text starts an escape there.
    public override string WriteText(string text) => $"'{text.Replace("\\", "\\\\").Replace("'", "''")}'";
    protected override IReadOnlySet<string> ReservedWords => s_reserved;
    private static readonly HashSet<string> s_reserved = new(
        ("ACCESSIBLE ADD ALL ALTER ANALYZE AND AS ASC BEFORE BETWEEN BIGINT BINARY BLOB BOTH BY CALL CASCADE CASE CHANGE CHAR CHARACTER CHECK COLLATE "
        + "COLUMN CONDITION CONSTRAINT CONTINUE CONVERT CREATE CROSS CUBE CUME_DIST CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER CURSOR "
        + "DATABASE DATABASES DEC DECIMAL DECLARE DEFAULT DELAYED DELETE DENSE_RANK DESC DESCRIBE DISTINCT DIV DOUBLE DROP DUAL EACH ELSE ELSEIF EMPTY "
        + "ENCLOSED ESCAPED EXCEPT EXISTS EXIT EXPLAIN FALSE FETCH FIRST_VALUE FLOAT FOR FORCE FOREIGN FROM FULLTEXT FUNCTION GENERATED GET GRANT GROUP "
        + "GROUPING GROUPS HAVING IF IGNORE IN INDEX INFILE INNER INOUT INSERT INT INTEGER INTERVAL INTO IS ITERATE JOIN KEY KEYS KILL LAG LAST_VALUE "
        + "LATERAL LEAD LEADING LEAVE LEFT LIKE LIMIT LINEAR LINES LOAD LOCK LONG LOOP MATCH MOD NATURAL NOT NTH_VALUE NTILE NULL NUMERIC OF ON OPTIMIZE "
        + "OPTION OR ORDER OUT OUTER OVER PARTITION PERCENT_RANK PRECISION PRIMARY PROCEDURE PURGE RANGE RANK READ READS REAL RECURSIVE REFERENCES REGEXP "
        + "RELEASE RENAME REPEAT REPLACE REQUIRE RESTRICT RETURN REVOKE RIGHT RLIKE ROW ROWS ROW_NUMBER SCHEMA SCHEMAS SELECT SENSITIVE SEPARATOR SET SHOW "
        + "SIGNAL SMALLINT SPATIAL SPECIFIC SQL SSL STARTING STORED SYSTEM TABLE TERMINATED THEN TINYINT TO TRAILING TRIGGER TRUE UNDO UNION UNIQUE UNLOCK "
        + "UNSIGNED UPDATE USAGE USE USING VALUES VARCHAR VARYING VIRTUAL WHEN WHERE WHILE WINDOW WITH WRITE XOR").Split(' '), StringComparer.OrdinalIgnoreCase);

    // It reads the date as a number such as 20240131.
    public override bool ReadsDateAsNumber => true;

    // MySQL has no Boolean type: a condition in the result is 1 or 0.
    public override string? WriteBoolean(bool value, bool isResult) => isResult ? null : base.WriteBoolean(value, isResult);
    public override string? WriteConditionAsValue(string condition, bool isResult) => isResult ? null : condition;

    public override bool? SortsNullFirst => true;
    public override bool HasFullJoin => false;
    public override bool GroupsBySelectItem => true;
    public override bool SortsByCalculatedSelectItem => true;

    // MySQL has no OFFSET without LIMIT.
    public override string WriteLimit(string? limit, string? offset) =>
        limit == null && offset == null ? "" : $" LIMIT {limit ?? "18446744073709551615"}" + (offset == null ? "" : $" OFFSET {offset}");

    public override string WriteIdentity(ColumnDefinition column) =>
        column is { IdentitySeed: 1, IdentityStep: 1 }
            ? "AUTO_INCREMENT"
            : throw new ExecutionException("MYSQL supports IDENTITY only as IDENTITY(1, 1).", null, column.Line, column.Column);
}
