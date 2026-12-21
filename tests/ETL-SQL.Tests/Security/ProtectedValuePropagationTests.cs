using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Protection belongs to the value. It follows assignment, every expression and every
/// script boundary, and ends only when a variable receives unrelated public data. Synthetic values only.
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class ProtectedValuePropagationTests : IDisposable
{
    private const string Marker = "SYNTHMARK7";
    private const string Public = "PUBLICOK";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-pvp-" + Guid.NewGuid().ToString("N"));

    public ProtectedValuePropagationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException ex) { Console.Error.WriteLine($"Temp cleanup skipped for {_dir}: {ex.Message}"); }
    }

    private string Child(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path.Replace('\\', '/');
    }

    private static async Task<(Evaluator Eval, string Output, Exception? Error)> Run(string sql)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        Exception? error = null;
        try { await eval.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse()); }
        catch (Exception ex) { error = ex; }
        var rows = eval.LastResult is { } table
            ? string.Join("\n", table.Rows.Select(r => string.Join("|", table.ColumnNames.Select(c => Convert.ToString(r[c])))))
            : "";
        return (eval, string.Join("\n", eval.Messages) + "\n" + rows, error);
    }

    private static async Task<string> RunOk(string sql)
    {
        var (_, output, error) = await Run(sql);
        Assert.Null(error);
        return output;
    }

    private static void AssertMasked(string output)
    {
        Assert.DoesNotContain(Marker, output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("********", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("@s")]
    [InlineData("'x' || @s")]
    [InlineData("'x' + @s")]
    [InlineData("'pre ${@s} post' || ''")]
    [InlineData("LOWER(@s)")]
    [InlineData("SUBSTRING(@s, 1, 9)")]
    [InlineData("TRIM(@s)")]
    [InlineData("REPLACE(@s, 'Q', 'Z')")]
    [InlineData("CAST(@s AS VARCHAR)")]
    [InlineData("COALESCE(NULL, @s)")]
    [InlineData("IIF(1 = 1, @s, 'n')")]
    [InlineData("CASE WHEN 1 = 1 THEN @s ELSE 'n' END")]
    [InlineData("CASE WHEN @s = 'SYNTHMARK7' THEN 'SYNTHMARK7' ELSE 'n' END")]
    [InlineData("COALESCE((SELECT @s), '')")]
    public async Task DerivedValue_IsMasked_InPrintAndSelect(string expression)
    {
        var sql = $"DECLARE @s SECRET = '{Marker}';\n";
        AssertMasked(await RunOk(sql + $"PRINT {expression};"));
        AssertMasked(await RunOk(sql + $"SELECT {expression} AS v;"));
    }

    [Theory]
    [InlineData("ENCRYPTED")]
    [InlineData("SECRET")]
    [InlineData("SENSITIVE")]
    public async Task EveryProtectedModifier_ProtectsAnAlias(string modifier) =>
        AssertMasked(await RunOk($"DECLARE @s {modifier} = '{Marker}'; DECLARE @a STRING; SET @a = @s; PRINT @a;"));

    [Fact]
    public async Task DeclaringANonProtectedVariable_DoesNotDowngradeTheValue() =>
        AssertMasked(await RunOk($"DECLARE @s SECRET = '{Marker}'; DECLARE @a VARCHAR = @s; DECLARE @b STRING = @a || '!'; PRINT @b;"));

    [Fact]
    public async Task ReassigningFromPublicData_MakesANonProtectedVariableReadable()
    {
        var output = await RunOk($"DECLARE @s SECRET = '{Marker}'; DECLARE @a STRING = @s; PRINT @a; SET @a = '{Public}'; PRINT @a; PRINT @s;");
        AssertMasked(output);
        Assert.Contains(Public, output);
    }

    [Fact]
    public async Task ReassigningFromPublicData_KeepsAProtectedDeclarationMasked()
    {
        var output = await RunOk($"DECLARE @s SECRET = '{Marker}'; SET @s = '{Public}'; PRINT @s;");
        Assert.DoesNotContain(Public, output);
    }

    [Fact]
    public async Task ProtectedValue_StillComparesAndCalculatesWithItsRealValue()
    {
        var output = await RunOk("""
            DECLARE @n INT PASSWORD = 41;
            IF @n + 1 = 42 PRINT 'sum ok';
            DECLARE @s SECRET = 'abc';
            IF @s = 'abc' AND @s LIKE 'a%' AND @s IN ('abc', 'd') AND @s IS NOT NULL PRINT 'text ok';
            IF @n BETWEEN 40 AND 42 AND LENGTH(@s) = 3 PRINT 'range ok';
            """);
        Assert.Contains("sum ok", output);
        Assert.Contains("text ok", output);
        Assert.Contains("range ok", output);
    }

    [Fact]
    public async Task PublicValues_StayReadable()
    {
        var output = await RunOk($"DECLARE @s SECRET = '{Marker}'; DECLARE @p STRING = '{Public}'; PRINT @p || '!'; SELECT LOWER(@p) AS v;");
        Assert.Contains(Public + "!", output);
        Assert.Contains(Public.ToLowerInvariant(), output);
    }

    [Fact]
    public async Task ProtectedValue_InARowStaysMasked_ThroughATempTable()
    {
        var output = await RunOk($"DECLARE @s SECRET = '{Marker}'; SELECT 1 AS id, @s AS v INTO #t; SELECT id, v || 'x' AS w FROM #t;");
        AssertMasked(output);
    }

    [Theory]
    [InlineData("MAX(v)")]
    [InlineData("MIN(v)")]
    [InlineData("STRING_AGG(v, ',')")]
    public async Task AggregateOverAProtectedValue_IsMasked(string aggregate) =>
        AssertMasked(await RunOk($"DECLARE @s SECRET = '{Marker}'; SELECT 1 AS id, @s AS v INTO #t; SELECT {aggregate} AS m FROM #t;"));

    [Fact]
    public async Task SumOverAProtectedNumber_IsMasked() =>
        AssertMasked((await RunOk("DECLARE @s INT PASSWORD = 7654321; SELECT @s AS v INTO #t; SELECT SUM(v) AS m FROM #t;")).Replace("7654321", Marker));

    [Fact]
    public async Task ChildOutput_ReachesTheCallerProtected()
    {
        var child = Child("out.etlsql", "DECLARE @k SECRET INPUT; DECLARE @r STRING OUTPUT; SET @r = @k;");
        AssertMasked(await RunOk($"DECLARE @s SECRET = '{Marker}'; DECLARE @got STRING; RUN SCRIPT '{child}' WITH (@k = @s, @r = @got OUTPUT); PRINT @got;"));
    }

    [Fact]
    public async Task ProtectedValuePassedToANonProtectedInput_StaysMaskedAndSaysSo()
    {
        var child = Child("in.etlsql", "DECLARE @x STRING INPUT; PRINT @x; PRINT 'child ran';");
        var output = await RunOk($"DECLARE @s SECRET = '{Marker}'; RUN SCRIPT '{child}' WITH (@x = @s);");
        AssertMasked(output);
        Assert.Contains("child ran", output);
        Assert.Contains("PROTECTION_CONFLICT_RETAINED", output);
    }

    [Fact]
    public async Task PublicValuePassedToANonProtectedInput_StaysReadable()
    {
        var child = Child("pub.etlsql", "DECLARE @x STRING INPUT; PRINT @x;");
        var output = await RunOk($"DECLARE @p STRING = '{Public}'; RUN SCRIPT '{child}' WITH (@x = @p);");
        Assert.Contains(Public, output);
        Assert.DoesNotContain("PROTECTION_CONFLICT", output);
    }

    [Fact]
    public async Task ExecuteScript_KeepsProtectionInBothDirections()
    {
        var child = Child("exec.etlsql", "DECLARE @x STRING INPUT; PRINT @x; DECLARE @r STRING OUTPUT = @x;");
        AssertMasked(await RunOk($"DECLARE @s SECRET = '{Marker}'; DECLARE @r STRING; EXECUTE '{child}' @x = @s, @r = @r OUTPUT; PRINT @r;"));
    }

    [Fact]
    public async Task ProcedureAndFunctionArguments_KeepProtection()
    {
        AssertMasked(await RunOk($"CREATE PROCEDURE p(@x STRING) AS BEGIN PRINT @x; END; DECLARE @s SECRET = '{Marker}'; EXECUTE p @x = @s;"));
        AssertMasked(await RunOk($"CREATE FUNCTION f(@x STRING) RETURNS STRING AS BEGIN RETURN @x || '!'; END; DECLARE @s SECRET = '{Marker}'; PRINT f(@s);"));
    }

    [Fact]
    public async Task ErrorTextBuiltFromAProtectedValue_IsMasked()
    {
        AssertMasked(await RunOk($"DECLARE @s SECRET = '{Marker}'; BEGIN TRY THROW 50001, @s, 1; END TRY BEGIN CATCH PRINT ERROR_MESSAGE(); PRINT @ERROR_MESSAGE; END CATCH"));
        var (_, output, error) = await Run($"DECLARE @s SECRET = '{Marker}'; RAISERROR(@s, 16, 1);");
        Assert.NotNull(error);
        Assert.DoesNotContain(Marker, output + error);
    }

    [Theory]
    [InlineData("CAST(@s AS INT)")]
    [InlineData("CAST(@s AS DATE)")]
    [InlineData("EXTRACT(YEAR FROM @s)")]
    public async Task FailedConversion_DoesNotQuoteTheProtectedValue(string expression)
    {
        var (_, output, error) = await Run($"DECLARE @s SECRET = '{Marker}'; PRINT {expression};");
        Assert.NotNull(error);
        Assert.DoesNotContain(Marker, output + error);
    }

    [Fact]
    public void ProtectedValue_ShowsOnlyTheFixedMask()
    {
        var value = ProtectedValue.Protect(Marker);
        Assert.Equal("********", value!.ToString());
        Assert.Equal("\"********\"", System.Text.Json.JsonSerializer.Serialize(value));
        Assert.Null(ProtectedValue.Protect(null));
        Assert.Same(value, ProtectedValue.Protect(value));
    }
}
