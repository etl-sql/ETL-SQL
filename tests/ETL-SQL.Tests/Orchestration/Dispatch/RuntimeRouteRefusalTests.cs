using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// durable dispatch X-6: while a run records its effects, a route hosted runs do not support yet is refused at
/// its own entry, before it does anything. Without a register the route runs as before.
/// </summary>
public sealed class RuntimeRouteRefusalTests
{
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ETL-SQL.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static async Task<Exception?> RunAsync(string script, bool recorded, EffectRegister? register = null)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = provider as IAsyncDisposable;
        var evaluator = provider.GetRequiredService<Evaluator>();
        var program = new ETL_SQL.Core.Parser.Parser(new ETL_SQL.Core.Parser.Lexer(script).Tokenize(), script).Parse();
        if (!recorded)
            return await Record.ExceptionAsync(() => evaluator.Evaluate(program));
        using (MutationGuard.Attach(register ?? new EffectRegister()))
            return await Record.ExceptionAsync(() => evaluator.Evaluate(program));
    }

    [Fact]
    public async Task AnIncludedScriptIsRefusedBeforeItRunsWhenTheRunRecordsEffects()
    {
        var directory = Path.Combine(Path.GetTempPath(), "etl-x6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var dir = directory.Replace('\\', '/');
            var included = Path.Combine(directory, "included.etlsql");
            await File.WriteAllTextAsync(included, $"CREATE DIRECTORY '{dir}/made';");
            var register = new EffectRegister();

            var refused = await RunAsync($"RUN SCRIPT '{included.Replace('\\', '/')}';", recorded: true, register);

            var error = Assert.IsAssignableFrom<ExecutionException>(refused);
            Assert.Contains(nameof(UnsupportedRoute.IncludedScript), error.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(directory, "made")));
            Assert.Empty(register.Entries());

            // The same script without a register still runs: the refusal is for hosted recorded runs only.
            Assert.Null(await RunAsync($"RUN SCRIPT '{included.Replace('\\', '/')}';", recorded: false));
            Assert.True(Directory.Exists(Path.Combine(directory, "made")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Record 46a B-3/B-4: in a bound run, a script that reaches RUN SCRIPT with a target the manifest does not list
    // (for example through text built at run time) fails before the included script is parsed or run.
    [Fact]
    public async Task ABoundRunRefusesAnIncludeItsManifestDoesNotList()
    {
        var directory = Path.Combine(Path.GetTempPath(), "etl-b3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var included = Path.Combine(directory, "unlisted.etlsql");
            await File.WriteAllTextAsync(included, $"CREATE DIRECTORY '{directory.Replace('\\', '/')}/made';");
            var register = new EffectRegister();

            Exception? refused;
            using (ArtifactBinding.Attach(new ArtifactBinding([])))
                refused = await RunAsync($"RUN SCRIPT '{included.Replace('\\', '/')}';", recorded: true, register);

            var error = Assert.IsAssignableFrom<ExecutionException>(refused);
            Assert.Contains("not bound to this hosted run", error.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(directory, "made")));
            Assert.Empty(register.Entries());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // B-3: the statements a bound run executes are parsed from the text it verified, never from a parse cached for
    // other text under the same file time and length.
    [Fact]
    public async Task ABoundRunExecutesTheTextItVerifiedNotACachedParse()
    {
        var directory = Path.Combine(Path.GetTempPath(), "etl-b3c-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var dir = directory.Replace('\\', '/');
            var included = Path.Combine(directory, "included.etlsql");
            var first = $"CREATE DIRECTORY '{dir}/aaaa';";
            var second = $"CREATE DIRECTORY '{dir}/bbbb';";
            await File.WriteAllTextAsync(included, first);
            var stamp = File.GetLastWriteTimeUtc(included);
            Assert.Null(await RunAsync($"RUN SCRIPT '{included.Replace('\\', '/')}';", recorded: false));
            Directory.Delete(Path.Combine(directory, "aaaa"));

            // Same length, same write time: the unbound cache stamp cannot tell the texts apart.
            await File.WriteAllTextAsync(included, second);
            File.SetLastWriteTimeUtc(included, stamp);
            var register = new EffectRegister();
            Exception? error;
            using (ArtifactBinding.Attach(new ArtifactBinding([new BoundArtifact(included, ArtifactBinding.DigestOf(second))])))
                error = await RunAsync($"RUN SCRIPT '{included.Replace('\\', '/')}';", recorded: true, register);

            Assert.Null(error);
            Assert.True(Directory.Exists(Path.Combine(directory, "bbbb")));
            Assert.False(Directory.Exists(Path.Combine(directory, "aaaa")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Only a route whose effects the register cannot record is refused at run time. EXECUTE TOOL, the
    // Orchestrator connector and Kafka publishes are recorded in durable dispatch (ToolLifecycleTests,
    // MutationGuardSendTests). What each still lacks is a security or retirement condition, so hosted admission keeps
    // refusing them statically until then.
    [Theory]
    [InlineData(@"ETL-SQL.Connectors\Orchestrator\OrchestratorDataSource.cs", "TRIGGER JOB nightly AT control;", UnsupportedRoute.UnsupportedConnector)]
    public void ARecordedRouteIsRefusedOnlyByAdmission(string file, string script, UnsupportedRoute route)
    {
        var text = File.ReadAllText(Path.Combine(Root(), "src", file.Replace('\\', Path.DirectorySeparatorChar)));
        Assert.DoesNotContain("RefuseUnsupportedRoute", text, StringComparison.Ordinal);
        Assert.Contains(route, EffectRouteClassifier.Classify(script, _ => "ORCHESTRATOR").Select(r => r.Route));
    }

    // EXECUTE TOOL is accounted at its launch (X-5, Security disposition 2026-12-15, EXECUTE TOOL only), so it
    // is refused neither at run time nor by admission.
    [Fact]
    public void AToolIsRefusedNeitherAtRunTimeNorByAdmission()
    {
        var text = File.ReadAllText(Path.Combine(Root(), "src", "ETL-SQL.Engine", "Handlers", "ExecuteToolStatementHandler.cs"));
        Assert.DoesNotContain("RefuseUnsupportedRoute", text, StringComparison.Ordinal);
        Assert.Empty(EffectRouteClassifier.Classify("EXECUTE TOOL 'pack';", _ => null));
    }

    [Fact]
    public void WithoutARegisterTheRefusalDoesNothing()
    {
        Assert.Null(MutationGuard.Current);
        foreach (var route in Enum.GetValues<UnsupportedRoute>())
            MutationGuard.RefuseUnsupportedRoute(route);
    }

    // Each entry of a route that is still refused calls the refusal first. A new entry point, or one that
    // loses its call, fails here.
    [Theory]
    [InlineData(@"ETL-SQL.Connectors.Messaging\Kafka\KafkaDataSource.cs", "UnsupportedConnector", 1)]
    [InlineData(@"ETL-SQL.Engine\Handlers\RunScriptStatementHandler.cs", "IncludedScript", 1)]
    public void EveryEntryOfARefusedRouteRefusesFirst(string file, string route, int expected)
    {
        var text = File.ReadAllText(Path.Combine(Root(), "src", file.Replace('\\', Path.DirectorySeparatorChar)));

        var calls = Regex.Matches(text, @"RefuseUnsupportedRoute\((?:[\w.]+\.)?UnsupportedRoute\." + route + @"\)");
        Assert.Equal(expected, calls.Count);

        // The call is the first statement of the method that contains it.
        foreach (Match call in calls)
        {
            var before = text[..text.LastIndexOf('\n', call.Index)].TrimEnd();
            var lastLine = before[(before.LastIndexOf('\n') + 1)..].Trim();
            Assert.True(lastLine == "{" || lastLine.StartsWith("//", StringComparison.Ordinal),
                $"{file}: the refusal must open its method, found '{lastLine}' before it.");
        }
    }
}
