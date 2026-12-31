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
/// GitHub #188, contract amendment 11 §9: the minimal SQLite execution profile, route by route.
///
/// <para>Route assertions do not rest on telemetry alone. The fixture's column <c>n.v</c> holds the
/// text '9', '10' and '100': ETL-SQL compares number-like text as numbers, so <c>v &gt; 9</c> selects
/// rows 2 and 3, while SQLite applies the column's TEXT affinity, compares '9', '10' and '100' with '9'
/// as text and selects none. A
/// result of 2 and 3 therefore shows the engine evaluated the query, wherever it entered.</para>
///
/// <para>Expected rows are written out by hand from ETL-SQL's semantics, or (for conflict and trigger
/// behaviour) from SQLite's documented semantics for the table as declared. Fixtures are synthetic.</para>
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class SqliteMinimalProfileTests
{
    private const string Profile = "ETLSQL-SQLITE-PROFILE-";

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithDb(Func<Evaluator, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-gh188p-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "p.db");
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

    // n       number-like text: the engine/SQLite discriminator.
    // dst     a persistent destination with one sentinel row (99).
    // src     text '1' to '4', then 'x' (CAST to INT fails on the fifth row).
    // uq      a UNIQUE ON CONFLICT FAIL column already holding 'c'.
    // trg     a trigger that RAISE(FAIL)s on id 3;  ign  a trigger that RAISE(IGNORE)s id 2.
    // iv      a column v and a different column " v";  "aux.y"  a main table whose name has a dot.
    // many    200 rows, for cancellation part way.
    private static void Seed(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var c = connection.CreateCommand();
        c.CommandText = """
            CREATE TABLE n(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO n VALUES (1, '9'), (2, '10'), (3, '100');
            CREATE TABLE dst(id INTEGER);
            INSERT INTO dst VALUES (99);
            CREATE TABLE src(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO src VALUES (1, '1'), (2, '2'), (3, '3'), (4, '4'), (5, 'x');
            CREATE TABLE uq(id INTEGER PRIMARY KEY, k TEXT UNIQUE ON CONFLICT FAIL);
            INSERT INTO uq VALUES (50, 'c');
            CREATE TABLE trg(id INTEGER);
            CREATE TRIGGER trg_fail BEFORE INSERT ON trg WHEN new.id = 3 BEGIN SELECT RAISE(FAIL, 'three'); END;
            CREATE TABLE ign(id INTEGER);
            CREATE TRIGGER ign_two BEFORE INSERT ON ign WHEN new.id = 2 BEGIN SELECT RAISE(IGNORE); END;
            CREATE TABLE iv(id INTEGER PRIMARY KEY, v TEXT, " v" TEXT);
            CREATE TABLE "aux.y"(id INTEGER PRIMARY KEY, v TEXT);
            INSERT INTO "aux.y" VALUES (1, 'm');
            CREATE TABLE many(id INTEGER PRIMARY KEY);
            WITH RECURSIVE r(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM r WHERE i < 200) INSERT INTO many SELECT i FROM r;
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

    private static List<string> Ids(Evaluator ev) =>
        ev.LastResult!.Rows.Select(r => Convert.ToString(r[ev.LastResult.ColumnNames[0]], System.Globalization.CultureInfo.InvariantCulture)!).ToList();

    // A declined candidate on a remote source still records the generic fallback; none may be accepted.
    private static List<PlanDecision> NativeAccepted(Evaluator ev) =>
        ev.Telemetry.PlanDecisions.Where(d => d.CandidatePath == "SqlPushdown" && d.Outcome == PlanDecisionOutcome.Accepted).ToList();

    private static async Task<string> Refused(Evaluator ev, string script, string rule)
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(script)));
        Assert.NotNull(error);
        Assert.Contains(Profile + rule, error!.Message);
        if (ev.TranCount > 0) await ev.Evaluate(Parse("ROLLBACK;"));
        ev.IsWhatIf = false;
        return error.Message;
    }

    private static readonly string[] Dst = { "99" };
    private static List<string> DstRows(string path) => Rows(path, "SELECT id FROM dst ORDER BY id");

    // ---- automatic native execution is off at every entry point ----------------------------------------

    [Theory]
    [InlineData("SELECT id FROM db.n WHERE v > 9 ORDER BY id;")]
    [InlineData("SELECT id INTO #r FROM db.n WHERE v > 9;\nSELECT id FROM #r ORDER BY id;")]
    [InlineData("SELECT id INTO #r FROM db.n WHERE 1 = 0;\nINSERT INTO #r SELECT id FROM db.n WHERE v > 9;\nSELECT id FROM #r ORDER BY id;")]
    [InlineData("SELECT id INTO #r FROM db.n WHERE 1 = 0;\nFOREACH @x IN (SELECT id FROM db.n WHERE v > 9 ORDER BY id) BEGIN INSERT INTO #r VALUES (@x.id); END;\nSELECT id FROM #r ORDER BY id;")]
    [InlineData("SET FOREACH_PAGE_SIZE = 1;\nSELECT id INTO #r FROM db.n WHERE 1 = 0;\nFOREACH @x IN (SELECT id FROM db.n WHERE v > 9 ORDER BY id) BEGIN INSERT INTO #r VALUES (@x.id); END;\nSELECT id FROM #r ORDER BY id;")]
    [InlineData("SELECT 2 AS id INTO #k;\nINSERT INTO #k VALUES (3);\nSELECT n.id FROM #k k JOIN db.n n ON k.id = n.id WHERE n.v > 9 ORDER BY n.id;")]
    [InlineData("SELECT id FROM db.n WHERE id IN (SELECT id FROM db.n WHERE v > 9) ORDER BY id;")]
    [InlineData("SELECT a.id FROM db.n a JOIN db.n b ON a.id = b.id WHERE b.v > 9 ORDER BY a.id;")]
    public async Task EveryEntryPoint_RunsInTheEngine_InsideATransactionOrNot(string script) => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse(script));
        Assert.Equal(new[] { "2", "3" }, Ids(ev));
        Assert.Empty(NativeAccepted(ev));

        // Inside a transaction a write has opened (SQLite's connection is then shared).
        await ev.Evaluate(Parse("DROP TABLE IF EXISTS #r; DROP TABLE IF EXISTS #k;\nBEGIN TRANSACTION;\nINSERT INTO db.dst VALUES (5);\n" + script));
        Assert.Equal(new[] { "2", "3" }, Ids(ev));
        await ev.Evaluate(Parse("ROLLBACK;"));
        Assert.Empty(NativeAccepted(ev));
        Assert.Equal(Dst, DstRows(path));
    });

    [Fact]
    public async Task InsertSelect_SameConnection_AppendsTheEngineRows() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("INSERT INTO db.dst SELECT id FROM db.n WHERE v > 9;"));
        Assert.Equal(new[] { "2", "3", "99" }, DstRows(path));
        Assert.Empty(NativeAccepted(ev));
    });

    [Fact]
    public async Task InsertValues_IsEvaluatedByTheEngine_AndWritesTheNamedColumns() => await WithDb(async (ev, path) =>
    {
        // " v" is not v.
        await ev.Evaluate(Parse("INSERT INTO db.iv (id, [ v]) VALUES (1, UPPER('abc'));\nINSERT INTO db.iv (id, v) VALUES (2, 'q');"));
        Assert.Equal(new[] { "1|NULL|ABC", "2|q|NULL" }, Rows(path, "SELECT id, v, \" v\" FROM iv ORDER BY id"));
    });

    // Recorded behaviour, not a goal (handoff to #206): the connector binds an ETL-SQL whole number as
    // the provider does, text '5.0', which a column without numeric affinity keeps. A native INSERT ...
    // SELECT of the literal stored the integer 5 there before amendment 11.
    [Fact]
    public async Task EngineWrite_StoresAWholeNumber_InTheProvidersForm() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("EXECUTE db BEGIN CREATE TABLE w(u, i INTEGER, t TEXT); END\nINSERT INTO db.w (u, i, t) SELECT 5, 5, 5 FROM db.n WHERE id = 1;"));
        Assert.Equal(new[] { "text|5.0|integer|5|text|5.0" }, Rows(path, "SELECT typeof(u), u, typeof(i), i, typeof(t), t FROM w"));
        await ev.Evaluate(Parse("SELECT u FROM db.w WHERE u = 5;"));
        Assert.Single(ev.LastResult!.Rows); // ETL-SQL still reads it back as the number 5
    });

    private const string QuarantineTable = "CREATE TABLE db.q (id INT, v INT, __dq_rule VARCHAR(4000), __dq_column VARCHAR(200), __dq_value VARCHAR(4000), "
        + "__dq_reason VARCHAR(4000), __dq_ts DATETIME, __dq_run_id VARCHAR(100), __dq_capture_scope VARCHAR(400), __dq_status VARCHAR(20), "
        + "__dq_row_id VARCHAR(100), __dq_origin_row_id VARCHAR(100));\n";
    private const string Quarantine = "CREATE TABLE #src (id INT, v INT);\nINSERT INTO #src VALUES (1, 10), (2, -5);\nstep1:\n"
        + "INSERT INTO db.clean (id, v) SELECT id, v EXPECT >= 0 ON FAILURE QUARANTINE FROM #src ON FAILURE QUARANTINE TO db.q WITH (RETENTION = '30 DAYS');\n";

    // The table for the refused rows was taken for one that the query reads (#726).
    [Fact]
    public async Task Quarantine_IntoASqliteTable_IsNotARead() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("CREATE TABLE db.clean (id INT, v INT);\n" + QuarantineTable + Quarantine));
        await ev.Evaluate(Parse("SELECT (SELECT COUNT(*) FROM db.clean) AS c, id, __dq_status AS s FROM db.q;"));
        var row = Assert.Single(ev.LastResult!.Rows);
        Assert.Equal("1 2 quarantined", $"{row["c"]:0} {row["id"]:0} {row["s"]}");
    });

    // More refused rows than one write takes, while the source is still being read.
    [Fact]
    public async Task Quarantine_WhileTheSameFileIsRead() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("SET MAX_GENERATE_ROWS = 30000;\nGENERATE 30000 ROWS INTO #g AS (id = 'SEQUENCE(1,1)');\nCREATE TABLE db.bulk (id INT, v INT);\n"
            + "INSERT INTO db.bulk (id, v) SELECT id, -1 FROM #g;\n" + QuarantineTable
            + "step1:\nSELECT id, v EXPECT >= 0 ON FAILURE QUARANTINE INTO #clean FROM db.bulk ON FAILURE QUARANTINE TO db.q;\n"
            + "SELECT COUNT(*) AS c FROM db.q;"));
        Assert.Equal(30000m, Convert.ToDecimal(ev.LastResult!.Rows[0]["c"]));
    });

    [Theory]
    [InlineData("", "The data-quality target db.q does not exist.")]
    [InlineData("CREATE TABLE db.q (id INT, v INT);\n", "The data-quality target db.q lacks the columns __dq_rule, ")]
    public async Task Quarantine_WithoutItsTable_SaysWhichColumnsItNeeds(string setup, string expected) => await WithDb(async (ev, path) =>
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => ev.Evaluate(Parse("CREATE TABLE db.clean (id INT, v INT);\n" + setup + Quarantine)));
        Assert.Contains(expected, error.Message);
        Assert.Contains("with the columns id, v, __dq_rule, __dq_column, ", error.Message);
    });

    [Fact]
    public async Task BasicReadsAndWrites_StillWork() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("SELECT * FROM db.n ORDER BY id;"));
        Assert.Equal(new[] { "1", "2", "3" }, Ids(ev));
        await ev.Evaluate(Parse("SELECT v FROM db.[aux.y];"));
        Assert.Equal(new[] { "m" }, Ids(ev));
        await ev.Evaluate(Parse("INSERT INTO db.[aux.y] (id, v) VALUES (2, 'n');\nTRUNCATE TABLE db.dst;\nINSERT INTO db.dst VALUES (1), (2);"));
        Assert.Equal(new[] { "1|m", "2|n" }, Rows(path, "SELECT id, v FROM \"aux.y\" ORDER BY id"));
        Assert.Equal(new[] { "1", "2" }, DstRows(path));
        await ev.Evaluate(Parse("BEGIN TRANSACTION;\nINSERT INTO db.dst VALUES (3);\nROLLBACK;\nBEGIN TRANSACTION;\nINSERT INTO db.dst VALUES (4);\nCOMMIT;"));
        Assert.Equal(new[] { "1", "2", "4" }, DstRows(path));
    });

    // ---- identity ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("SELECT id FROM db.main.n;")]
    [InlineData("SELECT id FROM db.x.main.n;")]
    [InlineData("INSERT INTO db.main.dst VALUES (1);")]
    [InlineData("INSERT INTO db.main.dst SELECT id FROM db.n;")]
    [InlineData("SELECT 1 AS id INTO db.main.dst;")]
    [InlineData("SELECT n.id FROM db.n n JOIN db.main.n m ON n.id = m.id;")]
    public async Task SchemaOrDatabaseQualifiedName_IsRefused_BeforeAnyEffect(string statement) => await WithDb(async (ev, path) =>
    {
        await Refused(ev, statement, "QualifiedName");
        await Refused(ev, $"SET WHAT_IF ON;\n{statement}", "QualifiedName");
        await Refused(ev, $"BEGIN TRANSACTION;\nINSERT INTO db.dst VALUES (5);\n{statement}\nCOMMIT;", "QualifiedName");
        Assert.Equal(Dst, DstRows(path));
    });

    // ---- persistent destinations ----------------------------------------------------------------------

    [Theory]
    [InlineData("SET BATCHSIZE = 1;\nINSERT INTO db.dst SELECT CAST(v AS INT) FROM db.src;", "SELECT id FROM dst ORDER BY id", "99")]
    [InlineData("INSERT INTO db.uq (id, k) SELECT id, CASE WHEN id = 3 THEN 'c' ELSE v END FROM db.src WHERE id < 5;", "SELECT id, k FROM uq ORDER BY id", "50|c")]
    [InlineData("INSERT INTO db.trg SELECT id FROM db.src WHERE id < 5;", "SELECT id FROM trg ORDER BY id", "")]
    public async Task LateFailure_OutsideATransaction_LeavesTheDestinationAsItWas(string script, string check, string before)
        => await WithDb(async (ev, path) =>
        {
            // A conversion error part way, a column declared UNIQUE ON CONFLICT FAIL, a trigger that
            // RAISE(FAIL)s: each keeps a single statement's earlier rows in SQLite. The connector writes in
            // a transaction of its own and rolls it back, so none of the earlier rows remains.
            Assert.NotNull(await Record.ExceptionAsync(() => ev.Evaluate(Parse(script))));
            Assert.Equal(before.Length == 0 ? Array.Empty<string>() : new[] { before }, Rows(path, check));
        });

    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task RaiseIgnoreTrigger_FailsTheStatement_AndSavesNothing() => await WithDb(async (ev, path) =>
    {
        // The table's own trigger drops row 2. SQLite reports no error, so the statement used to succeed (#633).
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("INSERT INTO db.ign SELECT id FROM db.src WHERE id < 5;")));
        Assert.Contains("ROWS_NOT_CONFIRMED", $"{error}");
        Assert.Empty(Rows(path, "SELECT id FROM ign ORDER BY id"));
    });

    [Fact]
    public async Task Cancellation_PartWayThroughAWrite_LeavesNothing() => await WithDb(async (ev, path) =>
    {
        using var cancellation = new CancellationTokenSource();
        var batches = 0;
        ev.OnBatchProcessed = _ => { if (++batches == 3) cancellation.Cancel(); };
        await ev.Evaluate(Parse("SET BATCHSIZE = 1;"));
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("INSERT INTO db.dst SELECT id FROM db.many;"), cancellation.Token));
        Assert.NotNull(error);
        Assert.True(batches >= 3);
        Assert.Equal(Dst, DstRows(path));
    });

    [Theory]
    [InlineData("INSERT INTO db.dst SELECT id FROM db.n;")]
    [InlineData("INSERT INTO db.dst SELECT k.id FROM #k k WHERE k.id IN (SELECT id FROM db.n);")]
    [InlineData("INSERT INTO db.dst SELECT id FROM vn;")]
    [InlineData("INSERT INTO db.dst VALUES (cnt());")]
    [InlineData("INSERT INTO db.dst EXEC ('SELECT id FROM n') AT db;")]
    public async Task SqliteDependentWrite_InsideATransaction_IsRefused_WhereverTheReadHides(string statement) => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("""
            SELECT 1 AS id INTO #k;
            CREATE VIEW vn AS SELECT id FROM db.n;
            CREATE FUNCTION cnt () RETURNS INT AS BEGIN RETURN (SELECT COUNT(*) FROM db.n); END;
            """));
        await Refused(ev, $"BEGIN TRANSACTION;\nINSERT INTO db.dst VALUES (5);\n{statement}\nCOMMIT;", "PersistentDestination");
        await Refused(ev, $"SET WHAT_IF ON;\nBEGIN TRANSACTION;\n{statement}\nCOMMIT;", "PersistentDestination");
        Assert.Equal(Dst, DstRows(path));
    });

    [Fact]
    public async Task NonSqliteSource_IntoSqlite_InsideATransaction_IsUnchanged() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("SELECT 7 AS id INTO #k;\nBEGIN TRANSACTION;\nINSERT INTO db.dst SELECT id FROM #k;\nCOMMIT;"));
        Assert.Equal(new[] { "7", "99" }, DstRows(path));
    });

    [Fact]
    public async Task DataQualityRules_OnAQueryThatReadsSqlite_AreRefusedForAPersistentDestination() => await WithDb(async (ev, path) =>
    {
        await Refused(ev, "INSERT INTO db.dst SELECT id EXPECT NOT NULL ON FAILURE WARN FROM db.n;", "PersistentDestination");
        await Refused(ev, "SELECT id EXPECT NOT NULL ON FAILURE WARN INTO db.dst FROM db.n;", "PersistentDestination");
        Assert.Equal(Dst, DstRows(path));

        // Into a temporary table the rules apply as before.
        await ev.Evaluate(Parse("SELECT id EXPECT NOT NULL ON FAILURE WARN INTO #clean FROM db.n;\nSELECT id FROM #clean ORDER BY id;"));
        Assert.Equal(new[] { "1", "2", "3" }, Ids(ev));
    });

    [Fact]
    public async Task OtherPersistentDestination_FromAQueryThatReadsSqlite_IsRefused_AndTheTempRouteWorks() => await WithDb(async (ev, path) =>
    {
        var file = Path.Combine(Path.GetDirectoryName(path)!, "out.csv").Replace('\\', '/');
        await ev.Evaluate(Parse($"CREATE CONNECTION f AS FLATFILE(PATH='{file}');"));
        await Refused(ev, "INSERT INTO f SELECT id FROM db.n;", "PersistentDestination");
        await Refused(ev, "SELECT id INTO f FROM db.n;", "PersistentDestination");
        Assert.False(File.Exists(file));

        await ev.Evaluate(Parse("SELECT id INTO #ids FROM db.n WHERE v > 9;\nINSERT INTO f SELECT id FROM #ids;"));
        Assert.Equal(new[] { "id", "2", "3" }, File.ReadAllLines(file).Where(l => l.Length > 0));
    });

    [Fact]
    public async Task InsertOrReplace_IsRefused_ForSqlite_AndStillReplacesInATempTable() => await WithDb(async (ev, path) =>
    {
        await Refused(ev, "INSERT OR REPLACE INTO db.n (id, v) VALUES (1, 'q');", "Replace");
        await Refused(ev, "SET WHAT_IF ON;\nINSERT OR REPLACE INTO db.n (id, v) VALUES (1, 'q');", "Replace");
        Assert.Equal(new[] { "1|9", "2|10", "3|100" }, Rows(path, "SELECT id, v FROM n ORDER BY id"));
    });

    // ---- FOREACH ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("DELETE FROM db.n WHERE id = @x.id;")]
    [InlineData("INSERT INTO db.n (id, v) VALUES (@x.id + 10, 'new');")]
    public async Task Foreach_WhoseBodyChangesTheSqliteList_IsRefused_BeforeTheBodyRuns(string change) => await WithDb(async (ev, path) =>
    {
        var loop = $"""
            DECLARE @runs INT = 0;
            FOREACH @x IN (SELECT id FROM db.n ORDER BY id)
            BEGIN
                SET @runs = @runs + 1;
                {change}
            END;
            """;
        await Refused(ev, loop, "PagedIteration");
        Assert.Equal(0, Convert.ToInt32(ev.VarContext.GetVariable("@runs")));
        await Refused(ev, "SET WHAT_IF ON;\n" + loop, "PagedIteration");
        await Refused(ev, "BEGIN TRANSACTION;\nINSERT INTO db.dst VALUES (5);\n" + loop, "PagedIteration");
        Assert.Equal(new[] { "1|9", "2|10", "3|100" }, Rows(path, "SELECT id, v FROM n ORDER BY id"));
        Assert.Empty(NativeAccepted(ev));

        // The documented route: iterate a temporary copy.
        await ev.Evaluate(Parse("SELECT id INTO #ids FROM db.n;\nFOREACH @x IN (SELECT id FROM #ids ORDER BY id) BEGIN INSERT INTO db.dst VALUES (@x.id); END;"));
        Assert.Equal(new[] { "1", "2", "3", "99" }, DstRows(path));
    });

    [Fact]
    public async Task Foreach_Streams_AndStopsAtBreak() => await WithDb(async (ev, _) =>
    {
        await ev.Evaluate(Parse("""
            DECLARE @runs INT = 0;
            FOREACH @x IN (SELECT id FROM db.many ORDER BY id)
            BEGIN
                SET @runs = @runs + 1;
                IF @runs = 2 BREAK;
            END;
            """));
        Assert.Equal(2, Convert.ToInt32(ev.VarContext.GetVariable("@runs")));
    });

    // src row 5 holds 'x', which does not convert to INT. A loop that stops at the second row never
    // evaluates the fifth when it streams; one that reads the whole list first fails on it.
    [Fact]
    public async Task Foreach_DoesNotReadTheListAhead_OfTheBody() => await WithDb(async (ev, _) =>
    {
        await ev.Evaluate(Parse("""
            SET BATCHSIZE = 1;
            DECLARE @runs INT = 0;
            FOREACH @x IN (SELECT CAST(v AS INT) AS n FROM db.src)
            BEGIN
                SET @runs = @runs + 1;
                IF @x.n = 2 BREAK;
            END;
            """));
        Assert.Equal(2, Convert.ToInt32(ev.VarContext.GetVariable("@runs")));
    });

    [Fact]
    public async Task Foreach_Cancellation_StopsTheLoop() => await WithDb(async (ev, _) =>
    {
        using var cancellation = new CancellationTokenSource();
        ev.OnResultSet = _ => cancellation.Cancel();
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("""
            DECLARE @runs INT = 0;
            FOREACH @x IN (SELECT id FROM db.many ORDER BY id)
            BEGIN
                SET @runs = @runs + 1;
                IF @runs = 3 SELECT @runs AS r;
            END;
            """), cancellation.Token));
        var runs = Convert.ToInt32(ev.VarContext.GetVariable("@runs"));
        Assert.True(error is OperationCanceledException, $"runs={runs}, error={error?.GetType().Name}");
        Assert.Equal(3, runs);
    });

    // ---- explicit native execution ----------------------------------------------------------------------

    [Fact]
    public async Task Execute_RunsSqlitesOwnSql_WithSqlitesSemantics() => await WithDb(async (ev, path) =>
    {
        // SQLite's TEXT affinity compares as text: no row. The engine says two.
        await ev.Evaluate(Parse("EXEC ('SELECT COUNT(*) AS c FROM n WHERE v > 9') AT db INTO #c;\nSELECT c FROM #c;"));
        Assert.Equal(new[] { "0" }, Ids(ev));
        await ev.Evaluate(Parse("EXECUTE db\nBEGIN\n    UPDATE n SET v = 'z' WHERE id = 1;\nEND"));
        Assert.Equal(new[] { "1|z", "2|10", "3|100" }, Rows(path, "SELECT id, v FROM n ORDER BY id"));
    });
}
