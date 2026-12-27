using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Spill;
using Microsoft.Win32.SafeHandles;

namespace ETL_SQL.Core.Common;

/// <summary>
/// The folders that hold the plain content of an encrypted file while it is read or written. Only this account can
/// open them (mode 0700 on Linux and macOS), and the process that uses one keeps an owner marker open in it. A run
/// that crashed cannot delete its folder, so the next one does (#539). See <see cref="SpillRootOwnership"/>.
/// </summary>
public static class PrivateWorkFolders
{
    private const string Prefix = "etlsql-work-";
    private const string ContentName = "content";

    /// <summary>How long a folder stays when its marker cannot tell whether the run is over.</summary>
    private static readonly TimeSpan StaleAge = TimeSpan.FromHours(24);

    private static readonly ConcurrentDictionary<string, IDisposable> Claims = new();
    private static int _cleaned;

    /// <summary>
    /// Returns a path for plain content in a new folder. The permissions of a file would not do, because decryption and
    /// compression create their output anew. The folder is never used again: after a temporary-folder cleaner, another
    /// account could own one of the same name.
    /// </summary>
    internal static string Create()
    {
        // Also here, for programs that do not clean up when they start.
        if (Interlocked.Exchange(ref _cleaned, 1) == 0) RemoveAbandoned();
        var folder = Directory.CreateTempSubdirectory(Prefix).FullName;
        var content = Path.Combine(folder, ContentName);
        try
        {
            // Inside the folder, where no other account can write a marker.
            Claims[folder] = SpillRootOwnership.Claim(content);
        }
        catch
        {
            Directory.Delete(folder, recursive: true);
            throw;
        }
        return content;
    }

    /// <summary>Removes the folder of a path from <see cref="Create"/>, and nothing for any other path.</summary>
    internal static void Release(string path)
    {
        var folder = Path.GetDirectoryName(path);
        if (folder == null || !Claims.TryRemove(folder, out var claim)) return;
        claim.Dispose();
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>
    /// Removes the folders of runs that ended without doing so, and returns how many. A folder goes when no process holds
    /// its marker and the process the marker names is gone, or, when the marker is missing or cannot tell, after 24 hours.
    /// The folder of a run that still works stays, whatever its age.
    /// </summary>
    /// <param name="tempRoot">The folder to look in; the temporary folder of this account when null.</param>
    /// <param name="log">Gets what was removed, and what could not be. Neither stops the caller.</param>
    public static int RemoveAbandoned(string? tempRoot = null, Action<string>? log = null)
    {
        tempRoot ??= Path.GetTempPath();
        if (!Directory.Exists(tempRoot)) return 0;
        var removed = 0;
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var folder in Directory.EnumerateDirectories(tempRoot, Prefix + "*", options))
            {
                try
                {
                    if (!IsOwn(folder) || !IsOver(folder)) continue;
                    Delete(folder);
                    removed++;
                }
                catch (Exception ex)
                {
                    // Whatever is wrong with an old folder must not stop the program that starts. Gone means
                    // that another run removed it first.
                    if (Directory.Exists(folder)) log?.Invoke($"Could not remove the private folder '{folder}' of an earlier run: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"Could not look for private folders of earlier runs in '{tempRoot}': {ex.Message}");
        }

        if (removed > 0) log?.Invoke($"Removed {removed} private folder(s) that earlier runs left behind.");
        return removed;
    }

    /// <summary>
    /// Whether this account made <paramref name="folder"/>. Others can add folders to a shared temporary folder, such as
    /// /tmp or the one of Windows services, with content that would stop or mislead the cleanup. The owner of a link is
    /// that of the link itself. What this account owns there, others cannot replace afterwards.
    /// </summary>
    internal static bool IsOwn(string folder) =>
        OperatingSystem.IsWindows() ? IsOwnOnWindows(folder) : UnixOwner(folder) == ToolPathGuard.GetEffectiveUnixUid();

    /// <summary>The user id of the owner, or null when it cannot be read.</summary>
    /// <param name="folder">The folder, or a link.</param>
    /// <param name="read">How to read it first; the system call when null.</param>
    internal static uint? UnixOwner(string folder, Func<string, uint?>? read = null)
    {
        try
        {
            return (read ?? WorkerFileIdentity.OwnerOf)(folder) ?? OwnerFromStat(folder);
        }
        catch (EntryPointNotFoundException)
        {
            // Linux before glibc 2.33, such as RHEL 8.
            return OwnerFromStat(folder);
        }
    }

    private static uint? OwnerFromStat(string folder) => ToolPathGuard.TryGetUnixOwnerUid(folder, out var owner) ? owner : null;

    [SupportedOSPlatform("windows")]
    private static bool IsOwnOnWindows(string folder)
    {
        const uint readControl = 0x00020000, shareAll = 7, openExisting = 3, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        using var handle = CreateFileW(folder, readControl, shareAll, 0, openExisting, backupSemantics | openReparsePoint, 0);
        if (handle.IsInvalid) return false;
        GetKernelObjectSecurity(handle, (uint)SecurityInfos.Owner, null, 0, out var length);
        var descriptor = new byte[length];
        if (length == 0 || !GetKernelObjectSecurity(handle, (uint)SecurityInfos.Owner, descriptor, length, out _)) return false;
        var owner = new RawSecurityDescriptor(descriptor, 0).Owner;
        // What an administrator creates can belong to the group instead of the user.
        using var identity = WindowsIdentity.GetCurrent();
        return owner != null && (owner == identity.User || owner == identity.Owner);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[]? descriptor, uint length, out uint needed);

    private static bool IsOver(string folder)
    {
        var content = Path.Combine(folder, ContentName);
        if (SpillRootOwnership.IsAbandoned(content)) return true;
        return Directory.GetLastWriteTimeUtc(folder) < DateTime.UtcNow - StaleAge && !IsHeld(SpillRootOwnership.MarkerPath(content));
    }

    private static bool IsHeld(string marker)
    {
        try
        {
            using var free = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    // Only the files ETL-SQL writes there. The marker goes last, so a cleanup that stops halfway is finished by the next.
    private static void Delete(string folder)
    {
        var marker = SpillRootOwnership.MarkerPath(Path.Combine(folder, ContentName));
        foreach (var file in Directory.GetFiles(folder, ContentName + "*"))
            if (!file.Equals(marker, StringComparison.OrdinalIgnoreCase)) File.Delete(file);
        File.Delete(marker);
        Directory.Delete(folder);
    }
}
