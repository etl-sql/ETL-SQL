using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>A Linux file's identity: the device and inode a path or an open descriptor names.</summary>
public readonly record struct UnixFileIdentity(ulong Device, ulong Inode)
{
    /// <summary>The device as <c>/proc/&lt;pid&gt;/maps</c> prints it (<c>major:minor</c>, hex).</summary>
    public string MapsDevice
    {
        get
        {
            // glibc gnu_dev_major / gnu_dev_minor.
            var major = ((Device >> 8) & 0xfff) | ((Device >> 32) & ~0xfffUL);
            var minor = (Device & 0xff) | ((Device >> 12) & ~0xffUL);
            return $"{major:x2}:{minor:x2}";
        }
    }
}

/// <summary>An open Linux file's identity, <c>st_mode</c> and link count.</summary>
internal readonly record struct UnixFileStatus(UnixFileIdentity Identity, uint Mode, ulong Links)
{
    private const uint TypeMask = 0xF000;
    public bool IsRegularFile => (Mode & TypeMask) == 0x8000;
    public bool IsDirectory => (Mode & TypeMask) == 0x4000;
}

/// <summary>
/// File identity on Linux, read with <c>stat</c>, <c>lstat</c> and <c>fstat</c> (glibc 2.33 or
/// later, x64 or arm64, where <c>st_dev</c> and <c>st_ino</c> are the first two 64-bit fields).
/// Elsewhere <see cref="IsSupported"/> is false and callers that need an identity refuse.
/// </summary>
public static class WorkerFileIdentity
{
    private const int StatBufferBytes = 256;

    public static bool IsSupported =>
        OperatingSystem.IsLinux()
        && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    /// <summary>The identity of what <paramref name="path"/> names; null when it cannot be read.</summary>
    public static UnixFileIdentity? OfPath(string path, bool followLinks)
    {
        if (!IsSupported) return null;
        var buffer = new byte[StatBufferBytes];
        return (followLinks ? Stat(path, buffer) : LStat(path, buffer)) == 0 ? Read(buffer) : null;
    }

    /// <summary>The user id of the owner of <paramref name="path"/>, or of a link itself; null when it cannot be read.</summary>
    internal static uint? OwnerOf(string path)
    {
        if (!IsSupported) return null;
        var buffer = new byte[StatBufferBytes];
        // st_uid follows st_mode on x64, and st_nlink on arm64; see StatusOfHandle.
        return LStat(path, buffer) == 0
            ? BitConverter.ToUInt32(buffer, RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 28 : 24)
            : null;
    }

    /// <summary>The identity of an open file; null when it cannot be read.</summary>
    public static UnixFileIdentity? OfHandle(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!IsSupported) return null;
        var buffer = new byte[StatBufferBytes];
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            return FStat((int)handle.DangerousGetHandle(), buffer) == 0 ? Read(buffer) : null;
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }

    /// <summary>
    /// An open file's identity, type and link count; null when it cannot be read. The layout differs
    /// after the first two fields: x64 has a 64-bit <c>st_nlink</c> then <c>st_mode</c>, arm64 (the
    /// generic layout) a 32-bit <c>st_mode</c> then a 32-bit <c>st_nlink</c>.
    /// </summary>
    internal static UnixFileStatus? StatusOfHandle(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!IsSupported) return null;
        var buffer = new byte[StatBufferBytes];
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            if (FStat((int)handle.DangerousGetHandle(), buffer) != 0) return null;
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
        var x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        var mode = BitConverter.ToUInt32(buffer, x64 ? 24 : 16);
        var links = x64 ? BitConverter.ToUInt64(buffer, 16) : BitConverter.ToUInt32(buffer, 20);
        return new UnixFileStatus(Read(buffer), mode, links);
    }

    private static UnixFileIdentity Read(byte[] buffer) =>
        new(BitConverter.ToUInt64(buffer, 0), BitConverter.ToUInt64(buffer, 8));

    [DllImport("libc", EntryPoint = "stat", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Stat(string path, byte[] buffer);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int LStat(string path, byte[] buffer);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStat(int descriptor, byte[] buffer);
}
