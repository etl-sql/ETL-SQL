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
/// GitHub #188, contract amendment 8, adapted to amendment 11 (the minimal SQLite profile): every
/// UPDATE and DELETE on SQLite is refused before anything is written (no trigger, no cascade, no
/// assignment), WHAT_IF and transactions included; explicit EXECUTE runs SQLite's own. Every read,
/// TOP and LIMIT included, runs in the engine. The mutations amendment 8 ran natively, and the ones it
/// refused for a stated reason, are all kept as inputs.
///
/// <para>Expected states are written out by hand from the engine's rules (numeric comparison of
/// number-like text, exact decimals) over the synthetic fixture below, not taken from a run.</para>
/// </summary>
public sealed class SqliteMutationSemanticGuardTests
{
    // id: code, amount_dec (TEXT), qty (INTEGER affinity, mixed storage), lim (TEXT)
    // 1 ALPHA '123456789012.3456' 10 '50' | 2 BRAVO '19.9950' 5.5 '100' | 3 CHARLIE '9.5' '5,000' '9'
    // 4 DELTA '100' NULL '1000' | 5 ECHO '100.01' 20000 '99' | 6 FOXTROT '1000' 9000.5 '200'
    // 7 GOLF '50' 7 '5' | 8 HOTEL '150.25' -3 '150.25'
    private static readonly int[] AllIds = { 1, 2, 3, 4, 5, 6, 7, 8 };

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithDb(Func<Evaluator, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-gh188m-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "m.db");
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

    private static void Seed(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE acct(id INTEGER PRIMARY KEY, code TEXT, amount_dec TEXT, qty INTEGER, lim TEXT, note TEXT);
            INSERT INTO acct(id, code, amount_dec, qty, lim) VALUES
              (1, 'ALPHA', '123456789012.3456', 10, '50'), (2, 'BRAVO', '19.9950', 5.5, '100'),
              (3, 'CHARLIE', '9.5', '5,000', '9'), (4, 'DELTA', '100', NULL, '1000'),
              (5, 'ECHO', '100.01', 20000, '99'), (6, 'FOXTROT', '1000', 9000.5, '200'),
              (7, 'GOLF', '50', 7, '5'), (8, 'HOTEL', '150.25', -3, '150.25');
            CREATE TABLE ledger(lid INTEGER PRIMARY KEY, acct_id INTEGER REFERENCES acct(id) ON DELETE CASCADE);
            INSERT INTO ledger SELECT 100 + id, id FROM acct;
            CREATE TABLE audit(seq INTEGER PRIMARY KEY AUTOINCREMENT, op TEXT, id INTEGER);
            CREATE TRIGGER acct_u AFTER UPDATE ON acct BEGIN INSERT INTO audit(op, id) VALUES ('U', new.id); END;
            CREATE TRIGGER acct_d AFTER DELETE ON acct BEGIN INSERT INTO audit(op, id) VALUES ('D', old.id); END;
            CREATE TRIGGER acct_i AFTER INSERT ON acct BEGIN INSERT INTO audit(op, id) VALUES ('I', new.id); END;
            CREATE VIEW vacct AS SELECT id, code FROM acct;
            CREATE TABLE sk(k INTEGER, v TEXT) STRICT;
            INSERT INTO sk VALUES (1, 'a'), (5, 'b'), (6, 'c'), (NULL, 'd'), (9223372036854775807, 'e'), (-2, 'f');
            CREATE TABLE big(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO big VALUES (9007199254740992, 'p53'), (9007199254740993, 'p53+1'), (9223372036854775807, 'max');
            CREATE TABLE kdesc(id INTEGER PRIMARY KEY DESC, v TEXT);
            CREATE TABLE kint(id INT PRIMARY KEY, v TEXT);
            CREATE TABLE kwr(id INTEGER PRIMARY KEY, v TEXT) WITHOUT ROWID;
            CREATE TABLE kcomp(id INTEGER, b INTEGER, v TEXT, PRIMARY KEY(id, b));
            CREATE TABLE kquoted("KeyCol" INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO kdesc VALUES (1, 'x'), (2, 'y');
            INSERT INTO kint VALUES (1, 'x'), (2, 'y');
            INSERT INTO kwr VALUES (1, 'x'), (2, 'y');
            INSERT INTO kcomp VALUES (1, 1, 'x'), (2, 1, 'y');
            INSERT INTO kquoted VALUES (1, 'x'), (2, 'y');
            CREATE TABLE dest(a TEXT, b TEXT);
            """;
        command.ExecuteNonQuery();
    }

    // ---- reading state directly from the file (not through ETL-SQL) -----------------------------

    private sealed record Snapshot(
        Dictionary<long, (string? NoteType, object? Note, string? QtyType, object? Qty)> Acct,
        List<long> LedgerParents,
        List<(string Op, long Id)> Audit);

    private static Snapshot Read(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        connection.Open();
        var acct = new Dictionary<long, (string?, object?, string?, object?)>();
        using (var c = connection.CreateCommand())
        {
            c.CommandText = "SELECT id, typeof(note), note, typeof(qty), qty FROM acct ORDER BY id";
            using var r = c.ExecuteReader();
            while (r.Read())
                acct[r.GetInt64(0)] = (r.GetString(1), r.IsDBNull(2) ? null : r.GetValue(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetValue(4));
        }
        var ledger = new List<long>();
        using (var c = connection.CreateCommand())
        {
            c.CommandText = "SELECT acct_id FROM ledger ORDER BY acct_id";
            using var r = c.ExecuteReader();
            while (r.Read()) ledger.Add(r.GetInt64(0));
        }
        var audit = new List<(string, long)>();
        using (var c = connection.CreateCommand())
        {
            c.CommandText = "SELECT op, id FROM audit ORDER BY seq";
            using var r = c.ExecuteReader();
            while (r.Read()) audit.Add((r.GetString(0), r.GetInt64(1)));
        }
        return new Snapshot(acct, ledger, audit);
    }

    private static List<string> Values(string path, string table, string key = "rowid")
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var c = connection.CreateCommand();
        c.CommandText = $"SELECT v FROM {table} ORDER BY {key}";
        using var r = c.ExecuteReader();
        var values = new List<string>();
        while (r.Read()) values.Add(r.GetString(0));
        return values;
    }

    /// <summary>The fixture exactly as seeded: no note set, every child, no trigger event.</summary>
    private static void AssertUntouched(string path)
    {
        var s = Read(path);
        Assert.Equal(AllIds.Select(i => (long)i), s.Acct.Keys);
        Assert.All(s.Acct.Values, row => Assert.Null(row.Note));
        Assert.Equal(AllIds.Select(i => (long)i), s.LedgerParents);
        Assert.Empty(s.Audit);
    }

    private static List<PlanDecision> Decisions(Evaluator ev) =>
        ev.Telemetry.PlanDecisions.Where(d => d.CandidatePath == "SqlPushdown").ToList();

    private const string MutationRefused = "ETLSQL-SQLITE-PROFILE-Mutation";

    private static async Task AssertRefused(Evaluator ev, string sql, string kind)
    {
        var earlier = Decisions(ev).Count;
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(sql)));
        Assert.NotNull(error);
        var message = error!.ToString();
        Assert.Contains($"{kind} on connection 'db' was not run ({MutationRefused})", message);
        Assert.Contains("EXECUTE db BEGIN ... END", message);
        var decision = Assert.Single(Decisions(ev).Skip(earlier));
        Assert.Equal(PlanDecisionOutcome.Rejected, decision.Outcome);
        Assert.Equal(PlanDecisionReasonCodes.SemanticGuard, decision.ReasonCode);
        Assert.Equal($"{kind.ToLowerInvariant()}.sqlite-profile", decision.OperatorId);
        Assert.Equal(MutationRefused, decision.Attributes["diagnosticCode"]);
        Assert.Equal("none", decision.Attributes["fallbackDestination"]);
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
    }

    // Reads are never offered to SQLite: no pushdown decision at all.
    private static void AssertEngine(Evaluator ev) =>
        Assert.DoesNotContain(Decisions(ev), d => d.Outcome == PlanDecisionOutcome.Accepted);

    // ---- C-1: refused before any effect ----------------------------------------------------------

    [Theory]
    [InlineData("UPDATE db.acct SET note = 'hit' WHERE amount_dec > 100;", "UPDATE")]
    [InlineData("DELETE FROM db.acct WHERE amount_dec > 100;", "DELETE")]
    [InlineData("UPDATE db.acct SET note = 'big' WHERE qty > 9000;", "UPDATE")]
    [InlineData("DELETE FROM db.acct WHERE qty > 9000;", "DELETE")]
    [InlineData("UPDATE db.acct SET note = 'over' WHERE amount_dec > lim;", "UPDATE")]
    [InlineData("DELETE FROM db.acct WHERE amount_dec > lim;", "DELETE")]
    [InlineData("DELETE FROM db.acct WHERE code = 'GOLF' OR amount_dec > 100;", "DELETE")]
    [InlineData("DELETE FROM db.acct WHERE code = 'SYN7';", "DELETE")]
    [InlineData("DELETE FROM db.acct WHERE amount_dec = 19.995;", "DELETE")]
    public async Task PredicateMutation_IsRefused_WithNoTriggerCascadeOrChange(string sql, string kind)
        => await WithDb(async (ev, path) =>
        {
            await AssertRefused(ev, sql, kind);
            AssertUntouched(path);
        });

    // Amendment 8 refused each SET value for its own reason; amendment 11 refuses the statement.
    [Theory]
    [InlineData("CAST(amount_dec AS DECIMAL(18,4))")]
    [InlineData("amount_dec * 2")]
    [InlineData("qty / 2")]
    [InlineData("7 / 2")]
    [InlineData("5 + 3")]
    [InlineData("id / 0")]
    [InlineData("ROUND(amount_dec, 2)")]
    [InlineData("ABS(qty)")]
    [InlineData("12.5")]
    [InlineData("code || 5")]
    [InlineData("UPPER(5)")]
    [InlineData("UPPER(code)")]
    [InlineData("9007199254740993")]
    [InlineData("CASE WHEN code = 'ALPHA' THEN CAST(amount_dec AS DECIMAL(18,4)) ELSE 'x' END")]
    [InlineData("COALESCE(note, qty * 1)")]
    public async Task SetValue_IsRefused_BeforeAnyAssignment(string value)
        => await WithDb(async (ev, path) =>
        {
            await AssertRefused(ev, $"UPDATE db.acct SET note = {value} WHERE id = 1;", "UPDATE");
            AssertUntouched(path);
        });

    [Fact]
    public async Task SubqueryInSet_IsRefused() => await WithDb(async (ev, path) =>
    {
        await AssertRefused(ev, "UPDATE db.acct SET note = (SELECT MAX(amount_dec) FROM db.acct) WHERE id = 1;", "UPDATE");
        AssertUntouched(path);
    });

    [Fact]
    public async Task FractionalVariable_InTheCondition_IsRefused() => await WithDb(async (ev, path) =>
    {
        ev.VarContext.DeclareVariable("@limit", 100.5m);
        await AssertRefused(ev, "DELETE FROM db.acct WHERE id > @limit;", "DELETE");
        AssertUntouched(path);
    });

    [Fact]
    public async Task IntegerBeyondTwoPow53_IsRefused_EvenAgainstARowidKey() => await WithDb(async (ev, path) =>
    {
        // Bound as TEXT '9007199254740993.0', SQLite reads 9007199254740992.0 and would delete both
        // rows above 2^53 - 1 instead of only 'max'.
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("DELETE FROM db.big WHERE id > 9007199254740993;")));
        Assert.Contains(MutationRefused, error!.ToString());
        Assert.Equal(new[] { "p53", "p53+1", "max" }, Values(path, "big", "id"));
    });

    [Fact]
    public async Task UpdateFrom_IsRefused() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("SELECT 'ALPHA' AS code INTO #k;"));
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(
            "UPDATE db.acct SET note = 'x' FROM #k k WHERE db.acct.code = k.code;")));
        Assert.NotNull(error);
        AssertUntouched(path);
    });

    [Fact]
    public async Task WhatIf_RefusesTheSameStatement_AndChangesNothing() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("SET WHAT_IF ON;"));
        await AssertRefused(ev, "DELETE FROM db.acct WHERE amount_dec > 100;", "DELETE");
        Assert.Contains(MutationRefused, (await Record.ExceptionAsync(() => ev.Evaluate(Parse("UPDATE db.acct SET note = 'tag' WHERE note IS NULL;"))))!.Message);
        AssertUntouched(path);
    });

    [Fact]
    public async Task RefusalInsideATransaction_KeepsTransactionSemantics() => await WithDb(async (ev, path) =>
    {
        // A transaction lives within one script: AutoRollbackOnFinish closes any left open.
        const string body = """
            DECLARE @open INT = -1;
            BEGIN TRANSACTION;
            INSERT INTO db.dest VALUES ('tx', 'tx');
            BEGIN TRY
                DELETE FROM db.acct WHERE amount_dec > 100;
            END TRY
            BEGIN CATCH
                SET @open = @@TRANCOUNT;
            END CATCH;
            """;

        // ROLLBACK also restores variables, so @open is checked after the COMMIT run below.
        await ev.Evaluate(Parse(body + "\nROLLBACK;"));
        AssertUntouched(path);
        Assert.Empty(ReadDest(path));

        // Uncaught, the refusal ends the script and the open transaction is rolled back as for any error.
        Assert.NotNull(await Record.ExceptionAsync(() => ev.Evaluate(Parse(
            "BEGIN TRANSACTION;\nINSERT INTO db.dest VALUES ('tx', 'tx');\nDELETE FROM db.acct WHERE amount_dec > 100;\nCOMMIT;"))));
        AssertUntouched(path);
        Assert.Empty(ReadDest(path));

        await ev.Evaluate(Parse(body + "\nCOMMIT;"));
        Assert.Equal(1, Convert.ToInt32(ev.VarContext.GetVariable("@open")));
        AssertUntouched(path);
        Assert.Equal(new[] { "tx" }, ReadDest(path));
    });

    [Fact]
    public async Task Refusal_IsCatchable_LikeAnyStatementError() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("""
            DECLARE @msg VARCHAR(4000) = '';
            BEGIN TRY
                DELETE FROM db.acct WHERE amount_dec > 100;
            END TRY
            BEGIN CATCH
                SET @msg = ERROR_MESSAGE();
            END CATCH;
            """));
        Assert.Contains(MutationRefused, Convert.ToString(ev.VarContext.GetVariable("@msg")));
        AssertUntouched(path);
    });

    [Fact]
    public async Task RefusalMessage_CarriesNoQueryTextOrValues() => await WithDb(async (ev, _) =>
    {
        ev.VarContext.DeclareVariable("@secret", 4242.4242m);
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(
            "UPDATE db.acct SET note = 'confidential-marker' WHERE amount_dec > @secret;")));
        var message = error!.Message;
        foreach (var marker in new[] { "confidential-marker", "4242", "amount_dec", "acct", "note" })
            Assert.DoesNotContain(marker, message);
        var decision = Assert.Single(Decisions(ev));
        Assert.DoesNotContain(decision.Attributes.Values.Concat(new[] { decision.Message }), v => v.Contains("4242") || v.Contains("confidential"));
    });

    // ---- C-1: safe mutations stay native and correct --------------------------------------------

    [Fact]
    public async Task KeyMutations_AreRefused_WithNoTriggerCascadeOrChange() => await WithDb(async (ev, path) =>
    {
        // Amendment 8 ran these natively (rows chosen by the rowid key). Amendment 11 refuses each.
        foreach (var (sql, kind) in new[]
        {
            ("UPDATE db.acct SET note = 'tag' WHERE id = 2;", "UPDATE"),
            ("UPDATE db.acct SET qty = 42 WHERE id = 3;", "UPDATE"),
            ("UPDATE db.acct SET note = code WHERE id = 4;", "UPDATE"),
            ("UPDATE db.acct SET note = 'DELTA' WHERE qty IS NULL AND id = 4;", "UPDATE"),
            ("DELETE FROM db.acct WHERE id IN (7, 8);", "DELETE"),
            ("DELETE FROM db.acct WHERE id > 5 AND id < 7;", "DELETE"),
        })
        {
            foreach (var script in new[] { sql, $"BEGIN TRANSACTION;\nINSERT INTO db.dest VALUES ('o', 'o');\n{sql}\nCOMMIT;" })
            {
                await AssertRefused(ev, script, kind);
            }
        }
        AssertUntouched(path);
        Assert.Empty(ReadDest(path));
    });

    [Fact]
    public async Task StrictIntegerPredicates_AreRefused() => await WithDb(async (ev, path) =>
    {
        var before = Values(path, "sk");
        await AssertRefused(ev, "BEGIN TRANSACTION;\nDELETE FROM db.sk WHERE k > 5;\nCOMMIT;", "DELETE");
        await AssertRefused(ev, "BEGIN TRANSACTION;\nUPDATE db.sk SET v = 'z' WHERE k = -2;\nCOMMIT;", "UPDATE");
        Assert.Equal(before, Values(path, "sk"));
    });

    [Fact]
    public async Task ExplicitNativeExecute_KeepsSqliteSemantics_AndIsNotGuarded() => await WithDb(async (ev, path) =>
    {
        // Intentional SQLite semantics: TEXT compared with 100 as text, so every row but '100'.
        await ev.Evaluate(Parse("EXECUTE db\nBEGIN\n    DELETE FROM acct WHERE amount_dec > 100;\nEND"));
        Assert.Empty(Decisions(ev));
        var s = Read(path);
        Assert.Equal(new long[] { 4 }, s.Acct.Keys);
        Assert.Equal(new long[] { 4 }, s.LedgerParents);
    });

    // ---- C-3: rowid-alias proof --------------------------------------------------------------------

    [Fact]
    public async Task RowidAliasKey_ReadRunsInTheEngine_AndItsUpdateIsRefused() => await WithDb(async (ev, path) =>
    {
        var rows = await Run(ev, "BEGIN TRANSACTION;\nINSERT INTO db.dest VALUES ('o', 'o');\n"
            + "SELECT code FROM db.acct WHERE id >= 7 ORDER BY id;\nROLLBACK;");
        Assert.Equal(new[] { "GOLF", "HOTEL" }, rows);
        AssertEngine(ev);
        await AssertRefused(ev, "BEGIN TRANSACTION;\nUPDATE db.kquoted SET v = 'z' WHERE keycol = 2;\nCOMMIT;", "UPDATE");
        Assert.Equal(new[] { "x", "y" }, Values(path, "kquoted"));
    });

    [Theory]
    [InlineData("kdesc")]
    [InlineData("kint")]
    [InlineData("kwr")]
    [InlineData("kcomp")]
    public async Task MisleadingPrimaryKeys_MutationIsRefused(string table) => await WithDb(async (ev, path) =>
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse($"BEGIN TRANSACTION;\nDELETE FROM db.{table} WHERE id = 1;\nCOMMIT;")));
        Assert.Contains(MutationRefused, error!.ToString());
        Assert.Equal(new[] { "x", "y" }, Values(path, table, "id"));
    });

    [Fact]
    public async Task OrdinaryIntegerColumnBesideARowidKey_MutationIsRefused() => await WithDb(async (ev, path) =>
    {
        await AssertRefused(ev, "BEGIN TRANSACTION;\nUPDATE db.acct SET note = 'q' WHERE qty = 7;\nCOMMIT;", "UPDATE");
        AssertUntouched(path);
    });

    [Fact]
    public async Task ViewColumn_ReadRunsInTheEngine() => await WithDb(async (ev, _) =>
    {
        var rows = await Run(ev, "SELECT code FROM db.vacct WHERE id = 7;");
        Assert.Equal(new[] { "GOLF" }, rows);
        AssertEngine(ev);
    });

    [Fact]
    public async Task RowidKeyAgainstNumberLikeText_MutationIsRefused() => await WithDb(async (ev, path) =>
    {
        await AssertRefused(ev, "BEGIN TRANSACTION;\nDELETE FROM db.acct WHERE id = '5,000';\nCOMMIT;", "DELETE");
        AssertUntouched(path);
    });

    // ---- parameter coercion on SELECT (unsafe in d135714ba) -------------------------------------

    [Fact]
    public async Task StrictIntegerEqualToInt64Max_RunsInTheEngine_AndFindsTheRow() => await WithDb(async (ev, _) =>
    {
        var rows = await Run(ev, "SELECT v FROM db.sk WHERE k = 9223372036854775807;");
        Assert.Equal(new[] { "e" }, rows);
        AssertEngine(ev);
    });

    [Fact]
    public async Task IntegerAtTwoPow53_RunsInTheEngine() => await WithDb(async (ev, _) =>
    {
        var rows = await Run(ev, "BEGIN TRANSACTION;\nINSERT INTO db.dest VALUES ('o', 'o');\n"
            + "SELECT v FROM db.big WHERE id = 9007199254740992;\nROLLBACK;");
        Assert.Equal(new[] { "p53" }, rows);
        AssertEngine(ev);
    });

    [Fact]
    public async Task NumberConcatenatedAsText_RunsInTheEngine() => await WithDb(async (ev, _) =>
    {
        var rows = await Run(ev, "SELECT code || 5 AS c FROM db.acct WHERE id = 1;");
        Assert.Equal(new[] { "ALPHA5" }, rows);
    });

    // ---- C-2: TOP -----------------------------------------------------------------------------------

    [Theory]
    [InlineData("SELECT TOP 2 code FROM db.acct ORDER BY id;", new[] { "ALPHA", "BRAVO" })]
    [InlineData("SELECT TOP 1 v FROM db.sk WHERE k > 0 ORDER BY k;", new[] { "a" })]
    [InlineData("SELECT TOP 2 code FROM db.acct WHERE id > 2 ORDER BY id DESC;", new[] { "HOTEL", "GOLF" })]
    [InlineData("SELECT TOP 2 code FROM db.acct WHERE amount_dec > 100 ORDER BY id;", new[] { "ALPHA", "ECHO" })]
    [InlineData("SELECT TOP 3 v FROM db.sk ORDER BY k;", new[] { "d", "f", "a" })]
    public async Task Top_RunsInTheEngine_WithTheRightRows(string sql, string[] expected) => await WithDb(async (ev, _) =>
    {
        var rows = await Run(ev, sql);
        Assert.Equal(expected, rows);
        AssertEngine(ev);
    });

    [Fact]
    public async Task VariableTop_AndTopInto_RunInTheEngine() => await WithDb(async (ev, path) =>
    {
        ev.VarContext.DeclareVariable("@n", 2m);
        var rows = await Run(ev, "SELECT TOP (@n) code FROM db.acct ORDER BY id;");
        Assert.Equal(new[] { "ALPHA", "BRAVO" }, rows);
        await ev.Evaluate(Parse("SELECT TOP 1 v INTO #t FROM db.sk WHERE k > 1 ORDER BY k;"));
        await ev.Evaluate(Parse("SELECT v FROM #t;"));
        Assert.Equal(new[] { "b" }, ev.LastResult!.Rows.Select(r => Convert.ToString(r["v"])!));
        // Amendment 11 §5: outside a transaction the engine's rows are appended by the connector in a
        // transaction of its own (amendment 10 refused this); the temporary-table route writes the same.
        await ev.Evaluate(Parse("INSERT INTO db.dest SELECT TOP 1 code, code FROM db.acct ORDER BY id;"));
        Assert.Equal(new[] { "ALPHA" }, ReadDest(path));
        await ev.Evaluate(Parse("SELECT TOP 1 code AS a, code AS b INTO #first FROM db.acct ORDER BY id;\nINSERT INTO db.dest SELECT a, b FROM #first;"));
        Assert.Equal(new[] { "ALPHA", "ALPHA" }, ReadDest(path));
    });

    [Fact]
    public async Task LimitOnAKey_RunsInTheEngine() => await WithDb(async (ev, _) =>
    {
        var rows = await Run(ev, "BEGIN TRANSACTION;\nINSERT INTO db.dest VALUES ('o', 'o');\n"
            + "SELECT code FROM db.acct ORDER BY id LIMIT 2;\nROLLBACK;");
        Assert.Equal(new[] { "ALPHA", "BRAVO" }, rows);
        AssertEngine(ev);
    });

    private static List<string> ReadDest(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var c = connection.CreateCommand();
        c.CommandText = "SELECT a FROM dest ORDER BY rowid";
        using var r = c.ExecuteReader();
        var values = new List<string>();
        while (r.Read()) values.Add(r.GetString(0));
        return values;
    }

    private static async Task<List<string>> Run(Evaluator ev, string sql)
    {
        await ev.Evaluate(Parse(sql));
        var table = ev.LastResult!;
        return table.Rows.Select(r => Convert.ToString(r[table.ColumnNames[0]])!).ToList();
    }
}
