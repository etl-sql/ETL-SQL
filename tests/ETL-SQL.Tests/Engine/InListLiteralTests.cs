namespace ETL_SQL.Tests.Engine;

/// <summary>#387: IN with a list literal compared the value with the whole list, and found nothing.</summary>
public class InListLiteralTests
{
    private const string Rows = "CREATE TABLE #t (p INT); INSERT INTO #t VALUES (1), (3), (5), (NULL); ";

    [Theory]
    [InlineData("p IN ([1, 3])", "p: 1 | 3")]
    [InlineData("p IN [1, 3]", "p: 1 | 3")]
    [InlineData("p NOT IN ([1, 3])", "p: 5")]
    [InlineData("p IN ([3, NULL])", "p: 3")]
    [InlineData("p NOT IN ([3, NULL])", "p: ")]
    [InlineData("p IN (1, 3)", "p: 1 | 3")]
    public async Task It_looks_at_the_items(string condition, string expected) =>
        await QueryResultText.AssertEverywhereAsync(Rows + $"SELECT p FROM #t WHERE {condition};", expected);

    [Fact]
    public async Task It_gives_what_a_list_variable_gives() =>
        await QueryResultText.AssertEverywhereAsync(Rows + "DECLARE @l LIST = [1, 3]; SELECT p FROM #t WHERE p IN (@l);", "p: 1 | 3");
}
