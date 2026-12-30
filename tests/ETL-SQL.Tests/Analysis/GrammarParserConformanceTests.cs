using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Analysis.Linting.Grammar;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.Analysis
{
    /// <summary>
    /// Proves the grammar state tree is a faithful model of the production parser on a curated corpus
    /// of complete statements covering the main authoring workflows. The fuzzer measures this
    /// statistically at scale; these tests pin the invariant for specific, human-readable cases so a
    /// regression names the exact statement that drifted.
    ///
    /// Two directions:
    ///   Recall    — every statement the parser accepts, the grammar must also accept (otherwise
    ///               completion would stop offering valid next tokens mid-statement).
    ///   Precision — the grammar must reject what the parser rejects (otherwise completion would
    ///               suggest tokens that lead to invalid SQL).
    /// </summary>
    public class GrammarParserConformanceTests
    {
        private static List<Token> Tokenize(string sql) => new Lexer(sql).Tokenize();

        private static bool ParserAccepts(string sql)
        {
            var parsed = new Parser(Tokenize(sql), sql).Parse();
            return !parsed.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        }

        private static bool GrammarAccepts(string sql, out string? error) =>
            DefaultGrammar.Build().ValidateSequence(Tokenize(sql), out error, requireComplete: true);

        // The built grammar hands a complete sequence to the production parser as its final check,
        // so the state transitions alone are tested here, without that check.
        private static bool StateTransitionsAccept(string sql, out string? error) =>
            DefaultGrammar.Build(requireParserAcceptance: false).ValidateSequence(Tokenize(sql), out error, requireComplete: true);

        // Complete, valid statements across the main authoring workflows.
        public static IEnumerable<object[]> ValidStatements() => new[]
        {
            new object[] { "CREATE BUTTON JumpBtn AS (ACTIONS (ON_CLICK = (NAVIGATE_PAGE('Overview'), HIDE_MODAL(DetailsBox), REFRESH_REPORT)));" },
            new object[] { "CREATE VISUAL SalesByRegion AS BAR (SOURCE = #sales, EMIT_FILTER (TARGETS = (Detail, Totals)));" },
            // SELECT shapes
            new object[] { "SELECT * FROM src.Users;" },
            new object[] { "SELECT UserID, UserName FROM src.Users WHERE UserID > 5;" },
            new object[] { "SELECT DISTINCT Region FROM src.Sales ORDER BY Region DESC;" },
            new object[] { "SELECT COUNT(*) AS cnt FROM src.Sales GROUP BY Region HAVING COUNT(*) > 1;" },
            // Joins / aliases
            new object[] { "SELECT u.UserID, o.Total FROM src.Users u JOIN src.Orders o ON u.UserID = o.UserID;" },
            new object[] { "SELECT * FROM src.Users u LEFT JOIN src.Orders o ON u.UserID = o.UserID;" },
            // CTE
            new object[] { "WITH t AS (SELECT * FROM src.Users) SELECT * FROM t;" },
            // Window / OVER / QUALIFY
            new object[] { "SELECT UserID, ROW_NUMBER() OVER (PARTITION BY Region ORDER BY Total DESC) AS rn FROM src.Sales;" },
            new object[] { "SELECT UserID FROM src.Sales QUALIFY ROW_NUMBER() OVER (ORDER BY Total) = 1;" },
            // DML
            new object[] { "INSERT INTO src.Users (UserID, UserName) VALUES (1, 'Alice');" },
            new object[] { "UPDATE src.Users SET UserName = 'Bob' WHERE UserID = 1;" },
            new object[] { "DELETE FROM src.Users WHERE UserID = 1;" },
            new object[] { "ALTER TABLE #t DROP COLUMN c;" },
            new object[] { "ALTER TABLE #t RENAME COLUMN a TO b;" },
            // Connections
            new object[] { "CREATE CONNECTION src AS MSSQL (PASSWORD = 'abc');" },
            new object[] { "CREATE CONNECTION f AS FLATFILE (PATH = 'C:\\data.csv', COMPRESS = ON);" },
            // Native capture lists, capture variables, and dynamic SQL text after INTO
            new object[] { "EXECUTE src INTO #a, _, #b BEGIN SELECT 1; SELECT 2; SELECT 3; END;" },
            new object[] { "EXECUTE src INTO #a, _ (@wm, @n) WITH (@id) BEGIN SELECT 1; SELECT 2, 3; END;" },
            new object[] { "EXEC ('SELECT 1; SELECT 2') AT src INTO #a, #b (@n);" },
            new object[] { "EXECUTE src.dbo.GetRows INTO _ (@wm, @n);" },
            new object[] { "EXECUTE src INTO #a (@query);" },
            new object[] { "EXECUTE src INTO #a (CONCAT('SELECT ', @n));" },
            new object[] { "EXECUTE src INTO #a (@n) (CONCAT('SELECT ', CONCAT('1', '2')));" },
            new object[] { "EXECUTE src INTO #a (@n) OPTION (RETRY = 1) BEGIN SELECT 1; END;" },
            // File operations
            new object[] { "COMPRESS FILE 'C:\\raw.csv' TO 'C:\\raw.zip' WITH (OVERWRITE = ON);" },
            new object[] { "ENCRYPT FILE 'C:\\raw.csv' TO 'C:\\raw.pgp' PASSWORD 'Secret123';" },
            // WAITFOR FILE UNLOCKED — the grammar modelled only DELAY/TIME/(condition), so these
            // valid statements linted as syntax errors ("Unexpected token 'FILE'").
            new object[] { "WAITFOR FILE UNLOCKED 'C:\\drop\\export.csv';" },
            new object[] { "WAITFOR FILE UNLOCKED 'C:\\drop\\export.csv' WITH (TIMEOUT = 120);" },
            new object[] { "WAITFOR FILE UNLOCKED 'C:\\drop\\export.csv' WITH (TIMEOUT = 120, POLL_INTERVAL_MS = 500);" },
            // The parser also accepts the options bare, without the WITH(...) wrapper
            // (ParseWaitForFileStatement's else-branch), so the grammar must accept that shape too.
            new object[] { "WAITFOR FILE UNLOCKED 'C:\\drop\\export.csv' TIMEOUT 120;" },
            new object[] { "WAITFOR FILE UNLOCKED 'C:\\drop\\export.csv' TIMEOUT 120 POLL_INTERVAL_MS 500;" },
            // Control flow
            new object[] { "IF @x > 1 BEGIN SELECT 1; END;" },
            new object[] { "WHILE @x < 10 BEGIN SET @x = @x + 1; END;" },
            new object[] { "DECLARE @x INT;" },
            new object[] { "SET @x = 5;" },
            // Native blocks with OPTION (TODO NT02/NT03): the state tree had no OPTION, so the
            // EXEC ... AT form linted as a syntax error and EXECUTE only passed through the
            // permissive tail after WITH (...).
            new object[] { "EXEC ('CALL rebuild()') AT dw OPTION (TIMEOUT_SECONDS = 600, RETRY = 1);" },
            new object[] { "EXEC ('SELECT 1') AT dw INTO #t OPTION (RETRY = 2);" },
            new object[] { "EXECUTE dw OPTION (TIMEOUT_SECONDS = 30) BEGIN SELECT 1; END" },
            new object[] { "EXECUTE dw INTO #t OPTION (TIMEOUT_SECONDS = @t) BEGIN SELECT 1; END" },
        };

        // Statements the parser rejects at a token the state tree models: the state transitions
        // alone must reject them, without the parser's final check.
        public static IEnumerable<object[]> InvalidStatements() => new[]
        {
            new object[] { "CREATE CONNECTION c WITH (PATH = 'x');" },   // WITH instead of AS TYPE(...)
            new object[] { "CREATE CONNECTION c AS MSSQL PATH = 'x';" }, // missing parentheses
            new object[] { "SELECT FROM WHERE;" },                       // no columns
        };

        // Statements the state tree cannot reject on its own: it validates a prefix and has no
        // accepting states, so a statement cut short passes, and DDL after ALTER/CREATE <kind> is a
        // wildcard tail. The built grammar rejects them through the parser's final check.
        public static IEnumerable<object[]> InvalidStatementsTheParserRejects() => new[]
        {
            new object[] { "CREATE BUTTON JumpBtn AS (ACTIONS (ON_CLICK = EMIT_FILTER (TARGETS = (Detail))));" },
            new object[] { "COMPRESS 'C:\\raw.csv';" },                  // legacy short form: no TO
            new object[] { "ALTER TABLE #t RENAME COLUMN a b;" },        // RENAME needs TO
            new object[] { "SELECT ;" },                                 // empty select list
        };

        [Theory]
        [Trait("CompatBreak", "0.25")]
        [InlineData("SHOW;", "eng.tables")]
        [InlineData("SHOW missing;", "eng.tables")]
        [InlineData("SHOW DATASETS;", "eng.datasets")]
        public void ShowGuidanceUsesEngineQueries(string sql, string replacement)
        {
            var diagnostic = Assert.Single(new Parser(Tokenize(sql), sql).Parse().Diagnostics);
            Assert.Contains(replacement, diagnostic.Message);
            Assert.DoesNotContain("Expected PROFILE", diagnostic.Message);
            Assert.Null(DefaultGrammar.Build().GetStartNode("SHOW"));
        }

        [Theory]
        [InlineData("SHOW PORTAL USAGE METRICS;", false)]
        [InlineData("SELECT * INTO #metrics FROM eng.usage_metrics(30);", true)]
        [InlineData("SELECT * INTO #ops FROM eng.operational_metrics;", true)]
        public void PortalMetricsUseSelectInsideNativeBlock(string inner, bool valid)
        {
            var sql = $"EXECUTE portal BEGIN {inner} END;";
            var block = Assert.IsType<ETL_SQL.Core.ExecutePushdownStatement>(new Parser(Tokenize(sql), sql).ParseStatement());
            Assert.Equal(valid, ParserAccepts(block.SqlText));
        }

        [Theory]
        [InlineData("ALTER")]
        [InlineData("REPLACE")]
        [Trait("CompatBreak", "0.25")]
        public void BookmarkDoesNotSilentlyDiscardCreationMode(string modifier)
        {
            const string plain = "CREATE BOOKMARK NorthView AS (PAGE = Main);";
            Grammar_Accepts_EverythingTheParserAccepts(plain);
            var sql = plain.Replace("CREATE ", $"CREATE OR {modifier} ");
            var error = Assert.Throws<ETL_SQL.Core.Common.Exceptions.SyntaxException>(() => new Parser(Tokenize(sql), sql).ParseStatement());
            Assert.Contains("not supported for BOOKMARK", error.Message);
            Assert.False(StateTransitionsAccept(sql, out _));
        }

        [Theory]
        [InlineData("CREATE TAG Item;")]
        [InlineData("CREATE LINEAGE Item;")]
        public void RetiredCreateKindsAreNotSuggested(string sql)
        {
            Assert.False(ParserAccepts(sql));
            Assert.False(StateTransitionsAccept(sql, out _));
        }

        [Theory]
        [InlineData("CREATE TABLE IF NOT EXISTS #stage (id INT);")]
        [InlineData("CREATE OR ALTER BUTTON JumpBtn AS (ACTIONS (ON_CLICK = BACK));")]
        [InlineData("CREATE OR REPLACE BUTTON JumpBtn AS (ACTIONS (ON_CLICK = BACK));")]
        [InlineData("DROP TOOL IF EXISTS MyTool;")]
        public void LifecycleSyntaxSurvivesFormatting(string sql)
        {
            var statement = new Parser(Tokenize(sql), sql).ParseStatement();
            var formatted = statement.ToSql();
            Assert.True(ParserAccepts(formatted), formatted);
            Assert.Equal(sql, formatted);
        }

        [Theory]
        [InlineData("ON", true)]
        [InlineData("OFF", false)]
        [Trait("CompatBreak", "0.25")]
        public void PersistenceRoundTripsThroughBothFormatters(string value, bool enabled)
        {
            var sql = $"SET PERSIST {value};";
            var statement = new Parser(Tokenize(sql), sql).ParseStatement();
            foreach (var text in new[] { ETL_SQL.Core.Formatting.SqlFormatter.Format(sql), statement.ToSql() })
            {
                Assert.True(ParserAccepts(text), text);
                Assert.Equal(enabled, Assert.IsType<ETL_SQL.Core.SetPersistStatement>(new Parser(Tokenize(text), text).ParseStatement()).Enabled);
            }
            Assert.Equal(sql, statement.ToSql());
        }

        [Theory]
        [InlineData("PROFILE", false)]
        [InlineData("PROFILING", false)]
        [InlineData("PERSIST", false)]
        [InlineData("WHAT_IF", false)]
        [InlineData("SPILL_ENCRYPTION", false)]
        [InlineData("SPILL_COMPRESSION", false)]
        [InlineData("NO_SAVE_CONNECTION", true)]
        [InlineData("NO_SAVE_SENSITIVE", true)]
        [InlineData("CONNECTION_ENCRYPTION", true)]
        [InlineData("ALLOW_PLAINTEXT_SECRETS", true)]
        public void BooleanSettingGrammarMatchesParser(string setting, bool allowsEquals)
        {
            foreach (var value in new[] { "ON", "OFF" })
            {
                Grammar_Accepts_EverythingTheParserAccepts($"SET {setting} {value};");
                var assignment = $"SET {setting} = {value};";
                Assert.Equal(allowsEquals, ParserAccepts(assignment));
                Assert.Equal(allowsEquals, StateTransitionsAccept(assignment, out _));
            }
        }

        [Theory]
        [MemberData(nameof(ValidStatements))]
        public void Grammar_Accepts_EverythingTheParserAccepts(string sql)
        {
            Assert.True(ParserAccepts(sql), $"Corpus sample should be valid SQL but the parser rejected it: {sql}");

            bool grammarAccepts = GrammarAccepts(sql, out var error);
            Assert.True(grammarAccepts,
                $"Grammar recall gap — the parser accepts this but the grammar rejected it (completion would " +
                $"stop suggesting valid next tokens):\n{sql}\nError: {error}");
            Assert.True(StateTransitionsAccept(sql, out error),
                $"Grammar state transitions reject a statement the parser accepts:\n{sql}\nError: {error}");
        }

        [Theory]
        [MemberData(nameof(InvalidStatements))]
        public void Grammar_Rejects_WhatTheParserRejects(string sql)
        {
            Assert.False(ParserAccepts(sql), $"Corpus 'invalid' sample was actually accepted by the parser: {sql}");

            bool grammarAccepts = StateTransitionsAccept(sql, out _);
            Assert.False(grammarAccepts,
                $"Grammar precision gap — the parser rejects this but the grammar accepted it (completion would " +
                $"suggest tokens leading to invalid SQL):\n{sql}");
        }

        [Theory]
        [MemberData(nameof(InvalidStatementsTheParserRejects))]
        public void BuiltGrammar_Rejects_WhatOnlyTheParserCanJudge(string sql)
        {
            Assert.False(ParserAccepts(sql), $"Corpus 'invalid' sample was actually accepted by the parser: {sql}");
            Assert.False(GrammarAccepts(sql, out _), $"The built grammar accepted SQL the parser rejects:\n{sql}");
        }
    }
}
