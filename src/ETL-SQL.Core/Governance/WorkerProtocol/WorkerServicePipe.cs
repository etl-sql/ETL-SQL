using System;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>
/// The parent's end of one worker's service channel: a pipe with a random name, open to the current user only, that
/// serves nobody but the launched process.
/// </summary>
/// <remarks>
/// The operating system, not the peer, says which process is connected. That matters because the worker's own
/// descendants, and every other worker on the node, run as the same user. Windows and Linux only, like
/// <see cref="WorkerControlChannel"/>.
/// </remarks>
public sealed class WorkerServiceListener : IDisposable, IAsyncDisposable
{
    // With the default of none, a write completes only when the other side reads.
    private const int BufferBytes = 64 * 1024;

    private readonly NamedPipeServerStream _pipe;
    private int _connections;

    private WorkerServiceListener(string name)
    {
        _pipe = new NamedPipeServerStream(name, PipeDirection.InOut, maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, BufferBytes, BufferBytes);
        Address = string.Create(CultureInfo.InvariantCulture, $"{Environment.ProcessId}:{name}");
    }

    public static WorkerServiceListener Create() => new(WorkerServicePipe.NamePrefix + Guid.NewGuid().ToString("N"));

    /// <summary>What the worker needs: this process's id and the pipe's name.</summary>
    public string Address { get; }

    /// <summary>Connections made so far, refused ones included.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>
    /// Waits for <paramref name="workerProcessId"/> to connect. Any other process is disconnected without being read, and
    /// the wait goes on. The listener still owns the returned stream; disposing either closes the channel.
    /// </summary>
    public async Task<Stream> AcceptAsync(int workerProcessId, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await _pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _connections);
                if (WorkerServicePipe.PeerProcessId(_pipe, peerIsServer: false) == workerProcessId) return _pipe;
            }
            catch (IOException)
            {
                // The client was gone before it was accepted; disconnected below like any other that is not served.
                cancellationToken.ThrowIfCancellationRequested();
            }
            _pipe.Disconnect();
        }
    }

    public void Dispose() => _pipe.Dispose();

    public ValueTask DisposeAsync() => _pipe.DisposeAsync();
}

/// <summary>The worker's end of the service channel's pipe.</summary>
public static class WorkerServicePipe
{
    internal const string NamePrefix = "etlsql-svc-";
    private const string Unavailable = "The parent's service channel could not be opened.";

    /// <summary>Connects to the pipe the launcher named, and refuses it unless the launcher's process holds the other end.</summary>
    public static async Task<Stream> ConnectAsync(string address, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var separator = address.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0
            || !int.TryParse(address.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var parent)
            || !address.AsSpan(separator + 1).StartsWith(NamePrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(address.AsSpan(separator + 1 + NamePrefix.Length), "N", out _))
            throw new WorkerServiceChannelException(Unavailable);

        var pipe = new NamedPipeClientStream(".", address[(separator + 1)..], PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeout, cancellationToken).ConfigureAwait(false);
            if (PeerProcessId(pipe, peerIsServer: true) == parent) return pipe;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new WorkerServiceChannelException(Unavailable);
        }
        catch (OperationCanceledException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        await pipe.DisposeAsync().ConfigureAwait(false);
        throw new WorkerServiceChannelException(Unavailable);
    }

    /// <summary>The process at the other end as the operating system reports it, or -1 when it cannot say.</summary>
    internal static int PeerProcessId(PipeStream pipe, bool peerIsServer)
    {
        if (OperatingSystem.IsWindows())
        {
            uint id;
            var known = peerIsServer
                ? GetNamedPipeServerProcessId(pipe.SafePipeHandle, out id)
                : GetNamedPipeClientProcessId(pipe.SafePipeHandle, out id);
            return known ? (int)id : -1;
        }
        if (OperatingSystem.IsLinux())
        {
            // .NET pipes are Unix domain sockets here; the kernel recorded the peer when the connection was made.
            var length = Marshal.SizeOf<PeerCredentials>();
            return GetSocketOption(pipe.SafePipeHandle, SocketLevel, PeerCredentialsOption, out var peer, ref length) == 0 ? peer.ProcessId : -1;
        }
        return -1;
    }

    private const int SocketLevel = 1;
    private const int PeerCredentialsOption = 17;

    [StructLayout(LayoutKind.Sequential)]
    private struct PeerCredentials
    {
        public int ProcessId;
        public uint UserId;
        public uint GroupId;
    }

    [DllImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int GetSocketOption(SafePipeHandle socket, int level, int option, out PeerCredentials value, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
