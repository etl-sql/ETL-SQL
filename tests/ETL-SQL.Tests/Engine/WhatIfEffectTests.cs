using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>#329: a WHAT_IF preview performs no outside effect, and a new handler cannot skip the check unnoticed.</summary>
public sealed class WhatIfEffectTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-whatif-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Evaluator NewEvaluator()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.SessionRoot = Path.Combine(_root, "session");
        evaluator.SecurityService.ApprovedSafeZones.Add(_root);
        ((IExecutionContext)evaluator).ReportContext.TemplatePath = Path.Combine(_root, "Templates");
        return evaluator;
    }

    private static Task Run(Evaluator evaluator, string sql) => evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());

    private string[] ReportFiles() => Directory.Exists(Path.Combine(_root, "Templates"))
        ? Directory.GetFiles(Path.Combine(_root, "Templates"), "*", SearchOption.AllDirectories) : [];

    [Theory]
    [InlineData("CREATE THEME dark AS (BACKGROUND = '#000000');", "DROP THEME dark;")]
    [InlineData("CREATE TEMPLATE card AS (color = 'red');", "DROP TEMPLATE card;")]
    public async Task ReportFiles_AreNeitherWrittenNorDeleted(string create, string drop)
    {
        var evaluator = NewEvaluator();
        await Run(evaluator, "SET WHAT_IF ON; " + create);
        Assert.False(Directory.Exists(Path.Combine(_root, "Templates")));

        evaluator = NewEvaluator();
        await Run(evaluator, create);
        var file = Assert.Single(ReportFiles());

        await Run(evaluator, "SET WHAT_IF ON; " + drop);
        Assert.Equal(file, Assert.Single(ReportFiles()));
    }

    [Fact]
    public async Task AlterTemplate_LeavesTheFileAsItWas()
    {
        var evaluator = NewEvaluator();
        await Run(evaluator, "CREATE TEMPLATE card AS (color = 'red');");
        var file = Assert.Single(ReportFiles());
        var before = await File.ReadAllTextAsync(file);

        await Run(evaluator, "SET WHAT_IF ON; ALTER TEMPLATE card (OPTIONS (color = 'blue'));");

        Assert.Equal(before, await File.ReadAllTextAsync(file));
    }

    [Theory]
    [InlineData("MARKDOWN", "lineage.md")]
    [InlineData("OPENLINEAGE", "lineage.jsonl")]
    public async Task ExportLineage_WritesNoFile(string format, string name)
    {
        var evaluator = NewEvaluator();
        var path = Path.Combine(_root, "out", name);
        await Run(evaluator, "CREATE TABLE #a (Id INT); INSERT INTO #a (Id) VALUES (1); SELECT Id INTO #b FROM #a;");
        var export = $"EXPORT LINEAGE FOR #b AS {format} TO '{path.Replace('\\', '/')}';";

        await Run(evaluator, "SET WHAT_IF ON; " + export);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await Run(evaluator, "SET WHAT_IF OFF; " + export);
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KillJob_CancelsNothingInAPreview(bool whatIf)
    {
        var jobs = new Mock<IJobManager>();
        jobs.Setup(j => j.KillJob(It.IsAny<long>())).Returns(true);
        var context = new Mock<IExecutionContext>();
        context.SetupGet(c => c.ServiceProvider).Returns(new ServiceCollection().AddSingleton(jobs.Object).BuildServiceProvider());
        context.SetupGet(c => c.IsWhatIf).Returns(whatIf);
        context.SetupGet(c => c.EvaluationContext).Returns(context.Object);
        context.Setup(c => c.EvaluateValue(It.IsAny<Expression?>(), It.IsAny<Row>(), It.IsAny<bool>())).ReturnsAsync(5L);
        const string sql = "KILL JOB 5;";
        var statement = Assert.Single(new Parser(new Lexer(sql).Tokenize(), sql).Parse().Statements);

        await new KillJobStatementHandler(NullLogger.Instance).Execute(statement, context.Object);

        jobs.Verify(j => j.KillJob(5), whatIf ? Times.Never() : Times.Once());
    }

    /// <summary>
    /// Handlers that write but need no check of their own. Everything else that reaches an effect must
    /// consult IsWhatIf; add a line here only with the reason a preview may still run it.
    /// </summary>
    private static readonly Dictionary<string, string> NoCheckNeeded = new(StringComparer.Ordinal)
    {
        ["DatasetFileTransaction"] = "helper: its calling statement checks",
        ["DatasetTransport"] = "helper: its calling statement checks",
        ["NativeBlockOptionResolver"] = "helper: decides retries only",
        ["OutputClauseHelper"] = "helper: its calling statement checks",
        ["RunScriptStatementHandler"] = "each included statement checks",
        ["ExplainStatementHandler"] = "INTO accepts only a # table",
        ["TestConnectionStatementHandler"] = "INTO captures the result in the session",
    };

    [Fact]
    public async Task EveryHandlerWithAnEffect_ConsultsWhatIf()
    {
        string[] effects = ["MutationGuard.", ".KillJob(", ".TryAcquireQuarantineReplayLeaseAsync("];
        var missing = new List<string>();
        foreach (var file in Directory.GetFiles(HandlerDirectory(), "*.cs"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var source = await File.ReadAllTextAsync(file);
            if (!effects.Any(source.Contains) || source.Contains("IsWhatIf", StringComparison.Ordinal)) continue;
            // SHOW ... INTO captures its own result in a session table.
            if (name.StartsWith("Show", StringComparison.Ordinal) || NoCheckNeeded.ContainsKey(name)) continue;
            missing.Add(name);
        }

        Assert.True(missing.Count == 0, "No WHAT_IF check in: " + string.Join(", ", missing.Order()));
    }

    private static string HandlerDirectory([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", "src", "ETL-SQL.Engine", "Handlers"));
}
