using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>#426: parameters, function results and OUTPUT values have the declared type.</summary>
[Trait("CompatBreak", "0.24")]
public sealed class StmtTypedCallTests : IDisposable
{
    private readonly string _child = $"typed_call_{Guid.NewGuid():N}.etlsql";
    private readonly Evaluator _evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

    public void Dispose() => File.Delete(_child);

    private async Task<object?> RunAsync(string sql)
    {
        await _evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return _evaluator.VarContext.GetVariable("@x");
    }

    [Theory]
    [InlineData("INT", "2.7", 2)]
    [InlineData("INT", "'5'", 5)]
    [InlineData("INT", "NULL", null)]
    [InlineData("VARCHAR(3)", "12", "12")]
    [InlineData("VARCHAR(3)", "'abcdef'", "abcdef")]
    [InlineData("BOOL", "'true'", true)]
    public async Task Parameters_and_results_are_converted(string type, string value, object? expected)
    {
        Assert.Equal(expected, await RunAsync($"CREATE FUNCTION f(@a {type}) RETURNS SQL_VARIANT AS BEGIN RETURN @a; END; DECLARE @x SQL_VARIANT; SET @x = f({value});"));
        Assert.Equal(expected, await RunAsync($"CREATE FUNCTION g(@a SQL_VARIANT) RETURNS {type} AS BEGIN RETURN @a; END; SET @x = g({value});"));
        Assert.Equal(expected, await RunAsync($"CREATE PROCEDURE p @a {type}, @r SQL_VARIANT AS BEGIN SET @r = @a; END; EXEC p {value}, @x OUTPUT;"));
        Assert.Equal(expected, await RunAsync($"EXEC p @r = @x OUTPUT, @a = {value};"));
        Assert.Equal(expected, await RunAsync($"CREATE PROCEDURE q @a {type}, @r SQL_VARIANT AS BEGIN SET @a = {value}; SET @r = @a; END; EXEC q NULL, @x OUTPUT;"));
    }

    [Fact]
    public async Task An_output_value_gets_the_type_of_the_callers_variable()
    {
        Assert.Equal(2, await RunAsync("CREATE PROCEDURE p @r DECIMAL AS BEGIN SET @r = 2.7; END; DECLARE @x INT = 9; EXEC p @x OUTPUT;"));

        await File.WriteAllTextAsync(_child, "DECLARE @r DECIMAL OUTPUT; SET @r = 4.9;");
        Assert.Equal(4, await RunAsync($"DECLARE @x INT = 9; RUN SCRIPT '{_child}' WITH (@r = @x OUTPUT);"));
    }

    [Theory]
    [InlineData("CREATE PROCEDURE p @a INT AS BEGIN PRINT @a; END; EXEC p 'abc';")]
    [InlineData("CREATE FUNCTION f(@a INT) RETURNS INT AS BEGIN RETURN @a; END; SELECT f('abc');")]
    [InlineData("CREATE FUNCTION f(@a VARCHAR(9)) RETURNS INT AS BEGIN RETURN @a; END; SELECT f('abc');")]
    public async Task A_value_that_does_not_convert_is_an_error(string sql) =>
        Assert.Contains("'INT'", (await Assert.ThrowsAnyAsync<ExecutionException>(() => RunAsync("DECLARE @x INT; " + sql))).Message);

    [Fact]
    public async Task No_output_variable_changes_when_one_value_does_not_convert()
    {
        var result = await RunAsync("CREATE PROCEDURE p @a VARCHAR(9), @b VARCHAR(9) AS BEGIN SET @a = '5'; SET @b = 'abc'; END;"
            + "DECLARE @x INT = 1, @y INT = 1; BEGIN TRY EXEC p @x OUTPUT, @y OUTPUT; END TRY BEGIN CATCH SET @y = 7; END CATCH;");

        Assert.Equal(1, result);
        Assert.Equal(7, _evaluator.VarContext.GetVariable("@y"));
    }

    [Fact]
    public async Task A_protected_variable_is_converted_and_stays_protected()
    {
        Assert.Equal(ProtectedValue.Protect(5), await RunAsync("DECLARE @x INT PASSWORD = '4'; SET @x = '5';"));
        Assert.Equal(ProtectedValue.Protect(6), await RunAsync("SELECT @x = '6';"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync("SET @x = 'never-echo-this';"));
        Assert.DoesNotContain("never-echo-this", error.ToString());
    }

    [Theory]
    [InlineData("CREATE PROCEDURE p @r VARCHAR(20) AS BEGIN SET @r = 'never-echo-this'; END; EXEC p @x OUTPUT;")]
    [InlineData("RUN SCRIPT '{child}' WITH (@x = @x OUTPUT);")]
    [InlineData("EXECUTE '{child}' @x OUTPUT;")]
    [InlineData("CREATE SETS !s BEGIN @x = 'never-echo-this' END; USE SETS !s;")]
    public async Task An_error_for_a_protected_variable_does_not_show_the_value(string sql)
    {
        await File.WriteAllTextAsync(_child, "DECLARE @x VARCHAR(20) OUTPUT; SET @x = 'never-echo-this';");
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync("DECLARE @x INT PASSWORD = '4'; " + sql.Replace("{child}", _child)));

        Assert.IsType<ProtectedValueException>(error is ProtectedValueException ? error : error.InnerException);
        Assert.DoesNotContain("never-echo-this", error.ToString());
        Assert.Equal(ProtectedValue.Protect(4), _evaluator.VarContext.GetVariable("@x"));
    }

    [Theory]
    [InlineData("CREATE PROCEDURE p @r VARCHAR(20) AS BEGIN SET @r = '5'; END; EXEC p @x OUTPUT;")]
    [InlineData("CREATE SETS !s BEGIN @x = '5' END; USE SETS !s;")]
    public async Task A_value_for_a_protected_variable_becomes_protected(string sql) =>
        Assert.Equal(ProtectedValue.Protect(5), await RunAsync("DECLARE @x INT PASSWORD = '4'; " + sql));

    [Fact]
    public async Task After_a_conversion_error_the_other_values_of_a_child_script_come_back_protected()
    {
        await File.WriteAllTextAsync(_child, "DECLARE @a VARCHAR(9) OUTPUT; SET @a = 'abc'; DECLARE @s VARCHAR(9) PASSWORD; SET @s = '5';");
        await Assert.ThrowsAnyAsync<ExecutionException>(() =>
            RunAsync($"DECLARE @x INT = 1, @y INT = 1; RUN SCRIPT '{_child}' WITH (@a = @x OUTPUT, @s = @y OUTPUT);"));

        Assert.Equal(1, _evaluator.VarContext.GetVariable("@x"));
        Assert.Equal(ProtectedValue.Protect(5), _evaluator.VarContext.GetVariable("@y"));
    }

    [Fact]
    public async Task An_error_in_a_child_script_is_not_hidden_by_a_conversion_error()
    {
        await File.WriteAllTextAsync(_child, "DECLARE @r VARCHAR(9) OUTPUT; SET @r = 'abc'; THROW 'the child failed';");
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"DECLARE @x INT = 1; RUN SCRIPT '{_child}' WITH (@r = @x OUTPUT);"));
        Assert.Contains("the child failed", error.Message);
        Assert.Equal(1, _evaluator.VarContext.GetVariable("@x"));

        await File.WriteAllTextAsync(_child, "DECLARE @r VARCHAR(9) OUTPUT; SET @r = 'abc';");
        await Assert.ThrowsAnyAsync<ExecutionException>(() => RunAsync($"DECLARE @x INT = 1; RUN SCRIPT '{_child}' WITH (@r = @x OUTPUT);"));
        Assert.Equal(1, _evaluator.VarContext.GetVariable("@x"));
    }
}
