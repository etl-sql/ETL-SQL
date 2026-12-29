using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>Clauses that were ignored, or applied to the wrong rows, without an error (#363 to #367).</summary>
public class WholeResultClauseTests
{
    private const string Rows =
        "CREATE TABLE #t (id INT, s STRING); INSERT INTO #t VALUES (1, 'a'), (2, 'b'), (3, 'c'); " +
        "CREATE TABLE #u (k INT, v INT); INSERT INTO #u VALUES (1, 5), (2, 1), (7, 4); ";

    [Theory]
    // TOP without ORDER BY returned every row (#363).
    [InlineData("SELECT TOP 1 id FROM #t", "id: 1")]
    [InlineData("SELECT TOP (2) id FROM #t WHERE id > 1", "id: 2 | 3")]
    [InlineData("SELECT TOP 0 id FROM #t", ": ")]
    [InlineData("SELECT TOP 50 PERCENT id FROM #t", "id: 1 | 2")]
    [InlineData("SELECT * FROM (SELECT TOP 1 id FROM #t) q", "id: 1")]
    [InlineData("SELECT TOP 2 id, ROW_NUMBER() OVER (ORDER BY id) AS r FROM #t", "id,r: 1,1 | 2,2")]
    [InlineData("INSERT INTO #u (k) SELECT TOP 1 id FROM #t; SELECT COUNT(*) AS n FROM #u", "n: 4")]
    [InlineData("SELECT TOP 1 id FROM #t UNION ALL SELECT TOP 1 k FROM #u", "id: 1 | 1")]
    // ORDER BY and LIMIT applied to the last SELECT only (#364).
    [InlineData("SELECT id FROM #t UNION ALL SELECT k FROM #u ORDER BY id DESC", "id: 7 | 3 | 2 | 2 | 1 | 1")]
    [InlineData("SELECT id FROM #t UNION ALL SELECT k FROM #u ORDER BY 1 DESC LIMIT 2", "id: 7 | 3")]
    [InlineData("SELECT id FROM #t UNION SELECT k FROM #u ORDER BY id OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY", "id: 2 | 3")]
    [InlineData("SELECT id FROM #t EXCEPT SELECT k FROM #u ORDER BY ALL LIMIT 1", "id: 3")]
    [InlineData("SELECT id AS a FROM #t UNION SELECT k AS b FROM #u ORDER BY b DESC LIMIT 2", "a: 7 | 3")]
    [InlineData("SELECT id - 1 AS a FROM #t UNION SELECT k - 1 AS b FROM #u ORDER BY k - 1 DESC LIMIT 2", "a: 6 | 2")]
    [InlineData("SELECT * FROM #t UNION ALL SELECT * FROM #t ORDER BY 1 DESC LIMIT 1", "id,s: 3,c")]
    [InlineData("(SELECT id FROM #t) UNION ALL (SELECT k FROM #u) ORDER BY 1 DESC LIMIT 2", "id: 7 | 3")]
    [InlineData("SELECT id FROM #t WHERE id = 1 UNION ALL (SELECT k FROM #u ORDER BY 1 DESC LIMIT 1)", "id: 1 | 7")]
    [InlineData("SELECT COUNT(*) AS n FROM (SELECT id FROM #t UNION ALL SELECT k FROM #u LIMIT 4) q", "n: 4")]
    [InlineData("SELECT id, (SELECT k FROM #u UNION ALL SELECT 4 ORDER BY ABS(k - id) DESC LIMIT 1) AS r FROM #t WHERE id = 1", "id,r: 1,7")]
    [InlineData("SELECT id AS x INTO #n FROM #t UNION ALL SELECT k FROM #u ORDER BY x DESC LIMIT 2; SELECT x FROM #n", "x: 7 | 3")]
    [InlineData("WITH RECURSIVE r AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM r LIMIT 5) SELECT n FROM r", "n: 1 | 2 | 3 | 4 | 5")]
    [InlineData("WITH RECURSIVE r AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM r WHERE n < 5 ORDER BY n DESC LIMIT 2) SELECT n FROM r", "n: 5 | 4")]
    // HAVING without GROUP BY was ignored (#365).
    // INTERSECT runs first (#378).
    [InlineData("SELECT 1 AS x UNION SELECT 2 INTERSECT SELECT 2", "x: 1 | 2")]
    [InlineData("(SELECT 1 AS x UNION SELECT 2) INTERSECT SELECT 2", "x: 2")]
    [InlineData("SELECT 1 AS x EXCEPT SELECT 1 INTERSECT SELECT 2", "x: 1")]
    [InlineData("SELECT 1 AS x INTERSECT SELECT 1 UNION ALL SELECT 2 INTERSECT SELECT 2 INTERSECT SELECT 3 UNION ALL SELECT 4", "x: 1 | 4")]
    [InlineData("SELECT id FROM #t UNION ALL SELECT k FROM #u INTERSECT SELECT 7 ORDER BY 1 DESC LIMIT 2", "id: 7 | 3")]
    [InlineData("SELECT 1 AS a FROM #t HAVING 1 < 2", "a: 1")]
    [InlineData("SELECT 1 AS a FROM #t HAVING 1 > 2", ": ")]
    [InlineData("SELECT 1 AS a FROM #t WHERE id = 0 HAVING 1 < 2", "a: 1")]
    [InlineData("SELECT MAX(id) AS a FROM #t HAVING COUNT(*) > 2", "a: 3")]
    // Frames that should be empty had rows, and some bounds were ignored (#367).
    [InlineData("SELECT id, SUM(id) OVER (ORDER BY id GROUPS BETWEEN 1 FOLLOWING AND 2 FOLLOWING) AS n FROM #t ORDER BY id", "id,n: 1,5 | 2,3 | 3,null")]
    [InlineData("SELECT id, SUM(id) OVER (ORDER BY id GROUPS BETWEEN 2 PRECEDING AND 1 PRECEDING) AS n FROM #t ORDER BY id", "id,n: 1,null | 2,1 | 3,3")]
    [InlineData("SELECT id, SUM(id) OVER (ORDER BY id RANGE BETWEEN 1 FOLLOWING AND 2 FOLLOWING) AS n FROM #t ORDER BY id", "id,n: 1,5 | 2,3 | 3,null")]
    [InlineData("SELECT id, SUM(id) OVER (ORDER BY id DESC RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) AS n FROM #t ORDER BY id", "id,n: 1,3 | 2,5 | 3,3")]
    [InlineData("SELECT id, COUNT(*) OVER (ORDER BY id RANGE BETWEEN 2 FOLLOWING AND 1 FOLLOWING) AS n FROM #t ORDER BY id", "id,n: 1,0 | 2,0 | 3,0")]
    [InlineData("SELECT id, COUNT(*) OVER (ORDER BY s RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) AS n FROM #t ORDER BY id", "id,n: 1,3 | 2,2 | 3,1")]
    [InlineData("SELECT id, COUNT(*) OVER (ORDER BY s, id RANGE BETWEEN CURRENT ROW AND CURRENT ROW) AS n FROM #t ORDER BY id", "id,n: 1,1 | 2,1 | 3,1")]
    // UNPIVOT returned each kept column twice (#369).
    [InlineData("SELECT * FROM (SELECT k, v, k AS w FROM #u WHERE k = 1) AS x UNPIVOT (amount FOR part IN (v, w)) AS p", "k,part,amount: 1,v,5 | 1,w,1")]
    public async Task Clause_applies_to_the_right_rows(string query, string expected)
    {
        foreach (var byColumn in new[] { false, true })
            foreach (var spill in new[] { "", QueryResultText.Spill })
            {
                var actual = await QueryResultText.RunAsync(spill + Rows + query + ";", sorted: false, byColumn);
                // A result without rows may or may not name its columns.
                if (expected == ": ") actual = actual[actual.IndexOf(": ", StringComparison.Ordinal)..];
                Assert.True(expected == actual, $"By column: {byColumn}, spill: {spill.Length > 0}\nExpected: {expected}\nActual:   {actual}");
            }
    }

    [Theory]
    [InlineData("SELECT id FROM #t HAVING id > 1", "Column 'id' is not in GROUP BY")]
    [InlineData("SELECT SUM(id, 5) AS n FROM #t", "SUM takes one argument, but it has 2")]
    [InlineData("SELECT COUNT(DISTINCT id, s) AS n FROM #t", "COUNT takes one argument, but it has 2")]
    [InlineData("SELECT MIN(id, 5) AS n FROM #t", "Use LEAST or GREATEST")]
    [InlineData("SELECT SUM(id, 5) OVER (ORDER BY id) AS n FROM #t", "SUM takes one argument, but it has 2")]
    [InlineData("SELECT id FROM #t UNION SELECT k FROM #u ORDER BY 2", "ORDER BY position 2 is out of range (1..1)")]
    [InlineData("SELECT COUNT(*) OVER (ORDER BY s RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) AS n FROM #t", "RANGE with an offset needs a numeric ORDER BY column")]
    [InlineData("SELECT COUNT(*) OVER (ORDER BY id, s RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) AS n FROM #t", "exactly one ORDER BY column")]
    public async Task Clause_that_cannot_apply_is_an_error(string query, string expected)
        => Assert.Contains(expected, await QueryResultText.ErrorAsync(Rows + query + ";"));

    /// <summary>The clauses were ignored, so every row changed (#368).</summary>
    [Theory]
    [InlineData("FROM #t JOIN #u ON #t.id = #u.k WHERE 1 = 1")]
    [InlineData("FROM #u WHERE id < 9")]
    public async Task Update_with_from_changes_nothing(string clauses)
    {
        var script = Rows + $"BEGIN TRY UPDATE #t SET s = 'hit' {clauses}; END TRY BEGIN CATCH PRINT 'refused'; END CATCH; ";
        Assert.Equal("s: a | b | c", await QueryResultText.RunAsync(script + "SELECT s FROM #t;"));
        Assert.Contains("Use MERGE", await QueryResultText.ErrorAsync(Rows + $"UPDATE #t SET s = 'hit' {clauses};"));
    }

    [Theory]
    [InlineData("SELECT a FROM #a UNION SELECT a FROM #b INTERSECT SELECT a FROM #c;", "(SELECT a FROM #a) UNION ((SELECT a FROM #b) INTERSECT (SELECT a FROM #c));")]
    [InlineData("(SELECT a FROM #a UNION SELECT a FROM #b) INTERSECT SELECT a FROM #c;", "((SELECT a FROM #a) UNION (SELECT a FROM #b)) INTERSECT (SELECT a FROM #c);")]
    public void Formatted_set_operation_keeps_its_order(string script, string expected)
    {
        static string Format(string text) => new Parser(new Lexer(text).Tokenize(), text).Parse().Statements.Single().ToSql();

        Assert.Equal(expected, Format(script));
        Assert.Equal(expected, Format(expected));
    }

    [Theory]
    [InlineData("SELECT a FROM #a UNION SELECT a FROM #b ORDER BY 1 DESC LIMIT 2 OFFSET 1 ROWS;")]
    [InlineData("(SELECT a FROM #a LIMIT 1) UNION ALL (SELECT a FROM #b ORDER BY a ASC);")]
    [InlineData("SELECT a FROM #a EXCEPT SELECT a FROM #b ORDER BY ALL DESC;")]
    public void Formatted_set_operation_keeps_its_clauses(string script)
    {
        static string Format(string text) => new Parser(new Lexer(text).Tokenize(), text).Parse().Statements.Single().ToSql();

        var formatted = Format(script);
        Assert.Equal(formatted, Format(formatted));
        Assert.EndsWith(script[script.LastIndexOf(" ORDER BY", StringComparison.Ordinal)..], formatted.Replace("(1)", "1"), StringComparison.Ordinal);
    }
}
