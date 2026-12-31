using System;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Formatting;
using Xunit;

namespace ETL_SQL.Tests.Core;

public sealed class ReusableStatementSqlTests
{
    private static Statement Parse(string text)
    {
        var script = TestHelpers.Parse(text);
        Assert.Empty(script.Diagnostics);
        return Assert.Single(script.Statements);
    }

    private static string Serialize(Statement statement) => AstSerializer.FormatReusable(statement);

    [Theory]
    [InlineData("CREATE")]
    [InlineData("ALTER")]
    [InlineData("CREATE OR ALTER")]
    [InlineData("CREATE OR REPLACE")]
    public void ProcedureRetainsParametersAndControlFlow(string verb)
    {
        var before = Assert.IsType<CreateProcedureStatement>(Parse(
            $"{verb} PROCEDURE p(@n INT, @step INT) AS BEGIN WHILE @n > 0 BEGIN PRINT('one'); SET @n = @n - @step; END; PRINT('done'); END;"));
        var after = Assert.IsType<CreateProcedureStatement>(Parse(Serialize(before)));
        Assert.Equal(before.Mode, after.Mode);
        Assert.Equal(before.ProcedureName, after.ProcedureName);
        Assert.Equal(new[] { ("@n", "INT"), ("@step", "INT") }, after.Parameters.Select(p => (p.Name, p.DataType)));
        var body = Assert.IsType<BlockStatement>(after.Body);
        Assert.Equal(2, body.Statements.Count);
        var loop = Assert.IsType<WhileStatement>(body.Statements[0]);
        var original = Assert.IsType<WhileStatement>(Assert.IsType<BlockStatement>(before.Body).Statements[0]);
        Assert.Equal(original.Condition.ToSql(), loop.Condition.ToSql());
        Assert.Equal(Assert.IsType<BlockStatement>(original.Body).Statements.Select(s => s.ToSql()),
            Assert.IsType<BlockStatement>(loop.Body).Statements.Select(s => s.ToSql()));
        Assert.Equal("'done'", Assert.Single(Assert.IsType<PrintStatement>(body.Statements[1]).Arguments).ToSql());
    }

    [Fact]
    public void FunctionsWithIdenticalSignaturesKeepDistinctReturns()
    {
        const string prefix = "CREATE OR REPLACE FUNCTION f(@n INT) RETURNS INT AS ";
        var left = Parse(prefix + "RETURN 1;");
        var right = Parse(prefix + "RETURN 2;");
        Assert.NotEqual(Serialize(left), Serialize(right));
        Assert.Contains("...", StatementDiagnosticFormatter.Format(left));
        var fn = Assert.IsType<CreateFunctionStatement>(Parse(Serialize(right)));
        Assert.Equal(Assert.IsType<CreateFunctionStatement>(right).Mode, fn.Mode);
        Assert.Equal("INT", fn.ReturnType);
        Assert.Equal("@n", Assert.Single(fn.Parameters).Name);
        Assert.Equal("2", Assert.IsType<ReturnStatement>(fn.Body).ReturnValue!.ToSql());
    }

    [Theory]
    [InlineData("CREATE OR REPLACE PROCEDURE p() AS PRINT('ok');")]
    [InlineData("CREATE PROCEDURE [example routine]() AS PRINT('quoted');")]
    [InlineData("CREATE FUNCTION [calc.v2]() RETURNS INT AS RETURN 7;")]
    [InlineData("CREATE FUNCTION f(@a INT) RETURNS INT AS BEGIN IF @a > 1 RETURN 3; ELSE IF @a = 1 RETURN 2; ELSE RETURN 0; END;")]
    [InlineData("BEGIN TRY PRINT('a'); END TRY BEGIN CATCH PRINT('b'); END CATCH;")]
    [InlineData("FOR @i = 1 TO 5 STEP 2 BEGIN PRINT(@i); END;")]
    [InlineData("FOREACH @x IN @items BEGIN PRINT(@x); END;")]
    [InlineData("PARALLEL (2) BEGIN PRINT('left'); PRINT('right'); END;")]
    [InlineData("PARALLEL (3) FOR @i TO 7 STEP 2 BEGIN PRINT(@i); END;")]
    [InlineData("EXPORT REPORT 'a.rptsql' FORMAT PDF TO 'a.pdf' WITH (PDF_MODE = BROWSER, HOST = 'http://localhost:5080', BROWSER_PATH = 'browser');")]
    public void ReusableFormsRoundTrip(string sql)
    {
        var original = Parse(sql);
        var result = Serialize(original);
        Assert.DoesNotContain("...", result);
        Assert.Equal(result, Serialize(Parse(result)));
        if (original is ExportReportStatement or ParallelStatement or ParallelForStatement)
            Assert.Equal(sql, result);
    }

    [Fact]
    public void ProtectedDeclarationsCannotBecomeReusableBodyText()
    {
        var original = Parse("CREATE PROCEDURE p() AS BEGIN DECLARE @x SECRET = 'test-marker'; END;");
        Assert.DoesNotContain("test-marker", StatementDiagnosticFormatter.Format(original));
        var error = Assert.Throws<NotSupportedException>(() => Serialize(original));
        Assert.DoesNotContain("test-marker", error.Message);
    }

    [Fact]
    public void DoesNotFallBackToDisplaySummaries()
    {
        var legacy = new ExportStatement(new IdentifierExpression("t"), "out.csv", new() { ["FORMAT"] = "CSV" });
        Assert.Throws<NotSupportedException>(() => Serialize(new BlockStatement([legacy])));
    }
}
