using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>
/// The worker's end of the control channel: the anonymous pipes its parent created for this one
/// process's standard input and standard output.
/// </summary>
/// <remarks>
/// <para><see cref="TakeOwnership"/> is the worker's first action, before configuration, logging,
/// policy or dependency injection. It moves both pipe ends to private <b>native</b> descriptors that
/// no child process can inherit, puts the null device on standard input and points standard output
/// at standard error, which the parent captures with a bound. Script output, and every process the
/// script starts, therefore never holds or writes the control channel.</para>
/// <para>Supported on Windows and Linux only. Any other platform refuses (policy, the design contract
/// AT-8): exclusive channel ownership is not established there.</para>
/// </remarks>
public sealed class WorkerControlChannel : IDisposable
{
    private WorkerControlChannel(Stream input, Stream output)
    {
        Input = input;
        Output = output;
    }

    /// <summary>Frames from the parent (the former standard input).</summary>
    public Stream Input { get; }

    /// <summary>Frames to the parent (the former standard output).</summary>
    public Stream Output { get; }

    public static bool IsSupportedPlatform => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    /// <summary>
    /// Takes the standard pipes as the private control channel. Throws
    /// <see cref="WorkerProtocolException"/> (<see cref="WorkerRejectionCode.Platform"/>) when the
    /// platform is unsupported or any native step fails; nothing is written to the channel then.
    /// </summary>
    public static WorkerControlChannel TakeOwnership()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return TakeOwnershipWindows();
            if (OperatingSystem.IsLinux()) return TakeOwnershipLinux();
            throw new WorkerProtocolException(WorkerRejectionCode.Platform);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A standard handle that is not a pipe: this process was not launched by a v2 parent.
            throw new WorkerProtocolException(WorkerRejectionCode.Platform);
        }
    }

    public void Dispose()
    {
        Input.Dispose();
        Output.Dispose();
    }

    // ── Windows ────────────────────────────────────────────────────────────────────────────────

    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint DuplicateSameAccess = 0x2;
    private const uint DuplicateCloseSource = 0x1;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareReadWrite = 0x3;
    private const uint OpenExisting = 3;

    private static WorkerControlChannel TakeOwnershipWindows()
    {
        var process = GetCurrentProcess();
        var stdin = GetStdHandle(StdInputHandle);
        var stdout = GetStdHandle(StdOutputHandle);
        var stderr = GetStdHandle(StdErrorHandle);
        if (IsInvalid(stdin) || IsInvalid(stdout))
            throw new WorkerProtocolException(WorkerRejectionCode.Platform);

        // Duplicate each pipe end as NOT inheritable and close the inheritable original, so no
        // process created later (with handle inheritance) receives either end.
        if (!DuplicateHandle(process, stdin, process, out var privateIn, 0, false, DuplicateSameAccess | DuplicateCloseSource)
            || !DuplicateHandle(process, stdout, process, out var privateOut, 0, false, DuplicateSameAccess | DuplicateCloseSource))
            throw new WorkerProtocolException(WorkerRejectionCode.Platform);

        // Standard input reads the null device; standard output is standard error. Both stay
        // inheritable so descendants still get usable standard handles.
        var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), InheritHandle = true };
        var nul = CreateFileW("NUL", GenericRead, FileShareReadWrite, ref security, OpenExisting, 0, IntPtr.Zero);
        if (IsInvalid(nul)
            || !SetStdHandle(StdInputHandle, nul)
            || !SetStdHandle(StdOutputHandle, IsInvalid(stderr) ? nul : stderr))
            throw new WorkerProtocolException(WorkerRejectionCode.Platform);

        RebindConsole();
        return new WorkerControlChannel(
            new AnonymousPipeClientStream(PipeDirection.In, new SafePipeHandle(privateIn, ownsHandle: true)),
            new AnonymousPipeClientStream(PipeDirection.Out, new SafePipeHandle(privateOut, ownsHandle: true)));
    }

    private static bool IsInvalid(IntPtr handle) => handle == IntPtr.Zero || handle == new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr hSourceProcessHandle, IntPtr hSourceHandle, IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle, uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwOptions);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        ref SecurityAttributes lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    // ── Linux ──────────────────────────────────────────────────────────────────────────────────

    private const int FDupFdCloexec = 1030;
    private const int ORdonly = 0;
    private const int OCloexec = 0x80000;
    private const int FirstPrivateDescriptor = 3;

    private static WorkerControlChannel TakeOwnershipLinux()
    {
        // Private copies at descriptors >= 3, close-on-exec: never inherited across exec.
        var privateIn = fcntl(0, FDupFdCloexec, FirstPrivateDescriptor);
        var privateOut = fcntl(1, FDupFdCloexec, FirstPrivateDescriptor);
        if (privateIn < 0 || privateOut < 0)
            throw new WorkerProtocolException(WorkerRejectionCode.Platform);

        // Descriptor 0 becomes /dev/null and descriptor 1 a copy of descriptor 2. dup2 closes the
        // previous pipe ends atomically, so the parent's pipes now exist only as the private copies.
        var devNull = open("/dev/null", ORdonly | OCloexec);
        if (devNull < 0 || dup2(devNull, 0) < 0 || dup2(2, 1) < 0)
            throw new WorkerProtocolException(WorkerRejectionCode.Platform);
        close(devNull);

        RebindConsole();
        return new WorkerControlChannel(
            new AnonymousPipeClientStream(PipeDirection.In, new SafePipeHandle((IntPtr)privateIn, ownsHandle: true)),
            new AnonymousPipeClientStream(PipeDirection.Out, new SafePipeHandle((IntPtr)privateOut, ownsHandle: true)));
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int cmd, int arg);

    [DllImport("libc", SetLastError = true)]
    private static extern int dup2(int oldfd, int newfd);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int open(string pathname, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    /// <summary>
    /// Managed console writers and readers bind lazily to the handles they first saw. Rebinding them
    /// explicitly makes every managed write to standard output go to standard error, and every
    /// managed read of standard input read nothing.
    /// </summary>
    private static void RebindConsole()
    {
        var error = new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(error);
        Console.SetIn(TextReader.Null);
    }
}
