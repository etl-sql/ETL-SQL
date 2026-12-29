using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// A change reads the table as it was before the statement (#370), and one that fails leaves the table as it was (#373).
/// </summary>
public class TempTableChangeTests
{
    private const string Rows = "CREATE TABLE #s (id INT, a INT, b INT); INSERT INTO #s VALUES (1, 10, 100), (2, 20, 200), (3, 30, 300); ";

    private const string Checked =
        "CREATE TABLE #c (id INT PRIMARY KEY, a INT CHECK (a < 100), t VARCHAR(5)); INSERT INTO #c VALUES (1, 10, '5'), (2, 20, 'x'), (3, 30, '7'); ";

    private const string Source = "USING (SELECT 1 AS k UNION ALL SELECT 2 UNION ALL SELECT 3) AS u ON t.id = u.k WHEN MATCHED THEN ";

    [Theory]
    [InlineData("UPDATE #s SET a = b, b = a WHERE id > 1", "1,10,100 | 2,200,20 | 3,300,30")]
    [InlineData("UPDATE #s SET a = b, b = a WHERE id + 0 > 1", "1,10,100 | 2,200,20 | 3,300,30")]
    [InlineData("UPDATE #s SET a = (SELECT MAX(q.a) FROM #s q WHERE q.a <> #s.a) WHERE id + 0 > 0", "1,30,100 | 2,30,200 | 3,20,300")]
    [InlineData("UPDATE #s SET a = (SELECT MAX(q.a) FROM #s q WHERE q.a <> #s.a) WHERE id > 0", "1,30,100 | 2,30,200 | 3,20,300")]
    [InlineData("CREATE FUNCTION top_a() RETURNS INT AS BEGIN RETURN (SELECT MAX(a) FROM #s); END; UPDATE #s SET a = top_a() WHERE id > 1", "1,10,100 | 2,30,200 | 3,30,300")]
    [InlineData("MERGE INTO #s AS t " + Source + "UPDATE SET a = b, b = a", "1,100,10 | 2,200,20 | 3,300,30")]
    [InlineData("MERGE INTO #s AS t " + Source + "UPDATE SET a = (SELECT MAX(q.a) FROM #s q WHERE q.a <> t.a)", "1,30,100 | 2,30,200 | 3,20,300")]
    public async Task Expressions_read_the_original_rows(string statement, string expected) =>
        await QueryResultText.AssertEverywhereAsync($"{Rows}{statement}; SELECT * FROM #s;", "id,a,b: " + expected);

    [Theory]
    [InlineData("UPDATE #c SET a = 500 WHERE id = 2")]
    [InlineData("UPDATE #c SET a = 500 WHERE id + 0 = 2")]
    [InlineData("UPDATE #c SET id = 1 WHERE id + 0 = 2")]
    [InlineData("UPDATE #c SET a = CAST(t AS INT) WHERE id + 0 > 0")]
    [InlineData("UPDATE #c SET a = 1 / (id - 2) WHERE id + 0 > 0")]
    [InlineData("MERGE INTO #c AS t " + Source + "UPDATE SET a = 500")]
    [InlineData("MERGE INTO #c AS t " + Source + "UPDATE SET id = 7")]
    [InlineData("MERGE INTO #c AS t " + Source + "UPDATE SET a = CAST(t.t AS INT)")]
    [InlineData("MERGE INTO #c AS t USING (SELECT 9 AS k) AS u ON t.id = u.k WHEN NOT MATCHED THEN INSERT (id, a, t) VALUES (u.k, 500, 'n')")]
    public async Task A_refused_change_leaves_the_table_as_it_was(string statement)
    {
        const string before = "id,a,t: 1,10,5 | 2,20,x | 3,30,7";
        await Assert.ThrowsAnyAsync<Exception>(() => QueryResultText.RunAsync($"{Checked}{statement};"));
        await QueryResultText.AssertEverywhereAsync($"{Checked}BEGIN TRY {statement}; END TRY BEGIN CATCH PRINT 'x'; END CATCH; SELECT * FROM #c;", before);
    }

    private const string Twice = "MERGE INTO #s AS t USING (SELECT 1 AS k, 7 AS v UNION ALL SELECT 1, 8) AS u ON ";

    /// <summary>The last source row used to win, so the result depended on the order of the source (#377).</summary>
    [Theory]
    [InlineData(Twice + "t.id = u.k WHEN MATCHED THEN UPDATE SET a = u.v")]
    [InlineData(Twice + "t.id = u.k WHEN MATCHED THEN UPDATE SET id = u.v")]
    [InlineData(Twice + "t.id <= u.k WHEN MATCHED THEN UPDATE SET a = u.v")]
    [InlineData(Twice + "t.id = u.k WHEN MATCHED THEN DELETE")]
    [InlineData(Twice + "t.id = u.k WHEN MATCHED AND u.v = 7 THEN DELETE WHEN MATCHED THEN UPDATE SET a = u.v")]
    public async Task Merge_refuses_to_change_a_row_twice(string statement)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => QueryResultText.RunAsync($"{Rows}{statement};"));
        Assert.Contains("more than once", error.Message);
        await QueryResultText.AssertEverywhereAsync(
            $"{Rows}BEGIN TRY {statement}; END TRY BEGIN CATCH PRINT 'x'; END CATCH; SELECT * FROM #s;", "id,a,b: 1,10,100 | 2,20,200 | 3,30,300");
    }

    [Theory]
    // Only one of the two source rows changes the target row.
    [InlineData(Twice + "t.id = u.k WHEN MATCHED AND u.v = 8 THEN UPDATE SET a = u.v", "1,8,100 | 2,20,200 | 3,30,300")]
    [InlineData("MERGE INTO #s AS t USING (SELECT * FROM (SELECT 1 AS k, 7 AS v UNION ALL SELECT 1, 8) q QUALIFY ROW_NUMBER() OVER (PARTITION BY k ORDER BY v DESC) = 1) AS u "
        + "ON t.id = u.k WHEN MATCHED THEN UPDATE SET a = u.v", "1,8,100 | 2,20,200 | 3,30,300")]
    // The first source row changes id 1 to 2. The second still matches the row that had id 2.
    [InlineData("MERGE INTO #s AS t USING (SELECT 1 AS k UNION ALL SELECT 2) AS u ON t.id = u.k WHEN MATCHED THEN UPDATE SET id = t.id + 1", "2,10,100 | 3,20,200 | 3,30,300")]
    [InlineData("MERGE INTO #s AS t USING (SELECT 1 AS k UNION ALL SELECT 2) AS u ON t.id = u.k AND 1 = 1 WHEN MATCHED THEN UPDATE SET id = t.id + 1", "2,10,100 | 3,20,200 | 3,30,300")]
    [InlineData("MERGE INTO #s AS t USING (SELECT 1 AS k) AS u ON t.id = u.k WHEN MATCHED THEN DELETE WHEN NOT MATCHED BY SOURCE THEN UPDATE SET a = 0", "2,0,200 | 3,0,300")]
    public async Task Merge_matches_the_original_rows(string statement, string expected) =>
        await QueryResultText.AssertEverywhereAsync($"{Rows}{statement}; SELECT * FROM #s;", "id,a,b: " + expected);

    /// <summary>The clauses were ignored, so every row that WHERE allowed was changed (#368).</summary>
    [Theory]
    [InlineData("UPDATE #s SET a = 0 FROM #c WHERE #s.id = #c.id")]
    [InlineData("UPDATE s SET a = 0 FROM #s s JOIN #c c ON s.id = c.id WHERE c.id = 1")]
    public async Task Update_with_from_or_join_is_refused(string statement)
    {
        foreach (var setting in new[] { "", "SET WHAT_IF ON; " })
            Assert.Contains("Use MERGE", await QueryResultText.ErrorAsync($"{Rows}{Checked}{setting}{statement};"));
        await QueryResultText.AssertEverywhereAsync(
            $"{Rows}{Checked}BEGIN TRY {statement}; END TRY BEGIN CATCH PRINT 'x'; END CATCH; SELECT * FROM #s;", "id,a,b: 1,10,100 | 2,20,200 | 3,30,300");
    }

    [Theory]
    [InlineData("UPDATE #s SET a = stop_now() WHERE id + 0 > 0", true)]
    [InlineData("UPDATE #s SET a = stop_now() WHERE id + 0 > 0", false)]
    [InlineData("DELETE FROM #s WHERE stop_now() = 1", true)]
    [InlineData("DELETE FROM #s WHERE stop_now() = 1", false)]
    [InlineData("MERGE INTO #s AS t " + Source + "UPDATE SET a = stop_now()", true)]
    [InlineData("MERGE INTO #s AS t " + Source + "UPDATE SET a = stop_now()", false)]
    public async Task A_cancelled_change_leaves_the_table_as_it_was(string statement, bool byColumn)
    {
        static Script Parse(string text) => new Lexer(text).TokenizeToScript();
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = !byColumn;
        using var cancel = new CancellationTokenSource();
        evaluator.FunctionRegistry.Register("STOP_NOW", (_, _) => { cancel.Cancel(); return 1; });
        await evaluator.Evaluate(Parse(Rows));

        await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(Parse(statement + ";"), cancel.Token));

        await evaluator.Evaluate(Parse("SELECT a FROM #s ORDER BY id;"));
        Assert.Equal(["10", "20", "30"], evaluator.LastResult!.Rows.Select(row => row["a"]?.ToString()));
    }

    /// <summary>SKIP_ERROR leaves out a row that is loaded. A row that is changed would be deleted.</summary>
    [Fact]
    public async Task Skip_error_does_not_delete_a_changed_row() =>
        await QueryResultText.AssertEverywhereAsync(
            Checked + "SET SKIP_ERROR ON; BEGIN TRY UPDATE #c SET a = 500 WHERE id + 0 = 2; END TRY BEGIN CATCH PRINT 'x'; END CATCH; SELECT id FROM #c;",
            "id: 1 | 2 | 3");

    [Fact]
    public async Task Rollback_restores_the_table() =>
        await QueryResultText.AssertEverywhereAsync(
            Checked + "BEGIN TRANSACTION; UPDATE #c SET a = 11 WHERE id + 0 = 1; MERGE INTO #c AS t " + Source + "DELETE; ROLLBACK; SELECT id, a FROM #c;",
            "id,a: 1,10 | 2,20 | 3,30");

    [Fact]
    public async Task Keys_can_move_to_a_value_that_another_row_had() =>
        await QueryResultText.AssertEverywhereAsync(Checked + "UPDATE #c SET id = id + 1 WHERE id > 0; SELECT id FROM #c;", "id: 2 | 3 | 4");
}
