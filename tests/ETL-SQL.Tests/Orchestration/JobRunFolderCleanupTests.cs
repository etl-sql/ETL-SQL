using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Spill;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// A tenant's job spills inside its private run folder. After a crash that folder must go as soon as the
/// Orchestrator starts again, and the folder of a run that still works must never go, however old it is.
/// </summary>
public sealed class JobRunFolderCleanupTests : IDisposable
{
    private static readonly string DeadOwner = $"{Environment.MachineName}\n{int.MaxValue}\n0";
    private static readonly string OtherHost = $"another-host\n{int.MaxValue}\n0";
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-run-cleanup-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder(string name, string? orchestrator, string? worker = null, bool old = false)
    {
        var folder = Path.Combine(_root, JobRunFolders.Prefix + name);
        var scratch = Path.Combine(folder, "0123", "scratch", "tenant-a", "0123");
        Directory.CreateDirectory(scratch);
        File.WriteAllText(Path.Combine(scratch, "sort_1.tmp"), "spilled rows");
        if (orchestrator != null) File.WriteAllText(Path.Combine(folder, "run.owner"), orchestrator);
        if (worker != null) File.WriteAllText(SpillRootOwnership.MarkerPath(Path.Combine(folder, "0123")), worker);
        if (old) Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddHours(-25));
        return folder;
    }

    [Fact]
    public void Cleanup_RemovesCrashedAndStaleRuns_AndKeepsTheOthers()
    {
        using var self = Process.GetCurrentProcess();
        var live = $"{Environment.MachineName}\n{self.Id}\n{self.StartTime.ToUniversalTime().Ticks}";
        Folder("crashed", DeadOwner);
        Folder("crashed-with-worker", DeadOwner, DeadOwner);
        Folder("worker-still-runs", DeadOwner, live);
        Folder("unmarked-new", null);
        Folder("unmarked-old", null, old: true);
        Folder("other-host-new", OtherHost);
        Folder("other-host-old", OtherHost, old: true);
        Directory.CreateDirectory(Path.Combine(_root, "etlsql-other"));
        var held = Folder("held-old", OtherHost, old: true);
        var log = new List<string>();

        using (new FileStream(Path.Combine(held, "run.owner"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(4, JobRunFolders.RemoveAbandoned(_root, log.Add));

        Assert.Equal(["etlsql-job-run-held-old", "etlsql-job-run-other-host-new", "etlsql-job-run-unmarked-new",
            "etlsql-job-run-worker-still-runs", "etlsql-other"], Directory.GetDirectories(_root).Select(Path.GetFileName).Order());
        Assert.Contains("4", Assert.Single(log));
    }

    [Fact]
    public void Cleanup_LeavesTheTargetOfALinkAlone()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        File.WriteAllText(Path.Combine(target, "keep.txt"), "x");
        var folder = Folder("crashed", DeadOwner);
        try { Directory.CreateSymbolicLink(Path.Combine(folder, "0123", "scratch", "link"), target); }
        catch (IOException) when (OperatingSystem.IsWindows()) { return; } // This account may not create links.

        Assert.Equal(1, JobRunFolders.RemoveAbandoned(_root));

        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(Path.Combine(target, "keep.txt")));
    }

    [Fact]
    public async Task ARunLongerThanADay_KeepsItsFolderUntilItEnds()
    {
        var mark = "run-folder-" + Guid.NewGuid().ToString("N");
        var executor = Executor("a.json", out _);
        var run = executor.ExecuteTextAsync($"PRINT '{mark}'; WAITFOR DELAY '00:00:08'; PRINT 'done';",
            sessionId: Guid.NewGuid().ToString("N"), jobName: "LongRun",
            executionIdentity: ProcessCallerIdentityTests.AliceIdentity());

        var folder = await FindRunFolderAsync(mark, run);
        var worker = await UntilAsync(() => Directory.GetFiles(folder, "*.owner").FirstOrDefault(f => Path.GetFileName(f) != "run.owner"), run);
        Assert.False(SpillRootOwnership.IsAbandoned(worker[..^SpillRootOwnership.MarkerSuffix.Length]), "The worker is alive.");
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddHours(-25));

        // What another Orchestrator does when it starts beside this one.
        Executor("b.json", out var other);
        other.CleanupOrphans();

        Assert.False(run.IsCompleted, "The run must still be working for this test to mean anything.");
        Assert.True(File.Exists(Path.Combine(folder, "job.etlsql")), "The folder of a live run was cleaned up.");
        var result = await run;
        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(Directory.Exists(folder), "A run that ended removes its folder itself.");
        other.Dispose();
    }

    [Fact]
    public void OrchestratorStart_RemovesTheRunFolderOfACrashedOne()
    {
        var folder = Path.Combine(Path.GetTempPath(), JobRunFolders.Prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "0123", "scratch"));
        File.WriteAllText(Path.Combine(folder, "0123", "scratch", "sort_1.tmp"), "spilled rows");
        File.WriteAllText(Path.Combine(folder, "run.owner"), DeadOwner);

        using var tracker = new ChildProcessTracker(NullLogger<ChildProcessTracker>.Instance, Path.Combine(_root, "pids.json"));
        tracker.CleanupOrphans();

        Assert.False(Directory.Exists(folder));
    }

    private ProcessJobExecutor Executor(string store, out ChildProcessTracker tracker)
    {
        tracker = new ChildProcessTracker(NullLogger<ChildProcessTracker>.Instance, Path.Combine(_root, store));
        return new ProcessJobExecutor(
            Options.Create(new ProcessJobExecutorOptions { ExecutablePath = ProcessCallerIdentityTests.ResolveChildExecutablePath(), TimeoutSeconds = 60 }),
            tracker, NullLogger<ProcessJobExecutor>.Instance, new ConfigurationBuilder().Build());
    }

    private static Task<string> FindRunFolderAsync(string mark, Task run) => UntilAsync(() =>
        Directory.GetDirectories(Path.GetTempPath(), JobRunFolders.Prefix + "*").FirstOrDefault(folder =>
        {
            try { return File.ReadAllText(Path.Combine(folder, "job.etlsql")).Contains(mark, StringComparison.Ordinal); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }), run);

    private static async Task<string> UntilAsync(Func<string?> find, Task run)
    {
        var ended = new CancellationTokenSource(); // Not disposed: the run ends after this method.
        _ = run.ContinueWith(_ => ended.Cancel(), TaskScheduler.Default);
        return (await LoadAwareWait.UntilAsync("the run to use its folder", _ => Task.FromResult(find()), found => found != null,
            TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(50), cancellationToken: ended.Token))!;
    }
}
