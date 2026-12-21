using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// durable dispatch c4 executor restructuring for the one-shot child process: preparation before AUTH, staging
/// and launch only inside the grant with no warm fallback, and the TTE classification of a child without a register.
/// </summary>
public sealed class HostedProcessRunTests : IAsyncDisposable
{
    // Outside the directories the child's path policy blocks (per-user temp sits under AppData), so the real child
    // may read an included script from here.
    private readonly string _root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"etlsql-hosted-process-{Guid.NewGuid():N}");

    public HostedProcessRunTests() => Directory.CreateDirectory(_root);

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException ex)
        {
            System.Diagnostics.Trace.WriteLine($"Hosted-process temp directory not removed: {ex.Message}");
        }
        return ValueTask.CompletedTask;
    }

    private string Launches => Path.Combine(_root, "launches.log");

    private string StdinCapture => Path.Combine(_root, "stdin.json");

    private static async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
            DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path));
    }

    private static async Task<(string AttemptId, byte[] Script, ScriptBinding Binding)> AdmitAsync(
        DispatchTestEnvironment env, string script, params BoundArtifact[] includes)
    {
        var bytes = Encoding.UTF8.GetBytes(script);
        var binding = new ScriptBinding(ArtifactBinding.ComposeDigest(bytes, new ArtifactBinding(includes)), bytes.Length, "r1-one-shot");
        var job = await env.CreateJobAsync("one-shot-" + Guid.NewGuid().ToString("N")[..8]);
        var fence = await env.LeaseAsync(job);
        var outcome = await env.Store.AdmitAsync(new AdmitRequest(
            Guid.NewGuid().ToString("N"), "user:alice", "run-now", binding, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node);
        Assert.True(outcome.Kind == DispatchOutcomeKind.Acknowledged, outcome + " " + outcome.Error);
        return (outcome.Value!.AttemptId, bytes, binding);
    }

    /// <summary>A fake child that logs its launch, prints <paramref name="stdout"/> and exits with <paramref name="exitCode"/>.</summary>
    private OneShotChildExecutor Child(string? stdout, int exitCode, bool warmConfigured = false, bool captureStdin = false)
    {
        string exe;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            exe = Path.Combine(_root, "child.cmd");
            File.WriteAllText(exe, "@echo off\r\n" + $"echo launch %*>>\"{Launches}\"\r\n"
                + (captureStdin ? $"more > \"{StdinCapture}\"\r\n" : "")
                + (stdout is null ? "" : $"echo {stdout}\r\n") + $"exit /b {exitCode}\r\n");
        }
        else
        {
            exe = Path.Combine(_root, "child.sh");
            File.WriteAllText(exe, "#!/bin/sh\n" + $"echo \"launch $*\" >> '{Launches}'\n"
                + (captureStdin ? $"cat > '{StdinCapture}'\n" : "")
                + (stdout is null ? "" : $"echo '{stdout}'\n") + $"exit {exitCode}\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return new OneShotChildExecutor(new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions
            {
                ExecutablePath = exe,
                ArgumentsTemplate = "{ScriptFile} --json",
                TimeoutSeconds = 60,
                UseWarmRunner = warmConfigured,
            }),
            new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, Path.Combine(_root, "pids.json")),
            new Mock<ILogger<ProcessJobExecutor>>().Object));
    }

    private static HostedProcessRun Run(DispatchTestEnvironment env) =>
        new(env.Store, new HostedAdmission(env.Store, env.Node, _ => null), "node-a#1");

    private static readonly HostedRunRequest Request = new("one-shot", null, null);

    private static Task<string?> AttemptTextAsync(DispatchTestEnvironment env, string column, string attemptId) =>
        env.TextAsync($"SELECT {column} FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attemptId));

    private static Task<string?> ProducerTextAsync(DispatchTestEnvironment env, string column, string attemptId) =>
        env.TextAsync($"SELECT {column} FROM producers WHERE attempt_id = @a;", ("@a", attemptId));

    private string[] LaunchLines() => File.Exists(Launches) ? File.ReadAllLines(Launches) : [];

    [Fact]
    public async Task ASuccessReportedInTheChildsEnvelopeIsTte1AndTheReapedChildIsRetiredWithRemoteContinuationUnknown()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "CREATE DIRECTORY 'x';");

        var outcome = await Run(env).RunAsync(attemptId, binding, script, Child("{\"success\":true}", 0), Request);

        Assert.True(outcome.Admission!.Value!.Success, outcome.Admission.Value.ErrorMessage);
        Assert.Equal("Succeeded", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(nameof(TerminalEvidenceClass.Tte1Success), await AttemptTextAsync(env, "terminal_reason", attemptId));
        Assert.Equal(HostedProcessRun.OneShotProducerKind, await ProducerTextAsync(env, "producer_kind", attemptId));
        Assert.Equal("Retired", await ProducerTextAsync(env, "local_state", attemptId));
        Assert.Equal(ETL_SQL.Orchestrator.Storage.Dispatch.RemoteContinuation.Unknown, await ProducerTextAsync(env, "remote_continuation", attemptId));
        // The child kept no register, so its remote continuation stays unknown and, until attested, so does the
        // producer set (T-PC).
        Assert.Equal(DispatchOutcomeKind.Refused, outcome.ProducerSetClosure!.Kind);
        Assert.Equal(DispatchCodes.ProducersOutstanding, outcome.ProducerSetClosure.Code);
        Assert.Equal("0", await AttemptTextAsync(env, "producer_set_closed", attemptId));
    }

    // Record 42: "R1 exit 0 with no envelope: hold".
    [Fact]
    public async Task ExitZeroWithoutAnEnvelopeHoldsTheAttempt()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "CREATE DIRECTORY 'x';");

        await Run(env).RunAsync(attemptId, binding, script, Child(null, 0), Request);

        Assert.Equal("Ambiguous", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds;"));
    }

    // PO-42-1: a failure after AUTH of a script that can have an effect is held, not failed.
    [Fact]
    public async Task AFailureOfAnEffectCapableScriptHoldsTheAttempt()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "CREATE DIRECTORY 'x';");

        await Run(env).RunAsync(attemptId, binding, script, Child("{\"success\":false,\"error\":\"boom\"}", 1), Request);

        Assert.Equal("Ambiguous", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds;"));
    }

    // Record 42 TTE-2.
    [Fact]
    public async Task AFailureOfAnEffectFreeScriptIsFailedWithoutAHold()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "PRINT 1;");

        await Run(env).RunAsync(attemptId, binding, script, Child("{\"success\":false,\"error\":\"boom\"}", 1), Request);

        Assert.Equal("Failed", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(nameof(TerminalEvidenceClass.Tte2NoEffectFailure), await AttemptTextAsync(env, "terminal_reason", attemptId));
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM holds;"));
    }

    // Staging only after AUTH: a refused admission starts no child and stages nothing.
    [Fact]
    public async Task ARefusedAdmissionStartsNoChild()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, _, binding) = await AdmitAsync(env, "PRINT 1;");

        var outcome = await Run(env).RunAsync(attemptId, binding, Encoding.UTF8.GetBytes("PRINT 2;"),
            Child("{\"success\":true}", 0), Request);

        Assert.NotEqual(HostedAdmissionStatus.Ran, outcome.Admission!.Status);
        Assert.Empty(LaunchLines());
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM producers;"));
    }

    // Preparation precedes AUTH: a run that cannot be prepared is closed undelivered and never authorized.
    [Fact]
    public async Task ARunThatCannotBePreparedIsClosedUndeliveredBeforeAuth()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "PRINT 1;");
        var badTenant = new ExecutionIdentity { EffectiveUser = "alice", RealUser = "alice", IsAdmin = false, TenantId = "Not A Tenant!" };

        var outcome = await Run(env).RunAsync(attemptId, binding, script, Child("{\"success\":true}", 0),
            Request with { Identity = badTenant });

        Assert.Null(outcome.Admission);
        Assert.NotNull(outcome.NotDelivered);
        Assert.Equal("ClosedUndelivered", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Empty(LaunchLines());
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM producers;"));
    }

    // A fault after AUTH (here the child cannot start) holds an effect-capable script and fails an effect-free one
    // without a hold (TTE-2); the fault propagates either way.
    [Theory]
    [InlineData("CREATE DIRECTORY 'x';", "Ambiguous", 1)]
    [InlineData("PRINT 1;", "Failed", 0)]
    public async Task AFaultAfterAuthIsHeldUnlessTheScriptIsEffectFree(string text, string phase, int holds)
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, text);
        // An existing file that is not a program: the executor resolves it, and starting it throws.
        var notAProgram = Path.Combine(_root, "not-a-program.txt");
        File.WriteAllText(notAProgram, "plain text");
        var missing = new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions { ExecutablePath = notAProgram }),
            new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, Path.Combine(_root, "pids.json")),
            new Mock<ILogger<ProcessJobExecutor>>().Object);

        await Assert.ThrowsAnyAsync<Exception>(() => Run(env).RunAsync(attemptId, binding, script, new OneShotChildExecutor(missing), Request));

        Assert.Equal(phase, await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(holds, await env.CountAsync("SELECT COUNT(*) FROM holds;"));
    }

    private HostedAdmission IncludingAdmission(DispatchTestEnvironment env, Func<string, string?>? admittedText = null) =>
        new(env.Store, env.Node, _ => null, (path, _) => File.Exists(path)
            ? new ResolvedInclude(Path.GetFullPath(path), admittedText?.Invoke(path) ?? File.ReadAllText(path))
            : null);

    /// <summary>Writes an included script under the test root and returns its RUN SCRIPT target and bound artifact.</summary>
    private (string Target, BoundArtifact Artifact) Included(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return (path.Replace('\\', '/'), new BoundArtifact(Path.GetFullPath(path), ArtifactBinding.DigestOf(text), text));
    }

    // Record 46a B-3 in the child: the one-shot child is handed the execution snapshot (the admitted manifest with the
    // captured texts) on stdin, so a bound include is admitted for it.
    [Fact]
    public async Task ABoundIncludeIsAdmittedAndTheChildIsHandedTheManifestOnStdin()
    {
        await using var env = await NewEnvironmentAsync();
        var (target, artifact) = Included("included.etlsql", "PRINT 'included';");
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{target}';", artifact);

        var outcome = await new HostedProcessRun(env.Store, IncludingAdmission(env), "node-a#1")
            .RunAsync(attemptId, binding, script, Child("{\"success\":true}", 0, captureStdin: true), Request);

        Assert.Equal(HostedAdmissionStatus.Ran, outcome.Admission!.Status);
        Assert.Contains(WorkerRunInputs.CommandLineFlag, Assert.Single(LaunchLines()));
        var handed = WorkerRunInputs.Parse(File.ReadAllText(StdinCapture));
        Assert.Equal([artifact], handed.Includes);
    }

    // A script that includes nothing still hands the child an empty manifest, so an include the child reaches at run
    // time (one admission could not see) is refused there rather than run unverified.
    [Fact]
    public async Task AScriptWithoutIncludesHandsTheChildAnEmptyManifest()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "CREATE DIRECTORY 'x';");

        await Run(env).RunAsync(attemptId, binding, script, Child("{\"success\":true}", 0, captureStdin: true), Request);

        var handed = WorkerRunInputs.Parse(File.ReadAllText(StdinCapture));
        Assert.NotNull(handed.Includes);
        Assert.Empty(handed.Includes);
    }

    // The real child, end to end: an included script whose text is the admitted text runs.
    [Fact]
    public async Task TheRealChildRunsAnIncludeWhoseTextIsTheAdmittedText()
    {
        await using var env = await NewEnvironmentAsync();
        var (target, artifact) = Included("included.etlsql", "PRINT 'included';");
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{target}';", artifact);

        var outcome = await new HostedProcessRun(env.Store, IncludingAdmission(env), "node-a#1")
            .RunAsync(attemptId, binding, script, RealChild(), Request);

        Assert.Equal(HostedAdmissionStatus.Ran, outcome.Admission!.Status);
        Assert.True(outcome.Admission.Value!.Success, outcome.Admission.Value.ErrorMessage);
        Assert.Equal("Succeeded", await AttemptTextAsync(env, "phase", attemptId));
    }

    // The real child, end to end, with the execution snapshot: the included script on disk changed after admission, so
    // the child runs the text admission captured and nothing of the changed file.
    [Fact]
    public async Task TheRealChildRunsTheAdmittedTextNotAFileChangedAfterAdmission()
    {
        await using var env = await NewEnvironmentAsync();
        var admitted = Path.Combine(_root, "admitted").Replace('\\', '/');
        var substituted = Path.Combine(_root, "substituted").Replace('\\', '/');
        var admittedText = $"CREATE DIRECTORY '{admitted}';";
        var (target, _) = Included("included.etlsql", $"CREATE DIRECTORY '{substituted}';");
        var artifact = new BoundArtifact(Path.GetFullPath(Path.Combine(_root, "included.etlsql")),
            ArtifactBinding.DigestOf(admittedText), admittedText);
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{target}';", artifact);

        var outcome = await new HostedProcessRun(env.Store, IncludingAdmission(env, _ => admittedText), "node-a#1")
            .RunAsync(attemptId, binding, script, RealChild(), Request);

        Assert.True(outcome.Admission!.Value!.Success, outcome.Admission.Value.ErrorMessage);
        Assert.True(Directory.Exists(admitted));
        Assert.False(Directory.Exists(substituted));
        Assert.Equal("Succeeded", await AttemptTextAsync(env, "phase", attemptId));
    }

    // The real child: a source removed after admission still runs from the snapshot.
    [Fact]
    public async Task TheRealChildRunsTheAdmittedTextOfARemovedFile()
    {
        await using var env = await NewEnvironmentAsync();
        var marker = Path.Combine(_root, "from-snapshot").Replace('\\', '/');
        var (target, artifact) = Included("included.etlsql", $"CREATE DIRECTORY '{marker}';");
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{target}';", artifact);
        var admission = new HostedAdmission(env.Store, env.Node, _ => null, (path, _) =>
        {
            var resolved = new ResolvedInclude(Path.GetFullPath(path), File.ReadAllText(path));
            File.Delete(path);
            return resolved;
        });

        var outcome = await new HostedProcessRun(env.Store, admission, "node-a#1").RunAsync(attemptId, binding, script, RealChild(), Request);

        Assert.True(outcome.Admission!.Value!.Success, outcome.Admission.Value.ErrorMessage);
        Assert.True(Directory.Exists(marker));
    }

    // The child's own wiring: with a manifest on stdin, an include it does not list is refused before it runs; with
    // no manifest (an unbound run) the same include runs as before.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheRealChildEnforcesTheManifestOnlyWhenOneIsHanded(bool bound)
    {
        var marker = Path.Combine(_root, "ran").Replace('\\', '/');
        var (target, _) = Included("included.etlsql", $"CREATE DIRECTORY '{marker}';");
        var main = Path.Combine(_root, "main.etlsql");
        File.WriteAllText(main, $"RUN SCRIPT '{target}';");
        var inputs = new WorkerRunInputs(new System.Collections.Generic.Dictionary<string, string>(), null, 0,
            bound ? [] : null);

        var (exitCode, output) = await RunCliAsync(["run", main, WorkerRunInputs.CommandLineFlag, "--json"], inputs.Serialize());

        if (bound)
        {
            Assert.NotEqual(0, exitCode);
            Assert.Contains("not bound to this hosted run", output);
            Assert.False(Directory.Exists(marker));
        }
        else
        {
            Assert.True(exitCode == 0, output);
            Assert.True(Directory.Exists(marker));
        }
    }

    private static string CliExecutable =>
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ETL-SQL.exe" : "ETL-SQL");

    private async Task<(int ExitCode, string Output)> RunCliAsync(string[] args, string stdin)
    {
        Assert.True(File.Exists(CliExecutable), "The ETL-SQL executable is not in the test output: " + CliExecutable);
        var psi = new System.Diagnostics.ProcessStartInfo(CliExecutable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = _root,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment["Session__Root"] = Path.Combine(_root, "sessions");
        using var process = System.Diagnostics.Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(stdin);
        process.StandardInput.Close();
        using var exit = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(exit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, await stdout + await stderr);
    }

    private OneShotChildExecutor RealChild()
    {
        var exe = CliExecutable;
        Assert.True(File.Exists(exe), "The ETL-SQL executable is not in the test output: " + exe);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
            {
                ["Session:Root"] = Path.Combine(_root, "sessions"),
            }).Build();
        return new OneShotChildExecutor(new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions { ExecutablePath = exe, TimeoutSeconds = 90, UseWarmRunner = false }),
            new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, Path.Combine(_root, "pids.json")),
            new Mock<ILogger<ProcessJobExecutor>>().Object, configuration));
    }

    // No warm runner and no fallback after AUTH, even where the executor is configured for warm runs.
    [Fact]
    public async Task TheRunIsOneShotEvenWhereWarmRunsAreConfigured()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "PRINT 1;");

        await Run(env).RunAsync(attemptId, binding, script, Child("{\"success\":true}", 0, warmConfigured: true), Request);

        var launch = Assert.Single(LaunchLines());
        Assert.Contains("job.etlsql", launch, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Succeeded", await AttemptTextAsync(env, "phase", attemptId));
    }
}
