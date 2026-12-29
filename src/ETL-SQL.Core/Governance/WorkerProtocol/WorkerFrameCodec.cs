using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>Outcome of reading one control-channel frame.</summary>
public enum WorkerFrameReadStatus
{
    Frame,
    /// <summary>The stream ended before the first byte of a length prefix.</summary>
    EndOfStream,
    /// <summary>The stream ended inside a length prefix or a body.</summary>
    Truncated,
    /// <summary>The length prefix is zero or above the limit for the expected frame kind.</summary>
    LengthRejected,
    TimedOut,
}

public readonly record struct WorkerFrameReadResult(WorkerFrameReadStatus Status, byte[]? Body);

/// <summary>What followed a frame that must be the last one on its stream.</summary>
public enum WorkerStreamEnd
{
    /// <summary>The stream ended cleanly with no further byte.</summary>
    EndOfStream,
    /// <summary>At least one more byte arrived.</summary>
    DataFollowed,
    /// <summary>Neither an end nor a byte arrived before the deadline.</summary>
    TimedOut,
    /// <summary>The read failed: the end is not confirmed.</summary>
    Failed,
}

/// <summary>
/// Control-channel framing: a 4-byte big-endian length followed by exactly that many bytes. The
/// length is checked against the caller's limit <b>before</b> the body is allocated, and every read
/// runs under a deadline. Frame contents are never logged or echoed.
/// </summary>
public static class WorkerFrameCodec
{
    public const int PrefixLength = 4;

    /// <remarks>
    /// The deadline does not rely on cancelling the read: a read on a synchronous pipe handle may not
    /// observe cancellation. On <see cref="WorkerFrameReadStatus.TimedOut"/> the read may still be
    /// pending, so the caller must end the peer (kill the process or dispose the stream), never read
    /// the stream again.
    /// </remarks>
    public static async Task<WorkerFrameReadResult> ReadAsync(
        Stream stream, int maximumLength, TimeSpan deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumLength);
        var read = ReadCoreAsync(stream, maximumLength, cancellationToken);
        return await WithDeadlineAsync(read, deadline, new WorkerFrameReadResult(WorkerFrameReadStatus.TimedOut, null), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<WorkerFrameReadResult> ReadCoreAsync(Stream stream, int maximumLength, CancellationToken cancellationToken)
    {
        try
        {
            var prefix = new byte[PrefixLength];
            var read = await ReadAtMostAsync(stream, prefix, cancellationToken).ConfigureAwait(false);
            if (read == 0) return new(WorkerFrameReadStatus.EndOfStream, null);
            if (read < PrefixLength) return new(WorkerFrameReadStatus.Truncated, null);

            var length = BinaryPrimitives.ReadUInt32BigEndian(prefix);
            if (length == 0 || length > (uint)maximumLength) return new(WorkerFrameReadStatus.LengthRejected, null);

            var body = new byte[length];
            read = await ReadAtMostAsync(stream, body, cancellationToken).ConfigureAwait(false);
            return read < body.Length
                ? new(WorkerFrameReadStatus.Truncated, null)
                : new(WorkerFrameReadStatus.Frame, body);
        }
        catch (IOException)
        {
            // A broken pipe mid-frame is a truncation; the caller decides what that means.
            return new(WorkerFrameReadStatus.Truncated, null);
        }
        catch (ObjectDisposedException)
        {
            return new(WorkerFrameReadStatus.Truncated, null);
        }
    }

    /// <summary>
    /// Waits for the end of the stream after a frame that must be the last one (same deadline rule
    /// as <see cref="ReadAsync"/>). Only <see cref="WorkerStreamEnd.EndOfStream"/> confirms the end: a
    /// read that fails is not a clean end, because what the peer meant to send is unknown.
    /// </summary>
    public static async Task<WorkerStreamEnd> ExpectEndOfStreamAsync(Stream stream, TimeSpan deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        async Task<WorkerStreamEnd> ProbeAsync()
        {
            try
            {
                var probe = new byte[1];
                return await stream.ReadAsync(probe, cancellationToken).ConfigureAwait(false) == 0
                    ? WorkerStreamEnd.EndOfStream
                    : WorkerStreamEnd.DataFollowed;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return WorkerStreamEnd.Failed;
            }
        }
        return await WithDeadlineAsync(ProbeAsync(), deadline, WorkerStreamEnd.TimedOut, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> WithDeadlineAsync<T>(Task<T> operation, TimeSpan deadline, T onTimeout, CancellationToken cancellationToken)
    {
        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(deadline, delayCancellation.Token);
        var winner = await Task.WhenAny(operation, delay).ConfigureAwait(false);
        if (winner == operation)
        {
            await delayCancellation.CancelAsync().ConfigureAwait(false);
            return await operation.ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        // The pending read is abandoned; observe its eventual fault so it is never unobserved.
        _ = operation.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return onTimeout;
    }

    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> body, int maximumLength, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (body.Length == 0 || body.Length > maximumLength)
            throw new ArgumentOutOfRangeException(nameof(body), "The frame is empty or exceeds its limit.");
        var frame = new byte[PrefixLength + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame.AsMemory(PrefixLength));
        // One write per frame so a reader never sees a prefix without the writer having tried the body.
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ReadAtMostAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}
