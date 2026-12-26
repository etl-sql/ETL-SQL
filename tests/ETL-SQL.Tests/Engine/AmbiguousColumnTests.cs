using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Tests.Integration;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// A column name without a table that two joined tables have (#475). It meant the left table in memory and the right
/// table when the join spilled, so the same query gave two answers.
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class AmbiguousColumnTests
{
    private const string Setup = """
        CREATE TABLE #d (id INT, v INT, only_d INT, note VARCHAR(20));
        INSERT INTO #d VALUES (1, 1, 5, 'a,b'), (2, 2, 6, 'c'), (3, 3, 7, 'd');
        CREATE TABLE #p (id INT, v INT, only_p INT);
        INSERT INTO #p VALUES (1, 40, 8), (2, 30, 9), (4, 20, 10);

        """;

    private static async Task<string> Run(string sql, bool spill = false)
    {
        await using var ev = ReplaceTestRun.Evaluator(null);
        if (spill) ev.JoinSpillThreshold = 1;
        var script = TestHelpers.Parse(sql);
        Assert.Empty(script.Diagnostics);
        await ev.Evaluate(script);
        return string.Join(" ", ev.LastResult!.Rows.Select(row => string.Join(",", ev.LastResult.ColumnNames.Select(name => row[name] ?? "NULL"))));
    }

    [Theory]
    [InlineData("SELECT v FROM #d d JOIN #p p ON d.id = p.id;")]
    [InlineData("SELECT SUM(v) AS s FROM #d d JOIN #p p ON d.id = p.id;")]
    [InlineData("SELECT UPPER(v) AS s FROM #d d, #p p WHERE d.id = p.id;")]
    [InlineData("SELECT d.id AS a FROM #d d JOIN #p p ON d.id = p.id WHERE v = 2;")]
    [InlineData("SELECT d.id AS a FROM #d d LEFT JOIN #p p ON d.id = p.id WHERE v IS NULL;")]
    [InlineData("SELECT COUNT(*) AS n FROM #d d JOIN #p p ON d.id = p.id GROUP BY v;")]
    [InlineData("SELECT COUNT(*) AS n FROM #d d JOIN #p p ON d.id = p.id GROUP BY ROLLUP (v);")]
    [InlineData("SELECT d.id AS a FROM #d d JOIN #p p ON d.id = p.id GROUP BY d.id HAVING SUM(v) > 1;")]
    [InlineData("SELECT d.id AS a FROM #d d JOIN #p p ON d.id = p.id ORDER BY v;")]
    [InlineData("SELECT d.v, p.v FROM #d d JOIN #p p ON d.id = p.id ORDER BY v;")]
    // An expression in ORDER BY and in QUALIFY reads the tables, not the output columns.
    [InlineData("SELECT d.id AS a, p.v FROM #d d JOIN #p p ON d.id = p.id ORDER BY -v;")]
    [InlineData("SELECT d.id AS a, p.v AS v FROM #d d JOIN #p p ON d.id = p.id QUALIFY v = 40 AND ROW_NUMBER() OVER (ORDER BY d.id) = 1;")]
    [InlineData("SELECT d.id AS a FROM #d d JOIN #p p ON d.id = p.id AND v = 40;")]
    [InlineData("SELECT d.id AS a, ROW_NUMBER() OVER (ORDER BY v) AS r FROM #d d JOIN #p p ON d.id = p.id;")]
    [InlineData("SELECT d.id AS a, SUM(d.v) OVER w AS r FROM #d d JOIN #p p ON d.id = p.id WINDOW w AS (PARTITION BY v);")]
    [InlineData("SELECT d.id AS a FROM #d d JOIN #p p ON d.id = p.id QUALIFY ROW_NUMBER() OVER (ORDER BY v) = 1;")]
    [InlineData("SELECT d.v AS v, v * 2 AS x FROM #d d JOIN #p p ON d.id = p.id;")]
    [InlineData("SELECT v FROM #d d JOIN (SELECT id, v FROM #p) p ON d.id = p.id;")]
    [InlineData("SELECT v FROM (SELECT * FROM #d) d JOIN (SELECT id, v AS v FROM #p) p ON d.id = p.id;")]
    [InlineData("WITH q AS (SELECT id, v FROM #p) SELECT v FROM #d d JOIN q ON d.id = q.id;")]
    [InlineData("SELECT v FROM #d d CROSS APPLY (SELECT p.v FROM #p p WHERE p.id = d.id) x;")]
    [InlineData("SELECT v INTO #x FROM #d d JOIN #p p ON d.id = p.id;")]
    [InlineData("SELECT d.id AS a FROM #d d JOIN #p p ON d.id = p.id WHERE EXISTS (SELECT 1 FROM (SELECT 40 AS w) z WHERE z.w = v);")]
    [InlineData("SELECT d.id AS a, (SELECT MAX(z.w) FROM (SELECT 1 AS w) z WHERE v = 1) AS m FROM #d d JOIN #p p ON d.id = p.id;")]
    [InlineData("SELECT d.id AS a FROM #d d JOIN #p p ON d.id = p.id WHERE d.id IN (SELECT v FROM (SELECT 1 AS w) z);")]
    [InlineData("SELECT v FROM #d d JOIN JSON_TABLE('[{\"id\":1,\"v\":7}]', '$[*]' COLUMNS (id INT PATH '$.id', v INT PATH '$.v')) j ON d.id = j.id;")]
    [InlineData("SELECT v FROM (VALUES (1, 2)) a (id, v) JOIN (VALUES (1, 3)) b (id, v) ON a.id = b.id;")]
    public async Task ANameThatTwoTablesHaveIsAnError(string sql)
    {
        foreach (var spill in new[] { false, true })
        {
            var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => Run(Setup + sql, spill));
            Assert.Contains("Ambiguous column name 'v'", error.Message);
        }
    }

    [Fact]
    public async Task TheErrorNamesBothTablesAndThePlace()
    {
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => Run(Setup + "SELECT\n  v FROM #d d JOIN #p ON d.id = #p.id;"));
        Assert.Contains("d and #p", error.Message);
        Assert.Contains("d.v", error.Message);
        Assert.Equal(Setup.Count(c => c == '\n') + 2, error.Line);
    }

    [Fact]
    public async Task ItIsAlsoAnErrorWithoutRows()
    {
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() =>
            Run("CREATE TABLE #a (id INT, v INT); CREATE TABLE #b (id INT, v INT); SELECT v FROM #a a JOIN #b b ON a.id = b.id;"));
        Assert.Contains("Ambiguous column name 'v'", error.Message);
    }

    [Theory]
    [InlineData("SELECT only_d, only_p, d.v FROM #d d JOIN #p p ON d.id = p.id ORDER BY only_d;", "5,8,1 6,9,2")]
    // USING and NATURAL JOIN share the name, so it is clear.
    [InlineData("SELECT id, d.v FROM #d d JOIN #p p USING (id) ORDER BY id;", "1,1 2,2")]
    [InlineData("SELECT id, v FROM #d d NATURAL JOIN (SELECT id AS id, only_p FROM #p) p ORDER BY id;", "1,1 2,2")]
    // The name of one output column.
    [InlineData("SELECT d.id AS a, p.v FROM #d d JOIN #p p ON d.id = p.id ORDER BY v;", "2,30 1,40")]
    [InlineData("SELECT p.id, SUM(p.v) AS v FROM #d d JOIN #p p ON d.id = p.id GROUP BY p.id HAVING v > 35 ORDER BY v;", "1,40")]
    [InlineData("SELECT d.id AS a, ROW_NUMBER() OVER (ORDER BY p.v) AS v FROM #d d JOIN #p p ON d.id = p.id QUALIFY v = 1;", "2,1")]
    [InlineData("SELECT * FROM #d d JOIN #p p ON d.id = p.id ORDER BY v DESC;", "2,2,6,c,2,30,9 1,1,5,a,b,1,40,8")]
    [InlineData("SELECT p.id, SUM(p.v) AS v FROM #d d JOIN #p p ON d.id = p.id GROUP BY p.id ORDER BY -v;", "1,40 2,30")]
    // A SEMI or ANTI join returns only the columns of the left table.
    [InlineData("SELECT v FROM #d d LEFT SEMI JOIN #p p ON d.id = p.id ORDER BY v;", "1 2")]
    [InlineData("SELECT v FROM #d d LEFT ANTI JOIN #p p ON d.id = p.id;", "3")]
    // A subquery finds its own columns first.
    [InlineData("SELECT d.id AS a FROM #d d JOIN #p p ON d.id = p.id WHERE EXISTS (SELECT 1 FROM #p z WHERE v = 30 AND z.id = d.id);", "2")]
    [InlineData("SELECT d.id AS a FROM #d d JOIN #p p ON d.id = p.id WHERE d.id IN (SELECT id FROM #p WHERE v = 30);", "2")]
    [InlineData("SELECT d.id AS a, (SELECT MAX(v) FROM #p) AS m FROM #d d JOIN #p p ON d.id = p.id ORDER BY a;", "1,40 2,40")]
    // A date part and a type are not columns.
    [InlineData("SELECT DATEPART(year, CAST('2026-05-01' AS DATE)) AS y FROM (SELECT 1 AS id, 2 AS year) a JOIN (SELECT 1 AS id, 3 AS year) b ON a.id = b.id;", "2026")]
    [InlineData("SELECT CAST(a.date AS date) IS NULL AS n FROM (SELECT 1 AS id, NULL AS date) a JOIN (SELECT 1 AS id, 3 AS date) b ON a.id = b.id;", "True")]
    // The table comes after the condition that uses the name.
    [InlineData("SELECT a.id FROM (SELECT 1 AS id) a JOIN #d d ON a.id = d.id AND v = 1 JOIN #p p ON p.id = a.id;", "1")]
    public async Task AClearNameIsAllowed(string sql, string expected)
    {
        foreach (var spill in new[] { false, true })
            Assert.Equal(expected, await Run(Setup + sql, spill));
    }

    [Theory]
    [InlineData("DIRECTORY('{0}')", "Name")]
    [InlineData("listing", "FileName")]
    public async Task TheOldNameOfAListingColumnCounts(string source, string name)
    {
        var folder = Directory.CreateTempSubdirectory("ambiguous_");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "a.csv"), "");
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "b.csv"), "");
            var from = string.Format(source, folder.FullName);
            var setup = $"CREATE CONNECTION listing AS DIRECTORY('{folder.FullName}');\nCREATE TABLE #done ({name} VARCHAR(50));\nINSERT INTO #done VALUES ('a.csv');\n";
            var tail = $"FROM {from} d LEFT JOIN #done p ON d.{name} = p.{name} WHERE p.{name} IS NULL;";

            var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => Run($"{setup}SELECT {name} {tail}"));
            Assert.Contains($"Ambiguous column name '{name}'", error.Message);
            Assert.Equal("b.csv", await Run($"{setup}SELECT d.{name} {tail}"));
            Assert.Equal("b.csv", await Run($"{setup}SELECT d.{name} {tail}", spill: true));
        }
        finally { folder.Delete(true); }
    }
}
