namespace ETL_SQL.Tests.Engine;

/// <summary>A function that returns a table gave the text 'ETL_SQL.Data.DataTable' where a value belongs (#379).</summary>
public class TableAsValueTests
{
    [Theory]
    [InlineData("SELECT UNNEST([1, 2]) AS x;")]
    [InlineData("SELECT 1 + UNNEST([1, 2]) AS x;")]
    [InlineData("SELECT UPPER(UNNEST([1, 2])) AS x;")]
    [InlineData("SELECT COUNT(UNNEST([1, 2])) AS x;")]
    [InlineData("SELECT COUNT(*) AS n FROM (SELECT UNNEST([1, 2]) AS x) q;")]
    [InlineData("SELECT CASE WHEN 1 = 1 THEN UNNEST([1, 2]) END AS x;")]
    [InlineData("SELECT (SELECT UNNEST([1, 2])) AS x;")]
    [InlineData("SELECT 1 AS id INTO #t; SELECT id FROM #t WHERE UNNEST([1, 2]) = 1;")]
    [InlineData("SELECT 1 AS id INTO #t; SELECT id FROM #t ORDER BY UNNEST([1, 2]);")]
    [InlineData("CREATE TABLE #t (v VARCHAR(50)); INSERT INTO #t VALUES (UNNEST([1, 2]));")]
    [InlineData("SELECT UNNEST([1, 2]) AS x INTO #t;")]
    public async Task A_table_is_not_a_value(string script) =>
        Assert.Contains("UNNEST returns a table", await QueryResultText.ErrorAsync(script));

    [Fact]
    public async Task The_error_names_the_function() =>
        Assert.Contains("STRING_SPLIT returns a table", await QueryResultText.ErrorAsync("SELECT STRING_SPLIT('a,b', ',') AS x;"));

    [Theory]
    [InlineData("SELECT Value AS v FROM UNNEST([1, 2]) q;", "v: 1 | 2")]
    [InlineData("SELECT Value AS v FROM UNNEST(UNNEST([1, 2])) q;", "v: 1 | 2")]
    [InlineData("SELECT 1 AS id, [3, 4] AS l INTO #t; SELECT t.id, q.Value AS v FROM #t t CROSS APPLY UNNEST(t.l) q;", "id,v: 1,3 | 1,4")]
    [InlineData("DECLARE @t = UNNEST([1, 2]); SELECT Value AS v FROM @t;", "v: 1 | 2")]
    [InlineData("CREATE TABLE #t (v INT); FOREACH @r IN UNNEST([1, 2]) BEGIN INSERT INTO #t VALUES (@r); END; SELECT v FROM #t;", "v: 1 | 2")]
    [InlineData("CREATE FUNCTION f() RETURNS ANY AS BEGIN RETURN UNNEST([1, 2]); END; SELECT Value AS v FROM f() q;", "v: 1 | 2")]
    [InlineData("SELECT GENERATE_SERIES(1, 3) AS l;", "l: [1,2,3]")]
    public async Task A_table_still_works_where_a_table_belongs(string script, string expected) =>
        Assert.Equal(expected, await QueryResultText.RunAsync(script));
}
