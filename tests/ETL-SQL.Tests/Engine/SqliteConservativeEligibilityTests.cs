using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Planning;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #188, contract amendment 10 (conservative SQLite semantic eligibility), adapted to amendment
/// 11 (the minimal SQLite profile). Each test states the behaviour the engine must show:
/// <list type="bullet">
/// <item>Every read runs in the engine (the rows ETL-SQL computes).</item>
/// <item>UPDATE and DELETE are refused before anything changes, inside a transaction or not.</item>
/// <item>A persistent destination written from a query that reads SQLite is refused before it is
/// touched, except an INSERT … SELECT into a SQLite table outside a transaction, which the connector
/// writes in one transaction of its own.</item>
/// </list>
/// <para>Expected rows are written out by hand from ETL-SQL's documented semantics: string equality
/// and LIKE are case-insensitive for every letter (SQLite folds ASCII letters only), LIKE has no
/// character classes ([ is literal on both sides), a bare value as a condition is Convert.ToBoolean
/// with failure as false. Where a case says "the engine's answer", the
/// oracle is the same statement over a local copy of the table (#copy), never the SQLite route.</para>
/// </summary>
public sealed class SqliteConservativeEligibilityTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithDb(Func<Evaluator, string, Task> test, string journalMode = "DELETE")
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-gh188c-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "c.db");
        try
        {
            Seed(path, journalMode);
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            await evaluator.Evaluate(Parse(
                $"CREATE CONNECTION db AS SQLITE(DATABASE='{path.Replace('\\', '/')}', JOURNAL_MODE='{journalMode}');"));
            await test(evaluator, path);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    // t      genuine rowid table, cascading child tc, audit triggers.
    // " t "  a different table whose name differs from t only by whitespace; its key is TEXT.
    // wc     a rowid key "id" and a TEXT column " id" (leading space): two different columns.
    // c      mixed-case and non-ASCII text.
    // p      text flags that are not booleans.
    // s      STRICT integers.
    // dst    a persistent destination holding one sentinel row (99).
    private static void Seed(string path, string journalMode)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var c = connection.CreateCommand();
        c.CommandText = $"""
            PRAGMA journal_mode={journalMode};
            CREATE TABLE audit(seq INTEGER PRIMARY KEY AUTOINCREMENT, entry TEXT);
            CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO t VALUES (1, 'a'), (2, 'b'), (3, 'c');
            CREATE TABLE tc(cid INTEGER PRIMARY KEY, pid REFERENCES t(id) ON DELETE CASCADE);
            INSERT INTO tc VALUES (11, 1), (12, 2), (13, 3);
            CREATE TRIGGER t_d AFTER DELETE ON t BEGIN INSERT INTO audit(entry) VALUES ('t:D:' || old.id); END;
            CREATE TRIGGER t_u AFTER UPDATE ON t BEGIN INSERT INTO audit(entry) VALUES ('t:U:' || new.id); END;
            CREATE TABLE " t "(id TEXT PRIMARY KEY, v TEXT);
            INSERT INTO " t " VALUES ('1', 'x'), ('01', 'y'), ('2', 'z');
            CREATE TABLE wc(id INTEGER PRIMARY KEY, " id" TEXT, v TEXT);
            INSERT INTO wc VALUES (1, '9', 'a'), (2, '1', 'b'), (3, '1', 'c');
            CREATE TABLE c(id INTEGER PRIMARY KEY, name TEXT);
            INSERT INTO c VALUES (1, 'alpha'), (2, 'ALPHA'), (3, 'Alpha'), (4, 'beta'),
                                 (5, 'élan'), (6, 'Élan'), (7, 'a_b'), (8, 'axb'), (9, '[a]x');
            CREATE TABLE p(id INTEGER PRIMARY KEY, flag TEXT, note TEXT);
            INSERT INTO p VALUES (1, 'true', NULL), (2, '1', NULL), (3, 'false', NULL), (4, NULL, NULL),
                                 (5, '0', NULL), (6, 'yes', NULL), (7, ' TRUE ', NULL), (8, '2abc', NULL);
            CREATE TABLE s(id INTEGER PRIMARY KEY, k INTEGER NOT NULL) STRICT;
            INSERT INTO s VALUES (1, 10), (2, 20), (3, 30), (4, 40);
            CREATE TABLE dst(id);
            INSERT INTO dst VALUES (99);
            CREATE TABLE u(id INTEGER PRIMARY KEY);
            INSERT INTO u VALUES (3);
            CREATE TABLE m(a, b);
            """;
        c.ExecuteNonQuery();
    }

    private static List<string> Rows(string path, string sql)
    {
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

    private static readonly Dictionary<string, string> Snapshots = new()
    {
        ["t"] = "SELECT id, v FROM t ORDER BY id",
        ["tc"] = "SELECT cid, pid FROM tc ORDER BY cid",
        [" t "] = "SELECT id, v FROM \" t \" ORDER BY id",
        ["wc"] = "SELECT id, \" id\", v FROM wc ORDER BY id",
        ["c"] = "SELECT id, name FROM c ORDER BY id",
        ["p"] = "SELECT id, flag, note FROM p ORDER BY id",
        ["dst"] = "SELECT id FROM dst ORDER BY id",
        ["u"] = "SELECT id FROM u ORDER BY id",
        ["m"] = "SELECT a, b FROM m ORDER BY a",
        ["audit"] = "SELECT entry FROM audit ORDER BY seq",
    };

    private static Dictionary<string, List<string>> Snapshot(string path) =>
        Snapshots.ToDictionary(s => s.Key, s => Rows(path, s.Value));

    private static void AssertUnchanged(Dictionary<string, List<string>> before, string path)
    {
        foreach (var (table, rows) in Snapshot(path)) Assert.True(before[table].SequenceEqual(rows), $"{table} changed");
    }

    private static List<string> Ids(Evaluator ev, string column = "id") =>
        ev.LastResult!.Rows.Select(r => Convert.ToString(r[column], System.Globalization.CultureInfo.InvariantCulture)!).ToList();

    private static async Task<List<string>> Query(Evaluator ev, string sql)
    {
        await ev.Evaluate(Parse(sql));
        return Ids(ev);
    }

    private const string MutationRefused = "ETLSQL-SQLITE-PROFILE-Mutation";
    private const string DestinationRefused = "ETLSQL-SQLITE-PROFILE-PersistentDestination";

    private static async Task<string> Refusal(Evaluator ev, string sql)
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(sql)));
        Assert.NotNull(error);
        return error!.Message;
    }

    private static IEnumerable<PlanDecision> Rejections(Evaluator ev) =>
        ev.Telemetry.PlanDecisions.Where(d => d.CandidatePath == "SqlPushdown" && d.Outcome == PlanDecisionOutcome.Rejected);

    private static bool RanNatively(Evaluator ev, string operatorId) =>
        ev.Telemetry.PlanDecisions.Any(d => d.OperatorId == operatorId && d.CandidatePath == "SqlPushdown" && d.Outcome == PlanDecisionOutcome.Accepted);

    // ---- SR-1: exact object identity -----------------------------------------------------------------

    [Theory]
    [InlineData("DELETE FROM db.[ t ] WHERE id = 1;")]
    [InlineData("UPDATE db.[ t ] SET v = 'q' WHERE id = 1;")]
    [InlineData("DELETE FROM db.main.[ t ] WHERE id = 1;")]
    public async Task Identity_WhitespaceInATableName_MutationIsRefused(string mutation) => await WithDb(async (ev, path) =>
    {
        var before = Snapshot(path);
        var message = await Refusal(ev, $"BEGIN TRANSACTION;\n{mutation}\nCOMMIT;");
        Assert.Contains(MutationRefused, message);
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        AssertUnchanged(before, path);
    });

    [Fact]
    public async Task Identity_WhitespaceInATableName_ReadsThatTable() => await WithDb(async (ev, _) =>
    {
        Assert.Equal(new[] { "01", "1" }, (await Query(ev, "SELECT id FROM db.[ t ] WHERE id = 1 ORDER BY v;")).OrderBy(x => x));
        await ev.Evaluate(Parse("BEGIN TRANSACTION;"));
        Assert.Equal(new[] { "01", "1" }, (await Query(ev, "SELECT id FROM db.[ t ] WHERE id = 1;")).OrderBy(x => x));
        await ev.Evaluate(Parse("ROLLBACK;"));
    });

    [Theory]
    [InlineData("DELETE FROM db.wc WHERE [ id] = 1;")]
    [InlineData("UPDATE db.wc SET v = 'q' WHERE [ id] = 1;")]
    public async Task Identity_DelimitedColumn_MutationIsRefused(string mutation) => await WithDb(async (ev, path) =>
    {
        var before = Snapshot(path);
        Assert.Contains(MutationRefused, await Refusal(ev, $"BEGIN TRANSACTION;\n{mutation}\nCOMMIT;"));
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        AssertUnchanged(before, path);
    });

    [Fact]
    public async Task Identity_DelimitedColumn_ReadSelectsByThatColumn() => await WithDb(async (ev, _) =>
    {
        // " id" holds '9', '1', '1': rows 2 and 3 equal 1. The rowid column would select row 1.
        Assert.Equal(new[] { "2", "3" }, await Query(ev, "SELECT id FROM db.wc WHERE [ id] = 1 ORDER BY id;"));
    });

    [Fact]
    public async Task Identity_TableNameCase_ReadsTheSameTable_AndItsDeleteIsRefused() => await WithDb(async (ev, path) =>
    {
        // SQLite resolves T as t.
        Assert.Equal(new[] { "1", "2", "3" }, await Query(ev, "SELECT id FROM db.T ORDER BY id;"));
        var before = Snapshot(path);
        Assert.Contains(MutationRefused, await Refusal(ev, "BEGIN TRANSACTION;\nDELETE FROM db.T WHERE id = 2;\nCOMMIT;"));
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        AssertUnchanged(before, path);
    });

    // ---- SR-1: execution context ---------------------------------------------------------------------

    [Fact]
    public async Task Context_ParallelBranch_MutationIsRefused() => await WithDb(async (ev, path) =>
    {
        // Amendment 10 kept proof out of a branch sharing the transaction; amendment 11 refuses the
        // mutation wherever it runs. The INSERT opens SQLite's transaction first.
        var before = Snapshot(path);
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(
            "BEGIN TRANSACTION;\nINSERT INTO db.dst VALUES (5);\nPARALLEL BEGIN DELETE FROM db.t WHERE id = 1; END\nCOMMIT;")));
        Assert.NotNull(error);
        Assert.Contains(MutationRefused, error!.ToString());
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        AssertUnchanged(before, path);
    });

    [Fact]
    public async Task Context_MutationInsideATransaction_IsRefused_AndLeavesItOpenForRollback() => await WithDb(async (ev, path) =>
    {
        var before = Snapshot(path);
        await ev.Evaluate(Parse("""
            BEGIN TRANSACTION;
            INSERT INTO db.dst VALUES (5);
            BEGIN TRY
                DELETE FROM db.t WHERE id = 1;
            END TRY
            BEGIN CATCH
                PRINT 'refused';
            END CATCH
            ROLLBACK;
            """));
        Assert.Contains(Rejections(ev), d => d.Attributes["diagnosticCode"] == MutationRefused);
        AssertUnchanged(before, path);
    });

    // ---- SR-3: complete expression equivalence -------------------------------------------------------

    [Theory]
    [InlineData("DELETE FROM db.c WHERE name = 'alpha';")]
    [InlineData("UPDATE db.c SET name = 'z' WHERE name = 'alpha';")]
    [InlineData("DELETE FROM db.c WHERE name LIKE 'a%';")]
    [InlineData("DELETE FROM db.c WHERE name LIKE 'élan';")]
    [InlineData("DELETE FROM db.c WHERE name LIKE 'a\\_b' ESCAPE '\\';")]
    [InlineData("DELETE FROM db.p WHERE CAST(flag AS INT) IS NULL;")]
    [InlineData("DELETE FROM db.p WHERE UPPER(flag) IS NOT NULL;")]
    [InlineData("DELETE FROM db.p WHERE note IS NULL AND UPPER(flag) = 'TRUE';")]
    [InlineData("DELETE FROM db.p WHERE id IN (SELECT id FROM db.p WHERE flag);")]
    [InlineData("DELETE FROM db.p WHERE EXISTS (SELECT 1 FROM db.c WHERE name = 'alpha');")]
    [InlineData("DELETE FROM db.p WHERE flag IS DISTINCT FROM 'true';")]
    [InlineData("DELETE FROM db.p WHERE flag BETWEEN 'a' AND 'z';")]
    [InlineData("DELETE FROM db.t WHERE id = 1 OR id IN (2, LENGTH(v));")]
    [InlineData("DELETE FROM db.t WHERE NOT (id = 1 AND CAST(v AS INT) IS NULL);")]
    [InlineData("UPDATE db.t SET v = UPPER(v) WHERE id = 1;")]
    [InlineData("DELETE FROM db.t WHERE id = NULL OR id = 1;")]
    public async Task Expression_AnyMutation_IsRefused(string mutation) => await WithDb(async (ev, path) =>
    {
        var before = Snapshot(path);
        foreach (var script in new[] { mutation, $"BEGIN TRANSACTION;\n{mutation}\nCOMMIT;" })
        {
            Assert.Contains(MutationRefused, await Refusal(ev, script));
            if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        }
        AssertUnchanged(before, path);
    });

    [Theory]
    [InlineData("name = 'alpha'", new[] { "1", "2", "3" })]
    [InlineData("name LIKE 'élan'", new[] { "5", "6" })]
    [InlineData("name LIKE 'ALPHA%'", new[] { "1", "2", "3" })]
    [InlineData("name LIKE '[a]%'", new[] { "9" })]
    [InlineData("name LIKE 'a\\_b' ESCAPE '\\'", new[] { "7" })]
    public async Task Expression_TextMatch_ReadReturnsTheEngineRows(string condition, string[] expected) => await WithDb(async (ev, _) =>
    {
        Assert.Equal(expected, await Query(ev, $"SELECT id FROM db.c WHERE {condition} ORDER BY id;"));
    });

    [Theory]
    [InlineData("CAST(flag AS INT) IS NULL")]
    [InlineData("UPPER(flag) = 'TRUE'")]
    [InlineData("note IS NULL AND NOT (flag = 'yes')")]
    [InlineData("flag BETWEEN 'a' AND 'z'")]
    public async Task Expression_NestedLeaves_ReadMatchesTheEngineOverALocalCopy(string condition) => await WithDb(async (ev, _) =>
    {
        await ev.Evaluate(Parse("SELECT * INTO #pc FROM db.p;"));
        var engine = await Record.ExceptionAsync(() => ev.Evaluate(Parse($"SELECT id FROM #pc WHERE {condition} ORDER BY id;")));
        var engineRows = engine == null ? Ids(ev) : null;
        var routed = await Record.ExceptionAsync(() => ev.Evaluate(Parse($"SELECT id FROM db.p WHERE {condition} ORDER BY id;")));
        Assert.Equal(engine?.GetType(), routed?.GetType());
        if (engineRows != null) Assert.Equal(engineRows, Ids(ev));
    });

    // ---- §6: every read route --------------------------------------------------------------------------

    // ETL-SQL: 'true' and ' TRUE ' convert to true; '1', '0', 'yes', '2abc' fail to convert (false).
    private static readonly string[] BareFlagRows = { "1", "7" };

    [Fact]
    public async Task ReadRoutes_Select_BarePredicate_ReturnsEngineRows() => await WithDb(async (ev, _) =>
    {
        Assert.Equal(BareFlagRows, await Query(ev, "SELECT id FROM db.p WHERE flag ORDER BY id;"));
        Assert.Equal(BareFlagRows, await Query(ev, "SELECT * FROM db.p WHERE flag ORDER BY id;"));
    });

    [Fact]
    public async Task ReadRoutes_SelectIntoTemp_BarePredicate_ReturnsEngineRows() => await WithDb(async (ev, _) =>
    {
        await ev.Evaluate(Parse("SELECT id INTO #hits FROM db.p WHERE flag;"));
        Assert.Equal(BareFlagRows, await Query(ev, "SELECT id FROM #hits ORDER BY id;"));
    });

    [Theory]
    [InlineData("")]
    [InlineData("SET FOREACH_PAGE_SIZE = 1;")]
    public async Task ReadRoutes_Foreach_BarePredicate_RunsTheBodyForEngineRows(string paging) => await WithDb(async (ev, _) =>
    {
        await ev.Evaluate(Parse($"""
            {paging}
            SELECT id INTO #seen FROM db.s WHERE 1 = 0;
            FOREACH @r IN (SELECT id FROM db.p WHERE flag ORDER BY id)
            BEGIN
                INSERT INTO #seen VALUES (@r.id);
            END;
            SELECT id FROM #seen ORDER BY id;
            """));
        Assert.Equal(BareFlagRows, Ids(ev));
    });

    [Fact]
    public async Task ReadRoutes_PagedForeach_DoesNotReuseEligibilityAfterTheBodyChangesAVariable() => await WithDb(async (ev, _) =>
    {
        const string loop = """
            DECLARE @lo DECIMAL = 0;
            SELECT id INTO #seen FROM db.s WHERE 1 = 0;
            FOREACH @r IN (SELECT id FROM {0} WHERE k > @lo ORDER BY id)
            BEGIN
                INSERT INTO #seen VALUES (@r.id);
                SET @lo = 25.5;
            END;
            SELECT id FROM #seen ORDER BY id;
            """;
        await ev.Evaluate(Parse("SELECT * INTO #sc FROM db.s;"));
        await ev.Evaluate(Parse(string.Format(loop, "#sc")));
        var engine = Ids(ev);
        await ev.Evaluate(Parse("DROP TABLE #seen; SET FOREACH_PAGE_SIZE = 1;\n" + string.Format(loop, "db.s")));
        Assert.Equal(engine, Ids(ev));

        // Inside a transaction a write has opened (amendment 10 proved the first page's predicate there).
        await ev.Evaluate(Parse("DROP TABLE #seen; SET FOREACH_PAGE_SIZE = 1;\nBEGIN TRANSACTION;\nINSERT INTO db.dst VALUES (5);\n"
            + string.Format(loop, "db.s") + "\nROLLBACK;"));
        Assert.Equal(engine, Ids(ev));
    });

    // ---- §7: persistent destinations ---------------------------------------------------------------

    [Theory]
    [InlineData("INSERT INTO db.dst SELECT id FROM db.p WHERE flag;")]
    [InlineData("INSERT INTO db.dst SELECT id FROM db.c WHERE name = 'alpha';")]
    [InlineData("SELECT id INTO db.dst FROM db.p WHERE flag;")]
    [InlineData("SELECT id INTO db.dst FROM db.c WHERE name LIKE 'a%';")]
    public async Task PersistentDestination_InsideATransaction_IsRefusedBeforeTheDestinationChanges(string statement) => await WithDb(async (ev, path) =>
    {
        var before = Snapshot(path);
        Assert.Contains(DestinationRefused, await Refusal(ev, $"BEGIN TRANSACTION;\n{statement}\nCOMMIT;"));
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        AssertUnchanged(before, path);
    });

    [Theory]
    [InlineData("SELECT id INTO db.dst FROM db.p WHERE flag;")]
    [InlineData("SELECT id INTO db.dst FROM db.c WHERE name LIKE 'a%';")]
    public async Task PersistentDestination_SelectInto_IsRefusedBeforeTheDestinationChanges(string statement) => await WithDb(async (ev, path) =>
    {
        var before = Snapshot(path);
        foreach (var script in new[] { statement, $"SET WHAT_IF ON;\n{statement}\nSET WHAT_IF OFF;" })
        {
            Assert.Contains(DestinationRefused, await Refusal(ev, script));
            ev.IsWhatIf = false;
        }
        AssertUnchanged(before, path);
    });

    [Theory]
    [InlineData("INSERT INTO db.dst SELECT id FROM db.p WHERE flag;", new[] { "1", "7", "99" })]
    [InlineData("INSERT INTO db.dst SELECT id FROM db.c WHERE name = 'alpha';", new[] { "1", "2", "3", "99" })]
    public async Task PersistentDestination_InsertOutsideATransaction_WritesTheEngineRows(string statement, string[] expected) => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse($"SET WHAT_IF ON;\n{statement}\nSET WHAT_IF OFF;"));
        ev.IsWhatIf = false;
        Assert.Equal(new[] { "99" }, Rows(path, Snapshots["dst"]));
        await ev.Evaluate(Parse(statement));
        Assert.Empty(Rejections(ev));
        Assert.Equal(expected, Rows(path, Snapshots["dst"]));
    });

    [Fact]
    public async Task PersistentDestination_InsertsExactlyTheseRows_OnlyOutsideATransaction() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("INSERT INTO db.dst (id) SELECT id FROM db.s;"));
        Assert.Contains(DestinationRefused, await Refusal(ev, "BEGIN TRANSACTION;\nINSERT INTO db.dst SELECT id FROM db.s WHERE id > 2;\nCOMMIT;"));
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        Assert.Equal(new[] { "1", "2", "3", "4", "99" }, Rows(path, Snapshots["dst"]));
    });

    [Theory]
    [InlineData("INSERT INTO {0} SELECT id AS b, v AS a FROM db.t;")]
    [InlineData("INSERT INTO {0} (b, a) SELECT id AS a, v AS b FROM db.t;")]
    [InlineData("INSERT INTO {0} (a, b) SELECT * FROM db.t;")]
    [InlineData("INSERT INTO {0} (a, b) SELECT id, 'k' AS b FROM db.t;")]
    public async Task PersistentDestination_ColumnMapping_IsTheEnginesMapping(string statement) => await WithDb(async (ev, path) =>
    {
        // Amendment 10 refused these, unable to prove SQLite would map them as the engine does. Now the
        // engine maps them; the oracle is the same statement into a local table with m's columns. (How a
        // number is stored is SqliteMinimalProfileTests.EngineWrite_StoresAWholeNumber_InTheProvidersForm.)
        await ev.Evaluate(Parse("SELECT a, b INTO #m FROM db.m;\n" + string.Format(statement, "#m") + "\nSELECT a, b FROM #m;"));
        var expected = ev.LastResult!.Rows
            .Select(r => string.Join("|", new[] { r["a"], r["b"] }.Select(v => v == null ? "NULL" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture))))
            .OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(3, expected.Count);

        await ev.Evaluate(Parse(string.Format(statement, "db.m")));
        Assert.Equal(expected, Rows(path, Snapshots["m"]).OrderBy(x => x, StringComparer.Ordinal).ToList());

        var before = Snapshot(path);
        Assert.Contains(DestinationRefused, await Refusal(ev, $"BEGIN TRANSACTION;\n{string.Format(statement, "db.m")}\nCOMMIT;"));
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        AssertUnchanged(before, path);
    });

    [Fact]
    public async Task PersistentDestination_ProvenColumnMapping_WritesByName() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("INSERT INTO db.m (b, a) SELECT id AS b, v AS a FROM db.t;"));
        await ev.Evaluate(Parse("INSERT INTO db.m SELECT v AS a, id AS b FROM db.t WHERE id = 2;"));
        Assert.Empty(Rejections(ev));
        Assert.Equal(new[] { "a|1", "b|2", "b|2", "c|3" }, Rows(path, Snapshots["m"]));
    });

    [Fact]
    public async Task PersistentDestination_LateRowFailure_LeavesNoPartialRows() => await WithDb(async (ev, path) =>
    {
        // Rows 1 and 2 insert, row 3 collides with u's existing key: the connector's own transaction
        // rolls the whole write back.
        var before = Snapshot(path);
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("INSERT INTO db.u (id) SELECT id FROM db.t;")));
        Assert.NotNull(error);
        AssertUnchanged(before, path);
    });

    [Fact]
    public async Task PersistentDestination_LateRowFailure_InsideATransaction_LeavesNothingToCommit() => await WithDb(async (ev, path) =>
    {
        // Inside a user transaction the failed statement's earlier rows must not wait there for COMMIT.
        var before = Snapshot(path);
        await ev.Evaluate(Parse("""
            BEGIN TRANSACTION;
            BEGIN TRY
                INSERT INTO db.u (id) SELECT id FROM db.t;
            END TRY
            BEGIN CATCH
                PRINT 'failed';
            END CATCH
            COMMIT;
            """));
        AssertUnchanged(before, path);
    });

    [Fact]
    public async Task PersistentDestination_RefusalInsideATransaction_LeavesItOpenForRollback() => await WithDb(async (ev, path) =>
    {
        var before = Snapshot(path);
        await ev.Evaluate(Parse("""
            BEGIN TRANSACTION;
            INSERT INTO db.dst VALUES (5);
            BEGIN TRY
                INSERT INTO db.dst SELECT id FROM db.p WHERE flag;
            END TRY
            BEGIN CATCH
                PRINT 'refused';
            END CATCH
            ROLLBACK;
            """));
        AssertUnchanged(before, path);
    });

    // ---- controls ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Control_ExplicitExecute_KeepsSqliteSemantics() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("EXECUTE db\nBEGIN\n    DELETE FROM c WHERE name = 'alpha';\nEND"));
        Assert.Equal(new[] { "2|ALPHA", "3|Alpha" }, Rows(path, "SELECT id, name FROM c WHERE lower(name) = 'alpha' ORDER BY id"));
    });

    [Fact]
    public async Task Control_ReadsRunInTheEngine_AndMutationsAreRefused() => await WithDb(async (ev, path) =>
    {
        // Amendment 10 ran these natively; amendment 11 refuses the mutations and evaluates the read.
        var before = Snapshot(path);
        foreach (var mutation in new[] { "DELETE FROM db.t WHERE id = 1;", "UPDATE db.s SET k = 11 WHERE k = 10;", "DELETE FROM db.p WHERE flag IS NULL;" })
            Assert.Contains(MutationRefused, await Refusal(ev, mutation));
        AssertUnchanged(before, path);

        Assert.Equal(new[] { "8" }, await Query(ev, "SELECT COUNT(*) AS id FROM db.p;"));
        Assert.False(RanNatively(ev, "select.sql-pushdown"));
    });

    [Fact]
    public async Task Control_Read_RunsInTheEngine_InsideATransactionOrNot() => await WithDb(async (ev, _) =>
    {
        Assert.Equal(new[] { "2" }, await Query(ev, "SELECT id FROM db.t WHERE id = 2;"));
        await ev.Evaluate(Parse("BEGIN TRANSACTION;\nSELECT id INTO #early FROM db.t WHERE id = 2;\n"
            + "INSERT INTO db.dst VALUES (5);\nSELECT id INTO #late FROM db.t WHERE id = 2;\n"
            + "SELECT id FROM #early UNION ALL SELECT id FROM #late;"));
        Assert.False(RanNatively(ev, "select.sql-pushdown"));
        Assert.False(RanNatively(ev, "select-into.sql-pushdown"));
        Assert.Equal(new[] { "2", "2" }, Ids(ev));
        await ev.Evaluate(Parse("ROLLBACK;"));
        Assert.Empty(await Query(ev, "SELECT id FROM #early;"));
        Assert.Empty(await Query(ev, "SELECT id FROM #late;"));
    });

    [Fact]
    public async Task Control_RefusalMessages_CarryNoNamesOrValues() => await WithDb(async (ev, _) =>
    {
        foreach (var sql in new[]
        {
            "DELETE FROM db.c WHERE name = 'secret-marker';",
            "BEGIN TRANSACTION;\nINSERT INTO db.dst SELECT id FROM db.c WHERE name = 'secret-marker';",
            "SELECT id INTO db.dst FROM db.c WHERE name = 'secret-marker';",
            "SELECT id FROM db.main.dst WHERE id = 'secret-marker';",
            "INSERT OR REPLACE INTO db.dst (id) VALUES ('secret-marker');",
            "FOREACH @r IN (SELECT id FROM db.c WHERE name = 'secret-marker') BEGIN DELETE FROM db.c WHERE id = @r.id; END",
        })
        {
            var message = await Refusal(ev, sql);
            if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
            Assert.Contains("ETLSQL-SQLITE-PROFILE-", message);
            foreach (var marker in new[] { "secret-marker", "name", "dst" })
                Assert.DoesNotContain(marker, message);
        }
    });

    // ---- SR-2: dataset positive control ------------------------------------------------------------

    [Fact]
    public async Task DataQuality_StatusUpdateOnADataset_StillWorks() => await WithDb(async (ev, path) =>
    {
        var before = Snapshot(path);
        await ev.Evaluate(Parse("""
            SELECT id, name, 'quarantined' AS __dq_status INTO #src FROM db.c WHERE id < 3;
            CREATE DATASET &qd AS (SELECT id, name, __dq_status FROM #src);
            UPDATE &qd SET __dq_status = 'released' WHERE id = 1;
            SELECT id, __dq_status FROM &qd ORDER BY id;
            """));
        Assert.Equal(new[] { "released", "quarantined" }, Ids(ev, "__dq_status"));
        Assert.Empty(Rejections(ev));
        AssertUnchanged(before, path);
    });
}
