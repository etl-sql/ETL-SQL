#nullable enable
using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace ETL_SQL.TestSupport;

/// <summary>
/// Gives each test process its own temp folder and removes it when the run is over.
/// </summary>
/// <remarks>
/// Test classes delete their own files, but a pooled SQLite connection still holds a database open at that
/// point, so on Windows the delete fails and the file stayed in the user's temp folder for good. The test host
/// can also be stopped before exit handlers finish, so each run removes the folders of runs that ended.
/// A lock file, held open for the life of the process, marks a folder that is in use.
/// </remarks>
internal static class TestTempRoot
{
    private const string Prefix = "etlsql-t-";
    private const string LockSuffix = ".lock";
    private const string ProcessKey = "ETL_SQL.TestSupport.TestTempRoot";

    // Runs before the static fields of test classes, some of which build temp paths.
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Several test assemblies can load in one process, each with its own copy of this class.
        if (AppContext.GetData(ProcessKey) is not null)
            return;

        var parent = Path.GetTempPath();
        // A test process started by another one shares its folder: the path guard allows only files in the own temp folder.
        if (Path.GetFileName(Path.TrimEndingDirectorySeparator(parent)).StartsWith(Prefix, StringComparison.Ordinal))
            return;

        var (root, lockStream) = Create(parent);
        AppContext.SetData(ProcessKey, lockStream);

        // Windows reads TMP and then TEMP; other systems read TMPDIR. Child processes inherit all three.
        Environment.SetEnvironmentVariable("TMP", root);
        Environment.SetEnvironmentVariable("TEMP", root);
        Environment.SetEnvironmentVariable("TMPDIR", root);

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            lockStream.Dispose();
            TryRemove(root + LockSuffix);
        };

        new System.Threading.Thread(() => RemoveEnded(parent)) { IsBackground = true, Name = "test-temp-cleanup" }.Start();
    }

    /// <summary>Creates a folder in <paramref name="parent"/> and the held lock file that marks it as in use.</summary>
    internal static (string Root, FileStream Lock) Create(string parent)
    {
        // Short, because tests build long paths and Unix socket paths below it.
        var root = Path.Combine(parent, Prefix + Guid.NewGuid().ToString("N")[..8]);

        // The lock comes first, so no other process ever sees the folder without it.
        var lockStream = new FileStream(root + LockSuffix, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        Directory.CreateDirectory(root);
        return (root, lockStream);
    }

    /// <summary>Removes the folders in <paramref name="parent"/> whose test process has ended.</summary>
    internal static void RemoveEnded(string parent)
    {
        foreach (var lockPath in Directory.GetFiles(parent, Prefix + "*" + LockSuffix))
            TryRemove(lockPath);
    }

    private static void TryRemove(string lockPath)
    {
        try
        {
            // Fails while the owner runs. Holding it also keeps two cleanups off the same folder.
            using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var root = lockPath[..^LockSuffix.Length];
                if (Directory.Exists(root))
                {
                    ClearReadOnly(root);
                    Directory.Delete(root, recursive: true);
                }
            }

            File.Delete(lockPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use, or a file in it is. The lock file is still there, so a later run tries again.
            System.Diagnostics.Trace.WriteLine($"Test temp folder kept for a later run: {lockPath}: {ex.Message}");
        }
    }

    private static void ClearReadOnly(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint, // Never follow a link out of the folder.
        };
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
        {
            if (file.IsReadOnly)
                file.IsReadOnly = false;
        }
    }
}
