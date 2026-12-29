using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Planning;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// FND-024 D-6 (#235): a 0–24 h TIME compares with dates and time-of-day text as that time on one
/// date per statement. Filters, nested-loop, in-memory hash and spilled hash joins all use that one
/// date, even when the clock passes midnight during the statement. The clock is injected, so no test
/// depends on the real time of day: the anchor date, 2001-02-03, is never "today".
/// </summary>
public class StatementDateAnchorTests
{
    private static readonly DateTimeOffset AnchorInstant = new(2001, 2, 3, 12, 0, 0, TimeSpan.Zero);

    private const string Fixture = """
        CREATE TABLE #t (id INT, dur TIME);
        INSERT INTO #t VALUES (1, '10:30:00'), (2, '00:00:00'), (3, '23:59:59'), (4, '-02:00:00'),
            (5, '1.02:00:00'), (6, NULL);
        CREATE TABLE #s (id INT, txt VARCHAR(40), ts DATETIME);
        INSERT INTO #s VALUES
            (1, '10:30:00', '2001-02-03 10:30:00'),
            (2, '00:00:00', '2001-02-03 00:00:00'),
            (3, '23:59:59', '2001-02-03 23:59:59'),
            (4, '-02:00:00', '2001-02-02 22:00:00'),
            (5, '1.02:00:00', '2001-02-04 02:00:00'),
            (6, NULL, NULL),
            (7, '10:30:00', '2001-02-04 10:30:00');
        """;

    // A 0–24 h TIME equals time-of-day text and the same time on the statement's date. Negative
    // and 24 h+ durations equal neither, and NULL equals nothing.
    private static readonly (int T, int S)[] TextPairs = [(1, 1), (1, 7), (2, 2), (3, 3)];
    private static readonly (int T, int S)[] DatePairs = [(1, 1), (2, 2), (3, 3)];

    public static TheoryData<string, bool> Strategies => new()
    {
        { "Arrow", false },
        { "Arrow", true },
        { "Json", true },
    };

    [Theory]
    [MemberData(nameof(Strategies))]
    public async Task TimeJoinsTextOnTheStatementDateInEveryStrategy(string spillFormat, bool spill)
    {
        var evaluator = NewEvaluator(new FixedClock(AnchorInstant), spillFormat, spill);
        await Run(evaluator, Settings(spill) + Fixture);

        await Run(evaluator, "SELECT t.id AS t, s.id AS s FROM #t t JOIN #s s ON t.dur = s.txt ORDER BY t.id, s.id;");
        Assert.Equal(TextPairs, Pairs(evaluator));
        if (spill) Assert.True(evaluator.Telemetry.TotalSpilledBytes > 0, "The join was expected to spill.");

        await Run(evaluator, "SELECT t.id AS t, s.id AS s FROM #s s JOIN #t t ON s.txt = t.dur ORDER BY t.id, s.id;");
        Assert.Equal(TextPairs, Pairs(evaluator));
    }

    [Theory]
    [MemberData(nameof(Strategies))]
    public async Task TimeJoinsDatesOnTheStatementDateInEveryStrategy(string spillFormat, bool spill)
    {
        var evaluator = NewEvaluator(new FixedClock(AnchorInstant), spillFormat, spill);
        await Run(evaluator, Settings(spill) + Fixture);

        await Run(evaluator, "SELECT t.id AS t, s.id AS s FROM #t t JOIN #s s ON t.dur = s.ts ORDER BY t.id, s.id;");
        Assert.Equal(DatePairs, Pairs(evaluator));
    }

    [Theory]
    [InlineData("HASH")]
    [InlineData("MERGE")]
    [InlineData("LOOP")]
    public async Task EveryInMemoryJoinAlgorithmAgrees(string algorithm)
    {
        // The hint forces the algorithm: a hash table or sorted keys, or the comparator per pair.
        var evaluator = NewEvaluator(new FixedClock(AnchorInstant), "Arrow", spill: false);
        await Run(evaluator, Fixture);

        await Run(evaluator, $"SELECT t.id AS t, s.id AS s FROM #t t INNER {algorithm} JOIN #s s ON t.dur = s.txt ORDER BY t.id, s.id;");
        Assert.Equal(TextPairs, Pairs(evaluator));
        await Run(evaluator, $"SELECT t.id AS t, s.id AS s FROM #t t INNER {algorithm} JOIN #s s ON t.dur = s.ts ORDER BY t.id, s.id;");
        Assert.Equal(DatePairs, Pairs(evaluator));
        await Run(evaluator, $"SELECT a.id AS t, b.id AS s FROM #t a INNER {algorithm} JOIN #t b ON a.dur = b.dur ORDER BY a.id, b.id;");
        Assert.Equal([(1, 1), (2, 2), (3, 3), (4, 4), (5, 5)], Pairs(evaluator));
    }

    [Theory]
    [MemberData(nameof(Strategies))]
    public async Task FiltersAgreeWithJoins(string spillFormat, bool spill)
    {
        var evaluator = NewEvaluator(new FixedClock(AnchorInstant), spillFormat, spill);
        await Run(evaluator, Settings(spill) + Fixture);

        // A predicate on each row of a cross product: the comparator, not a hash key.
        await Run(evaluator, "SELECT t.id AS t, s.id AS s FROM #t t CROSS JOIN #s s WHERE t.dur = s.ts OR 1 = 0 ORDER BY t.id, s.id;");
        Assert.Equal(DatePairs, Pairs(evaluator));
        await Run(evaluator, "SELECT t.id AS t, s.id AS s FROM #t t CROSS JOIN #s s WHERE t.dur = s.txt OR 1 = 0 ORDER BY t.id, s.id;");
        Assert.Equal(TextPairs, Pairs(evaluator));

        // Equality agrees with the order: a = b exactly when a <= b and a >= b.
        await Run(evaluator, "SELECT t.id AS t, s.id AS s FROM #t t CROSS JOIN #s s WHERE t.dur <= s.ts AND t.dur >= s.ts ORDER BY t.id, s.id;");
        Assert.Equal(DatePairs, Pairs(evaluator));

        await Run(evaluator, "SELECT id FROM #t WHERE dur = CAST('2001-02-03 10:30:00' AS DATETIME) ORDER BY id;");
        Assert.Equal([1], Ids(evaluator));
        await Run(evaluator, "SELECT id FROM #t WHERE dur = '10:30:00' ORDER BY id;");
        Assert.Equal([1], Ids(evaluator));
        await Run(evaluator, "SELECT id FROM #t WHERE dur IN (SELECT txt FROM #s) ORDER BY id;");
        Assert.Equal([1, 2, 3], Ids(evaluator));
    }

    [Theory]
    [MemberData(nameof(Strategies))]
    public async Task AStatementKeepsItsDateWhenTheClockPassesMidnight(string spillFormat, bool spill)
    {
        // Every clock read lands a day later, as if each one fell after a midnight. The statement
        // reads the clock once, so its build and probe sides and its filter all use one date.
        var clock = new AdvancingClock(AnchorInstant, TimeSpan.FromDays(1));
        var evaluator = NewEvaluator(clock, spillFormat, spill);
        await Run(evaluator, Settings(spill) + Fixture);

        await Run(evaluator, "SELECT a.id AS t, b.id AS s FROM #t a JOIN #t b ON a.dur = b.dur ORDER BY a.id, b.id;");
        Assert.Equal([(1, 1), (2, 2), (3, 3), (4, 4), (5, 5)], Pairs(evaluator));

        await Run(evaluator, "SELECT t.id AS t, s.id AS s FROM #t t JOIN #s s ON t.dur = s.txt ORDER BY t.id, s.id;");
        Assert.Equal(TextPairs, Pairs(evaluator));
    }

    public static TheoryData<string, string, int[]> ColumnarJoins => new()
    {
        // The direct columnar join takes only an unordered, unfiltered equi-join over columnar
        // #temp tables; it has no kernel for a TIME key against a DATETIME or text key.
        { "SELECT t.id AS t, s.id AS s FROM #t t JOIN #s s ON t.dur = s.txt;", "pairs-text", [] },
        { "SELECT t.id AS t, s.id AS s FROM #t t JOIN #s s ON t.dur = s.ts;", "pairs-date", [] },
        { "SELECT t.id AS t, s.id AS s FROM #t t LEFT JOIN #s s ON t.dur = s.txt;", "left-text", [] },
        { "SELECT t.id FROM #t t LEFT SEMI JOIN #s s ON t.dur = s.ts;", "ids", [1, 2, 3] },
        { "SELECT t.id FROM #t t LEFT ANTI JOIN #s s ON t.dur = s.txt;", "ids", [4, 5, 6] },
    };

    [Theory]
    [MemberData(nameof(ColumnarJoins))]
    public async Task ColumnarTempTablesGiveTheSameRows(string sql, string shape, int[] ids)
    {
        var evaluator = NewEvaluator(new FixedClock(AnchorInstant), "Arrow", spill: false);
        evaluator.IsPersistentSession = false; // columnar #temp storage
        evaluator.TelemetryEnabled = true;
        await Run(evaluator, Fixture);
        Assert.IsType<AppendOnlyColumnDataSource>(evaluator.Connections["#t"]);
        Assert.IsType<AppendOnlyColumnDataSource>(evaluator.Connections["#s"]);

        await Run(evaluator, sql);

        switch (shape)
        {
            case "pairs-text": Assert.Equal(TextPairs, Pairs(evaluator).Order()); break;
            case "pairs-date": Assert.Equal(DatePairs, Pairs(evaluator).Order()); break;
            case "left-text":
                var rows = evaluator.LastResult!.Rows
                    .Select(r => (Convert.ToInt32(r["t"], CultureInfo.InvariantCulture), r["s"] is null ? (int?)null : Convert.ToInt32(r["s"], CultureInfo.InvariantCulture)))
                    .Order().ToArray();
                Assert.Equal([(1, 1), (1, 7), (2, 2), (3, 3), (4, null), (5, null), (6, null)], rows);
                break;
            default: Assert.Equal(ids, Ids(evaluator).Order()); break;
        }
        Assert.Contains(evaluator.Telemetry.PlanDecisions, d => d.OperatorId == "select.join"
            && d.CandidatePath == "ColumnarJoin" && d.Outcome == PlanDecisionOutcome.Fallback);
    }

    [Fact]
    public async Task ColumnarTempTablesStillJoinTimeToTimeDirectly()
    {
        var evaluator = NewEvaluator(new FixedClock(AnchorInstant), "Arrow", spill: false);
        evaluator.IsPersistentSession = false;
        evaluator.TelemetryEnabled = true;
        await Run(evaluator, Fixture + "CREATE TABLE #u (id INT, dur TIME); INSERT INTO #u SELECT id, dur FROM #t;");

        await Run(evaluator, "SELECT t.id AS t, u.id AS s FROM #t t JOIN #u u ON t.dur = u.dur;");

        Assert.Equal([(1, 1), (2, 2), (3, 3), (4, 4), (5, 5)], Pairs(evaluator).Order());
        Assert.Contains(evaluator.Telemetry.PlanDecisions, d => d.OperatorId == "select.join"
            && d.CandidatePath == "ColumnarJoin" && d.Outcome == PlanDecisionOutcome.Accepted);
    }

    [Fact]
    public async Task AFunctionBodyRunInsideAStatementKeepsTheOuterDate()
    {
        // The function body's statements run while the outer SELECT is running. They must neither
        // take a new date nor clear the outer one when they finish. Every clock read lands a day
        // later, so any read after the outer statement's start would move the date.
        var clock = new AdvancingClock(AnchorInstant, TimeSpan.FromDays(1));
        var evaluator = NewEvaluator(clock, "Arrow", spill: false);
        await Run(evaluator, Fixture + "CREATE FUNCTION Ident(@N INT) RETURNS INT AS BEGIN RETURN @N; END;");

        // The outer statement reads the clock first; place the anchor date at that read.
        clock.Reset(AnchorInstant);
        await Run(evaluator, """
            SELECT t.id AS t, s.id AS s FROM #t t CROSS JOIN #s s
            WHERE Ident(t.id) = t.id AND (t.dur = s.ts OR 1 = 0)
            ORDER BY t.id, s.id;
            """);
        Assert.Equal(DatePairs, Pairs(evaluator));
    }

    [Fact]
    public async Task AStatementOnItsOwnStillTakesItsOwnDate()
    {
        // Standalone statements are unchanged by nesting: each outermost statement reads anew.
        var clock = new AdvancingClock(AnchorInstant, TimeSpan.FromDays(1));
        var evaluator = NewEvaluator(clock, "Arrow", spill: false);
        await Run(evaluator, Fixture + "CREATE FUNCTION Ident(@N INT) RETURNS INT AS BEGIN RETURN @N; END;");

        clock.Reset(AnchorInstant.AddDays(1));
        await Run(evaluator, "SELECT t.id AS t, s.id AS s FROM #t t CROSS JOIN #s s WHERE Ident(t.id) = t.id AND (t.dur = s.ts OR 1 = 0) ORDER BY t.id, s.id;");
        Assert.Equal([(1, 7)], Pairs(evaluator));
    }

    [Fact]
    public async Task EachStatementTakesTheDateWhenItStarts()
    {
        var clock = new FixedClock(AnchorInstant);
        var evaluator = NewEvaluator(clock, "Arrow", spill: false);
        await Run(evaluator, Fixture);

        clock.Now = AnchorInstant.AddDays(1);
        await Run(evaluator, "SELECT t.id AS t, s.id AS s FROM #t t JOIN #s s ON t.dur = s.ts ORDER BY t.id, s.id;");
        Assert.Equal([(1, 7)], Pairs(evaluator));
    }

    [Fact]
    public async Task ParallelBranchesUseTheSessionClock()
    {
        var evaluator = NewEvaluator(new FixedClock(AnchorInstant), "Arrow", spill: false);
        await Run(evaluator, Fixture + """
            PARALLEL
            BEGIN
                SELECT t.id, s.id AS sid INTO #p1 FROM #t t JOIN #s s ON t.dur = s.ts;
                SELECT t.id, s.id AS sid INTO #p2 FROM #t t JOIN #s s ON t.dur = s.txt;
            END;
            """);

        await Run(evaluator, "SELECT id FROM #p1 ORDER BY id;");
        Assert.Equal([1, 2, 3], Ids(evaluator));
        await Run(evaluator, "SELECT id FROM #p2 ORDER BY id;");
        Assert.Equal([1, 1, 2, 3], Ids(evaluator));
    }

    [Fact]
    public async Task GroupingKeepsTimeAsADuration()
    {
        var evaluator = NewEvaluator(new FixedClock(AnchorInstant), "Arrow", spill: false);
        await Run(evaluator, Fixture);

        await Run(evaluator, "SELECT dur FROM #t WHERE dur IS NOT NULL GROUP BY dur ORDER BY dur;");
        Assert.All(evaluator.LastResult!.Rows, row => Assert.IsType<TimeSpan>(row["dur"]));
        Assert.Equal(5, evaluator.LastResult!.Rows.Count);
    }

    [Fact]
    public void OutsideAStatementTheDateIsToday()
    {
        // No bound session: the comparator reads today, as it always did.
        DateTextOrder.Bind(null);
        Assert.True(EvaluationUtils.IsSoftEqual(TimeSpan.FromHours(10.5), DateTime.Today.AddHours(10.5)));
        Assert.True(EvaluationUtils.IsSoftEqual(TimeSpan.FromHours(10.5), "10:30:00"));
    }

    // ── Harness ────────────────────────────────────────────────────────

    // #243: text with a date part keeps its date; only date-less text takes the statement's date.
    // ISO 'T' text was read as time-of-day, so CAST and every DATETIME column got today's date.
    [Theory]
    [InlineData("2026-02-05T12:00:00", "2026-02-05T12:00:00.0000000")]
    [InlineData("2026-02-05T12:00", "2026-02-05T12:00:00.0000000")]
    [InlineData("2026-02-05T12:00:00.125", "2026-02-05T12:00:00.1250000")]
    [InlineData("2026-02-05 12:00", "2026-02-05T12:00:00.0000000")]
    [InlineData("Feb 5, 2026 13:00:00", "2026-02-05T13:00:00.0000000")]
    [InlineData("10:30:00", "2001-02-03T10:30:00.0000000")]
    [InlineData("10:30:00.5", "2001-02-03T10:30:00.5000000")]
    [InlineData("10:30 PM", "2001-02-03T22:30:00.0000000")]
    public async Task DateTextKeepsItsDateAndOnlyTimeOfDayTextTakesTheStatementDate(string text, string expected)
    {
        var evaluator = NewEvaluator(new FixedClock(AnchorInstant), "Arrow", spill: false);
        await Run(evaluator, $"CREATE TABLE #d (ts DATETIME); INSERT INTO #d VALUES ('{text}'); " +
            $"SELECT CAST('{text}' AS DATETIME) AS c, ts FROM #d;");

        var row = evaluator.LastResult!.Rows.Single();
        Assert.Equal(expected, Assert.IsType<DateTime>(row["c"]).ToString("o", CultureInfo.InvariantCulture));
        Assert.Equal(expected, Assert.IsType<DateTime>(row["ts"]).ToString("o", CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("2026-02-05T12:00:00")]
    [InlineData("2026-02-05T12:00:00.125")]
    public void DateTextKeepsItsDateInEveryParserOutsideAStatement(string text)
    {
        Assert.True(EvaluationUtils.TryToDateTime(text, out var viaDateTime));
        Assert.True(EvaluationUtils.SafeTryParseDate(text, out var viaDate));
        Assert.True(EvaluationUtils.TryToDateTimeOffset(text, out var viaOffset));
        Assert.All(new[] { viaDateTime, viaDate, viaOffset.DateTime }, value =>
            Assert.Equal(new DateTime(2026, 2, 5, 12, 0, 0), value.AddTicks(-(value.Ticks % TimeSpan.TicksPerSecond))));
    }

    private static Evaluator NewEvaluator(TimeProvider clock, string spillFormat, bool spill)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.StatementClock = clock;
        evaluator.SpillFormat = spillFormat;
        evaluator.TelemetryEnabled = spill;
        return evaluator;
    }

    private static string Settings(bool spill) => spill
        ? "SET TEMP_TABLE_SPILL_THRESHOLD = 2; SET EXTERNAL_SORT_CHUNK_SIZE = 3; SET JOIN_SPILL_THRESHOLD = 1;"
        : "";

    private static Task Run(Evaluator evaluator, string sql) =>
        evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());

    private static int[] Ids(Evaluator evaluator) =>
        evaluator.LastResult!.Rows.Select(r => Convert.ToInt32(r["id"], CultureInfo.InvariantCulture)).ToArray();

    private static (int, int)[] Pairs(Evaluator evaluator) =>
        evaluator.LastResult!.Rows
            .Select(r => (Convert.ToInt32(r["t"], CultureInfo.InvariantCulture), Convert.ToInt32(r["s"], CultureInfo.InvariantCulture)))
            .ToArray();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class AdvancingClock(DateTimeOffset start, TimeSpan step) : TimeProvider
    {
        private DateTimeOffset _next = start;
        public void Reset(DateTimeOffset next) => _next = next;
        public override DateTimeOffset GetUtcNow()
        {
            var now = _next;
            _next += step;
            return now;
        }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
