using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Each script has its own password. A child neither inherits nor replaces its
/// caller's; the caller hands one over only through a protected parameter. Synthetic values only.
/// </summary>
public sealed class ScriptPasswordIsolationTests : IDisposable
{
    private const string ParentPassword = "synthetic-parent-password";
    private const string ChildPassword = "synthetic-child-password";
    private const string Value = "SYNTHVALUE7";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-pw-" + Guid.NewGuid().ToString("N"));

    public ScriptPasswordIsolationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException ex) { Console.Error.WriteLine($"Temp cleanup skipped for {_dir}: {ex.Message}"); }
    }

    private static string Sealed(string password) => CryptoUtils.Encrypt(Value, password);

    private string Child(string sql)
    {
        var path = Path.Combine(_dir, "c.etlsql").Replace('\\', '/');
        File.WriteAllText(path, sql);
        return path;
    }

    private async Task<(string Output, string Error, Evaluator Eval)> Run(string sql, string? master = null)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        eval.SecurityService.ApprovedSafeZones.Add(_dir);
        eval.MasterPassword = master;
        eval.SealScriptOnFirstRun = false;
        var error = "";
        try { await eval.Evaluate(TestHelpers.Parse(sql)); }
        catch (Exception ex) { error = ex.ToString(); }
        return (string.Join("\n", eval.Messages.Select(m => m.Message)), error, eval);
    }

    private static string Opens(string password) => $"DECLARE @c SECRET = '{Sealed(password)}'; IF @c = '{Value}' BEGIN PRINT 'opened'; END";

    [Theory]
    [InlineData("RUN SCRIPT '{0}';")]
    [InlineData("EXECUTE '{0}';")]
    public async Task AChild_DoesNotInheritItsCallersPassword(string call)
    {
        var child = Child(Opens(ParentPassword));
        var run = await Run($"USE PASSWORD = '{ParentPassword}'; " + string.Format(call, child));
        Assert.Contains("Cannot decrypt the value of @c", run.Error);
        Assert.DoesNotContain("opened", run.Output);
    }

    [Theory]
    [InlineData("RUN SCRIPT '{0}';")]
    [InlineData("EXECUTE '{0}';")]
    public async Task AChildsPassword_DoesNotReplaceItsCallers(string call)
    {
        var child = Child($"USE PASSWORD = '{ChildPassword}'; {Opens(ChildPassword).Replace("'opened'", "'child opened'")}");
        var run = await Run($"USE PASSWORD = '{ParentPassword}'; {string.Format(call, child)} {Opens(ParentPassword)}");
        Assert.Equal("", run.Error);
        Assert.Contains("child opened", run.Output);
        Assert.EndsWith("opened", run.Output);
        Assert.Equal(ParentPassword, run.Eval.ScriptPassword);
    }

    [Fact]
    public async Task AChildThatFails_LeavesItsCallersPasswordInPlace()
    {
        var child = Child($"USE PASSWORD = '{ChildPassword}'; THROW 50001, 'stop', 1;");
        var run = await Run($"USE PASSWORD = '{ParentPassword}'; BEGIN TRY RUN SCRIPT '{child}'; END TRY BEGIN CATCH PRINT 'caught'; END CATCH {Opens(ParentPassword)}");
        Assert.Equal("", run.Error);
        Assert.Contains("opened", run.Output);
    }

    [Fact]
    public async Task ACaller_HandsOverAPasswordThroughAProtectedParameter()
    {
        var child = Child($"DECLARE @pw STRING PASSWORD INPUT; USE PASSWORD @pw; {Opens(ParentPassword)} PRINT @pw;");
        var run = await Run($"DECLARE @mine SECRET = '{ParentPassword}'; RUN SCRIPT '{child}' WITH (@pw = @mine);");
        Assert.Equal("", run.Error);
        Assert.Contains("opened", run.Output);
        Assert.DoesNotContain(ParentPassword, run.Output);
    }

    [Fact]
    public async Task UsePassword_RefusesAVariableThatIsNotProtected()
    {
        var run = await Run($"DECLARE @pw STRING = '{ParentPassword}'; USE PASSWORD @pw;");
        Assert.Contains("@pw", run.Error);
        Assert.Contains("declared protected", run.Error);
        Assert.DoesNotContain(ParentPassword, run.Error);
    }

    [Fact]
    public async Task ASealedArgument_IsOpenedWithTheCallersPassword()
    {
        var child = Child($"DECLARE @c SECRET INPUT; IF @c = '{Value}' BEGIN PRINT 'opened'; END");
        var run = await Run($"USE PASSWORD = '{ParentPassword}'; RUN SCRIPT '{child}' WITH (@c = '{Sealed(ParentPassword)}');");
        Assert.Equal("", run.Error);
        Assert.Contains("opened", run.Output);
    }

    [Fact]
    public async Task TheHostsPassword_OpensEveryScriptOfTheRun()
    {
        var child = Child(Opens(ParentPassword));
        var run = await Run($"RUN SCRIPT '{child}';", master: ParentPassword);
        Assert.Equal("", run.Error);
        Assert.Contains("opened", run.Output);
    }

    [Fact]
    public void UsePasswordVariable_RoundTripsWithoutAMaskedLiteral()
    {
        var statement = Assert.Single(TestHelpers.Parse("USE PASSWORD @pw;").Statements);
        Assert.Equal("USE PASSWORD @pw;", statement.ToSql());
    }
}
