using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.Core;

/// <summary>The formatter keeps <c>ALL</c>, <c>ANY</c> and <c>WITH TIES</c> (#410). The results are in <c>set_all_and_ties.test</c> and <c>quantified_subquery.test</c>.</summary>
public sealed class SetAllAndTiesFormatTests
{
    [Theory]
    [InlineData("SELECT x FROM a EXCEPT ALL SELECT x FROM b", "EXCEPT ALL")]
    [InlineData("SELECT x FROM a MINUS ALL SELECT x FROM b", "EXCEPT ALL")]
    [InlineData("SELECT x FROM a INTERSECT ALL SELECT x FROM b", "INTERSECT ALL")]
    [InlineData("SELECT x FROM a MINUS SELECT x FROM b", "EXCEPT")]
    [InlineData("SELECT x FROM a PIVOT (SUM(v) FOR p IN ('x')) MINUS SELECT x FROM b", "EXCEPT")]
    [InlineData("SELECT x FROM a UNPIVOT (v FOR p IN (x, y)) MINUS SELECT x FROM b", "EXCEPT")]
    [InlineData("SELECT x FROM a ORDER BY x OFFSET 1 ROWS FETCH NEXT 2 ROWS WITH TIES", "OFFSET 1 ROWS FETCH FIRST 2 ROWS WITH TIES")]
    [InlineData("SELECT x FROM a UNION ALL SELECT x FROM b ORDER BY x FETCH FIRST 2 ROWS WITH TIES", "FETCH FIRST 2 ROWS WITH TIES")]
    [InlineData("SELECT x FROM a ORDER BY x OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY", "LIMIT 2 OFFSET 1 ROWS")]
    [InlineData("SELECT x FROM a WHERE x > ALL (SELECT x FROM b)", "x > ALL (SELECT x FROM b)")]
    [InlineData("SELECT x FROM a WHERE x = some (SELECT x FROM b)", "x = ANY (SELECT x FROM b)")]
    public void The_text_of_the_query_keeps_the_clause(string sql, string expected)
    {
        var text = Single(sql).ToSql();
        Assert.Contains(expected, text);
        Assert.Equal(text, Single(text).ToSql());
    }

    private static Statement Single(string sql) => Assert.Single(new Parser(new Lexer(sql).Tokenize()).Parse().Statements);
}
