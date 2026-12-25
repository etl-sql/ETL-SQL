using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

public class ProcessJobExecutorChaosTests
{
    [Fact]
    public async Task WarmRunner_ExecutesMultipleJobs_AndClearsActiveProcessTracking()
    {
        var tempDir = NewTempDir();
        var pidStore = Path.Combine(tempDir, "child-pids.json");
        var tracker = new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, pidStore);
        var exePath = FindAppHost();

        Assert.True(File.Exists(exePath), $"Expected ETL-SQL apphost at {exePath}");

        var executor = new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions
            {
                ExecutablePath = exePath,
                TimeoutSeconds = 30,
                UseWarmRunner = true,
                WarmRunnerPoolSize = 1,
                WarmRunnerStartupTimeoutSeconds = 20
            }),
            tracker,
            new Mock<ILogger<ProcessJobExecutor>>().Object);

        try
        {
            var first = await executor.ExecuteTextAsync("SELECT 1 AS Val;", sessionId: "warm-test-1", jobName: "WarmRunnerOne");
            var second = await executor.ExecuteTextAsync("SELECT 2 AS Val;", sessionId: "warm-test-2", jobName: "WarmRunnerTwo");

            Assert.True(first.Success, first.ErrorMessage);
            Assert.True(second.Success, second.ErrorMessage);
            Assert.Equal("warm-test-1", first.SessionId);
            Assert.Equal("warm-test-2", second.SessionId);
            Assert.NotEmpty(first.StatementMetrics ?? []);
            Assert.Contains("?", first.StatementMetrics![0].Statement);
            Assert.Equal(0, tracker.ActiveCount);
        }
        finally
        {
            ProcessJobExecutor.ClearWarmRunnerPoolsForTests();
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task Timeout_KillsChildProcess_AndClearsActiveProcessTracking()
    {
        var tempDir = NewTempDir();
        var pidStore = Path.Combine(tempDir, "child-pids.json");
        var tracker = new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, pidStore);
        // The child sleeps far longer than the timeout so the duration assertion below has a wide
        // discriminating gap. At a 10s child with an <8s bound there were only ~2s of headroom, and
        // under full-suite CPU contention process spawn, kill and teardown exceeded it — the test
        // failed while the timeout logic was working correctly.
        var (exePath, argumentsTemplate) = SleepCommand(seconds: 120);

        var executor = new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions
            {
                ExecutablePath = exePath,
                ArgumentsTemplate = argumentsTemplate,
                TimeoutSeconds = 1
            }),
            tracker,
            new Mock<ILogger<ProcessJobExecutor>>().Object);

        try
        {
            var started = DateTime.UtcNow;
            var result = await executor.ExecuteTextAsync("WAITFOR DELAY '00:00:10';", jobName: "TimeoutChaosJob");

            Assert.False(result.Success);
            Assert.Contains("cancelled or timed out", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            // Proves the run ended on its own timeout/cancellation rather than the child finishing.
            // Anything well under the 120s child is conclusive, so the bound is generous enough to
            // survive a CPU-starved full-suite run without weakening what it asserts.
            Assert.True((DateTime.UtcNow - started).TotalSeconds < 60, // flaky-time-bound-ok: 60s is far below the 120s child sleep being ruled out
                "The run should have ended on timeout/cancellation, not by the child completing.");
            Assert.Equal(0, tracker.ActiveCount);
            Assert.False(File.Exists(pidStore) && File.ReadAllText(pidStore).Contains("etlsql-job-", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task CallerCancellation_KillsChildProcess_AndClearsActiveProcessTracking()
    {
        var tempDir = NewTempDir();
        var pidStore = Path.Combine(tempDir, "child-pids.json");
        var tracker = new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, pidStore);
        // See the note in the timeout test above: a child that outlives the cancellation by a wide
        // margin is what makes the duration assertion meaningful under load.
        var (exePath, argumentsTemplate) = SleepCommand(seconds: 120);

        var executor = new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions
            {
                ExecutablePath = exePath,
                ArgumentsTemplate = argumentsTemplate,
                TimeoutSeconds = 0
            }),
            tracker,
            new Mock<ILogger<ProcessJobExecutor>>().Object);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var started = DateTime.UtcNow;
            var result = await executor.ExecuteTextAsync(
                "WAITFOR DELAY '00:00:10';",
                cancellationToken: cts.Token,
                jobName: "CallerCancelledChaosJob");

            Assert.False(result.Success);
            Assert.Contains("cancelled or timed out", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            // Proves the run ended on its own timeout/cancellation rather than the child finishing.
            // Anything well under the 120s child is conclusive, so the bound is generous enough to
            // survive a CPU-starved full-suite run without weakening what it asserts.
            Assert.True((DateTime.UtcNow - started).TotalSeconds < 60, // flaky-time-bound-ok: 60s is far below the 120s child sleep being ruled out
                "The run should have ended on timeout/cancellation, not by the child completing.");
            Assert.Equal(0, tracker.ActiveCount);
            Assert.False(File.Exists(pidStore) && File.ReadAllText(pidStore).Contains("etlsql-job-", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task CleanupOrphans_KillsPersistedChildProcess_FromPreviousRun(int attempt)
    {
        var tempDir = NewTempDir();
        var pidStore = Path.Combine(tempDir, "child-pids.json");
        var (exePath, arguments) = SleepCommand(seconds: 30);
        using var child = StartProcess(exePath, arguments);

        try
        {
            var trackerLogger = new Mock<ILogger<ChildProcessTracker>>();
            var firstTracker = new ChildProcessTracker(
                trackerLogger.Object,
                pidStore,
                processes: null,
                sweepCoalesceInterval: null,
                orchestratorIdentity: new ChildProcessTracker.OrchestratorProcessIdentity(int.MaxValue, 1L),
                isOrchestratorAlive: (_, _) => false);
            firstTracker.Register(child.Id, $"orphaned-chaos-{attempt}.etlsql");

            var diagnostics = string.Join(Environment.NewLine, trackerLogger.Invocations
                .Where(invocation => invocation.Method.Name == nameof(ILogger.Log))
                .Select(invocation => $"{invocation.Arguments[2]} {invocation.Arguments[3]}"));
            Assert.True(firstTracker.ActiveCount == 1,
                $"Child registration failed. Exited={child.HasExited}. {diagnostics}");
            Assert.True(File.Exists(pidStore));

            var restartTracker = new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, pidStore);
            restartTracker.CleanupOrphans();

            await WaitForExitAsync(child, timeoutSeconds: 10);
            Assert.True(child.HasExited);
            Assert.Equal("[]", File.ReadAllText(pidStore));
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); } catch { }
            }
            TryDelete(tempDir);
        }
    }

    [Fact]
    public void CleanupOrphans_DoesNotKillChildOwnedByRunningOrchestrator()
    {
        var tempDir = NewTempDir();
        var pidStore = Path.Combine(tempDir, "child-pids.json");
        var (exePath, arguments) = SleepCommand(seconds: 30);
        using var child = StartProcess(exePath, arguments);

        try
        {
            var liveTracker = new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, pidStore);
            liveTracker.Register(child.Id, "sibling-live.etlsql");
            Assert.Equal(1, liveTracker.ActiveCount);

            var siblingTracker = new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, pidStore);
            siblingTracker.CleanupOrphans();

            Assert.False(child.HasExited);
            var stored = File.ReadAllText(pidStore);
            Assert.Contains($"\"Pid\":{child.Id}", stored, StringComparison.Ordinal);
            Assert.Contains($"\"OrchestratorPid\":{Environment.ProcessId}", stored, StringComparison.Ordinal);
            Assert.Contains("\"OrchestratorStartedUtcTicks\":", stored, StringComparison.Ordinal);
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException ex) { Debug.WriteLine($"Child exited during cleanup: {ex.Message}"); }
            }
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task ExternalTermination_ReportsMoreThanExitCodeMinusOne()
    {
        var tempDir = NewTempDir();
        var pidStore = Path.Combine(tempDir, "child-pids.json");
        var tracker = new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, pidStore);
        var (exePath, argumentsTemplate) = SleepCommand(seconds: 120);
        var executor = new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions
            {
                ExecutablePath = exePath,
                ArgumentsTemplate = argumentsTemplate,
                TimeoutSeconds = 0
            }),
            tracker,
            new Mock<ILogger<ProcessJobExecutor>>().Object);

        try
        {
            var runTask = executor.ExecuteTextAsync("WAITFOR DELAY '00:02:00';", jobName: "ExternalKillJob");

            int childPid = 0;
            await LoadAwareWait.UntilAsync(
                "child PID to be persisted in child-pids.json",
                _ =>
                {
                    if (!File.Exists(pidStore)) return Task.FromResult(0);
                    var doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(pidStore))?.AsArray();
                    if (doc is null || doc.Count == 0) return Task.FromResult(0);
                    childPid = doc[0]?["Pid"]?.GetValue<int>() ?? 0;
                    return Task.FromResult(childPid);
                },
                pid => pid > 0,
                TimeSpan.FromSeconds(15),
                describe: pid => $"pid={pid}");

            using (var victim = Process.GetProcessById(childPid))
                victim.Kill(entireProcessTree: true);

            var result = await runTask;
            Assert.False(result.Success);
            Assert.NotNull(result.ErrorMessage);
            Assert.Contains("without returning a result", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("terminated externally", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"PID {childPid}", result.ErrorMessage, StringComparison.Ordinal);
            Assert.NotEqual("Process exited with code -1.", result.ErrorMessage);
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Theory]
    [InlineData(-1, "terminated externally")]
    [InlineData(137, "SIGKILL")]
    [InlineData(143, "SIGTERM")]
    [InlineData(unchecked((int)0xC000013A), "STATUS_CONTROL_C_EXIT")]
    [InlineData(42, "without returning a result or output")]
    public void ParseResult_UnexpectedExitCodesExplainTermination(int exitCode, string expectedFragment)
    {
        var result = ProcessJobExecutor.ParseResult(exitCode, string.Empty, string.Empty, 0, 0, out var envelopeRead, processId: 4321);
        Assert.False(envelopeRead);
        Assert.False(result.Success);
        Assert.Contains("PID 4321", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains(exitCode.ToString(), result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains(expectedFragment, result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IdentityBoundRun_CarriesItsIdentityWithoutAnyConfiguredSigningSecret()
    {
        // R1: an identity-bound run gets a per-run envelope key, so process spawning needs no
        // Orchestrator:IdentitySigningSecret and is no longer refused for lacking one. The ETL-SQL
        // child fails closed when the envelope or key is missing or wrong (ProcessCallerIdentityTests).
        var tempDir = NewTempDir();
        var tracker = new ChildProcessTracker(
            new Mock<ILogger<ChildProcessTracker>>().Object, Path.Combine(tempDir, "child-pids.json"));
        // A no-op that ignores trailing arguments: an identity-bound run adds the stdin-inputs flag.
        var (exePath, argumentsTemplate) = NoOpCommand();
        var executor = new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions
            {
                ExecutablePath = exePath,
                ArgumentsTemplate = argumentsTemplate,
                TimeoutSeconds = 30
            }),
            tracker,
            new Mock<ILogger<ProcessJobExecutor>>().Object);
        var identity = new ETL_SQL.Core.Governance.ExecutionIdentity
        {
            EffectiveUser = "viewer@tenant-a",
            RealUser = "viewer@tenant-a",
            TenantId = "tenant-a",
            IsAdmin = false
        };

        try
        {
            var identityRun = await executor.ExecuteTextAsync(
                "SELECT 1 AS Val;", sessionId: "identity-run", executionIdentity: identity);
            var scheduled = await executor.ExecuteTextAsync("SELECT 1 AS Val;", sessionId: "scheduled-run");

            Assert.True(identityRun.Success, identityRun.ErrorMessage);
            Assert.True(scheduled.Success, scheduled.ErrorMessage);
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task WarmRunnerStartup_KillsTheProcessWhenTheHandshakeFails()
    {
        // A runner that never sends the ready line: the startup read fails (not JSON) or times out.
        // Before the handshake no client owns the process, so a failed start left it running.
        var tempDir = NewTempDir();
        var (exePath, findRunner) = HandshakeLessRunner(tempDir);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => WarmRunnerClient.StartAsync(
                exePath, TimeSpan.FromSeconds(3), new Mock<ILogger>().Object, default));

            await LoadAwareWait.UntilAsync(
                "handshake-less runner to exit after the failed start",
                _ =>
                {
                    using var survivor = findRunner();
                    return Task.FromResult(survivor is null);
                },
                exited => exited,
                TimeSpan.FromSeconds(10),
                describe: exited => $"exited={exited}");
        }
        finally
        {
            if (findRunner() is { } leftover)
            {
                try { leftover.Kill(entireProcessTree: true); } catch { }
                leftover.Dispose();
            }
            TryDelete(tempDir);
        }
    }

    // Record 42 (no fallback after the handoff) and AGENTS.md §18.1: once the warm runner has the script it
    // may have run part of it, so running it again in a one-shot process could repeat its effects.
    [Fact]
    public async Task AWarmRunnerThatFailsAfterReceivingTheScriptIsNotRunAgain()
    {
        var tempDir = NewTempDir();
        var (exePath, launches) = RunnerThatDiesOnItsFirstRequest(tempDir);
        var executor = new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions
            {
                ExecutablePath = exePath,
                TimeoutSeconds = 30,
                UseWarmRunner = true,
                WarmRunnerPoolSize = 1,
                WarmRunnerStartupTimeoutSeconds = 20
            }),
            new ChildProcessTracker(new Mock<ILogger<ChildProcessTracker>>().Object, Path.Combine(tempDir, "child-pids.json")),
            new Mock<ILogger<ProcessJobExecutor>>().Object);
        try
        {
            var result = await executor.ExecuteTextAsync("SELECT 1 AS Val;", sessionId: "handoff", jobName: "Handoff");

            Assert.False(result.Success);
            Assert.False(result.RetryAllowed);
            Assert.True(result.IsAmbiguous);
            Assert.Equal(ProcessJobExecutor.WarmRunnerHandoffFailedMessage, result.ErrorMessage);
            Assert.Contains("runner", launches());
            Assert.All(launches(), arguments => Assert.Equal("runner", arguments));
        }
        finally
        {
            ProcessJobExecutor.ClearWarmRunnerPoolsForTests();
            TryDelete(tempDir);
        }
    }

    // A runner that is gone before the request is written never had the script: that failure may still
    // fall back to one-shot, so it must not be reported as a handoff.
    [Fact]
    public async Task AWarmRunnerThatIsGoneBeforeTheRequestFailsWithoutAHandoff()
    {
        var tempDir = NewTempDir();
        var (exePath, _) = RunnerThatDiesOnItsFirstRequest(tempDir);
        try
        {
            using var client = await WarmRunnerClient.StartAsync(exePath, TimeSpan.FromSeconds(20), new Mock<ILogger>().Object, default);
            client.Kill();

            var failure = await Assert.ThrowsAnyAsync<Exception>(() => client.ExecuteAsync(
                new ETL_SQL.Orchestrator.Execution.WarmRunnerRequest("id", Path.Combine(tempDir, "job.etlsql"), null, null, 0, 0), default));

            Assert.IsType<InvalidOperationException>(failure);
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    /// <summary>
    /// A runner that completes the ready handshake, reads one request and exits without a result. Each
    /// launch appends its first argument to a log, so a one-shot launch (any argument but <c>runner</c>)
    /// shows up.
    /// </summary>
    private static (string ExePath, Func<string[]> Launches) RunnerThatDiesOnItsFirstRequest(string tempDir)
    {
        var log = Path.Combine(tempDir, "launches.log");
        string exe;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            exe = Path.Combine(tempDir, "runner.cmd");
            File.WriteAllText(exe, $"@echo off\r\necho arg=%1>>\"{log}\"\r\necho {{\"type\":\"ready\"}}\r\nset /p request=\r\nexit /b 3\r\n");
        }
        else
        {
            exe = Path.Combine(tempDir, "runner.sh");
            File.WriteAllText(exe, $"#!/bin/sh\necho \"arg=$1\" >> '{log}'\necho '{{\"type\":\"ready\"}}'\nread request\nexit 3\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return (exe, () => File.Exists(log)
            ? File.ReadAllLines(log).Select(line => line.Trim()).Where(line => line.Length > 0).Select(line => line["arg=".Length..]).ToArray()
            : []);
    }

    /// <summary>
    /// An executable that ignores its <c>runner</c> argument and stays alive without ever writing the
    /// ready handshake, plus a way to find its live process afterwards.
    /// </summary>
    private static (string ExePath, Func<Process?> FindRunner) HandshakeLessRunner(string tempDir)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // A uniquely named copy of cmd.exe: interactive on a redirected stdin, prints a banner
            // that is not JSON, and can be found by its name.
            var name = $"eo{Guid.NewGuid():N}"[..10];
            var exe = Path.Combine(tempDir, name + ".exe");
            File.Copy(Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe", exe);
            return (exe, () => Process.GetProcessesByName(name).FirstOrDefault());
        }

        var pidFile = Path.Combine(tempDir, "runner.pid");
        var script = Path.Combine(tempDir, "runner.sh");
        File.WriteAllText(script, $"#!/bin/sh\necho $$ > '{pidFile}'\nexec sleep 60\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (script, () =>
        {
            if (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid)) return null;
            try
            {
                var process = Process.GetProcessById(pid);
                if (!process.HasExited) return process;
                process.Dispose();
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
        );
    }

    private static string NewTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql-process-chaos-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static Process StartProcess(string exePath, string arguments)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(exePath, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };

        process.Start();
        return process;
    }

    private static (string ExePath, string Arguments) SleepCommand(int seconds)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var exe = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            return (exe, $"/c ping -n {seconds + 1} 127.0.0.1 > nul");
        }

        return ("/bin/sleep", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static (string ExePath, string Arguments) NoOpCommand() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", "/c rem")
            : ("/bin/sh", "-c exit");

    internal static string FindAppHost()
    {
        // Prefer the App build. Killing a worker launched from the instrumented test
        // directory can leave the test host's Coverlet hit files incomplete.
        // Only this platform's apphost name. Trying both names meant that on Windows, a linux-x64
        // publish left by the release lane offered an extensionless `ETL-SQL` that exists, carries
        // its dependencies, and is not a Windows executable — Process.Start then failed with
        // "not a valid application for this OS platform", which reads as a product defect.
        var appHostName = AppHostFileName;
        foreach (var dir in CandidateAppHostDirectories())
        {
            var candidate = Path.Combine(dir, appHostName);
            if (File.Exists(candidate) && HasRuntimeDependencies(dir))
                return candidate;
        }

        return Path.Combine(AppContext.BaseDirectory, appHostName);
    }

    private static string AppHostFileName =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ETL-SQL.exe" : "ETL-SQL";

    // Runtime identifiers this OS can actually execute. A RID-specific publish for another OS is a
    // complete deployment sitting in the same bin tree, so directory shape alone cannot rule it out.
    private static bool IsRunnableRid(string ridDirectoryName)
    {
        var rid = Path.GetFileName(ridDirectoryName);
        if (string.IsNullOrEmpty(rid)) return false;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return rid.StartsWith("win", StringComparison.OrdinalIgnoreCase);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return rid.StartsWith("osx", StringComparison.OrdinalIgnoreCase);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return rid.StartsWith("linux", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    // A framework-dependent CLI resolves Microsoft.Extensions from the shared runtime.
    private static bool HasRuntimeDependencies(string dir) =>
        File.Exists(Path.Combine(dir, "ETL-SQL.runtimeconfig.json")) &&
        File.Exists(Path.Combine(dir, "ETL-SQL.deps.json")) &&
        File.Exists(Path.Combine(dir, "ETL-SQL.dll")) &&
        File.Exists(Path.Combine(dir, "ETL-SQL.Engine.dll"));

    private static IEnumerable<string> CandidateAppHostDirectories()
    {
        // The App builds with the same config/rid/artifacts tail as this test project, so derive the
        // App's output directory by swapping the project name in this assembly's path. One transform
        // covers Debug/Release, RID subdirectories, and `dotnet test --artifacts-path`:
        //   artifacts:    <root>/bin/ETL-SQL.Tests/<cfg>/     -> <root>/bin/ETL-SQL.App/<cfg>/
        //   conventional: <root>/tests/ETL-SQL.Tests/bin/<Cfg>/net10.0[/<rid>]/
        //                 -> <root>/src/ETL-SQL.App/bin/<Cfg>/net10.0[/<rid>]/
        var testDir = AppContext.BaseDirectory.Replace('\\', '/').TrimEnd('/');
        var appDir = testDir.Replace("ETL-SQL.Tests", "ETL-SQL.App");
        yield return appDir.Replace("/tests/", "/src/");
        yield return appDir;

        // Fallback: walk up looking for the conventional App output under either configuration.
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            foreach (var cfg in new[] { "Debug", "Release" })
            {
                var appOutput = Path.Combine(
                    current.FullName, "src", "ETL-SQL.App", "bin", cfg, "net10.0");
                if (Directory.Exists(appOutput))
                {
                    // RID subdirectories only for RIDs this OS can run. The release publish lane
                    // leaves linux-x64/ and osx-arm64/ in this same tree.
                    foreach (var ridDir in Directory.GetDirectories(appOutput))
                    {
                        if (IsRunnableRid(ridDir))
                            yield return ridDir;
                    }
                    yield return appOutput;
                }
            }

            current = current.Parent;
        }

        yield return AppContext.BaseDirectory;
    }

    private static async Task WaitForExitAsync(Process process, int timeoutSeconds)
    {
        await LoadAwareWait.UntilAsync(
            $"process {process.Id} to exit",
            _ => Task.FromResult(process.HasExited),
            exited => exited,
            TimeSpan.FromSeconds(timeoutSeconds),
            TimeSpan.FromMilliseconds(50),
            exited => $"HasExited={exited}");
    }

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { }
    }
}
