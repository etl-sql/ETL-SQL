using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #188, contract amendment 11 §9: the findings of the independent review of the amendment 10
/// candidate, each stated as the contract the minimal SQLite profile must keep. Every case accepts one
/// of two outcomes and nothing else:
/// <list type="bullet">
/// <item>the result ETL-SQL's own semantics define, written out here by hand; or</item>
/// <item>a refusal carrying an <c>ETLSQL-</c> diagnostic, with no change to any object.</item>
/// </list>
/// A provider error (a SQLite syntax error, a constraint failure) is neither: it means ETL-SQL sent
/// SQL that does not say what the statement says. Fixtures are synthetic.
/// </summary>
public sealed class SqliteMinimalProfileFindingsTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private sealed record Files(string Main, string Other, string Aux);

    private static async Task WithDb(Func<Evaluator, Files, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-gh188m-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var files = new Files(Path.Combine(directory, "m.db"), Path.Combine(directory, "o.db"), Path.Combine(directory, "x.db"));
        try
        {
            Seed(files);
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            await evaluator.Evaluate(Parse(
                $"CREATE CONNECTION db AS SQLITE(DATABASE='{Slash(files.Main)}');\n"
                + $"CREATE CONNECTION db2 AS SQLITE(DATABASE='{Slash(files.Other)}');"));
            await test(evaluator, files);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string Slash(string path) => path.Replace('\\', '/');

    // m.db (connection db)
    //   aw       a rowid key, a column v and a different column " v" (leading space)
    //   kw       a column named with the SQL keyword "order"
    //   "aux.y"  a main table whose name contains a dot
    //   t        ordinary rows;   "main.t"  a different main table whose name is literally main.t
    //   a, b     join sides;      dst2  join destination
    //   s2       STRICT integers 1, 1, 2
    //   u        rows 1 and 3, for INSERT OR REPLACE
    //   src      text values '1' to '4', then 'x' (the fifth does not convert to INT)
    //   dst      one sentinel row 99;   iv  a column v and a column " v"
    // o.db (connection db2): b with the same keys as m.db's b but other values; dstx with sentinel 99.
    // x.db (attached as aux inside a transaction): y with one row.
    private static void Seed(Files files)
    {
        Exec(files.Main, """
            CREATE TABLE aw(id INTEGER PRIMARY KEY, v TEXT, " v" TEXT);
            INSERT INTO aw VALUES (1, 'a', 'b');
            CREATE TABLE kw(id INTEGER PRIMARY KEY, "order" TEXT);
            INSERT INTO kw VALUES (1, 'o');
            CREATE TABLE "aux.y"(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO "aux.y" VALUES (1, 'm');
            CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO t VALUES (1, 'a'), (2, 'b'), (3, 'c');
            CREATE TABLE "main.t"(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO "main.t" VALUES (1, 'WRONG');
            CREATE TABLE a(id INTEGER PRIMARY KEY);
            INSERT INTO a VALUES (1), (2);
            CREATE TABLE b(id INTEGER PRIMARY KEY, w TEXT);
            INSERT INTO b VALUES (1, 'db'), (2, 'db');
            CREATE TABLE dst2(id INTEGER PRIMARY KEY, w TEXT);
            CREATE TABLE s2(k INTEGER) STRICT;
            INSERT INTO s2 VALUES (1), (1), (2);
            CREATE TABLE u(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO u VALUES (1, 'old'), (3, 'old');
            CREATE TABLE src(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO src VALUES (1, '1'), (2, '2'), (3, '3'), (4, '4'), (5, 'x');
            CREATE TABLE dst(id INTEGER);
            INSERT INTO dst VALUES (99);
            CREATE TABLE iv(id INTEGER PRIMARY KEY, v TEXT, " v" TEXT);
            """);
        Exec(files.Other, """
            CREATE TABLE b(id INTEGER PRIMARY KEY, w TEXT);
            INSERT INTO b VALUES (1, 'other'), (2, 'other');
            CREATE TABLE dstx(id INTEGER);
            INSERT INTO dstx VALUES (99);
            """);
        Exec(files.Aux, """
            CREATE TABLE y(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO y VALUES (1, 'aux');
            """);
    }

    private static void Exec(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string> Rows(string path, string sql)
    {
        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount)
                .Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        return rows;
    }

    private static List<string> Column(Evaluator ev) =>
        ev.LastResult!.Rows.Select(r => Convert.ToString(r[ev.LastResult.ColumnNames[0]], System.Globalization.CultureInfo.InvariantCulture)!).ToList();

    /// <summary>Runs the script: null when it succeeded, else the error, which must be an ETL-SQL refusal.</summary>
    private static async Task<string?> RunOrRefuse(Evaluator ev, string script)
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(script)));
        if (error == null) return null;
        Assert.True(error.Message.Contains("ETLSQL-", StringComparison.Ordinal),
            "Expected the engine's result or an ETLSQL- refusal, got: " + error.Message);
        return error.Message;
    }

    // ---- assignment and insert column identity -------------------------------------------------

    [Fact]
    public async Task Update_DelimitedNameWithSpace_ChangesThatColumn_OrIsRefused() => await WithDb(async (ev, f) =>
    {
        var refused = await RunOrRefuse(ev, "BEGIN TRANSACTION;\nUPDATE db.aw SET [ v] = 'q' WHERE id = 1;\nCOMMIT;");
        Assert.Equal(new[] { refused == null ? "1|a|q" : "1|a|b" }, Rows(f.Main, "SELECT id, v, \" v\" FROM aw"));
    });

    [Fact]
    public async Task Update_KeywordColumnName_ChangesThatColumn_OrIsRefused() => await WithDb(async (ev, f) =>
    {
        var refused = await RunOrRefuse(ev, "BEGIN TRANSACTION;\nUPDATE db.kw SET [order] = 'x' WHERE id = 1;\nCOMMIT;");
        Assert.Equal(new[] { refused == null ? "1|x" : "1|o" }, Rows(f.Main, "SELECT id, \"order\" FROM kw"));
    });

    [Fact]
    public async Task Insert_DelimitedColumnWithSpace_WritesThatColumn_OrIsRefused() => await WithDb(async (ev, f) =>
    {
        var refused = await RunOrRefuse(ev, "INSERT INTO db.iv (id, [ v]) VALUES (1, 'x');");
        Assert.Equal(refused == null ? new[] { "1|NULL|x" } : Array.Empty<string>(), Rows(f.Main, "SELECT id, v, \" v\" FROM iv"));
    });

    // ---- object identity -----------------------------------------------------------------------

    [Fact]
    public async Task Update_DelimitedNameWithADot_IsThatTable_NotAnAttachedOne() => await WithDb(async (ev, f) =>
    {
        // [aux.y] names the main table "aux.y". An attached database aux with a table y must not be
        // changed in its place.
        var refused = await RunOrRefuse(ev, $"""
            BEGIN TRANSACTION;
            INSERT INTO db.dst VALUES (5);
            EXEC ('ATTACH DATABASE ''{Slash(f.Aux)}'' AS aux') AT db;
            UPDATE db.[aux.y] SET v = 'q' WHERE id = 1;
            COMMIT;
            """);
        Assert.Equal(new[] { "1|aux" }, Rows(f.Aux, "SELECT id, v FROM y"));
        Assert.Equal(new[] { refused == null ? "1|q" : "1|m" }, Rows(f.Main, "SELECT id, v FROM \"aux.y\""));
    });

    [Fact]
    public async Task Read_SchemaQualified_ReadsThatTable_NotADottedName() => await WithDb(async (ev, _) =>
    {
        var refused = await RunOrRefuse(ev, "SELECT v FROM db.main.t WHERE id = 1;");
        if (refused == null) Assert.Equal(new[] { "a" }, Column(ev));
    });

    [Fact]
    public async Task InsertSelect_JoinToAnotherConnection_ReadsThatConnection() => await WithDb(async (ev, f) =>
    {
        var refused = await RunOrRefuse(ev, """
            BEGIN TRANSACTION;
            INSERT INTO db.dst2 (id, w) SELECT a.id, b.w FROM db.a a JOIN db2.b b ON a.id = b.id;
            COMMIT;
            """);
        Assert.Equal(refused == null ? new[] { "1|other", "2|other" } : Array.Empty<string>(),
            Rows(f.Main, "SELECT id, w FROM dst2 ORDER BY id"));
    });

    [Fact]
    public async Task Select_JoinToAnotherConnection_ReadsThatConnection() => await WithDb(async (ev, _) =>
    {
        await ev.Evaluate(Parse("SELECT b.w FROM db.a a JOIN db2.b b ON a.id = b.id ORDER BY a.id;"));
        Assert.Equal(new[] { "other", "other" }, Column(ev));
    });

    [Fact]
    public async Task Read_Unqualified_ReadsTheTable() => await WithDb(async (ev, _) =>
    {
        await ev.Evaluate(Parse("SELECT v FROM db.t WHERE id = 2;"));
        Assert.Equal(new[] { "b" }, Column(ev));
    });

    // ---- compiled query semantics (reads inside a transaction a write has opened) --------------

    private static Task Txn(Evaluator ev, string body) =>
        ev.Evaluate(Parse($"BEGIN TRANSACTION;\nINSERT INTO db.dst VALUES (7);\n{body}\nROLLBACK;"));

    [Fact]
    public async Task CountDistinct_CountsDistinctValues() => await WithDb(async (ev, _) =>
    {
        await Txn(ev, "SELECT COUNT(DISTINCT k) AS n FROM db.s2;");
        Assert.Equal(new[] { "2" }, Column(ev));
    });

    // COUNT_BIG is not an ETL-SQL function. The contract is ETL-SQL's own answer (a count, or its
    // unknown-function error), never SQL SQLite rejects.
    [Fact]
    public async Task CountBig_IsAnsweredByEtlSql_NotSentToSqlite() => await WithDb(async (ev, _) =>
    {
        var error = await Record.ExceptionAsync(() => Txn(ev, "SELECT COUNT_BIG(*) AS n FROM db.s2;"));
        if (error == null) Assert.Equal(new[] { "3" }, Column(ev));
        else Assert.DoesNotContain("SQLite", error.Message, StringComparison.Ordinal);
    });

    [Fact]
    public async Task BetweenVariables_SelectTheRange() => await WithDb(async (ev, _) =>
    {
        await Txn(ev, "DECLARE @lo INT = 1;\nDECLARE @hi INT = 1;\nSELECT COUNT(*) AS n FROM db.s2 WHERE k BETWEEN @lo AND @hi;");
        Assert.Equal(new[] { "2" }, Column(ev));
    });

    [Fact]
    public async Task NullVariable_IsNull_IsTrue() => await WithDb(async (ev, _) =>
    {
        await Txn(ev, "DECLARE @v INT = NULL;\nSELECT COUNT(*) AS n FROM db.s2 WHERE @v IS NULL;");
        Assert.Equal(new[] { "3" }, Column(ev));
    });

    [Fact]
    public async Task OrderByOrdinal_SortsByThatColumn() => await WithDb(async (ev, _) =>
    {
        await Txn(ev, "SELECT k FROM db.s2 ORDER BY 1 DESC;");
        Assert.Equal(new[] { "2", "1", "1" }, Column(ev));
    });

    // ---- INSERT OR REPLACE ---------------------------------------------------------------------

    [Fact]
    public async Task InsertOrReplace_Select_Replaces_OrIsRefused() => await WithDb(async (ev, f) =>
    {
        var refused = await RunOrRefuse(ev, "BEGIN TRANSACTION;\nINSERT OR REPLACE INTO db.u (id, v) SELECT id, v FROM db.t;\nCOMMIT;");
        Assert.Equal(refused == null ? new[] { "1|a", "2|b", "3|c" } : new[] { "1|old", "3|old" },
            Rows(f.Main, "SELECT id, v FROM u ORDER BY id"));
    });

    [Fact]
    public async Task InsertOrReplace_Values_Replaces_OrIsRefused() => await WithDb(async (ev, f) =>
    {
        var refused = await RunOrRefuse(ev, "INSERT OR REPLACE INTO db.u (id, v) VALUES (1, 'new');");
        Assert.Equal(refused == null ? new[] { "1|new", "3|old" } : new[] { "1|old", "3|old" },
            Rows(f.Main, "SELECT id, v FROM u ORDER BY id"));
    });

    // ---- persistent destinations: a SQLite-dependent query that fails part way -----------------

    // CAST('x' AS INT) fails on src's last row; one-row batches let earlier rows reach the destination
    // first. The subquery keeps the query out of native pushdown.
    private const string Failing = "SELECT CAST(v AS INT) AS id FROM db.src WHERE id IN (SELECT id FROM db.src)";

    [Fact]
    public async Task InsertSelect_LateFailure_InATransaction_LeavesNothingToCommit() => await WithDb(async (ev, f) =>
    {
        await ev.Evaluate(Parse($"""
            SET BATCHSIZE = 1;
            BEGIN TRANSACTION;
            BEGIN TRY
                INSERT INTO db.dst {Failing};
            END TRY
            BEGIN CATCH
                PRINT 'failed';
            END CATCH
            COMMIT;
            """));
        Assert.Equal(new[] { "99" }, Rows(f.Main, "SELECT id FROM dst ORDER BY id"));
    });

    [Fact]
    public async Task InsertSelect_IntoAnotherConnection_LateFailure_InATransaction_LeavesNothingToCommit() => await WithDb(async (ev, f) =>
    {
        await ev.Evaluate(Parse($"""
            SET BATCHSIZE = 1;
            BEGIN TRANSACTION;
            BEGIN TRY
                INSERT INTO db2.dstx {Failing};
            END TRY
            BEGIN CATCH
                PRINT 'failed';
            END CATCH
            COMMIT;
            """));
        Assert.Equal(new[] { "99" }, Rows(f.Other, "SELECT id FROM dstx ORDER BY id"));
    });

    [Fact]
    public async Task SelectInto_LateFailure_LeavesTheDestination() => await WithDb(async (ev, f) =>
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(
            "SET BATCHSIZE = 1;\nSELECT CAST(v AS INT) AS id INTO db.dst FROM db.src WHERE id IN (SELECT id FROM db.src);")));
        Assert.NotNull(error);
        Assert.Equal(new[] { "99" }, Rows(f.Main, "SELECT id FROM dst ORDER BY id"));
    });
}
