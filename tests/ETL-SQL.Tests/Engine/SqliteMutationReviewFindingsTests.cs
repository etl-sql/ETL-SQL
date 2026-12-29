using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Sqlite;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Planning;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #188, contract amendment 9: the three findings of the independent Security review of
/// 35d2de2ea, each written as the behaviour the corrected engine must show.
/// <list type="bullet">
/// <item>SR-1: the catalog proof an UPDATE or DELETE relies on must describe the object the native
/// statement runs against, at the moment it runs. Without a transaction there is no such guarantee,
/// so a mutation that needs the proof is refused.</item>
/// <item>SR-2: a <c>__dq_status</c> assignment must not route a SQLite UPDATE to the engine-side
/// path, which deletes and reinserts the whole table.</item>
/// <item>SR-3: a WHERE condition (or CASE WHEN) that is not itself a comparison or other boolean
/// test is converted to a truth value differently: ETL-SQL uses Convert.ToBoolean (failure is
/// false), SQLite converts to a number.</item>
/// </list>
/// <para>Expected outcomes are written out by hand from those rules over the synthetic fixtures
/// below, not taken from a run. On the reviewed candidate each refusal test fails: the statement
/// runs and changes data.</para>
/// <para>Amendment 11 (the minimal SQLite profile) refuses every SQLite UPDATE and DELETE, so each
/// finding now holds by refusal: the statements amendments 9 and 10 ran natively are kept as inputs
/// and must change nothing. SR-2's refusal is the same refusal.</para>
/// </summary>
public sealed class SqliteMutationReviewFindingsTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithDb(Func<Evaluator, string, Task> test, string journalMode = "DELETE")
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-gh188r-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "r.db");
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

    // t: a genuine rowid table with a cascading child and audit triggers.
    // q: a SQLite-hosted quarantine-shaped table with the same protections.
    // p: predicate fixture; flag is TEXT, so its values reach both engines unchanged.
    //    id flag      ETL-SQL Convert.ToBoolean   SQLite numeric truth
    //    1  'true'    true                        false ('true' -> 0)
    //    2  '1'       false (FormatException)     true
    //    3  'false'   false                       false
    //    4  NULL      false                       false (NULL)
    //    5  '0'       false (FormatException)     false
    //    6  'yes'     false (FormatException)     false
    //    7  ' TRUE '  true (Boolean.Parse trims)  false
    //    8  '2abc'    false (FormatException)     true (leading '2')
    private static void Seed(string path, string journalMode)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            PRAGMA journal_mode = {journalMode};
            CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO t VALUES (1, 'a'), (2, 'b'), (3, 'c');
            CREATE TABLE tc(cid INTEGER PRIMARY KEY, tid INTEGER REFERENCES t(id) ON DELETE CASCADE);
            INSERT INTO tc VALUES (11, 1), (12, 2), (13, 3);
            CREATE TABLE audit(seq INTEGER PRIMARY KEY AUTOINCREMENT, op TEXT, id TEXT);
            CREATE TRIGGER t_u AFTER UPDATE ON t BEGIN INSERT INTO audit(op, id) VALUES ('U', new.id); END;
            CREATE TRIGGER t_d AFTER DELETE ON t BEGIN INSERT INTO audit(op, id) VALUES ('D', old.id); END;
            CREATE TRIGGER t_i AFTER INSERT ON t BEGIN INSERT INTO audit(op, id) VALUES ('I', new.id); END;
            CREATE TABLE q(id INTEGER PRIMARY KEY, name TEXT, __dq_status TEXT);
            INSERT INTO q VALUES (1, 'a', 'quarantined'), (2, 'b', 'quarantined'), (3, 'c', 'released');
            CREATE TABLE qc(cid INTEGER PRIMARY KEY, qid INTEGER REFERENCES q(id) ON DELETE CASCADE);
            INSERT INTO qc VALUES (21, 1), (22, 2), (23, 3);
            CREATE TRIGGER q_u AFTER UPDATE ON q BEGIN INSERT INTO audit(op, id) VALUES ('QU', new.id); END;
            CREATE TRIGGER q_d AFTER DELETE ON q BEGIN INSERT INTO audit(op, id) VALUES ('QD', old.id); END;
            CREATE TRIGGER q_i AFTER INSERT ON q BEGIN INSERT INTO audit(op, id) VALUES ('QI', new.id); END;
            CREATE TABLE p(id INTEGER PRIMARY KEY, flag TEXT, note TEXT);
            INSERT INTO p VALUES (1, 'true', NULL), (2, '1', NULL), (3, 'false', NULL), (4, NULL, NULL),
              (5, '0', NULL), (6, 'yes', NULL), (7, ' TRUE ', NULL), (8, '2abc', NULL);
            """;
        command.ExecuteNonQuery();
    }

    // ---- reading state directly from the file (not through ETL-SQL) ---------------------------------

    private static List<string> Rows(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var c = connection.CreateCommand();
        c.CommandText = sql;
        using var r = c.ExecuteReader();
        var rows = new List<string>();
        while (r.Read())
            rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "NULL" : Convert.ToString(r.GetValue(i)))));
        return rows;
    }

    private static readonly string[] SeededT = { "1|a", "2|b", "3|c" };

    private static void AssertTUntouched(string path)
    {
        Assert.Equal(SeededT, Rows(path, "SELECT id, v FROM main.t ORDER BY id"));
        Assert.Equal(new[] { "11|1", "12|2", "13|3" }, Rows(path, "SELECT cid, tid FROM tc ORDER BY cid"));
        Assert.Equal("table|0|INTEGER|1", Assert.Single(Rows(path,
            "SELECT l.type, l.wr, i.type, i.pk FROM pragma_table_list('t') l, pragma_table_info('t', 'main') i WHERE l.schema = 'main' AND i.name = 'id'")));
        Assert.Empty(Rows(path, "SELECT op FROM audit"));
    }

    private static void AssertQUntouched(string path)
    {
        Assert.Equal(new[] { "1|a|quarantined", "2|b|quarantined", "3|c|released" }, Rows(path, "SELECT id, name, __dq_status FROM q ORDER BY id"));
        Assert.Equal(new[] { "21|1", "22|2", "23|3" }, Rows(path, "SELECT cid, qid FROM qc ORDER BY cid"));
        Assert.Empty(Rows(path, "SELECT op FROM audit"));
    }

    private static readonly string[] SeededP =
        { "1|true|NULL", "2|1|NULL", "3|false|NULL", "4|NULL|NULL", "5|0|NULL", "6|yes|NULL", "7| TRUE |NULL", "8|2abc|NULL" };

    private static void AssertPUntouched(string path) =>
        Assert.Equal(SeededP, Rows(path, "SELECT id, flag, note FROM p ORDER BY id"));

    private static List<PlanDecision> Rejections(Evaluator ev) =>
        ev.Telemetry.PlanDecisions.Where(d => d.CandidatePath == "SqlPushdown" && d.Outcome == PlanDecisionOutcome.Rejected).ToList();

    private const string MutationRefused = "ETLSQL-SQLITE-PROFILE-Mutation";

    private static async Task<string> Refusal(Evaluator ev, string sql)
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(sql)));
        Assert.NotNull(error);
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        return error!.ToString();
    }

    // ---- SR-1: proof bound to execution ---------------------------------------------------------------

    [Theory]
    [InlineData("DELETE FROM db.t WHERE id = 2;", "DELETE")]
    [InlineData("UPDATE db.t SET v = 'z' WHERE id = 2;", "UPDATE")]
    [InlineData("DELETE FROM db.t WHERE id IN (1, 2);", "DELETE")]
    public async Task Sr1_AutocommitMutation_IsRefused(string sql, string kind) => await WithDb(async (ev, path) =>
    {
        var message = await Refusal(ev, sql);
        Assert.Contains($"{kind} on connection 'db' was not run ({MutationRefused})", message);
        var decision = Assert.Single(Rejections(ev));
        Assert.Equal(MutationRefused, decision.Attributes["diagnosticCode"]);
        AssertTUntouched(path);
    });

    [Fact]
    public async Task Sr1_AutocommitMutation_ThatNeededNoProof_IsRefused() => await WithDb(async (ev, path) =>
    {
        Assert.Contains(MutationRefused, await Refusal(ev, "UPDATE db.t SET v = 'z';"));
        Assert.Contains(MutationRefused, await Refusal(ev, "DELETE FROM db.t WHERE v IS NULL;"));
        AssertTUntouched(path);
    });

    [Theory]
    [InlineData("DELETE")]
    [InlineData("WAL")]
    public async Task Sr1_InsideATransaction_RowidKeyMutation_IsRefused(string journal) => await WithDb(async (ev, path) =>
    {
        Assert.Contains(MutationRefused, await Refusal(ev, "BEGIN TRANSACTION;\nDELETE FROM db.t WHERE id = 2;\nUPDATE db.t SET v = 'z' WHERE id = 3;\nCOMMIT;"));
        AssertTUntouched(path);
    }, journal);

    // The transaction replaces t with a TEXT-keyed table. ETL-SQL would delete '01' (number-like text
    // equals 1); SQLite compares the TEXT column with the bound value as text and deletes nothing.
    [Theory]
    [InlineData("DELETE")]
    [InlineData("WAL")]
    public async Task Sr1_TransactionLocalDdl_MutationIsRefused(string journal) => await WithDb(async (ev, path) =>
    {
        var message = await Refusal(ev, """
            BEGIN TRANSACTION;
            EXECUTE db
            BEGIN
                DROP TABLE t;
                CREATE TABLE t(id TEXT PRIMARY KEY, v TEXT);
                INSERT INTO t VALUES ('01', 'a'), ('2', 'b'), ('3', 'c');
            END
            DELETE FROM db.t WHERE id = 1;
            COMMIT;
            """);
        Assert.Contains(MutationRefused, message);
        AssertTUntouched(path); // the uncaught refusal rolled the whole transaction back
    }, journal);

    [Theory]
    [InlineData("db.t")]
    [InlineData("db.temp.t")]
    public async Task Sr1_TemporaryObject_MutationIsRefused(string target) => await WithDb(async (ev, path) =>
    {
        // Unqualified t resolves to temp.t first on the transaction's connection; temp.t has a TEXT key.
        var message = await Refusal(ev, $"""
            BEGIN TRANSACTION;
            EXECUTE db
            BEGIN
                CREATE TEMP TABLE t(id TEXT PRIMARY KEY, v TEXT);
                INSERT INTO temp.t VALUES ('01', 'tmp');
            END
            DELETE FROM {target} WHERE id = 1;
            COMMIT;
            """);
        Assert.Contains(MutationRefused, message);
        AssertTUntouched(path);
    });

    [Fact]
    public async Task Sr1_QualifiedMainTarget_BesideATemporaryShadow_IsRefused() => await WithDb(async (ev, path) =>
    {
        Assert.Contains(MutationRefused, await Refusal(ev, """
            BEGIN TRANSACTION;
            EXECUTE db
            BEGIN
                CREATE TEMP TABLE t(id TEXT PRIMARY KEY, v TEXT);
                INSERT INTO temp.t VALUES ('01', 'tmp');
            END
            DELETE FROM db.main.t WHERE id = 1;
            COMMIT;
            """));
        AssertTUntouched(path);
    });

    // An attached database is visible to the transaction's connection, so its identity counts.
    [Theory]
    [InlineData("id INTEGER PRIMARY KEY", "(1, 'x'), (2, 'y')", "DELETE FROM db.aux.t WHERE id = 1;")]
    [InlineData("id TEXT PRIMARY KEY", "('01', 'x'), ('2', 'y')", "DELETE FROM db.aux.t WHERE id = 1;")]
    [InlineData("id INTEGER PRIMARY KEY", "(1, 'x'), (2, 'y')", "DELETE FROM db.t WHERE id = 1;")] // t in main and aux
    public async Task Sr1_AttachedDatabase_MutationIsRefused(string key, string rows, string delete) => await WithDb(async (ev, path) =>
    {
        var aux = Path.Combine(Path.GetDirectoryName(path)!, "aux.db");
        using (var seed = new SqliteConnection($"Data Source={aux};Pooling=False"))
        {
            seed.Open();
            using var c = seed.CreateCommand();
            c.CommandText = $"CREATE TABLE t({key}, v TEXT); INSERT INTO t VALUES {rows};";
            c.ExecuteNonQuery();
        }
        var script = $"""
            BEGIN TRANSACTION;
            EXECUTE db
            BEGIN
                ATTACH DATABASE '{aux.Replace('\\', '/')}' AS aux;
            END
            {delete}
            COMMIT;
            """;
        Assert.Contains(MutationRefused, await Refusal(ev, script));
        Assert.Equal(2, Rows(aux, "SELECT id FROM t").Count);
        AssertTUntouched(path);
    });

    [Fact]
    public async Task Sr1_Mutation_InWhatIf_IsRefusedTheSameWay() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("SET WHAT_IF ON;"));
        Assert.Contains(MutationRefused, await Refusal(ev, "DELETE FROM db.t WHERE id = 2;"));
        Assert.Contains(MutationRefused, await Refusal(ev, "BEGIN TRANSACTION;\nDELETE FROM db.t WHERE id = 2;\nCOMMIT;"));
        AssertTUntouched(path);
    });

    // ---- SR-2: no whole-table rewrite through __dq_status ----------------------------------------------

    [Theory]
    [InlineData("UPDATE db.q SET __dq_status = 'released' WHERE name = 'a';")]
    [InlineData("UPDATE db.q SET __dq_status = 'released', name = 'fixed' WHERE id = 1;")]
    [InlineData("UPDATE db.q SET __dq_status = 'discarded';")]
    public async Task Sr2_DataQualityStatusUpdate_OnASqliteTable_IsRefused(string sql) => await WithDb(async (ev, path) =>
    {
        var message = await Refusal(ev, sql);
        Assert.Contains($"UPDATE on connection 'db' was not run ({MutationRefused})", message);
        var decision = Assert.Single(Rejections(ev));
        Assert.Equal("update.sqlite-profile", decision.OperatorId);
        Assert.Equal("none", decision.Attributes["fallbackDestination"]);
        AssertQUntouched(path);
        AssertTUntouched(path);
    });

    [Fact]
    public async Task Sr2_WhatIf_RefusesTheSameStatement() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("SET WHAT_IF ON;"));
        var message = await Refusal(ev, "UPDATE db.q SET __dq_status = 'released' WHERE name = 'a';");
        Assert.Contains(MutationRefused, message);
        AssertQUntouched(path);
    });

    [Fact]
    public async Task Sr2_DataQualityStatusUpdate_OnATemporaryTable_StillWorks() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("SELECT id, name, __dq_status INTO #q FROM db.q;"));
        await ev.Evaluate(Parse("UPDATE #q SET __dq_status = 'released' WHERE name = 'a';"));
        await ev.Evaluate(Parse("SELECT id, __dq_status FROM #q ORDER BY id;"));
        Assert.Equal(new[] { "released", "quarantined", "released" },
            ev.LastResult!.Rows.Select(r => Convert.ToString(r["__dq_status"])!));
        Assert.Empty(Rejections(ev));
        AssertQUntouched(path);
    });

    [Fact]
    public async Task Sr2_RefusalMessage_CarriesNoNamesOrValues() => await WithDb(async (ev, _) =>
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(
            "UPDATE db.q SET __dq_status = 'released', name = 'confidential-marker' WHERE name = 'a';")));
        foreach (var marker in new[] { "confidential-marker", "name", "__dq_status", "released", " q " })
            Assert.DoesNotContain(marker, error!.Message);
    });

    // ---- SR-3: predicate positions ------------------------------------------------------------------

    [Theory]
    [InlineData("DELETE FROM db.p WHERE flag;", "DELETE")]
    [InlineData("UPDATE db.p SET note = 'hit' WHERE flag;", "UPDATE")]
    [InlineData("DELETE FROM db.p WHERE NOT flag;", "DELETE")]
    [InlineData("DELETE FROM db.p WHERE note IS NULL AND flag;", "DELETE")]
    [InlineData("UPDATE db.p SET note = 'hit' WHERE flag OR note = 'x';", "UPDATE")]
    [InlineData("DELETE FROM db.p WHERE (note = 'x' OR flag) AND note IS NULL;", "DELETE")]
    [InlineData("DELETE FROM db.p WHERE 'true';", "DELETE")]
    [InlineData("UPDATE db.p SET note = 'hit' WHERE '2abc';", "UPDATE")]
    [InlineData("DELETE FROM db.p WHERE @f;", "DELETE")]
    [InlineData("UPDATE db.p SET note = CASE WHEN flag THEN 'y' ELSE 'n' END WHERE note IS NULL;", "UPDATE")]
    [InlineData("DELETE FROM db.p WHERE CASE WHEN flag THEN 'x' END = 'x';", "DELETE")]
    [InlineData("DELETE FROM db.p WHERE EXISTS (SELECT 1 FROM db.t WHERE v);", "DELETE")]
    [InlineData("DELETE FROM db.p WHERE 1;", "DELETE")]
    [InlineData("DELETE FROM db.p WHERE flag LIKE 1;", "DELETE")]
    public async Task Sr3_NonBooleanPredicate_IsRefused_BeforeAnyChange(string sql, string kind) => await WithDb(async (ev, path) =>
    {
        ev.VarContext.DeclareVariable("@f", "1");
        var message = await Refusal(ev, sql);
        Assert.Contains($"{kind} on connection 'db' was not run ({MutationRefused})", message);
        Assert.Single(Rejections(ev));
        AssertPUntouched(path);
    });

    [Fact]
    public async Task Sr3_EngineAndSqlite_SelectDifferentRowsForABarePredicate() => await WithDb(async (ev, _) =>
    {
        // ETL-SQL's own semantics over a local copy: Convert.ToBoolean, failure is false.
        await ev.Evaluate(Parse("SELECT id, flag INTO #p FROM db.p;"));
        await ev.Evaluate(Parse("SELECT id FROM #p WHERE flag ORDER BY id;"));
        Assert.Equal(new[] { "1", "7" }, ev.LastResult!.Rows.Select(r => Convert.ToString(r["id"])!));

        // SQLite's own semantics, explicitly requested: numeric conversion of the text.
        await ev.Evaluate(Parse("EXECUTE db\nBEGIN\n    SELECT id FROM p WHERE flag ORDER BY id;\nEND"));
        Assert.Equal(new[] { "2", "8" }, ev.LastResult!.Rows.Select(r => Convert.ToString(r["id"])!));
    });

    [Fact]
    public async Task Sr3_NullAndBooleanLiteralConditions_AreRefused() => await WithDb(async (ev, path) =>
    {
        foreach (var sql in new[]
        {
            "DELETE FROM db.p WHERE NULL;",
            "DELETE FROM db.p WHERE FALSE OR NOT (flag IS NOT NULL);",
            "UPDATE db.p SET note = 'all' WHERE TRUE AND NOT (flag IS NULL);",
        })
            Assert.Contains(MutationRefused, await Refusal(ev, sql));
        AssertPUntouched(path);
    });

    // A bare value as a SELECT condition runs in the engine (every SQLite read does, amendment 11) and
    // returns the engine's rows.
    [Fact]
    public async Task Sr3_SelectPredicates_FollowThePredicateRule() => await WithDb(async (ev, _) =>
    {
        await ev.Evaluate(Parse("SELECT id INTO #hits FROM db.p WHERE flag;"));
        Assert.DoesNotContain(ev.Telemetry.PlanDecisions, d => d.CandidatePath == "SqlPushdown" && d.Outcome == PlanDecisionOutcome.Accepted);
        await ev.Evaluate(Parse("SELECT id FROM #hits ORDER BY id;"));
        Assert.Equal(new[] { "1", "7" }, ev.LastResult!.Rows.Select(r => Convert.ToString(r["id"])!));
    });

    [Fact]
    public async Task Sr3_KeyPredicates_AreRefused() => await WithDb(async (ev, path) =>
    {
        // Amendment 10 ran these natively inside a transaction; amendment 11 refuses them.
        Assert.Contains(MutationRefused, await Refusal(ev, """
            BEGIN TRANSACTION;
            UPDATE db.p SET note = 'n' WHERE flag IS NULL;
            UPDATE db.p SET note = 'y' WHERE id = 6 OR (id = 3 AND note IS NULL);
            DELETE FROM db.p WHERE NOT (id <> 1);
            DELETE FROM db.p WHERE id IN (99, 100) OR id BETWEEN 100 AND 200;
            COMMIT;
            """));
        AssertPUntouched(path);
    });

    [Fact]
    public async Task Sr3_ExplicitNativeExecute_KeepsSqliteSemantics() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("EXECUTE db\nBEGIN\n    DELETE FROM p WHERE flag;\nEND"));
        Assert.Empty(Rejections(ev));
        Assert.Equal(new[] { "1", "3", "4", "5", "6", "7" }, Rows(path, "SELECT id FROM p ORDER BY id"));
    });

    [Fact]
    public async Task Sr3_PredicateRefusal_CarriesNoValues() => await WithDb(async (ev, _) =>
    {
        ev.VarContext.DeclareVariable("@f", "secret-flag-value");
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("UPDATE db.p SET note = 'confidential-marker' WHERE @f;")));
        foreach (var marker in new[] { "confidential-marker", "secret-flag-value", "note", "flag" })
            Assert.DoesNotContain(marker, error!.Message);
    });
}
