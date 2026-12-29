using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>Any two lists were equal in a condition and never equal in a group (#371), and a list had no text (#372).</summary>
public class ListValueTests
{
    private const string Rows =
        "CREATE TABLE #s (id INT, a INT, t STRING); INSERT INTO #s VALUES (1, 10, 'x'), (2, 20, 'y'), (2, 20, 'y'), (3, NULL, 'z'); ";

    [Theory]
    [InlineData("SELECT id FROM #s WHERE (id, a) = (1, 10)", "id: 1")]
    [InlineData("SELECT id FROM #s WHERE (id, a) <> (1, 10)", "id: 2 | 2 | 3")]
    [InlineData("SELECT id FROM #s WHERE (id, a) = (3, NULL) OR (a, id) <> (NULL, 3)", "id: 1 | 2 | 2")]
    [InlineData("SELECT id FROM #s WHERE (id, a) > (1, 10)", "id: 2 | 2 | 3")]
    [InlineData("SELECT id FROM #s WHERE (id, t) IN ((1, 'x'), (2, 'n'))", "id: 1")]
    [InlineData("SELECT id FROM #s WHERE (id, a) NOT IN ((1, 10), (2, NULL))", "id: 3")]
    [InlineData("SELECT id FROM #s WHERE (id, t) IN (SELECT (id, t) FROM #s WHERE a = 20)", "id: 2 | 2")]
    [InlineData("SELECT CASE [id, a] WHEN [1, 10] THEN 'one' ELSE 'other' END AS c FROM #s WHERE id < 3", "c: one | other | other")]
    [InlineData("SELECT [id, t] AS l, COUNT(*) AS n FROM #s GROUP BY [id, t]", "l,n: [1,\"x\"],1 | [2,\"y\"],2 | [3,\"z\"],1")]
    [InlineData("SELECT DISTINCT [id, a] AS l FROM #s", "l: [1,10] | [2,20] | [3,null]")]
    [InlineData("SELECT [id, a] AS l FROM #s UNION SELECT [id, a] FROM #s", "l: [1,10] | [2,20] | [3,null]")]
    [InlineData("SELECT COUNT(DISTINCT [id, a]) AS n, MAX([id, a]) AS m FROM #s", "n,m: 3,[3,null]")]
    [InlineData("SELECT p.id FROM #s p JOIN (SELECT [id, t] AS l FROM #s WHERE id <> 2) q ON [p.id, p.t] = q.l", "id: 1 | 3")]
    [InlineData("SELECT CAST(CAST([1, 'x,y'] AS VARCHAR(50)) AS LIST) = [1, 'x,y'] AS same", "same: True")]
    public async Task A_list_is_its_items(string query, string expected) =>
        await QueryResultText.AssertEverywhereAsync(Rows + query + ";", expected);

    [Fact]
    public async Task Lists_sort_by_their_first_different_item() =>
        await QueryResultText.AssertEverywhereAsync(Rows + "SELECT id, t FROM #s ORDER BY [0 - id, t];", "id,t: 3,z | 2,y | 2,y | 1,x", sorted: false);

    [Fact]
    public async Task A_condition_on_lists_deletes_only_the_matching_rows() =>
        await QueryResultText.AssertEverywhereAsync(Rows + "DELETE FROM #s WHERE (id, a) IN ((2, 20), (1, 99)); SELECT id FROM #s;", "id: 1 | 3");

    [Fact]
    public void Text_is_json_that_keeps_every_value()
    {
        var list = new ListValue([1, 1.50m, "a\"b", null, true, new DateTime(2026, 1, 2), new List<object?> { 2L }, new[] { 3, 4 }]);
        Assert.Equal("[1,1.50,\"a\\\"b\",null,true,\"2026-01-02 00:00:00\",[2],[3,4]]", list.ToString());
        Assert.Equal("[3,4]", TypeConverter.ToInvariantText(new[] { 3, 4 }));
    }

    [Fact]
    public void Keys_ignore_the_number_type()
    {
        Assert.Equal(new CompoundKey(new List<object?> { 1, "a" }), new CompoundKey(new List<object?> { 1.0m, "a" }));
        Assert.NotEqual(new CompoundKey(new List<object?> { 1, "a" }), new CompoundKey(new List<object?> { 1, "b" }));
        Assert.Equal(CompoundKey.CreateJoinKey(false, [new List<object?> { "A" }]), CompoundKey.CreateJoinKey(false, [new List<object?> { "a" }]));
    }
}
