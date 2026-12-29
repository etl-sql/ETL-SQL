using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Spill;
using ETL_SQL.Orchestrator.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Decrypted content of a run that crashed must not stay on disk, and the folder of a run that still
/// works must never go, however old it is (#539).
/// </summary>
public sealed class PrivateWorkFolderCleanupTests : IDisposable
{
    private static readonly string DeadOwner = $"{Environment.MachineName}\n{int.MaxValue}\n0";
    private static readonly string OtherHost = $"another-host\n{int.MaxValue}\n0";
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-cleanup-test-").FullName;
    private readonly List<string> _log = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Folder(string root, string name, string? marker, bool old = false)
    {
        var folder = Path.Combine(root, "etlsql-work-" + name);
        Directory.CreateDirectory(folder);
        var content = Path.Combine(folder, "content");
        File.WriteAllText(content, "transient plaintext");
        File.WriteAllText(content + ".etlsql-decrypt-0123", "transient plaintext");
        if (marker != null) File.WriteAllText(SpillRootOwnership.MarkerPath(content), marker);
        if (old) Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddHours(-25));
        return folder;
    }

    private string[] Left() => [.. Directory.GetDirectories(_root).Select(d => Path.GetFileName(d)["etlsql-work-".Length..]).Order()];

    [Fact]
    public void Cleanup_RemovesCrashedAndStaleFolders_AndKeepsTheOthers()
    {
        Folder(_root, "crashed", DeadOwner);
        Folder(_root, "unmarked-new", null);
        Folder(_root, "unmarked-old", null, old: true);
        Folder(_root, "other-host-new", OtherHost);
        Folder(_root, "other-host-old", OtherHost, old: true);
        Folder(_root, "damaged-old", "not a marker", old: true);
        Directory.CreateDirectory(Path.Combine(_root, "etlsql-other"));
        var held = Folder(_root, "held-old", OtherHost, old: true);

        using (new FileStream(Path.Combine(held, "content.owner"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(4, PrivateWorkFolders.RemoveAbandoned(_root, _log.Add));

        Directory.Delete(Path.Combine(_root, "etlsql-other"));
        Assert.Equal(["held-old", "other-host-new", "unmarked-new"], Left());
        Assert.Contains("4", Assert.Single(_log));
    }

    [Fact]
    public void AFolderInUse_IsMarked_AndKeptUntilItIsReleased()
    {
        var content = FileConnectorPathHelper.CreatePrivateWorkPath();
        var folder = Path.GetDirectoryName(content)!;
        File.WriteAllText(content, "transient plaintext");
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-30));

        PrivateWorkFolders.RemoveAbandoned();
        Assert.Equal("transient plaintext", File.ReadAllText(content));

        TempFileHelper.SafeDelete(content);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Cleanup_DeletesOnlyWhatEtlSqlWritesThere()
    {
        var folder = Folder(_root, "planted", DeadOwner);
        File.WriteAllText(Path.Combine(folder, "letter.txt"), "not ours");

        Assert.Equal(0, PrivateWorkFolders.RemoveAbandoned(_root, _log.Add));

        Assert.Equal(["letter.txt"], Directory.GetFiles(folder).Select(Path.GetFileName));
        Assert.Contains("etlsql-work-planted", Assert.Single(_log));
    }

    [Fact]
    public void TheOrchestrator_RemovesFoldersOfCrashedRuns()
    {
        var folder = Folder(Path.GetTempPath(), "orch" + Guid.NewGuid().ToString("N"), DeadOwner);
        using var tracker = new ChildProcessTracker(NullLogger<ChildProcessTracker>.Instance, Path.Combine(_root, "children.json"))
        {
            SpillParentOverride = Path.Combine(_root, "spill")
        };

        tracker.CleanupOrphans();

        Assert.False(Directory.Exists(folder));
    }

    [UnixFact]
    [Trait("Platform", "Unix")]
    [Trait("Category", "Integration")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Cleanup_DoesNotFollowALink()
    {
        var target = Path.Combine(_root, "target");
        Directory.Move(Folder(_root, "real", DeadOwner), target);
        Directory.CreateSymbolicLink(Path.Combine(_root, "etlsql-work-link"), target);

        Assert.Equal(0, PrivateWorkFolders.RemoveAbandoned(_root, _log.Add));
        Assert.True(File.Exists(Path.Combine(target, "content")));
    }

    /// <summary>A service on Windows uses a temporary folder that other accounts can write to, as every account on Linux does.</summary>
    [Fact]
    public void AnotherAccountsFolderIsNotOurs()
    {
        Assert.True(PrivateWorkFolders.IsOwn(_root));
        Assert.False(PrivateWorkFolders.IsOwn(Path.Combine(_root, "missing")));
        if (OperatingSystem.IsWindows())
            Assert.False(PrivateWorkFolders.IsOwn(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        else
            // The root of the file system belongs to another account, or, for a test run as root, to this one.
            Assert.Equal(Environment.IsPrivilegedProcess, PrivateWorkFolders.IsOwn("/"));
    }

    /// <summary>Linux before glibc 2.33, such as RHEL 8, has no lstat to call. That must not stop the program that cleans up.</summary>
    [UnixFact]
    [Trait("Platform", "Unix")]
    [Trait("Category", "Integration")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void WithoutLstat_TheOwnerIsReadAnotherWay()
    {
        Func<string, uint?> missing = _ => throw new EntryPointNotFoundException("lstat");
        Assert.Equal(PrivateWorkFolders.UnixOwner(_root), PrivateWorkFolders.UnixOwner(_root, missing));
        Assert.NotNull(PrivateWorkFolders.UnixOwner(_root, missing));
        Assert.Equal(0u, PrivateWorkFolders.UnixOwner("/", missing));
    }

    /// <summary>The owner is that of a link itself, so a link to a folder of this account does not pass as one.</summary>
    [WindowsFact]
    [Trait("Platform", "Windows")]
    public async Task OnWindows_AJunctionIsNotFollowed()
    {
        var target = Path.Combine(_root, "target");
        Directory.Move(Folder(_root, "real", DeadOwner), target);
        var link = Path.Combine(_root, "etlsql-work-link");
        await Junction(link, target);
        var toWindows = Path.Combine(_root, "to-windows");
        await Junction(toWindows, Environment.GetFolderPath(Environment.SpecialFolder.Windows));

        Assert.Equal(0, PrivateWorkFolders.RemoveAbandoned(_root, _log.Add));
        Assert.True(File.Exists(Path.Combine(target, "content")));
        Assert.True(PrivateWorkFolders.IsOwn(toWindows), "This is the owner of the target, not of the link.");
        Directory.Delete(link);
        Directory.Delete(toWindows);
    }

    private static async Task Junction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>Two real processes: the export still runs, then it is killed, then the next run starts.</summary>
    [Fact]
    public async Task ARunningExportKeepsItsFolder_AndTheNextRunRemovesItAfterAKill()
    {
        var temp = Directory.CreateDirectory(Path.Combine(_root, "temp")).FullName;
        var export = Script("export.etlsql", $"""
            CREATE CONNECTION sales AS FLATFILE('{Path.Combine(_root, "sales.csv")}', ENCRYPT = MACHINE);
            SELECT a.value AS id INTO sales.FILE FROM GENERATE_SERIES(1, 1000000) a CROSS JOIN GENERATE_SERIES(1, 1000) b;
            """);
        var other = Script("other.etlsql", "SELECT 1 AS id;");
        var created = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(temp, "etlsql-work-*") { NotifyFilter = NotifyFilters.DirectoryName };
        watcher.Created += (_, e) => created.TrySetResult(e.FullPath);
        watcher.EnableRaisingEvents = true;
        using var running = Start(export, temp);
        try
        {
            var output = Task.WhenAll(running.StandardOutput.ReadToEndAsync(), running.StandardError.ReadToEndAsync());
            var first = await Task.WhenAny(created.Task, output).WaitAsync(TimeSpan.FromMinutes(2));
            Assert.True(first == created.Task, "The export ended early: " + (first == output ? string.Concat(await output) : ""));
            var folder = await created.Task;

            await RunToEnd(other, temp);
            Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-30));
            await RunToEnd(other, temp);
            Assert.False(running.HasExited);
            Assert.True(File.Exists(Path.Combine(folder, "content")), "A run removed the folder of another run that still works.");

            running.Kill(entireProcessTree: true);
            await running.WaitForExitAsync();
            Assert.True(File.Exists(Path.Combine(folder, "content")), "The kill has to leave the folder for this test to mean anything.");

            await RunToEnd(other, temp);
            Assert.False(Directory.Exists(folder));
        }
        finally
        {
            if (!running.HasExited) running.Kill(entireProcessTree: true);
            await running.WaitForExitAsync();
        }
    }

    private string Script(string name, string sql)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, sql);
        return path;
    }

    private Process Start(string script, string temp)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var name in new[] { "TEMP", "TMP", "TMPDIR" }) start.Environment[name] = temp;
        foreach (var argument in new[] { Path.Combine(AppContext.BaseDirectory, "ETL-SQL.dll"), "run", script, "--no-record" })
            start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    private async Task RunToEnd(string script, string temp)
    {
        using var process = Start(script, temp);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        Assert.True(process.ExitCode == 0, output + await error);
    }
}
