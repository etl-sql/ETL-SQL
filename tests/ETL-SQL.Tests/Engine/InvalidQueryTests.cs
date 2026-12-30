using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Engine;

[Trait("CompatBreak", "0.25")]
public class InvalidQueryTests
{
    [Theory]
    [InlineData("SELECT a, COUNT(*) FROM #t GROUP BY 1, 2", "GROUP BY")]
    [InlineData("SELECT SUM(a) OVER (ORDER BY a ROWS BETWEEN UNBOUNDED FOLLOWING AND UNBOUNDED PRECEDING) FROM #t", "frame")]
    [InlineData("SELECT SUM(a) OVER (ORDER BY a ROWS BETWEEN CURRENT ROW AND 1 PRECEDING) FROM #t", "frame")]
    [InlineData("SELECT SUM(a) OVER (ORDER BY a ROWS BETWEEN NULL PRECEDING AND CURRENT ROW) FROM #t", "offset")]
    [InlineData("SELECT NTH_VALUE(a, 0) OVER (ORDER BY a) FROM #t", "NTH_VALUE")]
    [InlineData("SELECT NTH_VALUE(a, -1) IGNORE NULLS OVER (ORDER BY a) FROM #t", "NTH_VALUE")]
    [InlineData("SELECT COUNT(*) FROM #t RIGHT JOIN #t ON #t.a > 0", "alias")]
    [InlineData("SELECT a FROM #t GROUP BY a ORDER BY b", "Column 'b' is not in GROUP BY", true)]
    public async Task RejectsInvalidQueries(string query, string message, bool empty = false)
    {
        var sql = "CREATE TABLE #t (a INT,b INT);" + (empty ? "" : "INSERT INTO #t VALUES (1,2),(3,4);") + query + ";";
        var script = TestHelpers.Parse(sql);
        Assert.Empty(script.Diagnostics);
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var error = await Assert.ThrowsAsync<ExecutionException>(() => evaluator.Evaluate(script));
        Assert.Contains(message, error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
