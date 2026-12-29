using System.Security;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// The CTE iteration limit (Engine:MaxRecursiveDepth, 10000) and the script/directory nesting
/// guardrail (Security:MaxRecursiveNestingDepth, 5) are separate settings. Every Evaluator used
/// to copy the CTE limit into the shared nesting guardrail, so the guardrail was 10000.
/// </summary>
public class RecursionGuardrailSplitTests
{
    [Theory]
    [InlineData(true, true, 7, true)]
    [InlineData(true, true, 6, false)]
    [InlineData(false, true, 7, false)]
    [InlineData(true, false, 7, false)]
    public async Task DirectoryLimitIsBoundedAndRequiresApprovedPaths(bool scriptApproved, bool treeApproved, int limit, bool allowed)
    {
        using var root = new TemporaryTree();
        var source = System.IO.Path.Combine(root.Path, "input");
        var leaf = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(source, "1/2/3/4/5/6/7"));
        await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(leaf.FullName, "row.csv"), "id\n1\n");
        await using var eval = Eval();
        var security = ((IExecutionContext)eval).SecurityService;
        security.IsTestMode = false;
        var scripts = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root.Path, "scripts"));
        eval.CurrentScriptPath = System.IO.Path.Combine(scripts.FullName, "job.etlsql");
        if (scriptApproved) security.ApprovedSafeZones.Add(scripts.FullName);
        if (treeApproved) security.ApprovedSafeZones.Add(source);
        var cte = eval.MaxRecursiveDepth;
        var destination = System.IO.Path.Combine(root.Path, "output");
        var sql = $"SET ALLOW_RECURSIVE_LAYERS = {limit}; SYNC DIRECTORY '{source.Replace("'", "''")}' TO '{destination.Replace("'", "''")}' WITH (RECURSIVE = ON);";
        var error = await Record.ExceptionAsync(() => eval.Evaluate(Parse(sql)));
        if (allowed)
        {
            Assert.Null(error);
            Assert.True(System.IO.File.Exists(System.IO.Path.Combine(destination, "1/2/3/4/5/6/7/row.csv")));
        }
        else
        {
            Assert.NotNull(error);
            Assert.Contains(limit == 6 ? "limit of 6" : "approved safe zone", error.ToString());
        }
        Assert.Equal(cte, eval.MaxRecursiveDepth);
        Assert.Equal(5, security.MaxRecursiveDepth);
    }

    private sealed class TemporaryTree : System.IDisposable
    {
        // Not the temp folder: on Windows it sits under AppData, which the path policy blocks.
        private readonly System.IO.DirectoryInfo root = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), $"etlsql-layers-{System.Guid.NewGuid():N}"));
        public string Path => root.FullName;
        public void Dispose() => root.Delete(recursive: true);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    public async Task InvalidLimitsDoNotReplaceAnEarlierLimit(string value)
    {
        await using var eval = Eval();
        const string sql = "SET ALLOW_RECURSIVE_LAYERS = 4;";
        Assert.Equal(sql, Parse(sql).Statements[0].ToSql());
        await eval.Evaluate(Parse(sql));
        var error = await Assert.ThrowsAnyAsync<System.Exception>(() =>
            eval.Evaluate(Parse($"SET ALLOW_RECURSIVE_LAYERS = {value};")));
        Assert.Contains("positive integer", error.Message);
        Assert.Equal(4, eval.DirectoryDepthLimit);
    }

    [Fact]
    public async Task LocalApprovalCannotAuthorizeRemoteDepthOrScriptNesting()
    {
        using var root = new TemporaryTree();
        await using var eval = Eval();
        eval.SecurityService.ApprovedSafeZones.Add(root.Path);
        eval.CurrentScriptPath = System.IO.Path.Combine(root.Path, "job.etlsql");
        await eval.Evaluate(Parse("SET ALLOW_RECURSIVE_LAYERS = 8;"));
        Assert.False(eval.AllowDeepRecursion);
        Assert.Throws<ETL_SQL.Services.SecurityException>(() =>
            eval.SecurityService.CheckDirectoryDepth(eval, 6, root.Path, remote: true));

        // The older ON form authorizes local depth only, too.
        await eval.Evaluate(Parse("SET ALLOW_RECURSIVE_GREATER_THAN_5_LAYERS ON;"));
        Assert.True(eval.AllowDeepRecursion);
        eval.SecurityService.CheckDirectoryDepth(eval, 6, root.Path);
        Assert.Throws<ETL_SQL.Services.SecurityException>(() =>
            eval.SecurityService.CheckDirectoryDepth(eval, 6, root.Path, remote: true));
    }

    private static Evaluator Eval() =>
        DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize()).Parse();

    [Fact]
    public void ConstructingAnEvaluator_LeavesTheNestingGuardrailAlone()
    {
        var eval = Eval();
        var security = ((IExecutionContext)eval).SecurityService;

        Assert.True(eval.MaxRecursiveDepth >= 1000);
        Assert.Equal(ETL_SQL.Services.SecurityService.DefaultMaxRecursiveDepth, security.MaxRecursiveDepth);
        Assert.Equal(eval.MaxRecursiveDepth, security.MaxCteRecursionDepth);
    }

    [Fact]
    public async Task RecursiveCte_IteratesPastTheNestingLimit()
    {
        var eval = Eval();
        await eval.Evaluate(Parse(@"
WITH RECURSIVE n AS (SELECT 1 AS i UNION ALL SELECT i + 1 FROM n WHERE i < 50)
SELECT COUNT(*) AS c FROM n;"));

        Assert.Equal(50m, System.Convert.ToDecimal(eval.LastResult!.Rows[0]["c"]));
    }

    [Fact]
    public async Task NestedDynamicExec_CountsTowardTheNestingLimit()
    {
        static string Nest(int levels)
        {
            var sql = "SELECT 1 AS x;";
            for (var i = 0; i < levels; i++)
                sql = "EXEC ('" + sql.Replace("'", "''") + "');";
            return sql;
        }

        await Eval().Evaluate(Parse(Nest(3)));

        // At depth 0, EXEC re-entered Evaluate as a fresh run, so nesting was never counted.
        var ex = await Assert.ThrowsAnyAsync<System.Exception>(() => Eval().Evaluate(Parse(Nest(8))));
        Assert.Contains("Recursive operation depth", ex.ToString());
    }

    [Theory]
    [InlineData("CREATE TOOL Masker AS EXECUTABLE (COMMAND = 'python');")]
    [InlineData("DROP TOOL Masker;")]
    public async Task ToolCatalogStatements_PointAtTheAdminCommand(string sql)
    {
        var ex = await Assert.ThrowsAnyAsync<System.Exception>(() => Eval().Evaluate(Parse(sql)));
        Assert.Contains("etl-sql admin machine tool", ex.ToString());
    }
}
