using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Which values are protected is settled before the first statement, and
/// a binding that only turns out to be protected while the run is under way ends it. Synthetic values only.
/// </summary>
public sealed class ProtectionPreflightTests : IDisposable
{
    private const string Marker = "SYNTHMARK7";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-pf-" + Guid.NewGuid().ToString("N"));

    public ProtectionPreflightTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException ex) { Console.Error.WriteLine($"Temp cleanup skipped for {_dir}: {ex.Message}"); }
    }

    private string Write(string name, string sql)
    {
        var path = Path.Combine(_dir, name).Replace('\\', '/');
        File.WriteAllText(path, sql);
        return path;
    }

    private Evaluator NewEval(params (string Name, string Value)[] inputs)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        eval.SecurityService.ApprovedSafeZones.Add(_dir);
        foreach (var (name, value) in inputs)
            eval.DeclareVariable(name, value, new VariableMetadata { IsInput = true, IsDeclared = false });
        return eval;
    }

    private static async Task<(string Output, Exception? Error)> Run(Evaluator eval, string sql)
    {
        Exception? error = null;
        try { await eval.Evaluate(TestHelpers.Parse(sql)); }
        catch (Exception ex) { error = ex; }
        return (string.Join("\n", eval.Messages.Select(m => m.Message)), error);
    }

    // ── Static children: settled before the first statement ──────────────────

    [Theory]
    [InlineData("SECRET")]
    [InlineData("ENCRYPTED")]
    [InlineData("SENSITIVE")]
    [InlineData("STRING PASSWORD")]
    public async Task AStaticChildThatProtectsItsParameter_ProtectsTheCallersInputFromTheStart(string type)
    {
        var child = Write("c.etlsql", $"DECLARE @k {type} INPUT; PRINT 'in child'; PRINT @k;");
        var run = await Run(NewEval(("@raw", Marker), ("@pub", "PUBLICOK")),
            $"DECLARE @raw STRING INPUT; DECLARE @pub STRING INPUT; PRINT @raw; PRINT @pub; RUN SCRIPT '{child}' WITH (@k = @raw); PRINT @raw;");

        Assert.Null(run.Error);
        Assert.DoesNotContain(Marker, run.Output);
        Assert.Contains("in child", run.Output);
        Assert.Contains("PUBLICOK", run.Output);
    }

    [Theory]
    [InlineData("RUN SCRIPT '{0}';", "@raw")]                                             // same name, no WITH
    [InlineData("DECLARE @b STRING; SET @b = @raw; PRINT @b; RUN SCRIPT '{0}' WITH (@raw = @b);", "@raw")] // alias
    [InlineData("RUN SCRIPT '{0}' WITH (@raw = 'x' || @raw);", "@raw")]                    // expression
    [InlineData("IF 1 = 0 BEGIN RUN SCRIPT '{0}' WITH (@raw = @raw); END", "@raw")]         // not reached
    [InlineData("EXECUTE '{0}' @raw = @raw;", "@raw")]
    public async Task EveryStaticRouteToAProtectedParameter_ProtectsTheInput(string call, string name)
    {
        var child = Write("c.etlsql", $"DECLARE {name} SECRET INPUT; PRINT {name};");
        var run = await Run(NewEval(("@raw", Marker)), "DECLARE @raw STRING INPUT; PRINT @raw; " + string.Format(call, child));
        Assert.DoesNotContain(Marker, run.Output + run.Error);
    }

    [Fact]
    public async Task AGrandchildsDeclaration_ReachesTheRootInput()
    {
        var grandchild = Write("g.etlsql", "DECLARE @z SECRET INPUT; PRINT @z;");
        var child = Write("c.etlsql", $"DECLARE @m STRING INPUT; PRINT @m; RUN SCRIPT '{grandchild}' WITH (@z = @m);");
        var run = await Run(NewEval(("@raw", Marker)), $"DECLARE @raw STRING INPUT; PRINT @raw; RUN SCRIPT '{child}' WITH (@m = @raw);");
        Assert.Null(run.Error);
        Assert.DoesNotContain(Marker, run.Output);
    }

    [Fact]
    public async Task TheSameNameWithADifferentSource_IsNotAConflict()
    {
        var child = Write("c.etlsql", "DECLARE @x SECRET INPUT; PRINT @x;");
        var run = await Run(NewEval(("@x", "PUBLICOK"), ("@other", Marker)),
            $"DECLARE @x STRING INPUT; DECLARE @other STRING INPUT; PRINT @x; RUN SCRIPT '{child}' WITH (@x = @other); PRINT 'after ' || @x; PRINT @other;");
        Assert.Null(run.Error);
        Assert.Contains("after PUBLICOK", run.Output);
        Assert.DoesNotContain(Marker, run.Output);
    }

    [Fact]
    public async Task ACallersLocalVariableOfTheSameName_IsNotBoundAndStaysReadable()
    {
        var child = Write("c.etlsql", "DECLARE @x SECRET INPUT; PRINT @x;");
        var run = await Run(NewEval(), $"DECLARE @x STRING = 'PUBLICOK'; RUN SCRIPT '{child}'; PRINT 'after ' || @x;");
        Assert.Null(run.Error);
        Assert.Contains("after PUBLICOK", run.Output);
    }

    // ── Children chosen at run time: refused ─────────────────────────────────

    [Theory]
    [InlineData("RUN SCRIPT @p WITH (@k = @pub);")]
    [InlineData("RUN SCRIPT @p WITH (@k = 'literal');")]
    [InlineData("RUN SCRIPT @p WITH (@k = 'a' || @pub);")]
    [InlineData("RUN SCRIPT @p;")]
    [InlineData("BEGIN TRY RUN SCRIPT @p WITH (@k = @pub); END TRY BEGIN CATCH PRINT 'caught'; END CATCH PRINT 'went on';")]
    [InlineData("EXEC ('RUN SCRIPT @p WITH (@k = @pub);'); PRINT 'went on';")]
    [InlineData("BEGIN TRY PARALLEL BEGIN RUN SCRIPT @p WITH (@k = @pub); END END TRY BEGIN CATCH PRINT 'caught'; END CATCH PRINT 'went on';")]
    public async Task ADynamicChildThatProtectsAPublicSource_EndsTheRunBeforeItStarts(string call)
    {
        var child = Write("c.etlsql", "PRINT 'in child'; DECLARE @k SECRET INPUT; PRINT @k;");
        var run = await Run(NewEval(("@pub", Marker), ("@k", Marker)),
            $"DECLARE @pub STRING INPUT; DECLARE @k STRING INPUT; DECLARE @p STRING = '{child}'; {call}");

        Assert.NotNull(run.Error);
        Assert.Contains("PROTECTION_CONFLICT", run.Error.ToString());
        Assert.Contains("rotate", run.Error.ToString());
        Assert.DoesNotContain(Marker, run.Output + run.Error);
        Assert.DoesNotContain("in child", run.Output);
        Assert.DoesNotContain("caught", run.Output);
        Assert.DoesNotContain("went on", run.Output);
    }

    [Fact]
    public async Task ADynamicChildWhoseGrandchildProtectsTheValue_IsRefusedToo()
    {
        var grandchild = Write("g.etlsql", "DECLARE @z SECRET INPUT; PRINT @z;");
        var child = Write("c.etlsql", $"PRINT 'in child'; DECLARE @m STRING INPUT; RUN SCRIPT '{grandchild}' WITH (@z = @m);");
        var run = await Run(NewEval(("@pub", Marker)), $"DECLARE @pub STRING INPUT; DECLARE @p STRING = '{child}'; RUN SCRIPT @p WITH (@m = @pub);");
        Assert.Contains("PROTECTION_CONFLICT", run.Error?.ToString());
        Assert.DoesNotContain("in child", run.Output);
    }

    [Fact]
    public async Task ADynamicChildThatPassesOnItsCallersVariableUndeclared_IsRefusedToo()
    {
        var grandchild = Write("g.etlsql", "DECLARE @z SECRET INPUT; PRINT @z;");
        var child = Write("c.etlsql", $"PRINT 'in child'; RUN SCRIPT '{grandchild}' WITH (@z = @pub);");
        var run = await Run(NewEval(("@pub", Marker)), $"DECLARE @pub STRING INPUT; DECLARE @p STRING = '{child}'; RUN SCRIPT @p;");
        Assert.Contains("PROTECTION_CONFLICT", run.Error?.ToString());
        Assert.DoesNotContain("in child", run.Output);
    }

    [Fact]
    public async Task AConflictInsideAProcedure_IsNotCaughtByItsCaller()
    {
        var child = Write("c.etlsql", "PRINT 'in child'; DECLARE @k SECRET INPUT;");
        var run = await Run(NewEval(("@pub", Marker)),
            $"DECLARE @pub STRING INPUT; DECLARE @p STRING = '{child}'; " +
            "CREATE PROCEDURE go_run AS BEGIN RUN SCRIPT @p WITH (@k = @pub); END; " +
            "BEGIN TRY EXECUTE go_run; END TRY BEGIN CATCH PRINT 'caught'; END CATCH PRINT 'went on';");
        Assert.Contains("PROTECTION_CONFLICT", run.Error?.ToString());
        Assert.DoesNotContain("in child", run.Output);
        Assert.DoesNotContain("caught", run.Output);
        Assert.DoesNotContain("went on", run.Output);
    }

    [Theory]
    [InlineData("DECLARE @v SECRET INPUT;")]
    [InlineData("")] // undeclared, so already masked
    public async Task ADynamicChildThatProtectsAnAlreadyMaskedSource_Runs(string declaration)
    {
        var child = Write("c.etlsql", "DECLARE @k SECRET INPUT; PRINT 'in child'; PRINT @k;");
        var run = await Run(NewEval(("@v", Marker)), $"{declaration} DECLARE @p STRING = '{child}'; RUN SCRIPT @p WITH (@k = @v);");
        Assert.Null(run.Error);
        Assert.Contains("in child", run.Output);
        Assert.DoesNotContain(Marker, run.Output);
    }

    // ── Preflight that can't finish ──────────────────────────────────────────

    [Theory]
    [InlineData("DECLARE @k SECRET INPUT; SELEC nonsense FROM (;")]
    [InlineData(null)] // the file is missing
    public async Task AStaticChildThatCannotBeRead_MasksEveryRunInput(string? childSql)
    {
        var child = Path.Combine(_dir, "broken.etlsql").Replace('\\', '/');
        if (childSql != null) File.WriteAllText(child, childSql);
        var run = await Run(NewEval(("@a", Marker)), $"DECLARE @a STRING INPUT; PRINT @a; PRINT 'ran'; IF 1 = 0 BEGIN RUN SCRIPT '{child}'; END");
        Assert.Null(run.Error);
        Assert.Contains("ran", run.Output);
        Assert.DoesNotContain(Marker, run.Output);
    }

    [Fact]
    public async Task AChainDeeperThanTheBound_MasksEveryRunInput()
    {
        var next = Write("s0.etlsql", "PRINT 'end';");
        for (var i = 1; i <= ETL_SQL.Engine.Services.ProtectionPreflight.MaxDepth + 1; i++)
            next = Write($"s{i}.etlsql", $"RUN SCRIPT '{next}';");
        var run = await Run(NewEval(("@a", Marker)), $"DECLARE @a STRING INPUT; PRINT @a; IF 1 = 0 BEGIN RUN SCRIPT '{next}'; END");
        Assert.Null(run.Error);
        Assert.DoesNotContain(Marker, run.Output);
    }

    [Fact]
    public async Task ADynamicCallAlone_LeavesPublicInputsReadable()
    {
        var child = Write("c.etlsql", "PRINT 'in child';");
        var run = await Run(NewEval(("@a", "PUBLICOK")), $"DECLARE @a STRING INPUT; DECLARE @p STRING = '{child}'; PRINT @a; RUN SCRIPT @p;");
        Assert.Null(run.Error);
        Assert.Contains("PUBLICOK", run.Output);
        Assert.Contains("in child", run.Output);
    }

    // ── Pins ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AStaticChildThatChangesAfterPreflight_IsRefused()
    {
        var child = Write("c.etlsql", "PRINT 'first';");
        var script = TestHelpers.Parse($"BEGIN TRY RUN SCRIPT '{child}'; END TRY BEGIN CATCH PRINT 'caught'; END CATCH");
        var eval = NewEval();
        await eval.PreflightAsync(script);
        File.WriteAllText(child, "PRINT 'second';");

        var error = await Assert.ThrowsAnyAsync<ProtectedValueException>(() => eval.Evaluate(script));
        Assert.Equal("PREFLIGHT_PIN_MISMATCH", error.Code);
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("second") || m.Message.Contains("caught"));
    }

    [Fact]
    public async Task AChildTheEngineSeals_CanRunTwice()
    {
        var child = Write("c.etlsql", $"DECLARE @s SECRET = '{Marker}'; PRINT 'in child';");
        var eval = NewEval();
        eval.MasterPassword = "synthetic-seal-password"; // a child does not inherit the script password
        eval.SealScriptOnFirstRun = true;
        var run = await Run(eval, $"RUN SCRIPT '{child}'; RUN SCRIPT '{child}';");
        Assert.Null(run.Error);
        Assert.Equal(2, run.Output.Split("in child").Length - 1);
        Assert.Contains("ENC:", File.ReadAllText(child));
    }
}
