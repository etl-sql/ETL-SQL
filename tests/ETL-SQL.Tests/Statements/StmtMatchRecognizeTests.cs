using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements
{
    public class StmtMatchRecognizeTests
    {
        private static Evaluator Build()
            => DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        private static Script Parse(string sql)
            => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

        [Fact]
        public async Task MatchRecognize_DetectsLinearPatternWithMeasures()
        {
            var ev = Build();
            var sql = @"
                SELECT start_ts, end_ts
                FROM (VALUES
                    ('acct1', 1, 10),
                    ('acct1', 2, 80),
                    ('acct1', 3, 90),
                    ('acct1', 4, 20)
                ) AS e(account_id, ts, amount)
                MATCH_RECOGNIZE (
                    PARTITION BY account_id
                    ORDER BY ts
                    MEASURES FIRST(A.ts) AS start_ts, LAST(B.ts) AS end_ts
                    ONE ROW PER MATCH
                    PATTERN (A B+)
                    DEFINE A AS A.amount < 50, B AS B.amount >= 80
                ) AS mr;";

            var batch = await ev.ExecuteQuery(Parse(sql).Statements[0]).FirstAsync();

            Assert.Single(batch.Rows);
            Assert.Equal(1m, Convert.ToDecimal(batch.Rows[0]["start_ts"]));
            Assert.Equal(3m, Convert.ToDecimal(batch.Rows[0]["end_ts"]));
        }

        [Fact]
        public async Task MatchRecognize_AllRowsPerMatch_EmitsClassifier()
        {
            var ev = Build();
            var sql = @"
                SELECT *
                FROM (VALUES (1, 10), (2, 20)) AS e(ts, amount)
                MATCH_RECOGNIZE (
                    ORDER BY ts
                    ALL ROWS PER MATCH
                    PATTERN (A+)
                    DEFINE A AS A.amount >= 10
                ) AS mr
                ORDER BY match_number, classifier;";

            var batch = await ev.ExecuteQuery(Parse(sql).Statements[0]).FirstAsync();

            Assert.Equal(2, batch.Rows.Count);
            Assert.Contains("match_number", batch.ColumnNames);
            Assert.Contains("classifier", batch.ColumnNames);
            Assert.All(batch.Rows, row => Assert.Equal("A", row["classifier"]?.ToString()));
            Assert.All(batch.Rows, row => Assert.Equal(1m, Convert.ToDecimal(row["match_number"])));
        }

        // #414. The measures used to read the wrong rows, and {2,3} was read as a variable.
        [Trait("CompatBreak", "0.24")]
        [Fact]
        public async Task MatchRecognize_Measures_use_all_rows_and_variables_give_rows_back()
        {
            var sql = @"
                SELECT highest, n, last_a, last_b
                FROM (VALUES (1, 60), (2, 90), (3, 70), (4, 80), (5, 10)) AS e(ts, amount)
                MATCH_RECOGNIZE (
                    ORDER BY ts
                    MEASURES MAX(amount) AS highest, COUNT(*) AS n, A.ts AS last_a, B.ts AS last_b
                    PATTERN (A{2,5} B)
                    DEFINE A AS A.amount > 50, B AS B.amount > 75
                ) AS mr;";

            var rows = (await Build().ExecuteQuery(Parse(sql).Statements[0]).ToListAsync()).SelectMany(b => b.Rows).ToList();

            var row = Assert.Single(rows);
            Assert.Equal([90, 4, 3, 4], new[] { "highest", "n", "last_a", "last_b" }.Select(c => Convert.ToInt32(row[c])));
        }

        [Trait("CompatBreak", "0.24")]
        [Theory]
        [InlineData("(A | B)", "")]
        [InlineData("((A B)+)", "")]
        [InlineData("(A+? B)", "")]
        [InlineData("(A B)", "AFTER MATCH SKIP TO LAST B")]
        public async Task MatchRecognize_What_is_not_supported_is_an_error(string pattern, string skip)
        {
            var script = Parse($"SELECT * FROM (VALUES (1), (2)) AS e(ts) MATCH_RECOGNIZE (ORDER BY ts MEASURES A.ts AS x {skip} PATTERN {pattern} DEFINE A AS A.ts > 0) AS mr;");
            if (script.Diagnostics.Count > 0) return;

            await Assert.ThrowsAnyAsync<Exception>(async () => await Build().ExecuteQuery(script.Statements[0]).ToListAsync());
        }

        [Fact]
        public async Task MatchRecognize_OverlappingMatches_StopAtTheMemoryGrant()
        {
            var ev = Build();
            ev.OperatorMemoryGrantMB = 1;
            var values = string.Join(", ", Enumerable.Range(1, 400).Select(i => $"({i})"));
            var sql = $"SELECT id FROM (VALUES {values}) AS e(id) MATCH_RECOGNIZE (ORDER BY id MEASURES COUNT(*) AS n "
                + "ALL ROWS PER MATCH AFTER MATCH SKIP TO NEXT ROW PATTERN (A+) DEFINE A AS A.id > 0) AS mr;";

            var error = await Assert.ThrowsAnyAsync<System.Exception>(async () => await ev.ExecuteQuery(Parse(sql).Statements[0]).ToListAsync());

            Assert.Contains("MATCH_RECOGNIZE exceeded its memory grant", error.Message);
        }
    }
}
