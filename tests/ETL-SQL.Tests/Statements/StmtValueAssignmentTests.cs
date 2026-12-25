using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>Queries that give one value, and the arguments of procedures and functions (#419, #420, #421, #423).</summary>
[Trait("CompatBreak", "0.24")]
public class StmtValueAssignmentTests
{
    private const string Setup = "CREATE TABLE #t (id INT, name VARCHAR(10)); INSERT INTO #t VALUES (1, 'a'), (2, 'b');"
        + "CREATE PROCEDURE p @a INT, @b INT AS BEGIN PRINT @a; END; CREATE FUNCTION f(@a INT) RETURNS INT AS BEGIN RETURN @a; END;";

    private static async Task<Evaluator> RunAsync(string sql)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var text = Setup + sql;
        await evaluator.Evaluate(new Parser(new Lexer(text).Tokenize(), text).Parse());
        return evaluator;
    }

    [Theory]
    [InlineData("DECLARE @x INT = 9; SELECT @x = COUNT(*) FROM #t;", 2)]
    [InlineData("DECLARE @x INT = 9, @y VARCHAR(5); SELECT @y = name, @x = id FROM #t WHERE id = 1;", 1)]
    [InlineData("DECLARE @x INT = 9; SELECT @x = id FROM #t WHERE id = 5;", 9)]
    [InlineData("DECLARE @x INT = 9; SELECT @x = @x + 1;", 10)]
    [InlineData("DECLARE @x INT = 9; SELECT COUNT(*) INTO @x FROM #t;", 2)]
    [InlineData("DECLARE @x INT = 9; SELECT id INTO @x FROM #t WHERE id = 5;", null)]
    [InlineData("DECLARE @x VARCHAR(5); SELECT id INTO @x FROM #t WHERE id = 2;", "2")]
    public async Task A_select_sets_the_variable(string sql, object? expected) =>
        Assert.Equal(expected, (await RunAsync(sql)).VarContext.GetVariable("@x"));

    [Theory]
    [InlineData("DECLARE @x INT; SELECT @x = id FROM #t;", "more than one row")]
    [InlineData("DECLARE @x INT; SELECT id INTO @x FROM #t;", "more than one row")]
    [InlineData("DECLARE @x INT; SELECT id, name INTO @x FROM #t WHERE id = 1;", "one column")]
    [InlineData("DECLARE @x INT; SELECT @x = id, name FROM #t WHERE id = 1;", "can't also return columns")]
    [InlineData("DECLARE @x INT; SELECT @x = id INTO #u FROM #t;", "can't also return columns or have INTO")]
    [InlineData("SELECT @no = 1;", "must be declared")]
    [InlineData("SELECT @@ROWCOUNT = 1;", "read-only")]
    [InlineData("SELECT (SELECT id FROM #t);", "more than one row")]
    [InlineData("DECLARE @x INT = (SELECT id, name FROM #t WHERE id = 1);", "more than one column")]
    [InlineData("EXEC p 1;", "needs a value for the parameter @b")]
    [InlineData("EXEC p 1, 2, 3;", "has 2 parameters, but the call has 3 arguments")]
    [InlineData("EXEC p @a = 1, @c = 2;", "has no parameter @c")]
    [InlineData("SELECT f();", "needs a value for the parameter @a")]
    [InlineData("SELECT f(1, 2);", "has 1 parameters, but the call has 2 arguments")]
    public async Task What_is_not_one_value_or_not_a_parameter_is_an_error(string sql, string message)
    {
        var error = await Assert.ThrowsAnyAsync<System.Exception>(() => RunAsync(sql));
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public async Task A_protected_variable_stays_protected()
    {
        var evaluator = await RunAsync("DECLARE @x ENCRYPTED = 'z'; SELECT @x = name FROM #t WHERE id = 1;");
        Assert.IsType<ETL_SQL.Core.Data.ProtectedValue>(evaluator.VarContext.GetVariable("@x"));
    }

    [Theory]
    [InlineData("DECLARE @x INT = 9; SELECT @x = id EXPECT >= 2 ON FAILURE THROW FROM #t WHERE id = 1;")]
    [InlineData("DECLARE @x INT = 9; SELECT id EXPECT >= 2 ON FAILURE THROW INTO @x FROM #t WHERE id = 1;")]
    public async Task A_data_quality_rule_stops_the_assignment(string sql) =>
        await Assert.ThrowsAnyAsync<System.Exception>(() => RunAsync(sql));

    [Fact]
    public async Task For_json_into_a_variable_gives_the_text() =>
        Assert.Contains("\"id\":2", (await RunAsync("DECLARE @x VARCHAR(500); SELECT id INTO @x FROM #t FOR JSON PATH;")).VarContext.GetVariable("@x")!.ToString()!.Replace(" ", ""));

    [Fact]
    public async Task For_json_in_a_select_that_sets_a_variable_is_an_error()
    {
        var error = await Assert.ThrowsAnyAsync<System.Exception>(() => RunAsync("DECLARE @x VARCHAR(500); SELECT @x = id FROM #t WHERE id = 1 FOR JSON PATH;"));
        Assert.Contains("FOR JSON", error.Message);
    }

    [Theory]
    [InlineData("SELECT @x = @p;")]
    [InlineData("SELECT @p INTO @x;")]
    public async Task A_conversion_error_does_not_show_a_protected_value(string sql)
    {
        var error = await Assert.ThrowsAnyAsync<System.Exception>(() => RunAsync("DECLARE @p ENCRYPTED = 'never-echo-this'; DECLARE @x INT; " + sql));
        Assert.DoesNotContain("never-echo-this", error.ToString());
    }
}
