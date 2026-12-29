using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Record 46 X-2: a run that records its effects never resumes from a saved session checkpoint. Labels are
/// admitted and still run as labels; resuming stays a manual recovery action outside the hosted run.
/// </summary>
public sealed class CheckpointResumeRefusalTests
{
    private const string Script = "step_one:\nCREATE DIRECTORY '{0}/before';\nstep_two:\nCREATE DIRECTORY '{0}/after';";

    private static async Task<(Exception? Error, string Directory)> RunAsync(bool resuming, EffectRegister? register)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etl-x2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var text = string.Format(Script, directory.Replace('\\', '/'));
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = provider as IAsyncDisposable;
        var evaluator = provider.GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = false;
        evaluator.IsResuming = resuming;
        if (resuming)
            evaluator.DeclareVariable("@_LAST_CHECKPOINT_LABEL", "step_two", new ETL_SQL.Data.VariableMetadata());
        var program = new ETL_SQL.Core.Parser.Parser(new ETL_SQL.Core.Parser.Lexer(text).Tokenize(), text).Parse();
        if (register is null)
            return (await Record.ExceptionAsync(() => evaluator.Evaluate(program)), directory);
        using (MutationGuard.Attach(register))
            return (await Record.ExceptionAsync(() => evaluator.Evaluate(program)), directory);
    }

    [Fact]
    public async Task AResumeIsRefusedBeforeAnyStatementWhenTheRunRecordsEffects()
    {
        var register = new EffectRegister();
        var (error, directory) = await RunAsync(resuming: true, register);
        try
        {
            Assert.IsAssignableFrom<ExecutionException>(error);
            Assert.Contains("do not resume from a saved checkpoint", error!.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(directory, "before")));
            Assert.False(Directory.Exists(Path.Combine(directory, "after")));
            Assert.Empty(register.Entries());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task WithoutARegisterAResumeSkipsToItsCheckpointAsBefore()
    {
        var (error, directory) = await RunAsync(resuming: true, register: null);
        try
        {
            Assert.Null(error);
            Assert.False(Directory.Exists(Path.Combine(directory, "before")));
            Assert.True(Directory.Exists(Path.Combine(directory, "after")));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task ARecordedRunWithLabelsRunsEveryStatement()
    {
        var register = new EffectRegister();
        var (error, directory) = await RunAsync(resuming: false, register);
        try
        {
            Assert.Null(error);
            Assert.True(Directory.Exists(Path.Combine(directory, "before")));
            Assert.True(Directory.Exists(Path.Combine(directory, "after")));
            Assert.Equal(2, register.Entries().Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
