using System;
using System.IO;
using System.Linq;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Spill;

namespace ETL_SQL.Orchestrator.Execution;

/// <summary>
/// The private folder of one job run: its script, its caller identity and, for a tenant's job, everything the
/// worker spills. The Orchestrator holds an owner marker open in it, and the worker that uses its storage leaves
/// a marker that names itself. After a crash nobody is left to delete the folder, so the next cleanup does.
/// See <see cref="SpillRootOwnership"/>.
/// </summary>
internal static class JobRunFolders
{
    internal const string Prefix = "etlsql-job-run-";

    /// <summary>How long a folder stays when its markers cannot tell whether the run is over.</summary>
    private static readonly TimeSpan StaleAge = TimeSpan.FromHours(24);

    internal static string NewPath() => Path.Combine(Path.GetTempPath(), $"{Prefix}{Guid.NewGuid():N}");

    /// <summary>Marks the folder as used by this process until the result is disposed.</summary>
    internal static IDisposable Claim(string folder) => SpillRootOwnership.Claim(Path.Combine(folder, "run"));

    /// <summary>
    /// Removes the folders of runs that nobody works on, and returns how many. A folder goes when every process its
    /// markers name is gone, or, when there is no marker or it cannot tell, after 24 hours. A folder whose marker is
    /// held open stays, whatever its age.
    /// </summary>
    internal static int RemoveAbandoned(string? tempRoot = null, Action<string>? log = null)
    {
        tempRoot ??= Path.GetTempPath();
        var removed = 0;
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var folder in Directory.EnumerateDirectories(tempRoot, Prefix + "*", options))
            {
                try
                {
                    // Another account can plant a folder with this name in a shared temporary folder.
                    if (!PrivateWorkFolders.IsOwn(folder) || !IsOver(folder)) continue;
                    Directory.Delete(folder, recursive: true);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Gone means that its run or another cleanup removed it first.
                    if (Directory.Exists(folder)) log?.Invoke($"Could not remove the job run folder '{folder}': {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Could not look for old job run folders in '{tempRoot}': {ex.Message}");
        }

        if (removed > 0) log?.Invoke($"Removed {removed} job run folder(s) that earlier runs left behind.");
        return removed;
    }

    private static bool IsOver(string folder)
    {
        var markers = Directory.GetFiles(folder, "*" + SpillRootOwnership.MarkerSuffix);
        if (markers.Length > 0 && markers.All(marker => SpillRootOwnership.IsAbandoned(marker[..^SpillRootOwnership.MarkerSuffix.Length])))
            return true;
        return Directory.GetLastWriteTimeUtc(folder) < DateTime.UtcNow - StaleAge && !markers.Any(SpillRootOwnership.IsHeld);
    }
}
