using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>A query that fails or stops early must leave the temp table it was reading as it was.</summary>
public class ColumnarFailedQueryTests
{
    [Theory]
    [InlineData("SELECT 1 FROM #t WHERE 1 IN (SELECT 1, 2)")]
    [InlineData("SELECT 1 FROM #t WHERE 1 IN (SELECT id, v FROM #t)")]
    [InlineData("SELECT 1 FROM #t WHERE 1 IN (SELECT * FROM #t)")]
    [InlineData("SELECT 1 FROM #t WHERE 1 IN (SELECT MIN(id), MAX(id) FROM #t)")]
    [InlineData("SELECT 1 / (id - 1) AS q FROM #t")]
    [InlineData("SELECT id FROM #t WHERE 1 / (id - 1) > 0")]
    [InlineData("SELECT SUM(1 / (id - 1)) AS s FROM #t")]
    [InlineData("SELECT v, SUM(1 / (id - 1)) AS s FROM #t GROUP BY v")]
    [InlineData("SELECT id FROM #t ORDER BY 1 / (id - 1)")]
    [InlineData("SELECT DISTINCT 1 / (id - 1) AS q FROM #t")]
    [InlineData("SELECT a.id FROM #t a JOIN #t b ON a.id = b.id WHERE 1 / (a.id - 1) > 0")]
    [InlineData("SELECT CAST(v AS INT) AS q FROM #t")]
    [InlineData("UPDATE #t SET v = CAST(1 / (id - 1) AS VARCHAR(20))")]
    [InlineData("DELETE FROM #t WHERE 1 / (id - 1) > 0")]
    public async Task The_table_is_still_readable(string failing)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = false;
        await RunAsync(evaluator, "CREATE TABLE #t (id INT, v VARCHAR(20)); INSERT INTO #t VALUES (1, 'x'), (2, 'y'), (3, NULL);");
        await RunAsync(evaluator, "SELECT id FROM #t;");

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(evaluator, failing + ";"));

        await AssertReadableAsync(evaluator);
    }

    [Fact]
    public async Task An_aggregate_that_overflows_leaves_the_table_readable()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = false;
        await RunAsync(evaluator, "CREATE TABLE #big (n DECIMAL(28,0)); INSERT INTO #big VALUES (9999999999999999999999999999), (9999999999999999999999999999), (9999999999999999999999999999), (9999999999999999999999999999), (9999999999999999999999999999), (9999999999999999999999999999), (9999999999999999999999999999), (9999999999999999999999999999), (9999999999999999999999999999);");

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(evaluator, "SELECT SUM(n) AS s FROM #big;"));

        await RunAsync(evaluator, "SELECT n FROM #big;");
        Assert.Equal(9, evaluator.LastResult!.Rows.Count);
    }

    [Theory]
    [InlineData("SELECT 1 AS x WHERE EXISTS (SELECT * FROM #t)")]
    [InlineData("SELECT id FROM #t WHERE EXISTS (SELECT id FROM #t)")]
    [InlineData("SELECT id FROM #t a WHERE EXISTS (SELECT * FROM #t b WHERE b.id > 1)")]
    [InlineData("IF EXISTS (SELECT * FROM #t) PRINT 'yes'")]
    [InlineData("SELECT TOP 1 * FROM (SELECT * FROM #t) s")]
    [InlineData("SELECT (SELECT TOP 1 id FROM #t) AS x")]
    [InlineData("WITH c AS (SELECT * FROM #t) SELECT TOP 1 id FROM c")]
    [InlineData("SELECT * FROM (SELECT * FROM #t) s LIMIT 1")]
    public async Task A_query_that_stops_early_leaves_the_table_readable(string query)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = false;
        await RunAsync(evaluator, "CREATE TABLE #t (id INT, v VARCHAR(20)); INSERT INTO #t VALUES (1, 'x'), (2, 'y'), (3, NULL);");

        await RunAsync(evaluator, query + ";");
        await RunAsync(evaluator, query + ";");

        await AssertReadableAsync(evaluator);
    }

    private static async Task AssertReadableAsync(Evaluator evaluator)
    {
        await RunAsync(evaluator, "SELECT id, v FROM #t;");
        Assert.Equal([1, 2, 3], evaluator.LastResult!.Rows.Select(row => row["id"]));
        Assert.Equal(["x", "y", null], evaluator.LastResult!.Rows.Select(row => row["v"]));
        await evaluator.Connections["#t"].DisposeAsync();
    }

    private static Task RunAsync(Evaluator evaluator, string sql) =>
        evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
}
