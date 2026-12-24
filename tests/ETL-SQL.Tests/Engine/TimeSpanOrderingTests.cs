using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Engines;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SortKey = ETL_SQL.Engine.Engines.SortKey;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// FND-024 (#235): <c>CompareConstants</c> had no <see cref="TimeSpan"/> rule. Zero and positive
/// durations under 24 hours parsed as times of day and ordered before every other duration, and
/// negative or 24-hour-plus durations compared as text, so <c>-1h</c> sorted before <c>-2h</c>.
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class TimeSpanOrderingTests
{
    // The fixture from HND-008, by id: 1 +26h, 2 zero, 3 -53h, 4 +30m.1234567, 5 -1h0.5s,
    // 6 NULL, 7 -2h, 8 zero again, 9 +1h.
    private static readonly (int Id, TimeSpan? Duration)[] Fixture =
    [
        (1, new TimeSpan(1, 2, 0, 0)),
        (2, TimeSpan.Zero),
        (3, -new TimeSpan(2, 5, 0, 0)),
        (4, TimeSpan.Parse("00:30:00.1234567", CultureInfo.InvariantCulture)),
        (5, TimeSpan.Parse("-01:00:00.5", CultureInfo.InvariantCulture)),
        (6, null),
        (7, TimeSpan.FromHours(-2)),
        (8, TimeSpan.Zero),
        (9, TimeSpan.FromHours(1)),
    ];

    private static readonly int[] ExpectedAscending = [6, 3, 7, 5, 2, 8, 4, 9, 1];
    private static readonly int[] ExpectedDescending = [1, 9, 4, 2, 8, 5, 7, 3, 6];

    private static readonly TimeSpan[] Durations =
    [
        TimeSpan.MinValue, -TimeSpan.FromDays(800_000), -new TimeSpan(2, 5, 0, 0), -TimeSpan.FromHours(24),
        TimeSpan.FromHours(-2), TimeSpan.Parse("-01:00:00.5", CultureInfo.InvariantCulture),
        TimeSpan.FromTicks(-1), TimeSpan.Zero, TimeSpan.FromTicks(1),
        TimeSpan.Parse("00:30:00.1234567", CultureInfo.InvariantCulture), TimeSpan.FromHours(1),
        TimeSpan.FromHours(23) + TimeSpan.FromTicks(9_999_999), TimeSpan.FromHours(24), new TimeSpan(1, 2, 0, 0),
        TimeSpan.FromDays(800_000), TimeSpan.MaxValue,
    ];

    [Fact]
    public void DurationsCompareByLength()
    {
        foreach (var a in Durations)
            foreach (var b in Durations)
                foreach (var caseSensitive in new[] { false, true })
                    Assert.True(
                        Math.Sign(a.CompareTo(b)) == Math.Sign(EvaluationUtils.CompareConstants(a, b, caseSensitive)),
                        $"CompareConstants({a:c}, {b:c}) disagrees with TimeSpan.CompareTo.");
    }

    [Fact]
    public void ADurationComparesWithTimeOfDayTextAsBefore()
    {
        // TIME columns hold TimeSpan values, and scripts compare them with text such as '10:30:00'.
        Assert.Equal(0, EvaluationUtils.CompareConstants(new TimeSpan(10, 30, 0), "10:30:00"));
        Assert.True(EvaluationUtils.CompareConstants(new TimeSpan(10, 29, 59), "10:30:00") < 0);
        Assert.True(EvaluationUtils.CompareConstants("10:30:00", new TimeSpan(10, 30, 1)) < 0);
        Assert.True(EvaluationUtils.CompareConstants(TimeSpan.FromHours(1), "00:00:00") > 0);

        // A negative duration is earlier than any time of day, and a 24-hour-plus one later.
        Assert.True(EvaluationUtils.CompareConstants(TimeSpan.FromHours(-2), "00:00:00") < 0);
        Assert.True(EvaluationUtils.CompareConstants(TimeSpan.FromHours(-2), "01:00:00") < 0);
        Assert.True(EvaluationUtils.CompareConstants(new TimeSpan(1, 2, 0, 0), "23:59:59") > 0);
    }

    [Fact]
    public void MixedValuesIncludingDurationsHaveNoOrderingCycles()
    {
        object?[] values =
        [
            .. Durations.Cast<object?>(), 9m, -3m, "10", "abc", "", "00:00:00", "01:00:00", "23:00:00",
            "2026-01-01", new DateTime(2026, 1, 2), new DateTime(1, 1, 1), DateTime.MaxValue, "-02:00:00", null,
            "1.02:00:00", "26:00:00", "24:00:00", DateTime.Today, true,
        ];
        foreach (var a in values)
            foreach (var b in values)
            {
                Assert.Equal(-Math.Sign(EvaluationUtils.CompareConstants(a, b)), Math.Sign(EvaluationUtils.CompareConstants(b, a)));
                foreach (var c in values)
                    if (EvaluationUtils.CompareConstants(a, b) < 0 && EvaluationUtils.CompareConstants(b, c) < 0)
                        Assert.True(EvaluationUtils.CompareConstants(a, c) < 0, $"{Show(a)} < {Show(b)} < {Show(c)}, but not {Show(a)} < {Show(c)}.");
            }
    }

    [Fact]
    public void SortPrefixesAgreeWithTheComparison()
    {
        // The external sort decides by the 64-bit key prefix whenever two prefixes differ.
        object[] values =
        [
            .. Durations.Cast<object>(), "00:00:00", "01:00:00", "23:00:00", new DateTime(2026, 1, 2), 5m, "abc",
            DateTime.MinValue, DateTime.MaxValue, DateTime.Today, "24:00:00", "-02:00:00", "1.02:00:00",
        ];
        foreach (var descending in new[] { false, true })
        {
            var clause = new OrderByClause(new IdentifierExpression("k"), descending);
            foreach (var a in values)
                foreach (var b in values)
                    foreach (var caseSensitive in new[] { false, true })
                    {
                        var ka = SortKey.FromValue(a);
                        var kb = SortKey.FromValue(b);
                        var pa = ExternalSortEngine.ComputeKeyPrefix(ka, clause, caseSensitive);
                        var pb = ExternalSortEngine.ComputeKeyPrefix(kb, clause, caseSensitive);
                        if (pa == pb) continue;
                        Assert.True(
                            Math.Sign(pa.CompareTo(pb)) == Math.Sign(SortKey.Compare(ka, kb, clause, caseSensitive)),
                            $"Prefix order of {Show(a)} and {Show(b)} (desc={descending}) disagrees with the comparison.");
                        Assert.Equal(pa, ExternalSortEngine.ComputeKeyPrefix([a], [clause], caseSensitive));
                    }
        }
    }

    // Values a duration meets in scripts: other durations, dates, time-of-day and duration text,
    // numbers, plain text, booleans and NULL.
    private static readonly object?[] MixedDomain =
    [
        .. Durations.Cast<object?>(), DateTime.MinValue, new DateTime(1900, 1, 1), DateTime.Today,
        DateTime.Today.AddTicks(-1), DateTime.Today.AddDays(1), DateTime.MaxValue, new DateOnly(2026, 1, 1),
        "00:00:00", "10:30:00", "23:59:59.9999999", "24:00:00", "-02:00:00", "-01:00:00.5", "1.02:00:00",
        "26:00:00", "2026-01-01", "abc", "", 0m, 5m, -2m, "7", true, null,
    ];

    [Fact]
    public void ADurationIsEqualToExactlyWhatItComparesAsZeroAgainst()
    {
        // FND-024 QA finding: TIME -2h was equal to the text '-02:00:00' while ordering apart from it.
        foreach (var a in MixedDomain)
            foreach (var b in MixedDomain)
            {
                if (a is not TimeSpan && b is not TimeSpan) continue;
                foreach (var caseSensitive in new[] { false, true })
                    Assert.True(
                        EvaluationUtils.IsSoftEqual(a, b, caseSensitive: caseSensitive)
                            == (EvaluationUtils.CompareConstants(a, b, caseSensitive) == 0),
                        $"{Show(a)} = {Show(b)} disagrees with their comparison.");
            }
    }

    [Theory]
    [InlineData("-02:00:00", -2 * TimeSpan.TicksPerHour)]
    [InlineData("-01:00:00.5", -(TimeSpan.TicksPerHour + TimeSpan.TicksPerSecond / 2))]
    [InlineData("1.02:00:00", 26 * TimeSpan.TicksPerHour)]
    [InlineData("1.00:00:00", 24 * TimeSpan.TicksPerHour)]
    public void DurationTextIsTextUntilCast(string text, long ticks)
    {
        // VARCHAR keeps its textual identity: text that is not a time of day orders as text after
        // every duration, and never equals one. CAST(text AS TIME) is how it becomes a duration.
        var duration = TimeSpan.FromTicks(ticks);
        Assert.False(EvaluationUtils.IsSoftEqual(duration, text));
        Assert.True(EvaluationUtils.CompareConstants(duration, text) < 0);
        Assert.True(EvaluationUtils.CompareConstants(text, duration) > 0);
        Assert.Equal(0, EvaluationUtils.CompareConstants(duration, TimeSpan.Parse(text, CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void NegativeAndLongDurationsOrderTheSameAgainstEveryDate()
    {
        // No duration outside a day is anchored to today, shifted or clamped: whatever the date,
        // a negative duration is before it and a 24-hour-plus duration after it, never equal.
        object[] dates =
        [
            DateTime.MinValue, new DateTime(1, 1, 1, 0, 0, 0, 1), new DateTime(1900, 1, 1), DateTime.Today.AddTicks(-1),
            DateTime.Today, DateTime.Today.AddDays(1), new DateTime(9999, 12, 31), DateTime.MaxValue,
            new DateOnly(2026, 1, 1), "2026-01-01", "00:00:00", "23:59:59.9999999",
        ];
        foreach (var duration in Durations.Where(d => d < TimeSpan.Zero || d >= TimeSpan.FromDays(1)))
            foreach (var date in dates)
            {
                int expected = duration < TimeSpan.Zero ? -1 : 1;
                Assert.True(expected == Math.Sign(EvaluationUtils.CompareConstants(duration, date)), $"{Show(duration)} against {Show(date)}");
                Assert.True(-expected == Math.Sign(EvaluationUtils.CompareConstants(date, duration)), $"{Show(date)} against {Show(duration)}");
                Assert.False(EvaluationUtils.IsSoftEqual(duration, date), $"{Show(duration)} = {Show(date)}");
            }
    }

    [Fact]
    public void DurationsGainNoNumericOrBooleanMeaning()
    {
        // No new implicit coercion: numbers order before every duration and plain text after it,
        // as numbers order before dates and text after them; neither is ever equal to a duration.
        foreach (var duration in Durations)
        {
            foreach (object number in new object[] { 0m, -2m, 5m, "7", 0L, 3, true })
            {
                Assert.True(EvaluationUtils.CompareConstants(number, duration) < 0, $"{Show(number)} < {Show(duration)}");
                Assert.False(EvaluationUtils.IsSoftEqual(number, duration));
            }
            foreach (object text in new object[] { "abc", "", "ON" })
            {
                Assert.True(EvaluationUtils.CompareConstants(text, duration) > 0, $"{Show(text)} > {Show(duration)}");
                Assert.False(EvaluationUtils.IsSoftEqual(text, duration));
            }
        }
    }

    [Fact]
    public void ExtremeDurationsCompareWithoutOverflow()
    {
        TimeSpan[] extremes = [TimeSpan.MinValue, TimeSpan.MinValue + TimeSpan.FromTicks(1), TimeSpan.MaxValue - TimeSpan.FromTicks(1), TimeSpan.MaxValue];
        foreach (var a in extremes)
            foreach (object b in new object[] { DateTime.MinValue, DateTime.MaxValue, DateTime.Today, "12:00:00", TimeSpan.Zero })
            {
                var compare = EvaluationUtils.CompareConstants(a, b);
                Assert.NotEqual(0, compare);
                Assert.True(EvaluationUtils.TryGetTemporalOrder(a, out var order));
                Assert.Equal(a.Ticks, order.Ticks);
            }
        Assert.True(EvaluationUtils.CompareConstants(TimeSpan.MinValue, TimeSpan.MinValue + TimeSpan.FromTicks(1)) < 0);
        Assert.True(EvaluationUtils.CompareConstants(TimeSpan.MaxValue - TimeSpan.FromTicks(1), TimeSpan.MaxValue) < 0);
    }

    [Theory]
    [InlineData("Arrow", 1000)]
    [InlineData("Arrow", 3)]
    [InlineData("Json", 3)]
    public async Task ExternalSortOrdersDurationsByLength(string spillFormat, int chunkSize)
    {
        foreach (var descending in new[] { false, true })
        {
            var services = DependencyInjectionSetup.BuildServiceProvider();
            var evaluator = services.GetRequiredService<Evaluator>();
            evaluator.SpillFormat = spillFormat;
            evaluator.ExternalSortChunkSize = chunkSize;
            var engine = new ExternalSortEngine(evaluator, services.GetRequiredService<ETL_SQL.Common.ILogger>());
            var schema = new TableSchema(["id", "dur"]);
            var rows = Fixture.Select(f =>
            {
                var row = new Row(schema);
                row["id"] = (decimal)f.Id;
                row["dur"] = f.Duration;
                return row;
            }).ToAsyncEnumerable();

            var sorted = new List<Row>();
            await foreach (var row in engine.SortStreamAsync(rows, [
                new(new IdentifierExpression("dur"), descending),
                new(new IdentifierExpression("id"), false),
            ]))
                sorted.Add(row);

            Assert.Equal(descending ? ExpectedDescending : ExpectedAscending,
                sorted.Select(r => Convert.ToInt32(r["id"], CultureInfo.InvariantCulture)));
            Assert.All(sorted.Where(r => r["dur"] != null), r => Assert.IsType<TimeSpan>(r["dur"]));
            if (chunkSize < Fixture.Length)
                Assert.True(evaluator.Telemetry.SortSpillCount > 0, "The sort was expected to spill.");
        }
    }

    [Theory]
    [InlineData("Arrow", false)]
    [InlineData("Arrow", true)]
    [InlineData("Json", true)]
    public async Task TimeColumnsSortFilterAndAggregateByDuration(string spillFormat, bool spill)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.SpillFormat = spillFormat;
        evaluator.TelemetryEnabled = true;
        var settings = spill ? "SET TEMP_TABLE_SPILL_THRESHOLD = 2; SET EXTERNAL_SORT_CHUNK_SIZE = 3;" : "";
        await Run(evaluator, settings + """
            CREATE TABLE #d (id INT, dur TIME);
            INSERT INTO #d VALUES (1, '1.02:00:00'), (2, '00:00:00'), (3, '-2.05:00:00'), (4, '00:30:00.1234567'),
                (5, '-01:00:00.5'), (6, NULL), (7, '-02:00:00'), (8, '00:00:00'), (9, '01:00:00');
            """);

        await Run(evaluator, "SELECT id FROM #d ORDER BY dur ASC, id ASC;");
        Assert.Equal(ExpectedAscending, Ids(evaluator));
        await Run(evaluator, "SELECT id FROM #d ORDER BY dur DESC, id ASC;");
        Assert.Equal(ExpectedDescending, Ids(evaluator));

        await Run(evaluator, "SELECT id, ROW_NUMBER() OVER (ORDER BY dur ASC, id ASC) AS rn FROM #d ORDER BY rn;");
        Assert.Equal(ExpectedAscending, Ids(evaluator));

        await Run(evaluator, "SELECT MIN(dur) AS lo, MAX(dur) AS hi FROM #d;");
        var extremes = Assert.Single(evaluator.LastResult!.Rows);
        Assert.Equal(-new TimeSpan(2, 5, 0, 0), extremes["lo"]);
        Assert.Equal(new TimeSpan(1, 2, 0, 0), extremes["hi"]);

        await Run(evaluator, "SELECT id FROM #d WHERE dur < '00:00:00' ORDER BY id;");
        Assert.Equal([3, 5, 7], Ids(evaluator));
        await Run(evaluator, "SELECT id FROM #d WHERE dur BETWEEN '00:00:00' AND '01:00:00' ORDER BY id;");
        Assert.Equal([2, 4, 8, 9], Ids(evaluator));
        await Run(evaluator, "SELECT a.id FROM #d a, #d b WHERE b.id = 7 AND a.dur > b.dur ORDER BY a.id;");
        Assert.Equal([1, 2, 4, 5, 8, 9], Ids(evaluator));

        if (spill) Assert.True(evaluator.Telemetry.TotalSpilledBytes > 0, "The table was expected to spill.");
    }

    [Theory]
    [InlineData("Arrow", false)]
    [InlineData("Arrow", true)]
    [InlineData("Json", true)]
    public async Task TimeEqualityFollowsTheOrderInFiltersJoinsAndGroups(string spillFormat, bool spill)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.SpillFormat = spillFormat;
        evaluator.TelemetryEnabled = true;
        // The join threshold makes joins and DISTINCT pack their rows, which once turned TIME into text.
        var settings = spill ? "SET TEMP_TABLE_SPILL_THRESHOLD = 2; SET EXTERNAL_SORT_CHUNK_SIZE = 3; SET JOIN_SPILL_THRESHOLD = 1;" : "";
        await Run(evaluator, settings + """
            CREATE TABLE #d (id INT, dur TIME);
            INSERT INTO #d VALUES (1, '1.02:00:00'), (2, '00:00:00'), (3, '-2.05:00:00'), (4, '00:30:00.1234567'),
                (5, '-01:00:00.5'), (6, NULL), (7, '-02:00:00'), (8, '00:00:00'), (9, '01:00:00');
            """);

        // Text that is not a time of day stays text; CAST makes it a duration.
        await Run(evaluator, "SELECT id FROM #d WHERE dur = '-02:00:00' ORDER BY id;");
        Assert.Empty(Ids(evaluator));
        await Run(evaluator, "SELECT id FROM #d WHERE dur = CAST('-02:00:00' AS TIME) ORDER BY id;");
        Assert.Equal([7], Ids(evaluator));
        await Run(evaluator, "SELECT id FROM #d WHERE dur = '1.02:00:00' ORDER BY id;");
        Assert.Empty(Ids(evaluator));
        await Run(evaluator, "SELECT id FROM #d WHERE dur >= CAST('1.00:00:00' AS TIME) ORDER BY id;");
        Assert.Equal([1], Ids(evaluator));
        await Run(evaluator, "SELECT id FROM #d WHERE dur < CAST('-1.00:00:00' AS TIME) ORDER BY id;");
        Assert.Equal([3], Ids(evaluator));

        // Time-of-day text keeps comparing as before.
        await Run(evaluator, "SELECT id FROM #d WHERE dur = '01:00:00' ORDER BY id;");
        Assert.Equal([9], Ids(evaluator));
        await Run(evaluator, "SELECT id FROM #d WHERE dur <> '00:00:00' ORDER BY id;");
        Assert.Equal([1, 3, 4, 5, 7, 9], Ids(evaluator));

        // Joins, IN, DISTINCT and GROUP BY agree with the order: equal durations match exactly.
        await Run(evaluator, "SELECT a.id FROM #d a JOIN #d b ON a.dur = b.dur WHERE a.id <> b.id ORDER BY a.id;");
        Assert.Equal([2, 8], Ids(evaluator));
        await Run(evaluator, "SELECT a.id FROM #d a JOIN #d b ON a.dur = b.dur ORDER BY a.id;");
        Assert.Equal([1, 2, 2, 3, 4, 5, 7, 8, 8, 9], Ids(evaluator));
        await Run(evaluator, "SELECT DISTINCT dur FROM #d WHERE dur IS NOT NULL ORDER BY dur;");
        Assert.Equal(
            [-new TimeSpan(2, 5, 0, 0), TimeSpan.FromHours(-2), TimeSpan.Parse("-01:00:00.5", CultureInfo.InvariantCulture), TimeSpan.Zero,
             TimeSpan.Parse("00:30:00.1234567", CultureInfo.InvariantCulture), TimeSpan.FromHours(1), new TimeSpan(1, 2, 0, 0)],
            evaluator.LastResult!.Rows.Select(r => Assert.IsType<TimeSpan>(r["dur"])));
        await Run(evaluator, "SELECT id FROM #d WHERE dur IN (SELECT dur FROM #d WHERE id IN (3, 7)) ORDER BY id;");
        Assert.Equal([3, 7], Ids(evaluator));
        await Run(evaluator, "SELECT COUNT(DISTINCT dur) AS n FROM #d;");
        Assert.Equal(7m, Convert.ToDecimal(Assert.Single(evaluator.LastResult!.Rows)["n"], CultureInfo.InvariantCulture));
        await Run(evaluator, "SELECT MIN(id) AS id, MIN(dur) AS lo FROM #d WHERE dur IS NOT NULL GROUP BY dur ORDER BY lo;");
        Assert.Equal([3, 7, 5, 2, 4, 9, 1], Ids(evaluator));
    }

    private static Task Run(Evaluator evaluator, string sql) =>
        evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());

    private static int[] Ids(Evaluator evaluator) =>
        evaluator.LastResult!.Rows.Select(r => Convert.ToInt32(r["id"], CultureInfo.InvariantCulture)).ToArray();

    private static string Show(object? value) => value switch
    {
        null => "NULL",
        TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture),
        string text => $"'{text}'",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };
}
