using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// A subquery that used an outer column without a prefix gave the answer of the first row to every row, so a DELETE
/// removed rows that did not match (#362).
/// </summary>
public class SubqueryOuterColumnTests
{
    private const string Rows =
        "CREATE TABLE #t (id INT, s STRING); INSERT INTO #t VALUES (1, 'a'), (2, 'b'), (3, 'c'); " +
        "CREATE TABLE #u (k INT, v INT); INSERT INTO #u VALUES (1, 5), (2, 1), (7, 4); ";

    [Theory]
    [InlineData("SELECT id, (SELECT MAX(v) FROM #u WHERE k = id) AS r FROM #t", "id,r: 1,5 | 2,1 | 3,null")]
    [InlineData("SELECT id, (SELECT id * 10) AS r FROM #t", "id,r: 1,10 | 2,20 | 3,30")]
    [InlineData("SELECT id, (SELECT (SELECT (SELECT id))) AS r FROM #t", "id,r: 1,1 | 2,2 | 3,3")]
    [InlineData("SELECT id, (SELECT MAX(z) FROM (SELECT id AS z) q) AS r FROM #t", "id,r: 1,1 | 2,2 | 3,3")]
    [InlineData("SELECT id, (SELECT MAX(z) FROM (SELECT k AS z FROM #u UNION ALL SELECT id * 10) q) AS r FROM #t", "id,r: 1,10 | 2,20 | 3,30")]
    [InlineData("SELECT id, (SELECT COUNT(*) FROM #u JOIN (SELECT 1 AS o) j ON k = id) AS r FROM #t", "id,r: 1,1 | 2,1 | 3,0")]
    [InlineData("SELECT id, (SELECT (SELECT COUNT(*) FROM #u WHERE k = id AND v = w) FROM (SELECT 5 AS w) q) AS r FROM #t", "id,r: 1,1 | 2,0 | 3,0")]
    [InlineData("SELECT id FROM #t WHERE EXISTS (SELECT 1 FROM #u WHERE k = id)", "id: 1 | 2")]
    [InlineData("SELECT id FROM #t WHERE NOT EXISTS (SELECT 1 FROM #u WHERE k = id)", "id: 3")]
    [InlineData("SELECT id FROM #t WHERE 5 IN (SELECT v FROM #u WHERE k = id)", "id: 1")]
    [InlineData("SELECT id, (WITH c AS (SELECT id AS z) SELECT z FROM c) AS r FROM #t", "id,r: 1,1 | 2,2 | 3,3")]
    // The inner subquery reads only the CTE, and the CTE is another one for each outer row.
    [InlineData("SELECT id, (WITH c AS (SELECT id AS z) SELECT (SELECT MAX(z) FROM c)) AS r FROM #t", "id,r: 1,1 | 2,2 | 3,3")]
    [InlineData("WITH c AS (SELECT 1 AS a) SELECT (SELECT a FROM c) AS r; WITH c AS (SELECT 2 AS a) SELECT (SELECT a FROM c) AS r", "r: 2")]
    [InlineData("WITH RECURSIVE r AS (SELECT 1 AS n UNION ALL SELECT (SELECT MAX(n) FROM r) + 1 FROM r WHERE n < 4) SELECT n FROM r", "n: 1 | 2 | 3 | 4")]
    // Values that compare as equal are still different values.
    [InlineData("SELECT q.s || '=' || (SELECT q.s || '!') AS r FROM (VALUES ('1'), ('01'), ('1.0')) AS q(s)", "r: 01=01! | 1.0=1.0! | 1=1!")]
    // The column of the inner table wins, also when it is NULL.
    [InlineData("SELECT q.x, (SELECT COUNT(x) FROM (SELECT CAST(NULL AS INT) AS x) w) AS r FROM (SELECT 5 AS x) q", "x,r: 5,0")]
    [InlineData("DELETE FROM #t WHERE EXISTS (SELECT 1 FROM #u WHERE k = id); SELECT id FROM #t", "id: 3")]
    [InlineData("UPDATE #t SET id = (SELECT MAX(v) FROM #u WHERE k = id) WHERE id < 3; SELECT id, s FROM #t", "id,s: 1,b | 3,c | 5,a")]
    [InlineData("MERGE INTO #t AS t USING (SELECT 1 AS j UNION ALL SELECT 2) AS n ON t.id = n.j WHEN MATCHED THEN UPDATE SET s = (SELECT CAST(MAX(v) AS STRING) FROM #u WHERE k = j); SELECT id, s FROM #t", "id,s: 1,5 | 2,1 | 3,c")]
    public async Task Each_outer_row_gets_its_own_answer(string query, string expected)
        => await QueryResultText.AssertEverywhereAsync(Rows + query + ";", expected);

    [Theory]
    [InlineData("SELECT id, (SELECT MAX(v) FROM #u) AS r FROM #t", 1)]
    // `s` is a column of both tables. The subquery reads its own, so it does not depend on the outer row.
    [InlineData("SELECT s, (SELECT MAX(s) FROM (SELECT 'x' AS s) q) AS r FROM #t", 1)]
    [InlineData("SELECT id, (SELECT MAX(v) FROM #u WHERE k = g) AS r FROM (SELECT id, 1 AS g FROM #t) q", 1)]
    [InlineData("SELECT id, (SELECT MAX(v) FROM #u WHERE k = id) AS r FROM #t", 3)]
    public async Task A_subquery_runs_once_for_the_values_it_reads(string query, int runs)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var script = Rows + query + ";";
        await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());

        Assert.Equal(3, evaluator.LastResult!.Rows.Count);
        Assert.Equal(runs, evaluator.Telemetry.SubqueryCacheMisses);
    }
}
