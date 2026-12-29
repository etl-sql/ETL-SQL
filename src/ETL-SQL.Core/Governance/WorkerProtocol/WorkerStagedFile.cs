using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>
/// Opens a file the parent staged in a run directory (AT-C4, contract), so that what is read is the
/// file the parent staged there and nothing it could be swapped for or aliased to. The directory is
/// opened without following a link at its last component; the file is opened by name inside that
/// directory without following a link and without blocking. It must be a regular file with exactly
/// one link, so a hard link to a file elsewhere, a FIFO, a device, a directory or a link is refused
/// before a byte is read. Every refusal is an <see cref="IOException"/> with fixed text.
/// </summary>
/// <remarks>
/// Linux anchors the name to the directory descriptor (<c>openat</c>). Windows opens the path with
/// <c>FILE_FLAG_OPEN_REPARSE_POINT</c> and then proves containment from the two handles: the
/// file's final path is the directory's final path plus the staged name. The directories above the
/// run directory are the parent's staging root, outside this check (see the design contract, AT-C4).
/// </remarks>
internal static class WorkerStagedFile
{
    public static SafeFileHandle Open(string path, bool consume)
    {
        var directory = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(name))
            throw Refused();
        if (OperatingSystem.IsWindows()) return Windows.Open(directory, name, path, consume);
        if (WorkerFileIdentity.IsSupported) return Linux.Open(directory, name, consume);
        throw Refused();
    }

    private static IOException Refused() => new("The staged file is missing or is not the run directory's own regular file.");

    private static class Linux
    {
        private const int ReadOnly = 0;
        private const int NoControllingTerminal = 0x100;
        private const int NonBlocking = 0x800;
        private const int CloseOnExec = 0x80000;
        private static bool X64 => RuntimeInformation.ProcessArchitecture == Architecture.X64;
        private static int Directory => X64 ? 0x10000 : 0x4000;
        private static int NoFollow => X64 ? 0x20000 : 0x8000;

        public static SafeFileHandle Open(string directory, string name, bool consume)
        {
            using var parent = new SafeFileHandle(OpenPath(directory, ReadOnly | Directory | NoFollow | CloseOnExec), ownsHandle: true);
            if (parent.IsInvalid || WorkerFileIdentity.StatusOfHandle(parent) is not { IsDirectory: true })
                throw Refused();

            // Never blocks: a FIFO or device opens at once and is refused by its type below.
            var handle = new SafeFileHandle(OpenAt(parent, name, ReadOnly | NonBlocking | NoFollow | CloseOnExec | NoControllingTerminal), ownsHandle: true);
            try
            {
                if (handle.IsInvalid || WorkerFileIdentity.StatusOfHandle(handle) is not { IsRegularFile: true, Links: 1 })
                    throw Refused();
                // Consumed whatever it holds: the name goes now, the open descriptor stays readable.
                if (consume) _ = UnlinkAt(parent, name);
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private static IntPtr OpenPath(string path, int flags) => Open(path, flags);

        private static IntPtr OpenAt(SafeFileHandle directory, string name, int flags)
        {
            var added = false;
            try
            {
                directory.DangerousAddRef(ref added);
                return OpenAtNative((int)directory.DangerousGetHandle(), name, flags);
            }
            finally
            {
                if (added) directory.DangerousRelease();
            }
        }

        private static int UnlinkAt(SafeFileHandle directory, string name)
        {
            var added = false;
            try
            {
                directory.DangerousAddRef(ref added);
                return UnlinkAtNative((int)directory.DangerousGetHandle(), name, 0);
            }
            finally
            {
                if (added) directory.DangerousRelease();
            }
        }

        // The return value is a descriptor or -1; an IntPtr keeps SafeFileHandle's invalid value (-1).
        [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern IntPtr Open(string path, int flags);

        [DllImport("libc", EntryPoint = "openat", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern IntPtr OpenAtNative(int directory, string name, int flags);

        [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern int UnlinkAtNative(int directory, string name, int flags);
    }

    private static class Windows
    {
        private const uint GenericRead = 0x80000000;
        private const uint Delete = 0x00010000;
        private const uint ReadAttributes = 0x80;
        private const uint ShareRead = 1;
        private const uint ShareAll = 7;
        private const uint ShareDelete = 4;
        private const uint OpenExisting = 3;
        private const uint BackupSemantics = 0x02000000;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint DeleteOnClose = 0x04000000;
        private const uint AttributeDirectory = 0x10;
        private const uint AttributeReparsePoint = 0x400;
        private const uint FileTypeDisk = 1;

        public static SafeFileHandle Open(string directory, string name, string path, bool consume)
        {
            using var parent = CreateFile(directory, ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            if (parent.IsInvalid || !GetFileInformationByHandle(parent, out var folder)
                || (folder.Attributes & AttributeDirectory) == 0 || (folder.Attributes & AttributeReparsePoint) != 0)
                throw Refused();

            var handle = CreateFile(path, GenericRead | (consume ? Delete : 0), ShareRead | (consume ? ShareDelete : 0), IntPtr.Zero,
                OpenExisting, OpenReparsePoint | (consume ? DeleteOnClose : 0), IntPtr.Zero);
            try
            {
                if (handle.IsInvalid || GetFileType(handle) != FileTypeDisk || !GetFileInformationByHandle(handle, out var file)
                    || (file.Attributes & (AttributeDirectory | AttributeReparsePoint)) != 0 || file.NumberOfLinks != 1
                    || file.VolumeSerialNumber != folder.VolumeSerialNumber)
                    throw Refused();
                // Contained: the file the handle names sits directly in the directory the other handle names, under the staged name.
                var filePath = FinalPath(handle);
                var folderPath = FinalPath(parent);
                if (filePath is null || folderPath is null
                    || !string.Equals(Path.GetDirectoryName(filePath), Path.TrimEndingDirectorySeparator(folderPath), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetFileName(filePath), name, StringComparison.OrdinalIgnoreCase))
                    throw Refused();
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private static string? FinalPath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(1024);
            var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0) return null;
            if (length >= buffer.Capacity)
            {
                buffer = new StringBuilder((int)length + 1);
                length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
                if (length == 0 || length >= buffer.Capacity) return null;
            }
            return buffer.ToString();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint Attributes;
            // Three FILETIMEs, each two 32-bit halves (4-byte aligned, unlike a 64-bit field).
            public uint CreationTimeLow;
            public uint CreationTimeHigh;
            public uint LastAccessTimeLow;
            public uint LastAccessTimeHigh;
            public uint LastWriteTimeLow;
            public uint LastWriteTimeHigh;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetFileType(SafeFileHandle handle);

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    }
}
