using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Quality;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine
{
    /// <summary>
    /// #163 part 2 (FND-010): a declared <c>#temp</c> quarantine destination exists after the
    /// statement even when no row failed. It is empty and has the columns a one-failure capture
    /// would have had, so the documented "read the quarantine table next" examples work on clean
    /// data. An existing destination is never truncated or replaced.
    /// </summary>
    public class QuarantineEmptyDestinationTests
    {
        private const string QuarantineScript = @"
            SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name
            INTO #clean FROM #src
            ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);";

        [Fact]
        public async Task ZeroFailures_CreatesAnEmptyQuarantineTable()
        {
            var eval = NewEvaluator();
            await Seed(eval, "(1, 'a'), (2, 'b')");

            await Run(eval, QuarantineScript);

            Assert.True(eval.Connections.ContainsKey("#q"));
            Assert.Empty(await ReadRows(eval, "#q"));
            Assert.Equal(0, eval.DataQuality.RowsQuarantined);
        }

        [Fact]
        public async Task ZeroFailures_LaterStatementsCanReadTheQuarantineTable()
        {
            var eval = NewEvaluator();
            await Seed(eval, "(1, 'a')");

            await Run(eval, QuarantineScript + @"
                SELECT Name, __dq_rule INTO #review FROM #q;");

            Assert.True(eval.Connections.ContainsKey("#review"));
            Assert.Empty(await ReadRows(eval, "#review"));
        }

        [Fact]
        public async Task ZeroFailures_HasTheSameColumnsAsTheOneFailureCase()
        {
            var clean = NewEvaluator();
            await Seed(clean, "(1, 'a')");
            await Run(clean, QuarantineScript);

            var failing = NewEvaluator();
            await Seed(failing, "(NULL, 'a')");
            await Run(failing, QuarantineScript);

            var expected = (await failing.Connections["#q"].GetColumnsAsync()).ToList();
            var actual = (await clean.Connections["#q"].GetColumnsAsync()).ToList();

            Assert.Contains("Name", expected);
            Assert.Contains(DataQualityColumns.OriginRowId, expected);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public async Task ZeroFailures_StewardHandledTempTargetIsAlsoCreated()
        {
            var eval = NewEvaluator();
            await Seed(eval, "(1, 'a')");

            await Run(eval, @"
                SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name
                INTO #clean FROM #src
                ON FAILURE QUARANTINE TO #q;");

            Assert.True(eval.Connections.ContainsKey("#q"));
            Assert.Empty(await ReadRows(eval, "#q"));
        }

        [Fact]
        public async Task NonzeroFailures_StillCaptureTheFailedRows()
        {
            var eval = NewEvaluator();
            await Seed(eval, "(1, 'a'), (NULL, 'b')");

            await Run(eval, QuarantineScript);

            var row = Assert.Single(await ReadRows(eval, "#q"));
            Assert.Equal("b", row["Name"]);
            Assert.Equal(1, await CountRows(eval, "#clean"));
        }

        [Fact]
        public async Task ZeroFailures_LeaveAnExistingQuarantineTableUntouched()
        {
            var eval = NewEvaluator();
            await Seed(eval, "(1, 'a')");
            await Run(eval, @"
                CREATE TABLE #q (Note VARCHAR(20));
                INSERT INTO #q (Note) VALUES ('kept');");
            var before = eval.Connections["#q"];

            await Run(eval, QuarantineScript);

            Assert.Same(before, eval.Connections["#q"]);
            var row = Assert.Single(await ReadRows(eval, "#q"));
            Assert.Equal("kept", row["Note"]);
            Assert.Equal(new[] { "Note" }, (await eval.Connections["#q"].GetColumnsAsync()).ToArray());
        }

        [Fact]
        public async Task ZeroFailures_AfterAnEarlierCapture_KeepThatCapture()
        {
            var eval = NewEvaluator();
            await Seed(eval, "(NULL, 'first')");
            await Run(eval, QuarantineScript);

            await Run(eval, "DELETE FROM #src; INSERT INTO #src (Id, Name) VALUES (1, 'clean');");
            await Run(eval, QuarantineScript);

            var row = Assert.Single(await ReadRows(eval, "#q"));
            Assert.Equal("first", row["Name"]);
        }

        [Fact]
        public async Task ZeroFailures_DoNotCreateANonTempDestination()
        {
            // Persistent destinations are out of this correction's scope: zero failures make no
            // connection, no table and no error there, exactly as before.
            var eval = NewEvaluator();
            await Seed(eval, "(1, 'a')");

            await Run(eval, @"
                SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name
                INTO #clean FROM #src
                ON FAILURE QUARANTINE TO nosuch.quarantine_rows;");

            Assert.False(eval.Connections.ContainsKey("nosuch.quarantine_rows"));
            Assert.False(eval.Connections.ContainsKey("nosuch"));
            Assert.Equal(1, await CountRows(eval, "#clean"));
        }

        // ── Zero input rows ────────────────────────────────────────────────
        // A statement can read no row at all and still know the columns a captured row would have
        // had: the source declares them. Where the captured row is the source row, that is the
        // expected schema and the table is created from it. Where the captured row is something the
        // pipeline builds (an aggregate row, a joined row), no row means no known schema, and
        // nothing is created rather than a guessed table.

        private const string ShapeSetup = @"
            CREATE TABLE #src (Id INT, Name VARCHAR(100));
            CREATE TABLE #o (Name VARCHAR(100), V INT);
            INSERT INTO #o (Name, V) VALUES ('a', 1);";

        [Theory]
        [InlineData("streaming", "SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name FROM #src")]
        [InlineData("into", "SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name INTO #clean FROM #src")]
        [InlineData("alias", "SELECT s.Id EXPECT NOT NULL ON FAILURE QUARANTINE, s.Name INTO #clean FROM #src s")]
        [InlineData("order-by", "SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name INTO #clean FROM #src ORDER BY Name")]
        [InlineData("limit", "SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name INTO #clean FROM #src ORDER BY Id LIMIT 5")]
        [InlineData("unique", "SELECT Id EXPECT UNIQUE ON FAILURE QUARANTINE, Name INTO #clean FROM #src")]
        // DISTINCT validates the source rows before it de-duplicates them.
        [InlineData("distinct", "SELECT DISTINCT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name INTO #clean FROM #src")]
        [InlineData("derived", "SELECT d.Id EXPECT NOT NULL ON FAILURE QUARANTINE, d.Name INTO #clean FROM (SELECT Id, Name FROM #src) d")]
        // A bare ROW_NUMBER() is numbered as rows stream; the validated row is still the source row.
        [InlineData("row-number", "SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name, ROW_NUMBER() OVER () AS Rn INTO #clean FROM #src")]
        public async Task NoInputRows_KnownSourceSchema_CreateTheOneFailureTable(string shape, string select)
        {
            var sql = select + " ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);";
            var failingSeed = shape == "unique" ? "(1, 'a'), (1, 'b')" : "(NULL, 'a')";

            var failing = NewEvaluator();
            await Run(failing, ShapeSetup + $" INSERT INTO #src (Id, Name) VALUES {failingSeed};");
            await Run(failing, sql);
            var expected = (await failing.Connections["#q"].GetColumnsAsync()).ToList();

            var empty = NewEvaluator();
            await Run(empty, ShapeSetup);
            await Run(empty, sql);

            Assert.True(empty.Connections.ContainsKey("#q"), $"{shape}: #q was not created");
            Assert.Empty(await ReadRows(empty, "#q"));
            Assert.Equal(expected, (await empty.Connections["#q"].GetColumnsAsync()).ToList());
        }

        [Fact]
        public async Task WhereRemovesEveryRow_CreatesTheOneFailureTable()
        {
            const string sql = @"
                SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name
                INTO #clean FROM #src WHERE Name <> 'a'
                ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);";

            var failing = NewEvaluator();
            await Seed(failing, "(NULL, 'b')");
            await Run(failing, sql);
            var expected = (await failing.Connections["#q"].GetColumnsAsync()).ToList();

            var filtered = NewEvaluator();
            await Seed(filtered, "(1, 'a'), (NULL, 'a')");
            await Run(filtered, sql);

            Assert.True(filtered.Connections.ContainsKey("#q"));
            Assert.Empty(await ReadRows(filtered, "#q"));
            Assert.Equal(expected, (await filtered.Connections["#q"].GetColumnsAsync()).ToList());
        }

        [Theory]
        // The captured row of an aggregate is the engine's aggregate row, not a source row.
        [InlineData("group-by", "", "SELECT MAX(Id) AS M EXPECT NOT NULL ON FAILURE QUARANTINE, Name INTO #clean FROM #src GROUP BY Name")]
        // RIGHT and FULL outer joins with zero input rows on either side have no fixed FROM-side schema (#253 out of scope).
        [InlineData("right-join", "DELETE FROM #o;", "SELECT s.Id EXPECT NOT NULL ON FAILURE QUARANTINE, o.V INTO #clean FROM #src s RIGHT JOIN #o o ON s.Name = o.Name")]
        [InlineData("full-join", "DELETE FROM #o;", "SELECT s.Id EXPECT NOT NULL ON FAILURE QUARANTINE, o.V INTO #clean FROM #src s FULL JOIN #o o ON s.Name = o.Name")]
        // With ORDER BY the window runs in the pipeline, which builds the row it validates.
        [InlineData("windowed", "", "SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name, ROW_NUMBER() OVER () AS Rn INTO #clean FROM #src ORDER BY Id")]
        public async Task NoInputRows_PipelineBuiltCapture_CreatesNothing(string shape, string seed, string select)
        {
            var eval = NewEvaluator();
            await Run(eval, ShapeSetup + seed);

            await Run(eval, select + " ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);");

            Assert.False(eval.Connections.ContainsKey("#q"), $"{shape}: #q was created from a guessed schema");
        }

        [Theory]
        [InlineData("inner-join-unmatched", "INSERT INTO #src (Id, Name) VALUES (1, 'unmatched');", "SELECT s.Id EXPECT NOT NULL ON FAILURE QUARANTINE, o.V INTO #clean FROM #src s INNER JOIN #o o ON s.Name = o.Name")]
        [InlineData("inner-join-empty", "", "SELECT s.Id EXPECT NOT NULL ON FAILURE QUARANTINE, o.V INTO #clean FROM #src s INNER JOIN #o o ON s.Name = o.Name")]
        [InlineData("left-join-empty", "", "SELECT s.Id EXPECT NOT NULL ON FAILURE QUARANTINE, o.V INTO #clean FROM #src s LEFT JOIN #o o ON s.Name = o.Name")]
        public async Task NoInputRows_InnerOrLeftJoin_CreatesEmptyQuarantineTarget(string shape, string seed, string select)
        {
            var eval = NewEvaluator();
            await Run(eval, ShapeSetup + seed);

            await Run(eval, select + " ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);");

            Assert.True(eval.Connections.ContainsKey("#q"), $"{shape}: expected empty #q to be created");
            Assert.Empty(await ReadRows(eval, "#q"));

            var cols = (await eval.Connections["#q"].GetColumnsAsync()).ToList();
            Assert.Contains("Id", cols);
            Assert.Contains("Name", cols);
            Assert.Contains(DataQualityColumns.OriginRowId, cols);
            Assert.DoesNotContain("V", cols);
            Assert.DoesNotContain("o.V", cols);

            // Compare exact non-DQ columns against a single-source empty capture (FROM-side shape).
            var baseline = NewEvaluator();
            await Run(baseline, ShapeSetup);
            await Run(baseline, "SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name INTO #clean FROM #src ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);");
            var expectedCols = (await baseline.Connections["#q"].GetColumnsAsync()).ToList();
            Assert.Equal(expectedCols, cols);
        }

        [Fact]
        public async Task NoInputRows_SourceWithNoKnownColumns_CreatesNothing()
        {
            var eval = NewEvaluator();
            eval.Connections["#src"] = new InMemoryDataSource();

            await Run(eval, QuarantineScript);

            Assert.False(eval.Connections.ContainsKey("#q"));
        }

        [Fact]
        public async Task NoInputRows_DryRun_CreatesNothing()
        {
            var eval = NewEvaluator();
            await Run(eval, ShapeSetup);

            await Run(eval, "SET DATA_QUALITY_DRY_RUN = ON;" + QuarantineScript);

            Assert.False(eval.Connections.ContainsKey("#q"));
        }

        [Fact]
        public async Task NoInputRows_LeaveAnExistingQuarantineTableUntouched()
        {
            var eval = NewEvaluator();
            await Run(eval, ShapeSetup + @"
                CREATE TABLE #q (Note VARCHAR(20));
                INSERT INTO #q (Note) VALUES ('kept');");
            var before = eval.Connections["#q"];

            await Run(eval, QuarantineScript);

            Assert.Same(before, eval.Connections["#q"]);
            Assert.Equal("kept", Assert.Single(await ReadRows(eval, "#q"))["Note"]);
            Assert.Equal(new[] { "Note" }, (await eval.Connections["#q"].GetColumnsAsync()).ToArray());
        }

        [Fact]
        public async Task NoInputRows_DoNotCreateANonTempDestination()
        {
            var eval = NewEvaluator();
            await Run(eval, ShapeSetup);

            await Run(eval, @"
                SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name
                INTO #clean FROM #src
                ON FAILURE QUARANTINE TO nosuch.quarantine_rows;");

            Assert.False(eval.Connections.ContainsKey("nosuch.quarantine_rows"));
            Assert.False(eval.Connections.ContainsKey("nosuch"));
        }

        [Fact]
        public async Task DryRun_DoesNotCreateTheQuarantineTable()
        {
            var eval = NewEvaluator();
            await Seed(eval, "(1, 'a')");

            await Run(eval, "SET DATA_QUALITY_DRY_RUN = ON;" + QuarantineScript);

            Assert.False(eval.Connections.ContainsKey("#q"));
        }

        [Fact]
        public async Task ZeroFailures_StreamingPathCreatesTheTable()
        {
            // A single-table SELECT with no ORDER BY / GROUP BY takes the streaming engine.
            var eval = NewEvaluator();
            await Seed(eval, "(1, 'a'), (2, 'b')");

            await Run(eval, @"
                SELECT Id EXPECT NOT NULL ON FAILURE QUARANTINE, Name
                FROM #src
                ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);");

            Assert.True(eval.Connections.ContainsKey("#q"));
            Assert.Empty(await ReadRows(eval, "#q"));
        }

        [Fact]
        public async Task ZeroFailures_UniquePrePassPathCreatesTheTable()
        {
            var eval = NewEvaluator();
            await Seed(eval, "(1, 'a'), (2, 'b')");

            await Run(eval, @"
                SELECT Id EXPECT UNIQUE ON FAILURE QUARANTINE, Name
                INTO #clean FROM #src
                ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);");

            Assert.True(eval.Connections.ContainsKey("#q"));
            Assert.Empty(await ReadRows(eval, "#q"));
            Assert.Equal(2, await CountRows(eval, "#clean"));
        }

        [Theory]
        [InlineData("COMMIT")]
        [InlineData("ROLLBACK")]
        public async Task InsideATransaction_EmptyTableFollowsTheOneFailureCase(string ending)
        {
            // Whatever a transaction ending does to a one-failure #q, it must do the same to the
            // empty one: same existence, same (empty or not) contents rule.
            var failing = NewEvaluator();
            await Seed(failing, "(NULL, 'a')");
            await Run(failing, "BEGIN TRANSACTION;" + QuarantineScript + ending + ";");

            var clean = NewEvaluator();
            await Seed(clean, "(1, 'a')");
            await Run(clean, "BEGIN TRANSACTION;" + QuarantineScript + ending + ";");

            Assert.Equal(failing.Connections.ContainsKey("#q"), clean.Connections.ContainsKey("#q"));
            if (clean.Connections.ContainsKey("#q"))
                Assert.Empty(await ReadRows(clean, "#q"));
        }

        // ── Harness ────────────────────────────────────────────────────────

        private static Evaluator NewEvaluator() =>
            DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        private static Task Seed(Evaluator eval, string valuesList) => Run(eval, $@"
            CREATE TABLE #src (Id INT, Name VARCHAR(100));
            INSERT INTO #src (Id, Name) VALUES {valuesList};");

        private static async Task Run(Evaluator eval, string sql) =>
            await eval.Evaluate(new Lexer(sql).TokenizeToScript());

        private static async Task<int> CountRows(Evaluator eval, string table) =>
            (await ReadRows(eval, table)).Count;

        private static async Task<List<Row>> ReadRows(Evaluator eval, string table)
        {
            var rows = new List<Row>();
            if (!eval.Connections.TryGetValue(table, out var source)) return rows;
            await foreach (var batch in source.ReadBatches(1000))
                rows.AddRange(batch.Rows);
            return rows;
        }
    }
}
