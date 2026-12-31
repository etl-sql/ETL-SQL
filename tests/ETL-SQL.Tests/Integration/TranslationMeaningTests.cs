using System.Globalization;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// GitHub #535: a query that a database runs means the same as in the script. Each form runs in the engine and in the
/// database, over the same rows. The database gives the same answer, or it is not sent the query.
/// </summary>
internal static class TranslationMeaning
{
    // One value per row of the table. Row 4 has only NULL. No empty text: Oracle stores it as NULL.
    internal static readonly string[] Values =
    [
        "i + j", "i - j", "i * j", "i + 1", "-i", "-n", "n * 1.5", "n + f", "(i + j) * 2",
        "i / 2", "i / j", "i / 2.0", "i * 1.0 / NULLIF(i, 0)", "i % NULLIF(j, 5)", "i % NULLIF(i, 0)", "n / 4", "n / j", "f / 2", "7 / 2", "CAST(i AS DECIMAL(10,2)) / j", "CAST(i AS INT) / CAST(j AS INT)",
        "i % 2", "i % j", "n % 2", "MOD(i, 3)", "MOD(n, 2)",
        "s || u", "s || '-' || u", "s || i", "i || j", "s || NULL", "CONCAT(s, u)", "CONCAT(s, '-', i)", "CONCAT_WS('-', s, u)",
        "UPPER(s)", "LOWER(s)", "LEN(s)", "LENGTH(s)", "CHAR_LENGTH(s)", "TRIM(s)", "LTRIM(s)", "RTRIM(s)", "TRIM(BOTH 'A' FROM s)", "TRIM(LEADING ' ' FROM s)",
        "SUBSTRING(s, 2, 3)", "SUBSTRING(s, 2)", "SUBSTRING(s, 0, 3)", "SUBSTRING(s, 1, i)", "SUBSTR(s, 2, 2)", "SUBSTR(s, 2)", "LEFT(s, 2)", "RIGHT(s, 2)",
        "REPLACE(s, 'b', 'zz')", "REPLACE(s, 'B', 'zz')", "REVERSE(s)", "REPLICATE(u, 3)", "REPEAT(u, 3)", "LPAD(u, 5, '*')", "RPAD(u, 5, '*')",
        "CHARINDEX('b', s)", "INSTR(s, 'b')", "POSITION('b' IN s)", "ASCII(u)", "CHAR(65)", "INITCAP(s)", "STUFF(s, 1, 1, 'q')", "TRANSLATE(s, 'ab', 'xy')",
        "OVERLAY(s PLACING 'q' FROM 1 FOR 1)", "PATINDEX('%b%', s)", "SPLIT_PART(s, ' ', 2)",
        "COALESCE(s, u, 'z')", "COALESCE(i, 0)", "COALESCE(i, n)", "ISNULL(i, -1)", "ISNULL(s, 'none at all')", "IFNULL(i, 0)", "NVL(i, 0)", "NVL2(i, 'a', 'b')",
        "NULLIF(i, 0)", "NULLIF(s, 'Abc')", "IIF(i > 0, 'p', 'n')", "DECODE(i, 7, 'seven', 'other')",
        "ABS(n)", "ABS(i)", "CEILING(n)", "CEIL(n)", "FLOOR(n)", "ROUND(n, 1)", "ROUND(n, 0)", "ROUND(n)", "ROUND(f, 1)", "ROUND(i, -1)", "SIGN(n)", "SIGN(i)",
        "POWER(i, 2)", "POW(i, 2)", "POWER(f, 2)", "SQRT(ABS(n))", "EXP(f / 1000)", "LN(ABS(i) + 1)", "LOG(ABS(i) + 1)", "LOG(8, 2)", "LOG10(100)", "PI()", "SIN(f)", "COS(f)", "TAN(f)", "ATAN(f)",
        "GREATEST(i, j)", "LEAST(i, j)", "TRUNCATE(n, 1)", "TRUNC(n, 1)", "TRUNC(n)", "BITAND(ABS(i), 3)", "BITOR(ABS(i), 3)", "BITXOR(ABS(i), 3)",
        "YEAR(d)", "MONTH(d)", "DAY(d)", "HOUR(t)", "MINUTE(t)", "SECOND(t)", "DATEPART(year, d)", "DATEPART(quarter, d)", "DATEPART(month, t)", "DATEPART(hour, t)", "DATEPART(second, t)", "DATENAME(month, d)",
        "EXTRACT(YEAR FROM d)", "EXTRACT(MONTH FROM t)", "EXTRACT(HOUR FROM t)", "EXTRACT(SECOND FROM t)", "DATE_PART('year', d)",
        "DATEADD(day, 1, d)", "DATEADD(month, 1, d)", "DATEADD(year, -1, d)", "DATEADD(hour, 5, t)", "DATEADD(day, i, d)",
        "DATEDIFF(day, d, t)", "DATEDIFF(month, d, t)", "DATEDIFF(year, d, t)", "DATEDIFF(hour, d, t)",
        "DATETRUNC(month, t)", "DATE_TRUNC('month', t)", "DATE_TRUNC('day', t)", "TRUNC(t)", "TRUNC(t, 'MM')", "TRUNC(t, 'YEAR')", "EOMONTH(d)", "d + 1", "d - 1", "t - 1", "d + i", "EOMONTH(d) + 1", "COALESCE(d, CAST('2024-01-01' AS DATE)) + 1", "d - CAST('2024-01-01' AS DATE)", "t - d", "d + 1 + 1", "TO_DATE('2024-01-31', 'YYYY-MM-DD')",
        "CAST(i AS VARCHAR(10))", "CAST(n AS INT)", "CAST(f AS INT)", "CAST(n AS VARCHAR(20))", "CAST(f AS VARCHAR(20))", "CAST('12' AS INT)", "CAST(i AS BIGINT)", "CAST(i AS SMALLINT)", "CAST(ABS(i) AS TINYINT)",
        "CAST(n AS DECIMAL(10,1))", "CAST(i AS DECIMAL(10,2))", "CAST(i AS DECIMAL)", "CAST(n AS FLOAT)", "CAST(i AS REAL)", "CAST(s AS VARCHAR(2))", "CAST(s AS NVARCHAR(50))", "CAST(s AS VARCHAR)", "CAST(s AS TEXT)",
        "CAST(d AS VARCHAR(10))", "CAST(t AS VARCHAR(19))", "CAST(t AS DATE)", "CAST(d AS DATETIME)", "CAST(d AS DATETIME2)", "CAST(d AS TIMESTAMP)", "CAST(t AS TIME)", "CAST('2024-01-31' AS DATE)", "CAST('2024-01-31 10:11:12' AS DATETIME)", "CAST(i AS BIT)", "CAST(i AS BOOLEAN)",
        "TRY_CAST(s AS INT)", "TRY_CAST('12' AS INT)", "FORMAT(d, 'yyyy-MM')", "TO_CHAR(d, 'YYYY-MM')",
        "CASE WHEN i > 2 THEN 'big' ELSE 'small' END", "CASE i WHEN 7 THEN 'seven' WHEN 3 THEN 'three' END", "CASE WHEN i > 2 THEN 1 END", "CASE WHEN s IS NULL THEN 0 ELSE i END", "CASE WHEN i > 2 THEN i ELSE n END",
        "i > 2", "s LIKE 'A%'", "i IS NULL", "TRUE", "NULL", "'text'", "42", "4.20", "1e3", "@v", "@v + i", "@w || s",
        "REGEXP_REPLACE(s, 'b', 'q')", "REGEXP_SUBSTR(s, 'b.')", "REGEXP_COUNT(s, 'b')", "MD5(s)", "CLEAN_TEXT(s)", "own_function(i)"
    ];

    internal static readonly string[] Filters =
    [
        "i = 7", "i <> 7", "i != 7", "i < 3", "i >= 3 AND j = 2", "i = 7 OR n > 50", "NOT i = 7", "NOT (i = 7 OR j = 5)", "i = NULL", "s = u", "n > i",
        "i IS NULL", "i IS NOT NULL", "i BETWEEN 0 AND 7", "i NOT BETWEEN 0 AND 7", "d BETWEEN '2024-01-01' AND '2024-12-31'", "d = '2024-02-29'", "d = CAST('2024-02-29' AS DATE)", "t >= '2024-02-29 13:00:00'",
        "i IN (7, 3)", "i NOT IN (7, 3)", "i IN (7, NULL)", "i NOT IN (7, NULL)", "s IN ('Abc', 'x')", "i IN (@v, 3)", "i IN (@list)", "i IN @list",
        "s LIKE 'A%'", "s NOT LIKE 'A%'", "s LIKE '%b%'", "s LIKE '_bc'", "s LIKE '%\\%'", "s LIKE '%[x]'", "s LIKE '%[a-c]%'", "s LIKE 'a!%b%' ESCAPE '!'", "s LIKE u || '%'", "s LIKE '%' || u || '%'", "s ILIKE 'a%'", "s LIKE ANY ('A%', '%y %')",
        "i IS DISTINCT FROM 7", "i IS NOT DISTINCT FROM j", "i IS NOT DISTINCT FROM NULL", "s ~ '^A'",
        "i % 2 = 1", "LEN(s) > 3", "UPPER(s) = 'ABC'", "COALESCE(i, 0) = 0", "CASE WHEN i > 2 THEN 1 ELSE 0 END = 1", "YEAR(d) = 2024", "d < CURRENT_DATE", "t < GETDATE()", "t < NOW()", "t < SYSDATE", "t < CURRENT_TIMESTAMP",
        "TRUE", "FALSE", "1 = 1", "i", "EXISTS (SELECT 1 FROM {0} x WHERE x.i = 3)", "NOT EXISTS (SELECT 1 FROM {0} x WHERE x.i = 99)", "i IN (SELECT x.i FROM {0} x WHERE x.j = 2)", "i > (SELECT MIN(x.j) FROM {0} x)", "i >= ALL (SELECT x.i FROM {0} x WHERE x.i IS NOT NULL)", "i = ANY (SELECT x.j FROM {0} x)"
    ];

    // The rows of a query with an ORDER BY are compared in their order.
    internal static readonly string[] Queries =
    [
        "SELECT COUNT(*) FROM {0}", "SELECT COUNT(i) FROM {0}", "SELECT COUNT(DISTINCT j) FROM {0}", "SELECT SUM(i), SUM(n), SUM(f) FROM {0}", "SELECT AVG(i) FROM {0}", "SELECT AVG(n), AVG(f) FROM {0}", "SELECT AVG(DISTINCT j) FROM {0}",
        "SELECT MIN(i), MAX(i), MIN(d), MAX(t) FROM {0}", "SELECT STDEV(i) FROM {0}", "SELECT STDDEV(i) FROM {0}", "SELECT STDEVP(i) FROM {0}", "SELECT VAR(i) FROM {0}", "SELECT VARP(i) FROM {0}", "SELECT MEDIAN(i) FROM {0}",
        "SELECT SUM(i) / 2 FROM {0}", "SELECT SUM(i) / COUNT(i) FROM {0}", "SELECT COUNT(*) FILTER (WHERE i > 2) FROM {0}", "SELECT SUM(i) FROM {0} WHERE i > 1000", "SELECT STRING_AGG(u, ',') FROM {0} WHERE k = 1",
        "SELECT STRING_AGG(u, ',') WITHIN GROUP (ORDER BY k) FROM {0}", "SELECT LISTAGG(u, ',') FROM {0} WHERE k = 1",
        "SELECT j, COUNT(*) AS c FROM {0} GROUP BY j ORDER BY j", "SELECT j, SUM(i) FROM {0} GROUP BY j HAVING COUNT(*) > 1 ORDER BY j", "SELECT YEAR(d) AS y, COUNT(*) FROM {0} GROUP BY YEAR(d) ORDER BY y", "SELECT i % 2 AS m, COUNT(*) FROM {0} GROUP BY i % 2 ORDER BY m",
        "SELECT i FROM {0} ORDER BY i", "SELECT i FROM {0} ORDER BY i DESC", "SELECT i FROM {0} ORDER BY i NULLS FIRST", "SELECT i FROM {0} ORDER BY i NULLS LAST", "SELECT i FROM {0} ORDER BY i DESC NULLS LAST", "SELECT i FROM {0} ORDER BY i DESC NULLS FIRST",
        "SELECT i, j FROM {0} ORDER BY j DESC, i", "SELECT i AS a FROM {0} ORDER BY a", "SELECT i, k FROM {0} ORDER BY 2", "SELECT i AS k2 FROM {0} ORDER BY k + 1", "SELECT i + 1 AS a FROM {0} ORDER BY a DESC",
        "SELECT TOP 2 i FROM {0} ORDER BY i DESC", "SELECT i FROM {0} ORDER BY i DESC LIMIT 2", "SELECT i FROM {0} ORDER BY i DESC LIMIT 2 OFFSET 1", "SELECT i FROM {0} ORDER BY k OFFSET 2 ROWS FETCH NEXT 2 ROWS ONLY", "SELECT i FROM {0} ORDER BY k OFFSET 4", "SELECT TOP 50 PERCENT i FROM {0} ORDER BY k",
        "SELECT DISTINCT j FROM {0} ORDER BY j", "SELECT * FROM {0} ORDER BY k", "SELECT x.* FROM {0} x ORDER BY x.k", "SELECT x.i, y.j FROM {0} x JOIN {0} y ON x.k = y.k ORDER BY x.k", "SELECT x.k, y.k AS yk FROM {0} x LEFT JOIN {0} y ON x.i = y.j ORDER BY x.k, yk",
        "SELECT x.k, y.k AS yk FROM {0} x CROSS JOIN {0} y ORDER BY x.k, yk", "SELECT COUNT(*) FROM {0} x FULL OUTER JOIN {0} y ON x.i = y.j",
        "SELECT i AS \"My Total\" FROM {0} ORDER BY k", "SELECT i AS \"order\" FROM {0} ORDER BY k", "SELECT [i] FROM {0} ORDER BY [k]", "SELECT (SELECT MAX(x.i) FROM {0} x) AS m FROM {0} ORDER BY k", "SELECT ROW_NUMBER() OVER (ORDER BY k) FROM {0} ORDER BY k"
    ];

    /// <summary>
    /// Forms whose answer may differ, with the reason. The page of the connector says so too. A form that is not here has to
    /// give the same answer, and one that is here has to differ.
    /// </summary>
    private static readonly (string Types, string Reason, string[] Forms)[] s_mayDiffer =
    [
        ("MSSQL POSTGRES ORACLE MYSQL", "The database's own functions: ETL-SQL has none with this name or number of arguments", ["ROUND(n)", "TO_CHAR(d, 'YYYY-MM')", "MD5(s)"]),
        ("MSSQL", "The collation of the database says which texts are equal", ["TRIM(BOTH 'A' FROM s)", "REPLACE(s, 'B', 'zz')", "TRANSLATE(s, 'ab', 'xy')"]),
        ("POSTGRES", "LIKE follows the database", ["s LIKE 'A%'"]),
        ("POSTGRES ORACLE", "LIKE follows the database", ["WHERE s LIKE 'A%'", "WHERE s NOT LIKE 'A%'", "WHERE s LIKE ANY ('A%', '%y %')"]),
        ("MSSQL", "The translator does not know that the column is a date", ["d + 1", "d - 1", "t - 1", "d + i", "EOMONTH(d) + 1", "COALESCE(d, CAST('2024-01-01' AS DATE)) + 1", "d + 1 + 1", "t - d"]),
        ("POSTGRES", "The translator does not know that the column is a date", ["t - 1", "t - d"]),
        ("ORACLE", "The translator does not know that the column is a date", ["t - d"]),
        ("POSTGRES", "The translator does not know that the column is not a condition", ["WHERE i"]),
        ("ORACLE", "An empty text is NULL", ["CONCAT(s, u)", "SUBSTRING(s, 1, i)"]),
        ("ORACLE", "The driver does not say that a FLOAT column is not a NUMBER", ["f / 2", "EXP(f / 1000)"]),
    ];

    private const string Rows = """
        (1, 7, 2, 10.50, 2.5, 'Abc', 'b', '2024-02-29', '2024-02-29 13:45:30'),
        (2, -7, 2, -3.25, -0.5, ' x y z', 'x', '2023-12-31', '2023-12-31 23:59:59'),
        (3, 3, -2, 0.00, 1000, 'a%b_c', '%', '2025-01-01', '2025-01-01 00:00:00'),
        (4, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL),
        (5, 0, 5, 2.65, 0.1, 'tail  ', 't', '2000-01-03', '1999-07-04 06:07:08'),
        (6, 10, 3, 100.00, 3, 'back\slash[x]', '\', '2024-03-31', '2024-03-31 12:00:00')
        """;

    internal static async Task Compare(string type, string connection, ITestOutputHelper output)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.Connections["db"] = services.GetRequiredService<IConnectorRegistry>().GetConnector(type)!.CreateDataSource(evaluator, connection, null);
        var (text, date, time) = type switch
        {
            "MSSQL" => ("NVARCHAR(30)", "DATE", "DATETIME2(0)"),
            "ORACLE" => ("VARCHAR2(30)", "DATE", "TIMESTAMP(0)"),
            "MYSQL" => ("VARCHAR(30)", "DATE", "DATETIME"),
            _ => ("VARCHAR(30)", "DATE", "TIMESTAMP"),
        };
        var table = "meaning_forms";
        await Run($"""
            EXECUTE db BEGIN CREATE TABLE {table} (k INT, i INT, j INT, n DECIMAL(10,2), f {(type is "MYSQL" ? "DOUBLE" : "FLOAT")}, s {text}, u {text}, d {date}, t {time}) END;
            """);
        try
        {
            await Run($"""
                CREATE TABLE #rows (k INT, i INT, j INT, n DECIMAL(10,2), f FLOAT, s VARCHAR(30), u VARCHAR(30), d DATE, t DATETIME);
                INSERT INTO #rows VALUES {Rows};
                INSERT INTO db.{table} SELECT * FROM #rows;
                DECLARE @v INT = 7; DECLARE @w VARCHAR(10) = 'w'; DECLARE @list LIST = [7, 3];
                CREATE FUNCTION own_function(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
                """);
            var forms = Values.Select(v => $"SELECT k, {v} AS v FROM {{0}} ORDER BY k")
                .Concat(Filters.Select(f => $"SELECT k FROM {{0}} WHERE {f} ORDER BY k")).Concat(Queries).ToList();
            var lines = new List<string>();
            foreach (var form in forms)
            {
                var expected = await Answer(string.Format(form, "#rows"));
                var sql = string.Format(form, $"db.{table}");
                var statement = (SelectStatement)Parse(sql).Statements[0];
                var translated = (await new PushdownEngine(NullLogger.Instance).PlanAsync(statement, evaluator)).Query;
                var sent = translated != null;
                var actual = await Answer(sql);
                var kind = expected == actual ? "same" : actual.StartsWith("error", StringComparison.Ordinal) ? "ERROR" : "DIFFERENT";
                lines.Add($"{(sent ? "sent" : "engine")}\t{kind}\t{form}\t{(kind == "same" ? "" : $"{expected}  <>  {actual}")}\t{translated?.Sql}");
            }
            if (Environment.GetEnvironmentVariable("ETLSQL_TRANSLATION_REPORT") is { Length: > 0 } folder)
                await File.WriteAllLinesAsync(Path.Combine(folder, type + ".tsv"), lines);
            foreach (var group in lines.GroupBy(l => string.Join(' ', l.Split('\t').Take(2)))) output.WriteLine($"{group.Key}: {group.Count()}");
            foreach (var line in lines.Where(l => l.Split('\t')[1] != "same")) output.WriteLine(line);

            var allowed = s_mayDiffer.Where(d => d.Types.Split(' ').Contains(type)).SelectMany(d => d.Forms)
                .Select(form => form.StartsWith("WHERE ", StringComparison.Ordinal) ? $"SELECT k FROM {{0}} {form} ORDER BY k" : $"SELECT k, {form} AS v FROM {{0}} ORDER BY k").Order(StringComparer.Ordinal);
            Assert.Equal(allowed, lines.Select(l => l.Split('\t')).Where(l => l[1] != "same").Select(l => l[2]).Order(StringComparer.Ordinal));
        }
        finally
        {
            await Run($"EXECUTE db BEGIN DROP TABLE {table} END;");
        }

        async Task Run(string sql) => await evaluator.Evaluate(Parse(sql));

        async Task<string> Answer(string sql)
        {
            try
            {
                await Run(sql + ";");
                return string.Join(" | ", evaluator.LastResult!.Rows.Select(row => string.Join(", ", Enumerable.Range(0, evaluator.LastResult.ColumnNames.Count).Select(c => Text(row[c])))));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return "error: " + ex.GetBaseException().Message.ReplaceLineEndings(" ");
            }
        }
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    /// <summary>A value without its type: how many digits a database gives after the first 12 is its own choice.</summary>
    private static string Text(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "true" : "false",
        string s => $"'{s}'",
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime { TimeOfDay.Ticks: 0 } d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        IFormattable when double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, out var number) =>
            (Math.Abs(number) < 1e-12 ? 0 : number).ToString("G12", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };
}

[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class TranslationMeaningTests(DatabaseFixture fixture, ITestOutputHelper output)
{
    [Fact]
    [Trait("Connector", "MSSQL")]
    public Task SqlServer() => TranslationMeaning.Compare("MSSQL", fixture.SqlConnectionString, output);

    [Fact]
    [Trait("Connector", "POSTGRES")]
    public Task Postgres() => TranslationMeaning.Compare("POSTGRES", fixture.PostgresConnectionString, output);

    [Fact]
    [Trait("Connector", "ORACLE")]
    public Task Oracle() => TranslationMeaning.Compare("ORACLE", fixture.OracleConnectionString, output);
}

[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public sealed class MySqlTranslationMeaningTests(MySqlFixture fixture, ITestOutputHelper output)
{
    [Fact]
    [Trait("Connector", "MYSQL")]
    public Task MySql() => TranslationMeaning.Compare("MYSQL", fixture.MySqlConnectionString, output);
}
