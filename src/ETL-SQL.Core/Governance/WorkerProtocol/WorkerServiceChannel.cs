using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>
/// The service channel: how a running worker asks its parent for a named operation. It is a stream of its own, separate from the assignment channel, and its frames carry their own
/// correlation. One request is answered before the next is read.
/// </summary>
public static class WorkerServiceConstants
{
    public const string KindRequest = "service-request";
    public const string KindReply = "service-reply";

    /// <summary>Names the pipe of this launch's service channel. Set by the launcher alone; the worker removes it as it starts.</summary>
    public const string AddressEnvironmentName = "ETLSQL_WORKER_SERVICE_CHANNEL";

    public const int RequestMaximumBytes = 256 * 1024;
    public const int ReplyMaximumBytes = 1024 * 1024;

    public const int MaximumNameLength = 128;

    /// <summary>An operation name, operation id or code: letters, digits, '-', '_' and '.', so it is safe in a log or audit record.</summary>
    public static bool IsName(string? value) =>
        value is { Length: > 0 and <= MaximumNameLength }
        && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

/// <summary>How the parent answered.</summary>
public enum WorkerServiceStatus
{
    /// <summary>The operation ran and its outcome is recorded.</summary>
    Succeeded,
    /// <summary>The operation's own authorization said no; nothing was changed.</summary>
    Denied,
    /// <summary>The operation ran, reports that it failed, and its outcome is recorded.</summary>
    Failed,
    /// <summary>The parent did not start the operation.</summary>
    Refused,
    /// <summary>The operation may or may not have had its effect. It is never retried automatically.</summary>
    Unresolved,
}

/// <summary>
/// One request. It says which attempt is speaking and what it wants; it has no member for a tenant, a user or a job,
/// and a frame that adds one is malformed.
/// </summary>
public sealed record WorkerServiceRequestFrame(
    Guid AttemptId, Guid AssignmentId, long Sequence, string OperationId, string Operation, JsonElement Arguments)
{
    /// <summary>What an operation id is bound to: the name and the exact argument text.</summary>
    public string Sha256() =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Operation + "\n" + Arguments.GetRawText())));

    public byte[] Serialize() => WorkerProtocolJson.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("kind", WorkerServiceConstants.KindRequest);
        writer.WriteString("attemptId", AttemptId);
        writer.WriteString("assignmentId", AssignmentId);
        writer.WriteNumber("seq", Sequence);
        writer.WriteString("operationId", OperationId);
        writer.WriteString("operation", Operation);
        writer.WritePropertyName("arguments");
        Arguments.WriteTo(writer);
        writer.WriteEndObject();
    });

    public static WorkerServiceRequestFrame Parse(byte[] body)
    {
        using var document = WorkerProtocolJson.Parse(body);
        var root = document.RootElement;
        WorkerProtocolJson.RequireMembers(root, "kind", "attemptId", "assignmentId", "seq", "operationId", "operation", "arguments");
        if (WorkerProtocolJson.String(root, "kind", 32) != WorkerServiceConstants.KindRequest)
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        var operationId = WorkerProtocolJson.String(root, "operationId", WorkerServiceConstants.MaximumNameLength);
        var operation = WorkerProtocolJson.String(root, "operation", WorkerServiceConstants.MaximumNameLength);
        if (!WorkerServiceConstants.IsName(operationId) || !WorkerServiceConstants.IsName(operation))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        return new(WorkerProtocolJson.Guid(root, "attemptId"), WorkerProtocolJson.Guid(root, "assignmentId"),
            WorkerProtocolJson.Int64(root, "seq"), operationId, operation,
            WorkerProtocolJson.Member(root, "arguments", JsonValueKind.Object).Clone());
    }

    /// <summary>Without the arguments, which may hold a secret.</summary>
    public override string ToString() => $"{Operation} {OperationId} #{Sequence}";
}

/// <summary>The parent's answer to the request with the same sequence number.</summary>
public sealed record WorkerServiceReply(WorkerServiceStatus Status, string? Code, JsonElement? Result)
{
    public byte[] Serialize(Guid attemptId, Guid assignmentId, long sequence) => WorkerProtocolJson.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("kind", WorkerServiceConstants.KindReply);
        writer.WriteString("attemptId", attemptId);
        writer.WriteString("assignmentId", assignmentId);
        writer.WriteNumber("seq", sequence);
        writer.WriteString("status", Status.ToString());
        writer.WriteString("code", Code);
        writer.WritePropertyName("result");
        if (Result is { } result) result.WriteTo(writer);
        else writer.WriteNullValue();
        writer.WriteEndObject();
    });

    /// <summary>Parses the answer to exactly the request named by the other arguments; anything else is malformed.</summary>
    public static WorkerServiceReply Parse(byte[] body, Guid attemptId, Guid assignmentId, long sequence)
    {
        using var document = WorkerProtocolJson.Parse(body);
        var root = document.RootElement;
        WorkerProtocolJson.RequireMembers(root, "kind", "attemptId", "assignmentId", "seq", "status", "code", "result");
        var code = WorkerProtocolJson.NullableString(root, "code", WorkerServiceConstants.MaximumNameLength);
        var status = WorkerProtocolJson.String(root, "status", 16);
        var result = root.GetProperty("result");
        if (WorkerProtocolJson.String(root, "kind", 32) != WorkerServiceConstants.KindReply
            || WorkerProtocolJson.Guid(root, "attemptId") != attemptId
            || WorkerProtocolJson.Guid(root, "assignmentId") != assignmentId
            || WorkerProtocolJson.Int64(root, "seq") != sequence
            || !Enum.GetNames<WorkerServiceStatus>().Contains(status, StringComparer.Ordinal)
            || (code is not null && !WorkerServiceConstants.IsName(code))
            || result.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        return new(Enum.Parse<WorkerServiceStatus>(status), code, result.ValueKind == JsonValueKind.Null ? null : result.Clone());
    }

    /// <summary>Without the result, which may hold a secret.</summary>
    public override string ToString() => Code is null ? Status.ToString() : $"{Status} {Code}";
}

/// <summary>The service channel is closed or can no longer be trusted. An operation in flight may have had its effect.</summary>
public sealed class WorkerServiceChannelException(string message) : Exception(message);

/// <summary>
/// The worker's end. Calls from several threads are sent one at a time. The first lost, late or malformed reply closes
/// the client for good: a reply that arrives afterwards can never be taken for the answer to another call.
/// </summary>
public sealed class WorkerServiceClient(Stream input, Stream output, Guid attemptId, Guid assignmentId, TimeSpan replyTimeout) : IDisposable
{
    private const string Closed = "The parent's service channel is closed. An operation in progress may or may not have taken effect.";

    private readonly SemaphoreSlim _turn = new(1, 1);
    private long _sequence;
    private bool _broken;

    /// <exception cref="ArgumentException">The request itself cannot be sent. Nothing was sent and the channel is still usable.</exception>
    /// <exception cref="WorkerServiceChannelException">The channel is closed, or closed during this call.</exception>
    public async Task<WorkerServiceReply> CallAsync(string operation, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (!WorkerServiceConstants.IsName(operation)) throw new ArgumentException("The operation name is not valid.", nameof(operation));
        if (arguments.ValueKind != JsonValueKind.Object) throw new ArgumentException("The arguments must be an object.", nameof(arguments));

        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_broken) throw new WorkerServiceChannelException(Closed);
            var sequence = _sequence + 1;
            var body = Serialize(new(attemptId, assignmentId, sequence, Guid.NewGuid().ToString("N"), operation, arguments));
            _sequence = sequence;

            // From the first byte until a valid reply, any way out of here leaves the channel closed.
            _broken = true;
            var reply = await ExchangeAsync(body, sequence, cancellationToken).ConfigureAwait(false);
            _broken = false;
            return reply;
        }
        finally
        {
            _turn.Release();
        }
    }

    public void Dispose() => _turn.Dispose();

    private static byte[] Serialize(WorkerServiceRequestFrame frame)
    {
        byte[] body;
        try
        {
            body = frame.Serialize();
        }
        catch (InvalidOperationException)
        {
            throw new ArgumentException("The arguments are nested too deeply.", nameof(frame));
        }
        return body.Length <= WorkerServiceConstants.RequestMaximumBytes
            ? body
            : throw new ArgumentException("The arguments are too large.", nameof(frame));
    }

    private async Task<WorkerServiceReply> ExchangeAsync(byte[] body, long sequence, CancellationToken cancellationToken)
    {
        try
        {
            await WorkerFrameCodec.WriteAsync(output, body, WorkerServiceConstants.RequestMaximumBytes, cancellationToken)
                .WaitAsync(replyTimeout, cancellationToken).ConfigureAwait(false);
            var read = await WorkerFrameCodec.ReadAsync(input, WorkerServiceConstants.ReplyMaximumBytes, replyTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (read.Status == WorkerFrameReadStatus.Frame)
                return WorkerServiceReply.Parse(read.Body!, attemptId, assignmentId, sequence);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException or WorkerProtocolException)
        {
            throw new WorkerServiceChannelException(Closed);
        }
        throw new WorkerServiceChannelException(Closed);
    }
}
