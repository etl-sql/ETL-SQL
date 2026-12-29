namespace ETL_SQL.Tests.Engine;

/// <summary>The rules of a temp table after ALTER TABLE renames or drops one of its columns (#380).</summary>
public class RenamedColumnRuleTests
{
    [Theory]
    [InlineData("x INT CHECK (x > 0), y INT", "(-1, 5)")]
    [InlineData("x INT, y INT CHECK (y > x)", "(5, 5)")]
    [InlineData("x INT, y INT, CHECK (x < y AND 'x' = 'x')", "(5, 5)")]
    [InlineData("x INT, y INT, CHECK (#t.x < y)", "(5, 5)")]
    [InlineData("x INT, y INT, PRIMARY KEY (x)", "(1, 5)")]
    [InlineData("x INT, y INT, UNIQUE (y, x)", "(1, 2)")]
    [InlineData("x INT NOT NULL, y INT", "(NULL, 5)")]
    [InlineData("x INT UNIQUE, y INT", "(1, 5)")]
    public async Task Rename_keeps_the_rules(string columns, string broken)
    {
        foreach (var name in new[] { "z", "[my col]", "[order]" })
        {
            var script = $"CREATE TABLE #t ({columns}); INSERT INTO #t VALUES (1, 2); ALTER TABLE #t RENAME COLUMN x TO {name}; INSERT INTO #t VALUES (3, 4); ";
            Assert.Equal("a,y: 1,2 | 3,4", await QueryResultText.RunAsync(script + $"SELECT {name} AS a, y FROM #t;"));
            await QueryResultText.ErrorAsync(script + $"INSERT INTO #t VALUES {broken};");
        }
    }

    [Theory]
    [InlineData("x INT, y INT, CHECK (x < y)")]
    [InlineData("x INT, y INT CHECK (y > x)")]
    [InlineData("x INT, y INT, UNIQUE (x, y)")]
    public async Task Drop_is_refused_when_another_rule_needs_the_column(string columns) =>
        Assert.Contains("another rule", await QueryResultText.ErrorAsync($"CREATE TABLE #t ({columns}); ALTER TABLE #t DROP COLUMN x;"));

    [Theory]
    [InlineData("x INT CHECK (x > 0), y INT")]
    [InlineData("x INT, y INT, UNIQUE (x)")]
    [InlineData("x INT PRIMARY KEY, y INT")]
    [InlineData("x INT, y INT, CHECK (y > 1)")]
    public async Task Drop_takes_the_rules_of_the_column_with_it(string columns) =>
        Assert.Equal("y: 2 | 3 | 3", await QueryResultText.RunAsync(
            $"CREATE TABLE #t ({columns}); INSERT INTO #t VALUES (1, 2); ALTER TABLE #t DROP COLUMN x; INSERT INTO #t VALUES (3), (3); SELECT y FROM #t;"));
}
