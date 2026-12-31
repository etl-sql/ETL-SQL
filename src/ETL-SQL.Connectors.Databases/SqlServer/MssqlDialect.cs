using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Dialects;

namespace ETL_SQL.Connectors.SqlServer;

/// <summary>SQL Server 2017 and later.</summary>
public sealed class MssqlDialect : SqlDialect
{
    public override string Name => "MSSQL";

    // Style 121 writes a date as 2024-02-29. Without it, DATETIME gives 'Feb 29 2024'.
    private static string Text(SqlCall call, int i, string length = "MAX") =>
        call.Kind(i) == SqlKind.Text && length == "MAX" ? call[i] : $"CONVERT(NVARCHAR({length}), {call[i]}, 121)";

    private static string NotNegative(SqlCall call, int i) => call.Whole(i) >= 0 ? call[i] : $"CASE WHEN {call[i]} < 0 THEN 0 ELSE {call[i]} END";

    private static readonly SqlForms s_forms = Create();

    private static SqlForms Create()
    {
        var forms = new SqlForms(Standard)
        {
            // POWER, LOG and the others calculate with FLOAT. POWER would round to the places of a DECIMAL.
            "SQRT", "EXP", "LOG10", "PI", "SIN", "COS", "TAN", "ASIN", "ACOS", "ATAN", "REVERSE", "SIGN", "LOG", "NEWID",
            { "CEILING CEIL", "CEILING({0})" },
            { "LN", "LOG({0})" },
            { "ROUND/2", "ROUND({0}, {1})" },
            { "TRUNCATE/2", "ROUND({0}, {1}, 1)" },
            { "TRUNC/2", call => call.Whole(1) != null ? $"ROUND({call[0]}, {call[1]}, 1)" : null },
            { "POWER POW", "POWER(CAST({0} AS FLOAT), {1})" },
            { "MOD", call => call.IsNotZero(1) ? $"({call[0]} % {call[1]})" : $"({call[0]} % NULLIF({call[1]}, 0))" },
            { "%", "{0} % {1}" }, { "/", "{0} / {1}" },
            { "BITAND", "({0} & {1})" }, { "BITOR", "({0} | {1})" }, { "BITXOR", "({0} ^ {1})" },

            { "||", call => string.Join(" + ", Enumerable.Range(0, call.Count).Select(i => Text(call, i))) },
            { "CONCAT CONCAT_WS", call => $"{call.Name}({string.Join(", ", Enumerable.Range(0, call.Count).Select(i => Text(call, i)))})" },
            // LEN leaves out the spaces at the end.
            { "LEN LENGTH", call => $"(LEN({Text(call, 0)} + N'x') - 1)" },
            { "TRIM/1", call => $"TRIM({call.Bind(WhiteSpace)} FROM {call[0]})" },
            { "TRIM/2", "TRIM({1} FROM {0})" },
            { "SUBSTRING/2", "SUBSTRING({0}, {1}, 2147483647)" },
            { "SUBSTRING/3", call => $"SUBSTRING({call[0]}, {call[1]}, {NotNegative(call, 2)})" },
            { "LEFT RIGHT", call => $"{call.Name}({call[0]}, {NotNegative(call, 1)})" },
            { "REPLACE", "REPLACE({0}, {1}, {2})" },
            { "REPLICATE REPEAT", call => call.Whole(1) >= 0 ? $"REPLICATE({Text(call, 0)}, {call[1]})" : null },
            { "CHARINDEX/2", "CHARINDEX({0}, {1})" },
            { "INSTR/2", "CHARINDEX({1}, {0})" },
            { "POSITION", "CHARINDEX({0}, {1})" },
            { "ASCII", "UNICODE({0})" },
            { "CHAR", "NCHAR({0})" },
            { "TRANSLATE", call => call.Text(1) is { } from && from.Length == call.Text(2)?.Length ? $"TRANSLATE({call[0]}, {call[1]}, {call[2]})" : null },
            { "FORMAT/2", call => call.Text(1) is { Length: > 1 } ? $"FORMAT({call[0]}, {call[1]}, N'en-US')" : null },
            // Unlike LIKE in ETL-SQL, [x] is a set of characters here.
            { "LIKE", call => $"{call[0]} LIKE {Pattern(call, "[")}" },
            { "LIKE:ESCAPE", call => call.Text(2) is { Length: 1 } mark ? $"{call[0]} LIKE {Pattern(call, mark)} ESCAPE {call[2]}" : null },
            { "ILIKE", call => $"LOWER({call[0]}) LIKE LOWER({Pattern(call, "[")})" },
            { "SAME", "EXISTS (SELECT {0} INTERSECT SELECT {1})" },
            { "ANY", "ANY {0}" }, { "ALL", "ALL {0}" },

            { "AVG", "AVG({0} * 1.0)" }, { "AVG:DISTINCT", "AVG(DISTINCT {0} * 1.0)" },
            { "STDEV STDDEV", "STDEV({0})" }, { "STDEVP", "STDEVP({0})" }, { "VAR", "VAR({0})" }, { "VARP", "VARP({0})" },
            { "STRING_AGG/2 LISTAGG/2", call => $"STRING_AGG({Text(call, 0)}, {call[1]})" },

            { "GETDATE NOW SYSDATE CURRENT_TIMESTAMP", "GETDATE()" },
            { "CURRENT_DATE", "CAST(GETDATE() AS DATE)" },
            { "DATEPART:WEEK", "DATEPART(ISO_WEEK, {0})" },
            // Sunday is 1, whatever the session's first day of the week is.
            { "DATEPART:WEEKDAY", "((DATEPART(WEEKDAY, {0}) + @@DATEFIRST - 1) % 7 + 1)" },
            { "DATEPART:DOW", "((DATEPART(WEEKDAY, {0}) + @@DATEFIRST - 1) % 7)" },
            { "DATENAME:MONTH", "FORMAT({0}, N'MMMM', N'en-US')" },
            { "DATENAME:WEEKDAY", "FORMAT({0}, N'dddd', N'en-US')" },
            { "EOMONTH/1", "EOMONTH({0})" }, { "EOMONTH/2", "EOMONTH({0}, {1})" },

            { "CAST:BIT", "CAST({0} AS BIT)" }, { "CAST:TINYINT", "CAST({0} AS TINYINT)" }, { "CAST:SMALLINT", "CAST({0} AS SMALLINT)" },
            { "CAST:INT", "CAST({0} AS INT)" }, { "CAST:BIGINT", "CAST({0} AS BIGINT)" },
            { "CAST:DECIMAL/2", "CAST({0} AS DECIMAL({1}))" },
            { "CAST:FLOAT", "CAST({0} AS FLOAT)" }, { "CAST:REAL", "CAST({0} AS REAL)" },
            { "CAST:DATE", "CAST({0} AS DATE)" }, { "CAST:TIME", "CAST({0} AS TIME)" }, { "CAST:DATETIME", "CAST({0} AS DATETIME2)" },
            { "CAST:DATETIMEOFFSET", "CAST({0} AS DATETIMEOFFSET)" }, { "CAST:UNIQUEIDENTIFIER", "CAST({0} AS UNIQUEIDENTIFIER)" },
            { "CAST:VARCHAR/1", call => Text(call, 0) },
            { "CAST:VARCHAR/2", call => int.TryParse(call[1], out var length) && length <= 4000 ? Text(call, 0, call[1]) : null },
        };
        foreach (var part in new[] { "YEAR", "QUARTER", "MONTH", "DAYOFYEAR", "DAY", "HOUR", "MINUTE", "SECOND", "MILLISECOND" })
            forms.Add("DATEPART:" + part, $"DATEPART({part}, {{0}})");
        foreach (var part in new[] { "YEAR", "QUARTER", "MONTH", "WEEK", "DAY", "HOUR", "MINUTE", "SECOND", "MILLISECOND" })
        {
            forms.Add("DATEDIFF:" + part, $"DATEDIFF({part}, {{0}}, {{1}})");
            // A DATE takes no hours. The engine adds a part of a day, and SQL Server drops the fraction.
            var date = part is "HOUR" or "MINUTE" or "SECOND" or "MILLISECOND" ? "CAST({1} AS DATETIME2)" : "{1}";
            var form = $"DATEADD({part}, {{0}}, {date})";
            forms.Add("DATEADD:" + part, call => call.Kind(0) is SqlKind.Whole or SqlKind.Column ? form.Replace("{0}", call[0]).Replace("{1}", call[1]) : null);
        }
        foreach (var part in new[] { "YEAR", "QUARTER", "MONTH", "DAY", "HOUR" })
            forms.Add("DATETRUNC:" + part, $"DATEADD({part}, DATEDIFF({part}, 0, {{0}}), 0)");
        return forms;
    }

    private static string Pattern(SqlCall call, string mark) =>
        call.Text(1) is { } text && !text.Contains('[') ? call[1] : $"REPLACE({call[1]}, N'[', N'{(mark == "[" ? "[[]" : mark.Replace("'", "''") + "[")}')";

    public override SqlForms Forms => s_forms;

    public override bool KeepsWhole(string function) => base.KeepsWhole(function) || function is "SUM" or "FLOOR" or "CEILING" or "CEIL" or "ROUND";

    protected override string Quote(string name) => $"[{name.Replace("]", "]]")}]";

    // Names with and without brackets are the same here, so a word too many does no harm.
    protected override IReadOnlySet<string> ReservedWords => s_reserved;
    private static readonly HashSet<string> s_reserved = new(
        ("ADD ALL ALTER AND ANY AS ASC AUTHORIZATION BACKUP BEGIN BETWEEN BREAK BROWSE BULK BY CASCADE CASE CHECK CHECKPOINT CLOSE CLUSTERED "
        + "COALESCE COLLATE COLUMN COMMIT COMPUTE CONSTRAINT CONTAINS CONTINUE CONVERT CREATE CROSS CURRENT CURSOR DATABASE DBCC DEALLOCATE DECLARE "
        + "DEFAULT DELETE DENY DESC DISK DISTINCT DISTRIBUTED DOUBLE DROP DUMP ELSE END ERRLVL ESCAPE EXCEPT EXEC EXECUTE EXISTS EXIT EXTERNAL FETCH "
        + "FILE FILLFACTOR FOR FOREIGN FREETEXT FROM FULL FUNCTION GOTO GRANT GROUP HAVING HOLDLOCK IDENTITY IF IN INDEX INNER INSERT INTERSECT INTO "
        + "IS JOIN KEY KILL LEFT LIKE LINENO LOAD MERGE NATIONAL NOCHECK NONCLUSTERED NOT NULL NULLIF OF OFF OFFSETS ON OPEN OPTION OR ORDER OUTER "
        + "OVER PERCENT PIVOT PLAN PRECISION PRIMARY PRINT PROC PROCEDURE PUBLIC RAISERROR READ READTEXT RECONFIGURE REFERENCES REPLICATION RESTORE "
        + "RESTRICT RETURN REVERT REVOKE RIGHT ROLLBACK ROWCOUNT ROWGUIDCOL RULE SAVE SCHEMA SELECT SET SETUSER SHUTDOWN SOME STATISTICS TABLE "
        + "TABLESAMPLE TEXTSIZE THEN TO TOP TRAN TRANSACTION TRIGGER TRUNCATE UNION UNIQUE UNPIVOT UPDATE UPDATETEXT USE USER VALUES VARYING VIEW "
        + "WAITFOR WHEN WHERE WHILE WITH WITHIN WRITETEXT").Split(' '), StringComparer.OrdinalIgnoreCase);

    public override string WriteTableName(string name) => name.StartsWith('[') ? name : Quote(name);

    public override string? WriteBoolean(bool value, bool isResult) => value ? "CAST(1 AS BIT)" : "CAST(0 AS BIT)";
    public override string? WriteConditionAsValue(string condition, bool isResult) => $"CAST(CASE WHEN {condition} THEN 1 WHEN NOT {condition} THEN 0 END AS BIT)";
    public override string? WriteValueAsCondition(string value) => $"({value} <> 0)";

    public override bool? SortsNullFirst => true;
    public override bool HasApply => true;
    public override bool HasTop => true;

    public override string WriteTop(string count, bool percent, bool withTies) =>
        $"TOP ({count}){(percent ? " PERCENT" : "")}{(withTies ? " WITH TIES" : "")}";

    public override string WriteLimit(string? limit, string? offset) =>
        offset == null ? "" : $" OFFSET {offset} ROWS" + (limit == null ? "" : $" FETCH NEXT {limit} ROWS ONLY");

    public override string WriteIdentity(ColumnDefinition column) => $"IDENTITY({column.IdentitySeed}, {column.IdentityStep})";

    public override string WriteRenameColumn(string table, string from, string to) =>
        $"EXEC sp_rename {WriteText($"{table}.{Quote(from)}")}, {WriteText(to)}, 'COLUMN'";

    public override string WriteCreateTableIfNotExists(string name, string definition) =>
        $"IF OBJECT_ID(N'{name.Replace("'", "''")}', N'U') IS NULL CREATE TABLE {name} {definition};";
}
