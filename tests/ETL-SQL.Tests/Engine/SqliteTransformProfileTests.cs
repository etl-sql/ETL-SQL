using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #188, contract amendment 11A: TRANSFORM under the minimal SQLite execution profile.
///
/// <para>TRANSFORM empties a database destination when its output sink opens, before the algorithm has
/// produced a row, and then writes batch by batch. On SQLite the emptying is a <c>DELETE FROM</c> of its
/// own (with the table's delete triggers and foreign-key actions), and each batch is a transaction of its
/// own. A TRANSFORM into a persistent SQLite table, or into any persistent destination from a source that
/// reads SQLite, is therefore refused before any effect, WHAT_IF included, as SELECT INTO is.</para>
///
/// <para>Expected rows are written out by hand: a refused statement leaves every table as seeded. The
/// cascade expectation follows SQLite's documented ON DELETE CASCADE for the table as declared (ETL-SQL
/// SQLite connections enforce foreign keys). Fixtures are synthetic.</para>
/// </summary>
public sealed class SqliteTransformProfileTests
{
    private const string Profile = "ETLSQL-SQLITE-PROFILE-";
    private const string Clean = "USING CLEAN (COLS = 'v', RULES = 'TRIM')";

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithDb(Func<Evaluator, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-gh188t-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "t.db");
        try
        {
            Seed(path);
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

    // src   ids 1-4 with text that TRIM changes.
    // tdst  a persistent destination holding one sentinel row.
    // ttrg  a sentinel row, and a trigger that RAISE(FAIL)s on id 3 (a failure part way through the write).
    // par   a parent whose rows chi references with ON DELETE CASCADE.
    private static void Seed(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var c = connection.CreateCommand();
        c.CommandText = """
            CREATE TABLE src(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO src VALUES (1, ' a'), (2, 'b '), (3, ' c '), (4, 'd');
            CREATE TABLE tdst(id INTEGER, d TEXT);
            INSERT INTO tdst VALUES (99, '2020-01-01');
            CREATE TABLE ttrg(id INTEGER, v TEXT);
            INSERT INTO ttrg VALUES (99, 's');
            CREATE TRIGGER ttrg_fail BEFORE INSERT ON ttrg WHEN new.id = 3 BEGIN SELECT RAISE(FAIL, 'three'); END;
            CREATE TABLE par(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO par VALUES (1, 'p1'), (2, 'p2');
            CREATE TABLE chi(pid INTEGER REFERENCES par(id) ON DELETE CASCADE);
            INSERT INTO chi VALUES (1), (2);
            """;
        c.ExecuteNonQuery();
    }

    private static List<string> Rows(string path, string sql)
    {
        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var c = connection.CreateCommand();
        c.CommandText = sql;
        using var r = c.ExecuteReader();
        var rows = new List<string>();
        while (r.Read())
            rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "NULL"
                : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        return rows;
    }

    private static List<string> Result(Evaluator ev) => ev.LastResult!.Rows
        .Select(r => string.Join("|", ev.LastResult.ColumnNames.Select(c =>
            Convert.ToString(r[c], System.Globalization.CultureInfo.InvariantCulture))))
        .ToList();

    private static readonly string[] Tdst = { "99|2020-01-01" };
    private static readonly string[] Ttrg = { "99|s" };
    private static readonly string[] Par = { "1|p1", "2|p2" };
    private static readonly string[] Chi = { "1", "2" };

    /// <summary>
    /// Runs <paramref name="script"/> and requires the profile refusal <paramref name="rule"/> with every
    /// table in <paramref name="checks"/> exactly as seeded. The failure message carries what was observed.
    /// </summary>
    private static async Task RefusedUnchanged(Evaluator ev, string path, string script, string rule,
        params (string Sql, string[] Expected)[] checks)
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(script)));
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        ev.IsWhatIf = false;
        var observed = checks.Select(c => (c.Sql, Rows: Rows(path, c.Sql), c.Expected)).ToList();
        var refused = error != null && error.Message.Contains(Profile + rule, StringComparison.Ordinal);
        var unchanged = observed.All(o => o.Rows.SequenceEqual(o.Expected));
        Assert.True(refused && unchanged,
            $"refused={refused} ({error?.GetType().Name}: {error?.Message}); "
            + string.Join("; ", observed.Select(o => $"{o.Sql} -> [{string.Join(", ", o.Rows)}], expected [{string.Join(", ", o.Expected)}]")));
    }

    private static async Task StageTemp(Evaluator ev, string sql) => await ev.Evaluate(Parse(sql));

    // ---- persistent SQLite destination ------------------------------------------------------------------

    [Fact]
    public async Task LateTransformationFailure_IntoSqlite_IsRefused_AndTheDestinationIsUnchanged() => await WithDb(async (ev, path) =>
    {
        // The second row's date cannot be converted: FILL_DATES fails after its sink has opened.
        await StageTemp(ev, "SELECT 1 AS id, '2024-01-01' AS d INTO #s;\nINSERT INTO #s VALUES (2, 'not a date');");
        await RefusedUnchanged(ev, path, "TRANSFORM db.tdst FROM #s USING FILL_DATES (DATE_COL = 'd');",
            "PersistentDestination", ("SELECT id, d FROM tdst ORDER BY id", Tdst));
    });

    [Fact]
    public async Task WriteFailurePartWay_IntoSqlite_IsRefused_AndNoBatchIsLeft() => await WithDb(async (ev, path) =>
    {
        // One row per batch; the destination's trigger fails the third row.
        await StageTemp(ev, "SET BATCHSIZE = 1;\nSELECT id, v INTO #s FROM db.src;");
        await RefusedUnchanged(ev, path, $"TRANSFORM db.ttrg FROM #s {Clean};",
            "PersistentDestination", ("SELECT id, v FROM ttrg ORDER BY id", Ttrg));
    });

    [Fact]
    public async Task SuccessfulReplacement_IntoSqlite_IsRefused_BeforeTheCascadeReachesAnotherTable() => await WithDb(async (ev, path) =>
    {
        // Emptying par with DELETE would cascade to chi, a table the statement does not name.
        await StageTemp(ev, "SELECT id, v INTO #s FROM db.src WHERE id < 3;");
        await RefusedUnchanged(ev, path, $"TRANSFORM db.par FROM #s {Clean};",
            "PersistentDestination", ("SELECT id, v FROM par ORDER BY id", Par), ("SELECT pid FROM chi ORDER BY pid", Chi));
    });

    [Fact]
    public async Task InPlaceTransform_OfASqliteTable_IsRefused() => await WithDb(async (ev, path) =>
    {
        // Rewriting par with its own (unchanged) values still empties it first.
        await RefusedUnchanged(ev, path, $"TRANSFORM db.par {Clean};",
            "PersistentDestination", ("SELECT id, v FROM par ORDER BY id", Par), ("SELECT pid FROM chi ORDER BY pid", Chi));
    });

    [Fact]
    public async Task InsideATransaction_IntoSqlite_IsRefused() => await WithDb(async (ev, path) =>
    {
        await StageTemp(ev, "SELECT 1 AS id, '2024-01-01' AS d INTO #s;\nINSERT INTO #s VALUES (2, 'not a date');");
        await RefusedUnchanged(ev, path,
            "BEGIN TRANSACTION;\nINSERT INTO db.par VALUES (7, 'x');\nTRANSFORM db.tdst FROM #s USING FILL_DATES (DATE_COL = 'd');\nCOMMIT;",
            "PersistentDestination", ("SELECT id, d FROM tdst ORDER BY id", Tdst), ("SELECT id, v FROM par ORDER BY id", Par));
    });

    [Fact]
    public async Task WhatIf_IntoSqlite_IsRefused() => await WithDb(async (ev, path) =>
    {
        await StageTemp(ev, "SELECT id, v INTO #s FROM db.src;");
        await RefusedUnchanged(ev, path, $"SET WHAT_IF ON;\nTRANSFORM db.ttrg FROM #s {Clean};",
            "PersistentDestination", ("SELECT id, v FROM ttrg ORDER BY id", Ttrg));
    });

    // ---- persistent non-SQLite destination, source reads SQLite -------------------------------------------

    [Fact]
    public async Task OtherPersistentDestination_FromSqlite_IsRefused_AsSelectIntoIs() => await WithDb(async (ev, path) =>
    {
        var file = Path.Combine(Path.GetDirectoryName(path)!, "out.csv").Replace('\\', '/');
        File.WriteAllText(file, "id,v\n99,s\n");
        await ev.Evaluate(Parse($"CREATE CONNECTION f AS FLATFILE(PATH='{file}');\nCREATE VIEW vsrc AS SELECT id, v FROM db.src;"));
        foreach (var script in new[] { $"TRANSFORM f FROM db.src {Clean};", $"TRANSFORM f FROM vsrc {Clean};" })
        {
            var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(script)));
            var content = File.ReadAllText(file);
            Assert.True(error?.Message.Contains(Profile + "PersistentDestination", StringComparison.Ordinal) == true
                && content == "id,v\n99,s\n",
                $"{script} -> {error?.GetType().Name}: {error?.Message}; file now [{content.ReplaceLineEndings("\\n")}]");
        }
    });

    // ---- the diagnostic names the rule that applies (D-3) ------------------------------------------------

    private static async Task<string> RefusalMessage(Evaluator ev, string script)
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(script)));
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        ev.IsWhatIf = false;
        Assert.NotNull(error);
        Assert.Contains(Profile + "PersistentDestination", error!.Message, StringComparison.Ordinal);
        return error.Message;
    }

    [Theory]
    [InlineData("SELECT id, v INTO db.ttrg FROM #s;")]
    [InlineData("SET WHAT_IF ON;\nSELECT id, v INTO db.ttrg FROM #s;")]
    [InlineData("TRANSFORM db.ttrg FROM #s USING CLEAN (COLS = 'v', RULES = 'TRIM');")]
    public async Task SqliteDestination_FromATempTable_IsRefusedByTheDestinationRule(string script) => await WithDb(async (ev, path) =>
    {
        // #s holds rows copied out of SQLite: the statement itself reads no SQLite.
        await StageTemp(ev, "SELECT id, v INTO #s FROM db.src;");
        var message = await RefusalMessage(ev, script);
        Assert.Contains("does not replace the rows of a SQLite table", message, StringComparison.Ordinal);
        Assert.DoesNotContain("reads SQLite", message, StringComparison.Ordinal);
        Assert.Equal(Ttrg, Rows(path, "SELECT id, v FROM ttrg ORDER BY id"));
    });

    [Theory]
    [InlineData("SELECT id, v INTO f FROM db.src;", "its query reads SQLite")]
    [InlineData("TRANSFORM f FROM db.src USING CLEAN (COLS = 'v', RULES = 'TRIM');", "its source reads SQLite")]
    public async Task OtherDestination_FromSqlite_IsRefusedByTheSourceRule(string script, string expected) => await WithDb(async (ev, path) =>
    {
        var file = Path.Combine(Path.GetDirectoryName(path)!, "out.csv").Replace('\\', '/');
        File.WriteAllText(file, "id,v\n99,s\n");
        await ev.Evaluate(Parse($"CREATE CONNECTION f AS FLATFILE(PATH='{file}');"));
        var message = await RefusalMessage(ev, script);
        Assert.Contains(expected, message, StringComparison.Ordinal);
        Assert.DoesNotContain("does not replace", message, StringComparison.Ordinal);
        Assert.Equal("id,v\n99,s\n", File.ReadAllText(file));
    });

    // ---- routes that stay -------------------------------------------------------------------------------

    [Fact]
    public async Task SqliteSource_IntoATempTable_RunsInTheEngine() => await WithDb(async (ev, _) =>
    {
        await ev.Evaluate(Parse($"TRANSFORM #o FROM db.src {Clean};\nSELECT id, v FROM #o ORDER BY id;"));
        Assert.Equal(new[] { "1|a", "2|b", "3|c", "4|d" }, Result(ev));
    });

    [Fact]
    public async Task TempRoute_ThenAppend_IntoSqlite_Works() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse($"TRANSFORM #o FROM db.src {Clean};\nINSERT INTO db.tdst (id, d) SELECT id, v FROM #o;"));
        Assert.Equal(new[] { "1|a", "2|b", "3|c", "4|d", "99|2020-01-01" }, Rows(path, "SELECT id, d FROM tdst ORDER BY id"));
    });

    [Fact]
    public async Task NonSqliteRoutes_AreUnchanged_WithASqliteConnectionOpen() => await WithDb(async (ev, path) =>
    {
        var file = Path.Combine(Path.GetDirectoryName(path)!, "out.csv").Replace('\\', '/');
        await ev.Evaluate(Parse($"CREATE CONNECTION f AS FLATFILE(PATH='{file}');"));
        await ev.Evaluate(Parse("SELECT 1 AS id, ' a' AS v INTO #s;\nINSERT INTO #s VALUES (2, 'b ');"));
        await ev.Evaluate(Parse($"TRANSFORM #s {Clean};\nTRANSFORM f FROM #s {Clean};\nSELECT id, v FROM #s ORDER BY id;"));
        Assert.Equal(new[] { "1|a", "2|b" }, Result(ev));
        Assert.Equal(new[] { "id,v", "1,a", "2,b" }, File.ReadAllLines(file).Where(l => l.Length > 0));
    });
}
