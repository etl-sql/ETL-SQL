using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #188, PO P0: integer fidelity of values ETL-SQL writes to SQLite.
///
/// <para>The oracle is SQLite itself, read on a separate read-only connection: <c>typeof(v)</c> and
/// <c>quote(v)</c>, compared with text written out by hand. No ETL-SQL conversion is involved in the
/// expected values. Each table declares one affinity: ti INTEGER, tb BIGINT, tn NUMERIC, td DECIMAL(20,0),
/// tr REAL, tt TEXT, tu none.</para>
///
/// <para>Contract under test: a value with an integer value reaches an INTEGER or NUMERIC column exactly
/// (it was rounded through a double above 2^53), a value no such column or a REAL column can hold
/// exactly is refused with nothing written, and TEXT or untyped columns store what they stored before.</para>
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class SqliteIntegerFidelityTests
{
    private const string NotExact = "cannot store the integer";

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithDb(Func<Evaluator, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-gh188i-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "i.db");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var c = connection.CreateCommand();
                c.CommandText = """
                    CREATE TABLE ti(v INTEGER); CREATE TABLE tb(v BIGINT); CREATE TABLE tn(v NUMERIC);
                    CREATE TABLE td(v DECIMAL(20,0)); CREATE TABLE tr(v REAL); CREATE TABLE tt(v TEXT); CREATE TABLE tu(v);
                    CREATE TABLE src(id INTEGER PRIMARY KEY, v INTEGER);
                    INSERT INTO src VALUES (1, 9007199254740993), (2, 9223372036854775807), (3, -9223372036854775808), (4, 5);
                    CREATE TABLE sentinel(v INTEGER); INSERT INTO sentinel VALUES (7);
                    """;
                c.ExecuteNonQuery();
            }
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            await evaluator.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE='{path.Replace('\\', '/')}');"));
            await test(evaluator, path);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static List<string> Native(string path, string sql)
    {
        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var c = connection.CreateCommand();
        c.CommandText = sql;
        using var r = c.ExecuteReader();
        var rows = new List<string>();
        while (r.Read()) rows.Add(r.IsDBNull(0) ? "NULL" : r.GetString(0));
        return rows;
    }

    private static List<string> Stored(string path, string table) =>
        Native(path, $"SELECT typeof(v) || ':' || quote(v) FROM {table} ORDER BY rowid");

    // ---- ETL-SQL integers (decimal in the engine) into each affinity ------------------------------------

    [Theory]
    // 2^53 - 1, 2^53, 2^53 + 1 and neighbours, negative boundaries, Int64 limits.
    [InlineData("9007199254740991", "integer:9007199254740991")]
    [InlineData("9007199254740992", "integer:9007199254740992")]
    [InlineData("9007199254740993", "integer:9007199254740993")]
    [InlineData("9007199254740994", "integer:9007199254740994")]
    [InlineData("9007199254740995", "integer:9007199254740995")]
    [InlineData("-9007199254740991", "integer:-9007199254740991")]
    [InlineData("-9007199254740993", "integer:-9007199254740993")]
    [InlineData("9223372036854775807", "integer:9223372036854775807")]
    [InlineData("-9223372036854775808", "integer:-9223372036854775808")]
    [InlineData("CAST(9007199254740993 AS BIGINT)", "integer:9007199254740993")]
    [InlineData("TRY_CAST(9007199254740993 AS BIGINT)", "integer:9007199254740993")]
    [InlineData("CAST('9007199254740993' AS BIGINT)", "integer:9007199254740993")]
    [InlineData("9007199254740992 + 1", "integer:9007199254740993")]
    [InlineData("CAST(9007199254740993 AS DECIMAL(20,0))", "integer:9007199254740993")]
    [InlineData("5", "integer:5")]
    [InlineData("-5", "integer:-5")]
    [InlineData("2.5", "real:2.5")]
    [InlineData("'9007199254740993'", "integer:9007199254740993")]
    [InlineData("'5.0'", "integer:5")]
    [InlineData("NULL", "null:NULL")]
    public async Task IntegerAndNumericColumns_StoreTheExactValue(string expression, string expected) => await WithDb(async (ev, path) =>
    {
        foreach (var table in new[] { "ti", "tb", "tn", "td" })
        {
            await ev.Evaluate(Parse($"INSERT INTO db.{table} (v) VALUES ({expression});"));
            Assert.Equal(new[] { expected }, Stored(path, table));
        }
    });

    [Theory]
    [InlineData("9223372036854775808")]
    [InlineData("-9223372036854775809")]
    // A computed value beyond Int64 reaches the writer (CAST itself rejects one, #233 C1-a).
    [InlineData("9223372036854775807 + 1")]
    public async Task IntegerAndNumericColumns_RefuseAValueOutsideInt64(string expression) => await WithDb(async (ev, path) =>
    {
        foreach (var table in new[] { "ti", "tn" })
        {
            var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse($"INSERT INTO db.{table} (v) VALUES ({expression});")));
            Assert.Contains(NotExact, error?.Message ?? "", StringComparison.Ordinal);
            Assert.Empty(Stored(path, table));
        }
    });

    [Theory]
    [InlineData("9007199254740992", "real:9007199254740992.0")]
    [InlineData("9007199254740994", "real:9007199254740994.0")]
    [InlineData("5", "real:5.0")]
    [InlineData("2.5", "real:2.5")]
    [InlineData("-9223372036854775808", "real:-9223372036854775808.0")]
    public async Task RealColumn_StoresValuesADoubleHoldsExactly(string expression, string expected) => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse($"INSERT INTO db.tr (v) VALUES ({expression});"));
        // quote() and printf() both round a REAL to 15-16 significant digits. An integral REAL is printed
        // through SQLite's own exact CAST to INTEGER instead, so the oracle shows the stored double exactly.
        Assert.Equal(new[] { expected }, Native(path,
            "SELECT typeof(v) || ':' || CASE WHEN v = CAST(v AS INTEGER) THEN CAST(CAST(v AS INTEGER) AS TEXT) || '.0' "
            + "ELSE printf('%.1f', v) END FROM tr ORDER BY rowid"));
    });

    [Theory]
    [InlineData("9007199254740993")]
    [InlineData("-9007199254740993")]
    [InlineData("9223372036854775807")]
    [InlineData("CAST(9007199254740995 AS BIGINT)")]
    public async Task RealColumn_RefusesAnIntegerItWouldRound(string expression) => await WithDb(async (ev, path) =>
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse($"INSERT INTO db.tr (v) VALUES ({expression});")));
        Assert.Contains(NotExact, error?.Message ?? "", StringComparison.Ordinal);
        Assert.Empty(Stored(path, "tr"));
    });

    [Theory]
    // TEXT and untyped columns keep what they stored before (P1 '5.0' representation, unchanged here).
    [InlineData("9007199254740993", "text:'9007199254740993.0'")]
    [InlineData("5", "text:'5.0'")]
    [InlineData("'9007199254740993'", "text:'9007199254740993'")]
    [InlineData("'05'", "text:'05'")]
    [InlineData("NULL", "null:NULL")]
    public async Task TextAndUntypedColumns_AreUnchanged(string expression, string expected) => await WithDb(async (ev, path) =>
    {
        foreach (var table in new[] { "tt", "tu" })
        {
            await ev.Evaluate(Parse($"INSERT INTO db.{table} (v) VALUES ({expression});"));
            Assert.Equal(new[] { expected }, Stored(path, table));
        }
    });

    // ---- sources and routes -------------------------------------------------------------------------------

    [Fact]
    public async Task SqliteSource_ThroughATempTable_KeepsTheExactValue() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("SELECT v INTO #s FROM db.src WHERE id < 4;\nINSERT INTO db.ti (v) SELECT v FROM #s;"));
        Assert.Equal(new[] { "integer:9007199254740993", "integer:9223372036854775807", "integer:-9223372036854775808" }, Stored(path, "ti"));
    });

    [Fact]
    public async Task SqliteSource_IntoAReal_RefusesWhatItWouldRound_AndWritesNothing() => await WithDb(async (ev, path) =>
    {
        // Row 1 (9007199254740993) cannot be held by a double; the connector's own transaction rolls back.
        await ev.Evaluate(Parse("SELECT id, v INTO #s FROM db.src;"));
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("INSERT INTO db.tr (v) SELECT v FROM #s ORDER BY id DESC;")));
        Assert.Contains(NotExact, error?.Message ?? "", StringComparison.Ordinal);
        Assert.Empty(Stored(path, "tr"));
    });

    [Fact]
    public async Task CsvSource_CastToBigint_KeepsTheExactValue() => await WithDb(async (ev, path) =>
    {
        var csv = Path.Combine(Path.GetDirectoryName(path)!, "ids.csv").Replace('\\', '/');
        File.WriteAllText(csv, "id\n9007199254740993\n-9007199254740993\n");
        await ev.Evaluate(Parse($"CREATE CONNECTION ids AS FLATFILE(PATH='{csv}');\nINSERT INTO db.ti (v) SELECT CAST(id AS BIGINT) FROM ids;\nINSERT INTO db.tt (v) SELECT id FROM ids;"));
        Assert.Equal(new[] { "integer:9007199254740993", "integer:-9007199254740993" }, Stored(path, "ti"));
        Assert.Equal(new[] { "text:'9007199254740993'", "text:'-9007199254740993'" }, Stored(path, "tt"));
    });

    [Fact]
    public async Task DeclaredTempTable_KeepsTheExactValue() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("CREATE TABLE #d (x BIGINT);\nINSERT INTO #d VALUES (9007199254740993);\nINSERT INTO #d VALUES (-9223372036854775808);\nINSERT INTO db.tb (v) SELECT x FROM #d;"));
        Assert.Equal(new[] { "integer:9007199254740993", "integer:-9223372036854775808" }, Stored(path, "tb"));
    });

    [Fact]
    public async Task OutOfRangeRow_PartWay_LeavesTheTableAsItWas() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("SELECT 1 AS k, 9007199254740993 AS v INTO #s;\nINSERT INTO #s VALUES (2, 9223372036854775808);"));
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("INSERT INTO db.sentinel (v) SELECT v FROM #s ORDER BY k;")));
        Assert.Contains(NotExact, error?.Message ?? "", StringComparison.Ordinal);
        Assert.Equal(new[] { "integer:7" }, Stored(path, "sentinel"));
    });

    [Fact]
    public async Task InsideATransaction_TheExactValueIsCommitted() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("BEGIN TRANSACTION;\nINSERT INTO db.ti (v) VALUES (9007199254740993);\nINSERT INTO db.ti (v) VALUES (CAST(9223372036854775807 AS BIGINT));\nCOMMIT;"));
        Assert.Equal(new[] { "integer:9007199254740993", "integer:9223372036854775807" }, Stored(path, "ti"));
    });

    [Fact]
    public async Task ReadBack_Equality_Join_Grouping_AndDistinct_UseTheExactValue() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("INSERT INTO db.ti (v) VALUES (9007199254740993);\nINSERT INTO db.ti (v) VALUES (9007199254740992);\nINSERT INTO db.ti (v) VALUES (9007199254740993);"));
        // Native: two distinct values, exact equality.
        Assert.Equal(new[] { "2" }, Native(path, "SELECT CAST(count(DISTINCT v) AS TEXT) FROM ti"));
        Assert.Equal(new[] { "2" }, Native(path, "SELECT CAST(count(*) AS TEXT) FROM ti WHERE v = 9007199254740993"));
        Assert.Equal(new[] { "2" }, Native(path, "SELECT CAST(count(*) AS TEXT) FROM ti JOIN src ON ti.v = src.v"));

        await ev.Evaluate(Parse("SELECT v FROM db.ti ORDER BY v;"));
        Assert.Equal(new object[] { 9007199254740992L, 9007199254740993L, 9007199254740993L }, ev.LastResult!.Rows.Select(r => r["v"]).ToArray());
        await ev.Evaluate(Parse("SELECT COUNT(*) AS n FROM db.ti WHERE v = 9007199254740993;"));
        Assert.Equal(2m, Convert.ToDecimal(ev.LastResult!.Rows[0]["n"]));
        await ev.Evaluate(Parse("SELECT COUNT(*) AS n FROM db.ti t JOIN db.src s ON t.v = s.v;"));
        Assert.Equal(2m, Convert.ToDecimal(ev.LastResult!.Rows[0]["n"]));
        await ev.Evaluate(Parse("SELECT COUNT(DISTINCT v) AS n FROM db.ti;"));
        Assert.Equal(2m, Convert.ToDecimal(ev.LastResult!.Rows[0]["n"]));
        await ev.Evaluate(Parse("SELECT v, COUNT(*) AS n FROM db.ti GROUP BY v ORDER BY v;"));
        Assert.Equal(new[] { "9007199254740992:1", "9007199254740993:2" },
            ev.LastResult!.Rows.Select(r => $"{r["v"]}:{Convert.ToDecimal(r["n"])}").ToArray());
    });
}
