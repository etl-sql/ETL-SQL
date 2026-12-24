namespace ETL_SQL.Tests.Engine;

/// <summary>INSERT whose query reads the table it writes to. The query sees the rows from before the statement.</summary>
public class InsertFromItselfTests
{
    private const string Table = "CREATE TABLE #t (id INT, d DECIMAL(5,1)); INSERT INTO #t VALUES (1, 1), (2, 2); SELECT 9 AS id, 9 AS d INTO #o; ";

    [Theory]
    [InlineData("SELECT * FROM #t", "1,2,1,2")]
    [InlineData("SELECT id + 2, d + 0.5 FROM #t", "1,2,3,4")]
    [InlineData("SELECT id, d FROM #o UNION ALL SELECT id, d FROM #t", "1,2,9,1,2")]
    [InlineData("SELECT o.id + t.id, 0 FROM #o o JOIN #t t ON t.id < o.id", "1,2,10,11")]
    [InlineData("SELECT (SELECT COUNT(*) FROM #t), 0 FROM #o", "1,2,2")]
    [InlineData("SELECT id + (SELECT MAX(id) FROM #t), 0 FROM #t", "1,2,3,4")]
    [InlineData("SELECT id, 0 FROM #o WHERE EXISTS (SELECT 1 FROM #t WHERE #t.id < #o.id)", "1,2,9")]
    [InlineData("SELECT COUNT(*), 0 FROM #t", "1,2,2")]
    [InlineData("SELECT id + 5, d FROM #t ORDER BY id", "1,2,6,7")]
    public Task The_query_sees_the_rows_from_before(string query, string expected) =>
        CheckAsync($"INSERT INTO #t {query};", expected);

    [Theory]
    [InlineData("CREATE VIEW v AS SELECT id + 5 AS id, d FROM #t; INSERT INTO #t SELECT id, d FROM v;", "1,2,6,7")]
    [InlineData("CREATE FUNCTION f() RETURNS INT AS BEGIN RETURN (SELECT MAX(id) FROM #t); END; INSERT INTO #t SELECT f() + id, 0 FROM #o;", "1,2,11")]
    [InlineData("INSERT INTO #t (id) SELECT id + 5 FROM #t;", "1,2,6,7")]
    [InlineData("INSERT INTO #t VALUES ((SELECT COUNT(*) + 5 FROM #t), 0);", "1,2,7")]
    [InlineData("WITH c AS (SELECT id + 5 AS id FROM #t) INSERT INTO #t SELECT id, 0 FROM c;", "1,2,6,7")]
    [InlineData("UPDATE #t SET id = id + (SELECT MAX(id) FROM #t) WHERE id > 0;", "3,4")]
    [InlineData("UPDATE #t SET id = 5 WHERE id IN (SELECT MAX(id) FROM #t);", "1,5")]
    [InlineData("DELETE FROM #t WHERE id = (SELECT MAX(id) FROM #t);", "1")]
    [InlineData("MERGE INTO #t t USING (SELECT id + 1 AS id FROM #t) s ON t.id = s.id WHEN MATCHED THEN UPDATE SET d = (SELECT MAX(id) FROM #t) WHEN NOT MATCHED THEN INSERT (id, d) VALUES (s.id, 0);", "1,2,3")]
    public Task Other_statements_see_the_rows_from_before(string statement, string expected) => CheckAsync(statement, expected);

    private static async Task CheckAsync(string statement, string expected)
    {
        var wanted = "id: " + string.Join(" | ", expected.Split(',').Order(StringComparer.Ordinal));
        var wrong = new List<string>();
        foreach (var byColumn in new[] { false, true })
            foreach (var spill in new[] { "", QueryResultText.Spill })
            {
                var run = Task.Run(() => QueryResultText.RunAsync($"{spill}{Table}{statement} SELECT id FROM #t;", byColumn: byColumn));
                string actual;
                try { actual = await run.WaitAsync(TimeSpan.FromSeconds(30)); }
                catch (TimeoutException) { actual = "it did not end"; }
                if (actual != wanted) wrong.Add($"By column: {byColumn}, spill: {spill.Length > 0}: {actual}");
            }
        Assert.True(wrong.Count == 0, $"Expected {wanted}\n{string.Join("\n", wrong)}");
    }
}
