using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using Parser = ETL_SQL.Core.Parser.Parser;

namespace ETL_SQL.Tests.Analysis;

public class GroupByAliasRuleTests
{
    private static async Task<List<LintResult>> LintAsync(string sql) =>
        (await new GroupByAliasRule().AnalyzeAsync(new Parser(new Lexer(sql).Tokenize(), sql).Parse(), new DefaultLintContext())).ToList();

    [Theory]
    [InlineData("SELECT a % 2 AS a, COUNT(*) AS c FROM #t GROUP BY a;")]
    [InlineData("SELECT UPPER(t.a) AS a, COUNT(*) AS c FROM #t t GROUP BY a;")]
    [InlineData("SELECT a % 2 AS a, COUNT(*) AS c FROM #t GROUP BY ROLLUP (a);")]
    [InlineData("SELECT n FROM (SELECT a % 2 AS a, COUNT(*) AS n FROM #t GROUP BY a) q;")]
    [InlineData("IF 1 = 1 BEGIN SELECT a % 2 AS a, COUNT(*) AS c INTO #u FROM #t GROUP BY a; END")]
    public async Task Two_meanings_are_reported_once(string sql)
    {
        var result = Assert.Single(await LintAsync(sql));
        Assert.Equal(LintSeverity.Info, result.Severity);
        Assert.Contains("uses the column 'a'", result.Message);
    }

    [Theory]
    [InlineData("SELECT a, COUNT(*) AS c FROM #t GROUP BY a;")]
    [InlineData("SELECT t.a AS a, COUNT(*) AS c FROM #t t GROUP BY a;")]
    [InlineData("SELECT a % 2 AS b, COUNT(*) AS c FROM #t GROUP BY b;")]
    [InlineData("SELECT a % 2 AS a, COUNT(*) AS c FROM #t GROUP BY a % 2;")]
    [InlineData("SELECT a % 2 AS a, COUNT(*) AS c FROM #t GROUP BY 1;")]
    [InlineData("SELECT region, SUM(x) AS x FROM #t GROUP BY region;")]
    public async Task One_meaning_is_not_reported(string sql) => Assert.Empty(await LintAsync(sql));
}
