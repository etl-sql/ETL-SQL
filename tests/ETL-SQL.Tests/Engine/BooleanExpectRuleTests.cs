using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Quality;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine
{
    /// <summary>
    /// GitHub #167: <c>TRUE</c> and <c>FALSE</c> in <c>EXPECT = …</c> and <c>EXPECT [NOT] IN (…)</c>.
    /// The rule must accept exactly the rows the equivalent <c>EXPECT EXPR</c> predicate accepts, so
    /// each case runs both forms over the same rows and compares the surviving ids.
    /// </summary>
    public class BooleanExpectRuleTests
    {
        // Flag BIT holds real booleans; Txt holds text that may or may not read as one.
        private const string Rows = @"
            CREATE TABLE #b (Id INT, Flag BIT, Txt VARCHAR(20));
            INSERT INTO #b (Id, Flag, Txt) VALUES
                (1, TRUE, 'true'), (2, FALSE, 'FALSE'), (3, NULL, NULL), (4, TRUE, '0'),
                (5, FALSE, 'on'), (6, TRUE, 'OFF'), (7, FALSE, 'no'), (8, TRUE, 'False');";

        [Theory]
        [InlineData("Flag", "= FALSE", "Flag = FALSE")]
        [InlineData("Flag", "= TRUE", "Flag = TRUE")]
        [InlineData("Flag", "IN (FALSE)", "Flag IN (FALSE)")]
        [InlineData("Flag", "IN (FALSE, TRUE)", "Flag IN (FALSE, TRUE)")]
        [InlineData("Flag", "NOT IN (TRUE)", "NOT (Flag IN (TRUE))")]
        [InlineData("Txt", "= FALSE", "Txt = FALSE")]
        [InlineData("Txt", "IN (TRUE, 'no')", "Txt IN (TRUE, 'no')")]
        [InlineData("Txt", "NOT IN (FALSE)", "NOT (Txt IN (FALSE))")]
        public async Task BooleanRule_KeepsTheSameRowsAsTheEquivalentExpr(string column, string rule, string predicate)
        {
            foreach (var caseSensitive in new[] { false, true })
            {
                var setting = caseSensitive ? "SET CASE_SENSITIVE = ON;" : string.Empty;
                var byRule = await CleanIds(setting + $@"
                    SELECT Id, {column} EXPECT {rule} ON FAILURE QUARANTINE
                    INTO #clean FROM #b ON FAILURE QUARANTINE TO #bad;");
                var byExpr = await CleanIds(setting + $@"
                    SELECT Id, {column} EXPECT EXPR (({predicate}) OR {column} IS NULL) ON FAILURE QUARANTINE
                    INTO #clean FROM #b ON FAILURE QUARANTINE TO #bad;");

                Assert.Equal(byExpr, byRule);
            }
        }

        [Fact]
        public async Task EqualsFalse_OnABitColumn_KeepsFalseAndNullRows()
        {
            // NULL skips every rule but NOT NULL, as for any other rule.
            Assert.Equal(new[] { 2, 3, 5, 7 }, await CleanIds(@"
                SELECT Id, Flag EXPECT = FALSE ON FAILURE QUARANTINE
                INTO #clean FROM #b ON FAILURE QUARANTINE TO #bad;"));
        }

        [Fact]
        public async Task BooleanAndOtherLiterals_MixInOneList()
        {
            // 'on'/'OFF' text equals TRUE/FALSE in the expression engine, so it does here too;
            // 'no' matches nothing and '0' matches only the numeric 0.
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 8 }, await CleanIds(@"
                SELECT Id, Txt EXPECT IN (TRUE, FALSE, 0) ON FAILURE QUARANTINE
                INTO #clean FROM #b ON FAILURE QUARANTINE TO #bad;"));
        }

        [Theory]
        [InlineData("= FALSE", false, false)]
        [InlineData("= TRUE", true, false)]
        [InlineData("IN (FALSE, TRUE)", null, false)]
        [InlineData("NOT IN (TRUE)", true, true)]
        public void ClauseParser_AcceptsBooleanLiterals(string text, bool? single, bool negated)
        {
            var rule = Assert.IsType<InListRule>(Assert.Single(ParseClauseRules(text)));
            Assert.Equal(negated, rule.Negated);
            Assert.All(rule.Values, v => Assert.IsType<bool>(v));
            if (single is { } expected) Assert.Equal(expected, Assert.Single(rule.Values));
        }

        [Theory]
        [InlineData("= FALSE", false, false)]
        [InlineData("=TRUE", true, false)]
        [InlineData("IN (FALSE, TRUE)", null, false)]
        [InlineData("NOT IN (true)", true, true)]
        public void TextRuleParser_AcceptsBooleanLiterals(string text, bool? single, bool negated)
        {
            var rule = Assert.IsType<InListRule>(Assert.Single(ColumnRuleParser.Parse(text)));
            Assert.Equal(negated, rule.Negated);
            Assert.All(rule.Values, v => Assert.IsType<bool>(v));
            if (single is { } expected) Assert.Equal(expected, Assert.Single(rule.Values));
        }

        [Theory]
        [InlineData(">= TRUE")]
        [InlineData("< FALSE")]
        [InlineData("= -TRUE")]
        [InlineData("IN (-FALSE)")]
        public void OrderingOrSignedBooleans_AreStillRefused(string text)
        {
            Assert.Throws<SyntaxException>(() => ParseClauseRules(text));
            Assert.Throws<ColumnRuleParseException>(() => ColumnRuleParser.Parse(text));
        }

        [Fact]
        public void NumericComparisons_AreUnchanged()
        {
            var rule = Assert.IsType<ComparisonRule>(Assert.Single(ParseClauseRules("= 1")));
            Assert.Equal(CompareOp.Equal, rule.Op);
            Assert.Equal(1m, rule.Value);
        }

        private static IReadOnlyList<ColumnRule> ParseClauseRules(string ruleText)
        {
            var sql = $"SELECT c EXPECT {ruleText} FROM src;";
            var statement = (SelectStatement)new ETL_SQL.Core.Parser.Parser(new Lexer(sql).Tokenize(), sql).ParseStatement();
            return Assert.Single(statement.Columns[0].Expectations!).Rules;
        }

        private static async Task<int[]> CleanIds(string sql)
        {
            var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await eval.Evaluate(new Lexer(Rows + sql).TokenizeToScript());
            var ids = new List<int>();
            await foreach (var batch in eval.Connections["#clean"].ReadBatches(1000))
                ids.AddRange(batch.Rows.Select(r => System.Convert.ToInt32(r["Id"])));
            return ids.OrderBy(i => i).ToArray();
        }
    }
}
