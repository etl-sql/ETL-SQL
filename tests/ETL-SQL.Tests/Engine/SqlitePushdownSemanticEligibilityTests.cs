using System.Globalization;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Planning;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #188: a query over SQLite returns what the engine computes. Since amendment 11 every query
/// runs in the engine (the minimal SQLite profile); these cases, written for amendment 10's native
/// allowlist, keep their expected results and now assert the engine route. Every fixture is synthetic. Expected values come from an independent oracle (Python
/// <c>decimal</c> over the same stored text, see the #188 evidence) or, for comparison semantics,
/// from the same query run over a local temp-table copy, which is the established engine route.
/// Each test also asserts the route: no SQL pushdown decision is made for SQLite.
/// </summary>
public sealed class SqlitePushdownSemanticEligibilityTests
{
    // Exact decimals stored as TEXT, the QA FND-019 shape: 12 values and 2 NULLs.
    private static readonly string?[] Amounts =
    {
        "1250.5000", "375.2500", "500.0000", "123456789012.3456", "0.0000", "-75.2500", "19.9950", null,
        "410.7500", "0.0000", "225.0000", "50.0000", "-50.0000", null,
    };

    // Python decimal over the stored text: sum(Decimal(v) for v in Amounts if v).
    private const decimal OracleSum = 123456791718.5906m;

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithSqlite(Func<Evaluator, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-gh188-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "g188.db");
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
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        void Exec(string sql, params object?[] values)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"$v{i}", values[i] ?? DBNull.Value);
            command.ExecuteNonQuery();
        }

        Exec("CREATE TABLE txn(txn_id TEXT PRIMARY KEY, amount_dec TEXT NULL)");
        for (var i = 0; i < Amounts.Length; i++)
            Exec("INSERT INTO txn VALUES($v0, $v1)", $"SYN188_{i + 1:0000}", Amounts[i]);

        // Ordinary INTEGER affinity: INTEGER, REAL, TEXT and NULL storage side by side.
        // '5,000' is not a number to SQLite (it stays TEXT) but is 5000 to the engine.
        Exec("CREATE TABLE mixed(id INTEGER, v INTEGER)");
        Exec("INSERT INTO mixed VALUES(1, 10), (2, 5.5), (3, '5,000'), (4, NULL), (5, 20000)");

        // STRICT tables: declared types enforced on every row.
        Exec("CREATE TABLE sval(id INTEGER PRIMARY KEY, k INTEGER) STRICT");
        Exec("INSERT INTO sval VALUES(1, 1), (2, 2), (3, 3), (4, NULL), (5, 9223372036854775807)");
        Exec("CREATE TABLE sname(id INTEGER PRIMARY KEY, label TEXT) STRICT");
        Exec("INSERT INTO sname VALUES(1, 'one'), (2, 'two'), (3, 'three')");
        Exec("CREATE TABLE sany(id INTEGER, a ANY) STRICT");
        Exec("INSERT INTO sany VALUES(1, 10), (2, '9'), (3, '5,000')");

        // Join keys stored as number-like text: the engine joins '1' to '1.0', SQLite does not.
        Exec("CREATE TABLE ja(k TEXT, name TEXT)");
        Exec("INSERT INTO ja VALUES('1', 'one'), ('2.0', 'two'), ('3', 'three')");
        Exec("CREATE TABLE jb(k TEXT, label TEXT)");
        Exec("INSERT INTO jb VALUES('1.0', 'uno'), ('2', 'dos'), ('4', 'cuatro')");

        Exec("CREATE TABLE grp(v TEXT)");
        Exec("INSERT INTO grp VALUES('1'), ('1.0'), ('2')");

        Exec("CREATE TABLE ints(v INTEGER)");
        Exec("INSERT INTO ints VALUES(9223372036854775807), (1)");
        Exec("CREATE TABLE avgs(v INTEGER) STRICT");
        Exec("INSERT INTO avgs VALUES(1), (2)");

        Exec("CREATE TABLE dest(txn_id TEXT, amount TEXT)");
    }

    private static async Task<DataTable> Run(Evaluator ev, string sql)
    {
        await ev.Evaluate(Parse(sql));
        return ev.LastResult!;
    }

    // Inside a transaction a write has opened on SQLite (a read never opens one). Amendment 10 proved
    // native reads there; amendment 11 runs them in the engine all the same. UPDATE is refused under the
    // profile, so an INSERT opens the transaction, and the rollback undoes it.
    private static Task<DataTable> RunInTransaction(Evaluator ev, string sql) =>
        Run(ev, $"BEGIN TRANSACTION;\nINSERT INTO db.dest (txn_id, amount) VALUES ('open', NULL);\n{sql}\nROLLBACK;");

    private static object? Scalar(DataTable table) => Assert.Single(table.Rows)[table.ColumnNames[0]];

    private static decimal Dec(object? value) => Convert.ToDecimal(value, CultureInfo.InvariantCulture);

    private static List<PlanDecision> SqlPushdownDecisions(Evaluator ev) =>
        ev.Telemetry.PlanDecisions.Where(d => d.CandidatePath == "SqlPushdown").ToList();

    // Amendment 11: SQLite is never offered compiled SQL, so no pushdown is accepted (a remote source
    // still records the generic "not accepted; runs in the engine" fallback). The results these tests
    // assert differ between SQLite and the engine, so they show the route too.
    private static void AssertEngine(Evaluator ev) =>
        Assert.DoesNotContain(SqlPushdownDecisions(ev), d => d.Outcome == PlanDecisionOutcome.Accepted);

    // ---- The reproduced defect --------------------------------------------------------------------

    [Fact]
    public async Task SumOfDecimalCast_IsExact_AndRunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT SUM(CAST(amount_dec AS DECIMAL(18,4))) AS total FROM db.txn;");
        Assert.Equal(OracleSum, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task SumOfDecimalCast_IntoTempTable_IsExact() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, """
            SELECT SUM(CAST(amount_dec AS DECIMAL(18,4))) AS total INTO #b FROM db.txn;
            SELECT total FROM #b;
            """);
        Assert.Equal(OracleSum, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task RowCast_HasNoDrift_AgainstTheEngineCast() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, """
            SELECT txn_id, CAST(amount_dec AS DECIMAL(18,4)) AS push_amt INTO #push FROM db.txn;
            SELECT txn_id, amount_dec INTO #raw FROM db.txn;
            SELECT txn_id, CAST(amount_dec AS DECIMAL(18,4)) AS eng_amt INTO #eng FROM #raw;
            SELECT p.txn_id, p.push_amt, p.push_amt - e.eng_amt AS diff FROM #push p JOIN #eng e ON p.txn_id = e.txn_id
            WHERE p.txn_id IN ('SYN188_0004', 'SYN188_0007') ORDER BY p.txn_id;
            """);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(123456789012.3456m, Dec(result.Rows[0]["push_amt"]));
        Assert.Equal(19.9950m, Dec(result.Rows[1]["push_amt"]));
        Assert.All(result.Rows, row => Assert.Equal(0m, Dec(row["diff"])));
    });

    [Fact]
    public async Task CountWhereDecimalTextAbove100_IsSix() => await WithSqlite(async (ev, _) =>
    {
        // SQLite compares the TEXT column with the bound value as text: natively this returned 8.
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.txn WHERE amount_dec > 100;");
        Assert.Equal(6m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task FractionalLiteralComparison_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.txn WHERE amount_dec > 100.5;");
        Assert.Equal(6m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task NumberLikeTextLiteral_ComparesAsTheEngineDoes() => await WithSqlite(async (ev, _) =>
    {
        // The engine compares '500.0000' and '500' as numbers; SQLite would compare text.
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.txn WHERE amount_dec = '500';");
        Assert.Equal(1m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    // ---- Operations amendment 10 ran natively now run in the engine, with the same results ---------

    [Fact]
    public async Task SimpleProjection_RunsInTheEngine_AndKeepsStoredText() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT txn_id, amount_dec FROM db.txn;");
        Assert.Equal(14, result.Rows.Count);
        Assert.Contains(result.Rows, r => Equals(r["amount_dec"], "123456789012.3456"));
        AssertEngine(ev);
    });

    [Fact]
    public async Task CountWithoutPredicate_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.txn;");
        Assert.Equal(14m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task IsNull_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.txn WHERE amount_dec IS NULL;");
        Assert.Equal(2m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task TextEquality_AndLike_RunInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        // Amendment 10: ETL-SQL compares text without regard to case, SQLite by the column's collation;
        // LIKE folds case differently. Neither is native any more.
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.ja WHERE name = 'TWO' OR name LIKE 'thr%';");
        Assert.Equal(2m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task LimitOnly_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT txn_id FROM db.txn LIMIT 3;");
        Assert.Equal(3, result.Rows.Count);
        AssertEngine(ev);
    });

    // ---- LIMIT with a predicate the engine evaluates -----------------------------------------------

    [Fact]
    public async Task LimitAfterLocalPredicate_KeepsOnlyQualifyingRows() => await WithSqlite(async (ev, _) =>
    {
        // Rows above 100, newest id first: 0011 (225) and 0009 (410.75). Natively SQLite's text
        // comparison also admitted 0012 (50.0000), which LIMIT would then have kept.
        var result = await Run(ev, "SELECT txn_id FROM db.txn WHERE amount_dec > 100 ORDER BY txn_id DESC LIMIT 2;");
        Assert.Equal(new[] { "SYN188_0011", "SYN188_0009" }, result.Rows.Select(r => (string)r["txn_id"]!).ToArray());
        AssertEngine(ev);
    });

    // ---- Ordinary INTEGER affinity is not proof ---------------------------------------------------

    [Fact]
    public async Task IntegerAffinityWithMixedStorage_ComparesAsTheEngineDoes() => await WithSqlite(async (ev, _) =>
    {
        // Engine: 20000 only ('5,000' is 5000). SQLite: TEXT sorts above every number, so 2.
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.mixed WHERE v > 9000;");
        Assert.Equal(1m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task IntegerAffinityWithMixedStorage_IsNoProof_InATransactionEither() => await WithSqlite(async (ev, _) =>
    {
        var result = await RunInTransaction(ev, "SELECT COUNT(*) AS n FROM db.mixed WHERE v > 9000;");
        Assert.Equal(1m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task OrdinaryIntegerKeyFilter_RunsInTheEngine_WithTheRightRow() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT id, v FROM db.mixed WHERE id = 5;");
        Assert.Equal(20000m, Dec(Assert.Single(result.Rows)["v"]));
        AssertEngine(ev);
    });

    [Fact]
    public async Task SameConnectionJoin_OnNumberLikeTextKeys_MatchesTheEngineRoute() => await WithSqlite(async (ev, _) =>
    {
        var pushed = await Run(ev, "SELECT a.name, b.label FROM db.ja a JOIN db.jb b ON a.k = b.k ORDER BY a.name;");
        var pushedRows = pushed.Rows.Select(r => $"{r["name"]}|{r["label"]}").ToArray();
        AssertEngine(ev);

        var local = await Run(ev, """
            SELECT k, name INTO #la FROM db.ja;
            SELECT k, label INTO #lb FROM db.jb;
            SELECT a.name, b.label FROM #la a JOIN #lb b ON a.k = b.k ORDER BY a.name;
            """);
        Assert.Equal(local.Rows.Select(r => $"{r["name"]}|{r["label"]}").ToArray(), pushedRows);
        Assert.Equal(new[] { "one|uno", "two|dos" }, pushedRows);
    });

    [Fact]
    public async Task GroupByNumberLikeText_GroupsAsTheEngineDoes() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT v, COUNT(*) AS n FROM db.grp GROUP BY v;");
        Assert.Equal(2, result.Rows.Count);
        AssertEngine(ev);
    });

    // ---- STRICT tables ----------------------------------------------------------------------------

    [Fact]
    public async Task StrictIntegerComparison_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await RunInTransaction(ev, "SELECT COUNT(*) AS n FROM db.sval WHERE k > 1;");
        Assert.Equal(3m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task StrictIntegerComparison_OutsideATransaction_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.sval WHERE k > 1;");
        Assert.Equal(3m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task StrictIntegerComparison_WithIntegerVariable_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await RunInTransaction(ev, "DECLARE @k INT = 2; SELECT id FROM db.sval WHERE k = @k;");
        Assert.Equal(2m, Dec(Assert.Single(result.Rows)["id"]));
        AssertEngine(ev);
    });

    [Fact]
    public async Task StrictIntegerNullHandling_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await RunInTransaction(ev, "SELECT COUNT(*) AS n FROM db.sval WHERE k IS NULL OR k = 3;");
        Assert.Equal(2m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task StrictIntegerJoinAndOrder_RunInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await RunInTransaction(ev, "SELECT s.id, n.label FROM db.sval s JOIN db.sname n ON s.id = n.id ORDER BY s.id;");
        Assert.Equal(new[] { "one", "two", "three" }, result.Rows.Select(r => (string)r["label"]!).ToArray());
        AssertEngine(ev);
    });

    [Fact]
    public async Task StrictIntegerComparison_WithFractionalLiteral_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.sval WHERE k > 1.5;");
        Assert.Equal(3m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task StrictAnyColumn_IsNotProof() => await WithSqlite(async (ev, _) =>
    {
        // Engine: 10 and '9' are below 100, '5,000' is 5000. SQLite ANY: text sorts above numbers, so 1.
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.sany WHERE a < 100;");
        Assert.Equal(2m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task StrictTextColumn_WithNumberLikeLiteral_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT COUNT(*) AS n FROM db.sname WHERE label > '1';");
        Assert.Equal(3m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    // ---- Aggregates and arithmetic at their boundaries --------------------------------------------

    [Fact]
    public async Task SumOverInt64Max_IsExact_NotAnOverflow() => await WithSqlite(async (ev, _) =>
    {
        // SQLite's SUM raises "integer overflow" here.
        var result = await Run(ev, "SELECT SUM(v) AS total FROM db.ints;");
        Assert.Equal(9223372036854775808m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task StrictIntegerSum_IsNotPushedDown() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT SUM(k) AS total FROM db.sval WHERE id < 4;");
        Assert.Equal(6m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task IntegerAvg_KeepsTheEngineSemantics() => await WithSqlite(async (ev, _) =>
    {
        // AVG never applies integer division (avg.md). The engine truncated integer input until #233;
        // the query still runs in the engine, which now returns the exact average.
        var result = await Run(ev, "SELECT AVG(v) AS a FROM db.avgs;");
        Assert.Equal(1.5m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task StrictIntegerArithmeticAtInt64Max_IsExact() => await WithSqlite(async (ev, _) =>
    {
        // SQLite turns the overflowing sum into a REAL (9.223372036854776E18).
        var result = await Run(ev, "SELECT k + 1 AS next FROM db.sval WHERE id = 5;");
        Assert.Equal(9223372036854775808m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    [Fact]
    public async Task NumericFunction_OnStrictInteger_RunsInTheEngine() => await WithSqlite(async (ev, _) =>
    {
        var result = await Run(ev, "SELECT ABS(k) AS a FROM db.sval WHERE id = 3;");
        Assert.Equal(3m, Dec(Scalar(result)));
        AssertEngine(ev);
    });

    // ---- Other routes -----------------------------------------------------------------------------

    [Fact]
    public async Task NativeExecute_KeepsSqliteSemantics() => await WithSqlite(async (ev, _) =>
    {
        // Explicit native EXECUTE is the user asking for SQLite's own arithmetic: untouched by #188.
        var result = await Run(ev, """
            EXECUTE db INTO #n BEGIN SELECT SUM(CAST(amount_dec AS DECIMAL(18,4))) AS total FROM txn; END
            SELECT total FROM #n;
            """);
        var total = Scalar(result);
        Assert.NotEqual(OracleSum, Dec(total));
        AssertEngine(ev);
    });

    [Fact]
    public async Task SameConnectionInsertSelect_WithADecimalCast_WritesTheEngineResult() => await WithSqlite(async (ev, path) =>
    {
        // Amendment 11 §5: outside a transaction the engine computes the rows and the connector appends
        // them in a transaction of its own. Amendment 10 refused this statement.
        await Run(ev, "INSERT INTO db.dest (txn_id, amount) SELECT txn_id, CAST(amount_dec AS DECIMAL(18,4)) FROM db.txn WHERE txn_id = 'SYN188_0004';");
        AssertEngine(ev);

        // The temporary-table route writes the same value.
        await Run(ev, """
            SELECT txn_id, CAST(amount_dec AS DECIMAL(18,4)) AS amount INTO #exact FROM db.txn WHERE txn_id = 'SYN188_0004';
            INSERT INTO db.dest (txn_id, amount) SELECT txn_id, amount FROM #exact;
            """);

        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT amount FROM dest";
        using var reader = command.ExecuteReader();
        var amounts = new List<decimal>();
        while (reader.Read()) amounts.Add(decimal.Parse(reader.GetString(0), CultureInfo.InvariantCulture));
        Assert.Equal(new[] { 123456789012.3456m, 123456789012.3456m }, amounts);
    });

    [Fact]
    public async Task SameConnectionInsertSelect_Projection_RunsInTheEngine() => await WithSqlite(async (ev, path) =>
    {
        await Run(ev, "INSERT INTO db.dest (txn_id, amount) SELECT txn_id, amount_dec FROM db.txn;");
        AssertEngine(ev);

        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM dest WHERE amount = '123456789012.3456'";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    });

    [Fact]
    public async Task ForeachOverUnsafePredicate_IteratesTheQualifyingRows() => await WithSqlite(async (ev, _) =>
    {
        await Run(ev, """
            DECLARE @n INT = 0;
            FOREACH @t IN (SELECT txn_id FROM db.txn WHERE amount_dec > 100)
            BEGIN
                SET @n = @n + 1;
            END
            """);
        // Natively this iterated 8 rows (SQLite text comparison); the engine iterates 6.
        Assert.Equal(6m, Dec(ev.VarContext.GetVariable("@n")));
        AssertEngine(ev);
    });

    // ---- Diagnostics -------------------------------------------------------------------------------

    [Fact]
    public async Task RefusalDecision_CarriesNoQueryText_LiteralsOrValues() => await WithSqlite(async (ev, _) =>
    {
        // Amendment 11 makes no fallback decision; the refusal is what is recorded and reported.
        var error = await Record.ExceptionAsync(() => Run(ev, """
            DECLARE @marker VARCHAR(40) = 'SENSITIVE_MARKER_9b1c';
            UPDATE db.txn SET amount_dec = 'SENSITIVE_MARKER_1d2e' WHERE amount_dec > 100.5 AND txn_id <> 'SENSITIVE_MARKER_7f3a' AND txn_id <> @marker;
            """));
        Assert.NotNull(error);
        var decision = Assert.Single(SqlPushdownDecisions(ev));
        Assert.Equal(PlanDecisionOutcome.Rejected, decision.Outcome);
        var text = error.Message + "|" + decision.Message + "|" + string.Join("|", decision.Attributes.Select(a => a.Key + "=" + a.Value));
        foreach (var forbidden in new[] { "SENSITIVE_MARKER", "100.5", "amount_dec", "txn_id", "SELECT", "txn", "@marker", "g188.db" })
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
    });
}
