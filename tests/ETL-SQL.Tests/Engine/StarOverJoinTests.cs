using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// <c>*</c> over a join gave the columns of the first table only, and <c>b.*</c> the values of the first table (#353).
/// It now gives every column of every source, in the order of FROM.
/// </summary>
public class StarOverJoinTests
{
    private const string Setup =
        "CREATE TABLE #a (id INT, v INT); INSERT INTO #a VALUES (1, 5), (2, 6), (3, 7); "
        + "CREATE TABLE #b (id INT, q INT); INSERT INTO #b VALUES (1, 50), (2, 60), (4, 80); "
        + "CREATE TABLE #none (id INT, z INT); ";

    [Theory]
    [InlineData("SELECT * FROM #a a JOIN #b b ON a.id = b.id", "id,v,id_1,q: 1,5,1,50 | 2,6,2,60")]
    [InlineData("SELECT * FROM #a a LEFT JOIN #b b ON a.id = b.id", "id,v,id_1,q: 1,5,1,50 | 2,6,2,60 | 3,7,null,null")]
    [InlineData("SELECT * FROM #a a RIGHT JOIN #b b ON a.id = b.id", "id,v,id_1,q: 1,5,1,50 | 2,6,2,60 | null,null,4,80")]
    [InlineData("SELECT * FROM #a a FULL JOIN #b b ON a.id = b.id", "id,v,id_1,q: 1,5,1,50 | 2,6,2,60 | 3,7,null,null | null,null,4,80")]
    [InlineData("SELECT * FROM #a a CROSS JOIN #b b WHERE b.id = 4", "id,v,id_1,q: 1,5,4,80 | 2,6,4,80 | 3,7,4,80")]
    [InlineData("SELECT * FROM #a a, #b b WHERE a.id = b.id", "id,v,id_1,q: 1,5,1,50 | 2,6,2,60")]
    [InlineData("SELECT * FROM #a a LEFT JOIN #none n ON a.id = n.id", "id,v,id_1,z: 1,5,null,null | 2,6,null,null | 3,7,null,null")]
    [InlineData("SELECT * FROM #none n RIGHT JOIN #b b ON b.id = n.id", "id,z,id_1,q: null,null,1,50 | null,null,2,60 | null,null,4,80")]
    [InlineData("SELECT * FROM #a a JOIN #b b ON a.id = b.id JOIN #a c ON c.id = b.id", "id,v,id_1,q,id_2,v_1: 1,5,1,50,1,5 | 2,6,2,60,2,6")]
    [InlineData("SELECT b.*, a.v FROM #a a JOIN #b b ON a.id = b.id", "id,q,v: 1,50,5 | 2,60,6")]
    [InlineData("SELECT DISTINCT * FROM #a a JOIN #b b ON a.id = b.id", "id,v,id_1,q: 1,5,1,50 | 2,6,2,60")]
    [InlineData("SELECT * FROM (SELECT id, COUNT(*) AS n FROM #a GROUP BY id) s JOIN #b b ON s.id = b.id", "id,n,id_1,q: 1,1,1,50 | 2,1,2,60")]
    [InlineData("WITH w AS (SELECT * FROM #b) SELECT * FROM #a a JOIN w ON a.id = w.id", "id,v,id_1,q: 1,5,1,50 | 2,6,2,60")]
    [InlineData("SELECT *, ROW_NUMBER() OVER (ORDER BY q) AS rn FROM #a a JOIN #b b ON a.id = b.id", "id,v,id_1,q,rn: 1,5,1,50,1 | 2,6,2,60,2")]
    [InlineData("SELECT * FROM #a a ASOF JOIN #b b ON a.id >= b.id", "id,v,id_1,q: 1,5,1,50 | 2,6,2,60 | 3,7,2,60")]
    [InlineData("SELECT * FROM #a a CROSS JOIN LATERAL (SELECT q FROM #b x WHERE x.id = a.id) l", "id,v,q: 1,5,50 | 2,6,60")]
    [InlineData("SELECT COLUMNS('q|v') FROM #a a JOIN #b b ON a.id = b.id", "v,q: 5,50 | 6,60")]
    public Task Star_gives_every_column_of_every_source(string query, string expected)
        => QueryResultText.AssertEverywhereAsync(Setup + query, expected);

    [Theory]
    [InlineData("SELECT a.*, b.* EXCLUDE (id) FROM #a a JOIN #b b ON a.id = b.id", "id,v,q: 1,5,50 | 2,6,60")]
    [InlineData("SELECT a.v, b.* RENAME (id AS bid) FROM #a a JOIN #b b ON a.id = b.id", "v,bid,q: 5,1,50 | 6,2,60")]
    [InlineData("SELECT b.* REPLACE (b.q + 1 AS q) FROM #a a JOIN #b b ON a.id = b.id", "id,q: 1,51 | 2,61")]
    [InlineData("SELECT a.*, b.* EXCLUDE (id) INTO #x FROM #a a JOIN #b b ON a.id = b.id; SELECT * FROM #x", "id,v,q: 1,5,50 | 2,6,60")]
    public Task Modifiers_work_for_the_star_of_one_table(string query, string expected)
        => QueryResultText.AssertEverywhereAsync(Setup + query, expected);

    [Fact]
    public async Task Into_refuses_repeated_names_and_tells_how_to_leave_one_out()
    {
        var error = await QueryResultText.ErrorAsync(Setup + "SELECT * INTO #x FROM #a a JOIN #b b ON a.id = b.id");
        Assert.Contains("more than one column named 'id'", error);
        Assert.Contains("* EXCLUDE (id)", error);
    }

    [Fact]
    public async Task A_star_for_an_unknown_table_is_an_error()
        => Assert.Contains("x.*: the query reads no table named 'x'",
            await QueryResultText.ErrorAsync(Setup + "SELECT x.* FROM #a a JOIN #b b ON a.id = b.id"));

    [Theory]
    [InlineData("SELECT * FROM #a a CROSS APPLY STRING_SPLIT('x,y', ',') s WHERE a.id = 1")]
    [InlineData("SELECT * FROM #a a CROSS JOIN GENERATE_SERIES(1, 2) s WHERE a.id = 1")]
    public async Task Star_includes_the_columns_of_a_table_function(string query)
    {
        var result = await QueryResultText.RunAsync(Setup + query);
        Assert.StartsWith("id,v,value", result, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, result.Split(": ")[1].Split(" | ").Length);
    }
}
