using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using ETL_SQL.Core.Governance.WorkerProtocol;
using Microsoft.Win32.SafeHandles;

namespace ETL_SQL.Orchestrator.Execution.WorkerProtocol;

/// <summary>Fixed reasons a worker executable selection is refused.</summary>
public static class WorkerExecutableRefusals
{
    public const string RootInvalid = "INSTALLATION_ROOT_INVALID";
    public const string RootLinked = "INSTALLATION_ROOT_LINKED";
    public const string RootBroadlyWritable = "INSTALLATION_ROOT_BROADLY_WRITABLE";
    public const string Missing = "WORKER_EXECUTABLE_MISSING";
    public const string Linked = "WORKER_EXECUTABLE_LINKED";
    public const string BroadlyWritable = "WORKER_EXECUTABLE_BROADLY_WRITABLE";
    public const string BuildUnreadable = "WORKER_BUILD_UNREADABLE";
    public const string PlatformUnsupported = "PLATFORM_UNSUPPORTED";
}

public sealed class WorkerExecutableRefusedException(string reason)
    : InvalidOperationException($"Worker executable refused ({reason}).")
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The worker executable one launch uses, selected once from an absolute installation root and held
/// until the launch is over (owner decision contract). The launcher takes no free path: the apphost and
/// assembly names are fixed, the root is canonical and not a link, and neither file nor the root is
/// writable by broad groups. The selection keeps both files open: on Windows no other opener may
/// write, rename or delete them while it is held; on Linux the process is started from the held
/// descriptor itself, and the launcher checks the running image and the mapped assembly against the
/// identities captured here.
/// </summary>
/// <remarks>
/// Assumptions, stated rather than enforced: the directories above the root are controlled by the
/// installer and the service account; same-account processes are not an adversary this subsystem defends
/// against; provenance of the installed bits (signing, installer integrity) is
/// qualified by dispatch, not here. A version string alone is never taken as identity.
/// </remarks>
public sealed class WorkerExecutableSelection : IDisposable
{
    public const string AssemblyFileName = "ETL-SQL.dll";

    /// <summary>The fixed apphost name on this platform.</summary>
    public static string ApphostFileName => OperatingSystem.IsWindows() ? "ETL-SQL.exe" : "ETL-SQL";

    private readonly SafeFileHandle _apphost;
    private readonly SafeFileHandle _assembly;
    private bool _disposed;

    private WorkerExecutableSelection(
        string root, string apphostPath, string assemblyPath, SafeFileHandle apphost, SafeFileHandle assembly,
        UnixFileIdentity? apphostIdentity, UnixFileIdentity? assemblyIdentity, string build)
    {
        Root = root;
        ApphostPath = apphostPath;
        AssemblyPath = assemblyPath;
        _apphost = apphost;
        _assembly = assembly;
        ApphostIdentity = apphostIdentity;
        AssemblyIdentity = assemblyIdentity;
        Build = build;
    }

    public string Root { get; }
    public string ApphostPath { get; }
    public string AssemblyPath { get; }

    /// <summary>The assembly's informational version, read from the held file.</summary>
    public string Build { get; }

    internal UnixFileIdentity? ApphostIdentity { get; }
    internal UnixFileIdentity? AssemblyIdentity { get; }

    public bool IsDisposed => _disposed;

    /// <summary>Selects the worker beside this service (its own installation directory).</summary>
    public static WorkerExecutableSelection ForServiceInstallation() => Resolve(AppContext.BaseDirectory);

    /// <summary>Selects the worker in <paramref name="installationRoot"/> (an operator-configured absolute directory).</summary>
    public static WorkerExecutableSelection Resolve(string installationRoot) =>
        Resolve(installationRoot, ApphostFileName, AssemblyFileName);

    /// <summary>Test seam: the same checks for another fixed pair of names (the channel probe).</summary>
    internal static WorkerExecutableSelection Resolve(string installationRoot, string apphostName, string assemblyName)
    {
        if (!OperatingSystem.IsWindows() && !WorkerFileIdentity.IsSupported)
            throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.PlatformUnsupported);
        var root = CanonicalRoot(installationRoot);
        CheckNotLinked(root);
        if (IsBroadlyWritable(root, directory: true))
            throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.RootBroadlyWritable);

        var apphostPath = Path.Combine(root, apphostName);
        var assemblyPath = Path.Combine(root, assemblyName);
        SafeFileHandle? apphost = null;
        SafeFileHandle? assembly = null;
        try
        {
            apphost = OpenHeld(apphostPath);
            assembly = OpenHeld(assemblyPath);
            UnixFileIdentity? apphostIdentity = null;
            UnixFileIdentity? assemblyIdentity = null;
            if (!OperatingSystem.IsWindows())
            {
                apphostIdentity = HeldIdentity(apphost, apphostPath);
                assemblyIdentity = HeldIdentity(assembly, assemblyPath);
            }
            // Checked on the held files: after this, nothing broad can change them.
            if (IsBroadlyWritable(apphostPath, directory: false) || IsBroadlyWritable(assemblyPath, directory: false))
                throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.BroadlyWritable);

            var build = ReadBuild(assembly, assemblyPath)
                        ?? throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.BuildUnreadable);
            var selection = new WorkerExecutableSelection(root, apphostPath, assemblyPath, apphost, assembly,
                apphostIdentity, assemblyIdentity, build);
            apphost = null;
            assembly = null;
            return selection;
        }
        finally
        {
            apphost?.Dispose();
            assembly?.Dispose();
        }
    }

    /// <summary>
    /// The file name the launcher starts: the checked path on Windows (held against change), the held
    /// descriptor itself on Linux, so what runs is the file that was checked.
    /// </summary>
    internal string LaunchFileName
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return OperatingSystem.IsWindows()
                ? ApphostPath
                : $"/proc/self/fd/{_apphost.DangerousGetHandle().ToInt64()}";
        }
    }

    /// <summary>Whether the started process runs the selected apphost (checked before the gate).</summary>
    internal bool IsRunningImage(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var image = QueryImagePath(process);
                return image is not null && string.Equals(image, ApphostPath, StringComparison.OrdinalIgnoreCase);
            }
            return ApphostIdentity is { } expected
                   && WorkerFileIdentity.OfPath($"/proc/{process.Id}/exe", followLinks: true) == expected;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the started process mapped the selected assembly (checked after <c>hello</c>). On Windows
    /// the held handle already denies any replacement; on Linux the assembly the runtime mapped must
    /// be the very file captured, by device and inode.
    /// </summary>
    internal bool HasMappedAssembly(Process process)
    {
        if (OperatingSystem.IsWindows()) return true;
        if (AssemblyIdentity is not { } expected) return false;
        try
        {
            var device = expected.MapsDevice;
            var inode = expected.Inode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var suffix = "/" + Path.GetFileName(AssemblyPath);
            var found = false;
            foreach (var line in File.ReadLines($"/proc/{process.Id}/maps"))
            {
                var fields = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 6 && fields[5].Trim().EndsWith(suffix, StringComparison.Ordinal))
                {
                    // Every mapping of a file with the assembly's name must be the captured file.
                    if (fields[3] != device || fields[4] != inode) return false;
                    found = true;
                }
            }
            return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _apphost.Dispose();
        _assembly.Dispose();
    }

    private static string CanonicalRoot(string installationRoot)
    {
        if (string.IsNullOrWhiteSpace(installationRoot) || !Path.IsPathFullyQualified(installationRoot))
            throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.RootInvalid);
        string full;
        try
        {
            full = Path.GetFullPath(installationRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.RootInvalid);
        }
        var trimmed = Path.TrimEndingDirectorySeparator(installationRoot);
        // Canonical: no relative segments, no alternate separators, nothing for the OS to rewrite.
        if (!string.Equals(Path.TrimEndingDirectorySeparator(full), trimmed, StringComparison.Ordinal)
            || installationRoot.Contains('\0') || !Directory.Exists(full))
            throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.RootInvalid);
        return trimmed;
    }

    /// <summary>Neither the root nor any directory above it is a link or reparse point.</summary>
    private static void CheckNotLinked(string root)
    {
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.RootLinked);
        }
    }

    private static SafeFileHandle OpenHeld(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.Missing);
        if (info.LinkTarget is not null || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.Linked);
        try
        {
            // Read sharing only: while held, no one may open these files to write, rename or delete them.
            var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if ((File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                handle.Dispose();
                throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.Linked);
            }
            return handle;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.Missing);
        }
    }

    /// <summary>The held descriptor's identity, which must be what the path names without following links.</summary>
    private static UnixFileIdentity HeldIdentity(SafeFileHandle handle, string path)
    {
        var held = WorkerFileIdentity.OfHandle(handle);
        if (held is null || held != WorkerFileIdentity.OfPath(path, followLinks: false))
            throw new WorkerExecutableRefusedException(WorkerExecutableRefusals.Linked);
        return held.Value;
    }

    private static string? ReadBuild(SafeFileHandle assembly, string assemblyPath)
    {
        try
        {
            // Linux: read through the held descriptor, so the version comes from the file checked.
            var source = OperatingSystem.IsWindows()
                ? assemblyPath
                : $"/proc/self/fd/{assembly.DangerousGetHandle().ToInt64()}";
            var version = FileVersionInfo.GetVersionInfo(source).ProductVersion;
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException)
        {
            return null;
        }
    }

    private static bool IsBroadlyWritable(string path, bool directory)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return IsBroadlyWritableWindows(path, directory);
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unknown permissions are not trusted.
            return true;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsBroadlyWritableWindows(string path, bool directory)
    {
        var broad = new[]
        {
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
        };
        var writeRights = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
                          | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
                          | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;
        if (directory) writeRights |= FileSystemRights.DeleteSubdirectoriesAndFiles;
        FileSystemSecurity security = directory
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            // An inherit-only entry applies to children, not to this object.
            if ((rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
            if ((rule.FileSystemRights & writeRights) != 0 && broad.Contains(rule.IdentityReference))
                return true;
        }
        return false;
    }

    [SupportedOSPlatform("windows")]
    private static string? QueryImagePath(Process process)
    {
        var buffer = new StringBuilder(32768);
        var size = buffer.Capacity;
        return QueryFullProcessImageNameW(process.SafeHandle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder name, ref int size);
}
