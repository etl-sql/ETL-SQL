using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.Core;

/// <summary>Parser and formatter of <c>USING</c> and <c>NATURAL JOIN</c> (#410). The results are in <c>join_using.test</c>.</summary>
public sealed class UsingJoinFormatTests
{
    [Theory]
    [InlineData("SELECT k FROM a JOIN b USING (k)", "USING (k)")]
    [InlineData("SELECT k FROM a LEFT JOIN b USING (k, j)", "USING (k, j)")]
    [InlineData("SELECT k FROM a FULL OUTER JOIN b USING (k)", "USING (k)")]
    [InlineData("SELECT k FROM a NATURAL JOIN b", "NATURAL")]
    [InlineData("SELECT k FROM a NATURAL LEFT JOIN b", "NATURAL LEFT")]
    [InlineData("SELECT k FROM a PIVOT (SUM(v) FOR p IN ('x')) NATURAL JOIN b", "NATURAL")]
    [InlineData("SELECT k FROM a UNPIVOT (v FOR p IN (x, y)) NATURAL JOIN b", "NATURAL")]
    public void The_text_of_the_query_keeps_the_join(string sql, string expected)
    {
        var text = Single(sql).ToSql();
        Assert.Contains(expected, text);
        Assert.DoesNotContain(" ON ", text);
        Assert.Equal(text, Single(text).ToSql());
    }

    [Fact]
    public void Natural_is_a_name_when_no_join_follows()
    {
        var select = Assert.IsType<SelectStatement>(Single("SELECT natural.k FROM a AS natural INNER JOIN b ON natural.k = b.k"));
        Assert.Equal("natural", select.FromTable.Alias);
        Assert.False(Assert.Single(select.Joins).HasSharedColumns);
    }

    [Theory]
    [InlineData("SELECT k FROM a JOIN b USING (k, K)")]
    [InlineData("SELECT k FROM a JOIN b USING ()")]
    [InlineData("SELECT k FROM a NATURAL CROSS JOIN b")]
    [InlineData("UPDATE a SET x = 1 FROM a JOIN b USING (k)")]
    public void A_wrong_join_is_a_syntax_error(string sql) =>
        Assert.NotEmpty(new Parser(new Lexer(sql).Tokenize()).Parse().Diagnostics);

    private static Statement Single(string sql) => Assert.Single(new Parser(new Lexer(sql).Tokenize()).Parse().Statements);
}
