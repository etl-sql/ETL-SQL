namespace ETL_SQL.Tests.Engine;

/// <summary>ALTER TABLE on a temp table whose rows are on disk. A renamed column lost its values there.</summary>
[Trait("CompatBreak", "0.24")]
public class AlterTableOnDiskTests
{
    private const string Table = "CREATE TABLE #t (id INT, v INT, s VARCHAR(9)); INSERT INTO #t VALUES (1, 10, 'a'), (2, 20, 'b'); INSERT INTO #t VALUES (3, 30, NULL); ";

    [Theory]
    [InlineData("ALTER TABLE #t RENAME COLUMN v TO w; SELECT * FROM #t;", "id,w,s: 1,10,a | 2,20,b | 3,30,null")]
    [InlineData("ALTER TABLE #t RENAME COLUMN v TO w; INSERT INTO #t VALUES (4, 40, 'd'); SELECT SUM(w) AS w, COUNT(*) AS c FROM #t;", "w,c: 100,4")]
    [InlineData("ALTER TABLE #t RENAME COLUMN v TO w; UPDATE #t SET w = w + 1 WHERE id = 2; SELECT w FROM #t;", "w: 10 | 21 | 30")]
    [InlineData("ALTER TABLE #t RENAME COLUMN v TO x; ALTER TABLE #t RENAME COLUMN id TO v; SELECT v, x FROM #t;", "v,x: 1,10 | 2,20 | 3,30")]
    // The values of a dropped column must not come back under a new one.
    [InlineData("ALTER TABLE #t DROP COLUMN v; ALTER TABLE #t ADD v INT; SELECT id, v FROM #t;", "id,v: 1,null | 2,null | 3,null")]
    [InlineData("ALTER TABLE #t DROP COLUMN v; ALTER TABLE #t RENAME COLUMN id TO v; SELECT * FROM #t;", "v,s: 1,a | 2,b | 3,null")]
    [InlineData("ALTER TABLE #t ADD n INT; ALTER TABLE #t RENAME COLUMN n TO m; SELECT id, m FROM #t;", "id,m: 1,null | 2,null | 3,null")]
    [InlineData("BEGIN TRANSACTION; ALTER TABLE #t RENAME COLUMN v TO w; ROLLBACK; SELECT id, v FROM #t;", "id,v: 1,10 | 2,20 | 3,30")]
    [InlineData("BEGIN TRANSACTION; ALTER TABLE #t DROP COLUMN v; ROLLBACK; SELECT id, v FROM #t;", "id,v: 1,10 | 2,20 | 3,30")]
    [InlineData("BEGIN TRANSACTION; ALTER TABLE #t ADD n INT; ROLLBACK; SELECT * FROM #t;", "id,v,s: 1,10,a | 2,20,b | 3,30,null")]
    [InlineData("BEGIN TRANSACTION; ALTER TABLE #t RENAME COLUMN v TO w; COMMIT; SELECT id, w FROM #t;", "id,w: 1,10 | 2,20 | 3,30")]
    public Task TheRowsKeepTheirValues(string change, string expected) => QueryResultText.AssertEverywhereAsync(Table + change, expected);

    [Theory]
    [InlineData("RENAME COLUMN v TO w")]
    [InlineData("DROP COLUMN v")]
    public Task AnIndexIsAsBeforeAfterARollback(string change) => QueryResultText.AssertEverywhereAsync(
        Table + $"CREATE UNIQUE INDEX ix ON #t (v); BEGIN TRANSACTION; ALTER TABLE #t {change}; ROLLBACK; "
        + "BEGIN TRY INSERT INTO #t VALUES (4, 10, 'd'); END TRY BEGIN CATCH PRINT 'refused'; END CATCH; "
        + "DROP INDEX ix; INSERT INTO #t VALUES (5, 10, 'e'); SELECT id, v FROM #t;",
        "id,v: 1,10 | 2,20 | 3,30 | 5,10");

    [Fact]
    public Task TheNextIdentityNumberAndTheKeyStay() => QueryResultText.AssertEverywhereAsync(
        "CREATE TABLE #t (id INT IDENTITY PRIMARY KEY, v INT); INSERT INTO #t (v) VALUES (10), (20); INSERT INTO #t (v) VALUES (30); "
        + "ALTER TABLE #t RENAME COLUMN id TO k; INSERT INTO #t (v) VALUES (40); "
        + "BEGIN TRY INSERT INTO #t (k, v) VALUES (2, 0); END TRY BEGIN CATCH PRINT 'refused'; END CATCH; SELECT k, v FROM #t;",
        "k,v: 1,10 | 2,20 | 3,30 | 4,40");
}
