using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>A CTE returns the values of its query with their types. It used to turn every value into text.</summary>
[Trait("CompatBreak", "0.24")]
public sealed class CteColumnTypeTests
{
    private const string Setup = """
        CREATE TABLE v (i INT, t TINYINT, d DECIMAL(10,2), f FLOAT, dt DATE, ts DATETIME, b BIT, s VARCHAR(10));
        INSERT INTO v VALUES (9, 3, 9.50, 1.5, '2024-02-01', '2024-02-01 10:11:12.1234567', 1, '9'),
                             (10, 4, 10.00, 0.1, '2024-10-01', '2024-10-01 01:00:00', 0, '10');
        """;

    private static async Task<object?[]> Values(string query)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Parser(new Lexer(Setup + query).Tokenize()).Parse());
        return evaluator.LastResult!.Rows.Select(row => row[0]).ToArray();
    }

    [Theory]
    [InlineData("i")]
    [InlineData("t")]
    [InlineData("d")]
    [InlineData("f")]
    [InlineData("dt")]
    [InlineData("ts")]
    [InlineData("b")]
    [InlineData("s")]
    [InlineData("i / 4")]
    [InlineData("MAX(i)")]
    [InlineData("MAX(dt)")]
    [InlineData("ts - dt")]
    [InlineData("CASE WHEN b = 1 THEN 'yes' ELSE 'no' END")]
    [InlineData("COALESCE(i, 0)")]
    public async Task An_expression_gives_the_same_value_on_a_cte_and_on_its_table(string expression)
    {
        var table = await Values($"SELECT {expression} AS x FROM v;");
        var cte = await Values($"WITH c AS (SELECT * FROM v) SELECT {expression} AS x FROM c;");

        Assert.Equal(table, cte);
        Assert.Equal(table.Select(value => value?.GetType()), cte.Select(value => value?.GetType()));
    }

    [Fact]
    public async Task A_condition_on_a_bit_of_a_cte_finds_the_row() =>
        Assert.Equal([9], await Values("WITH c AS (SELECT * FROM v) SELECT i FROM c WHERE b = 1;"));

    [Theory]
    [InlineData("t", typeof(byte))]
    [InlineData("dt", typeof(DateOnly))]
    [InlineData("b", typeof(bool))]
    public async Task A_recursive_cte_keeps_the_type(string column, Type type)
    {
        var values = await Values($"WITH RECURSIVE c AS (SELECT {column} AS x, 1 AS n FROM v WHERE i = 9 UNION ALL SELECT x, n + 1 FROM c WHERE n < 3) SELECT x FROM c;");

        Assert.Equal(3, values.Length);
        Assert.All(values, value => Assert.IsType(type, value));
    }

    [Fact]
    public async Task A_recursive_cte_that_starts_with_NULL_keeps_the_number_that_follows()
    {
        var values = await Values("WITH RECURSIVE c(x) AS (SELECT CAST(NULL AS INT) UNION ALL SELECT CAST(7 AS INT) FROM c WHERE x IS NULL) SELECT x FROM c;");

        Assert.Equal([null, 7], values);
    }

    [Fact]
    public async Task A_recursive_cte_accepts_a_FLOAT_outside_the_range_of_DECIMAL()
    {
        var values = await Values("WITH RECURSIVE c(x, n) AS (SELECT CAST(1e300 AS FLOAT), 1 UNION ALL SELECT x, n + 1 FROM c WHERE n < 2) SELECT x FROM c;");

        Assert.Equal([1e300, 1e300], values);
    }
}
