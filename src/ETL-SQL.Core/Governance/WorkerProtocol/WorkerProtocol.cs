using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>
/// Constants of the cold worker protocol:
/// the parent-created standard-input and standard-output pipes carry length-prefixed strict UTF-8
/// JSON frames; script output never does.
/// </summary>
public static class WorkerProtocolConstants
{
    /// <summary>
    /// The protocol version. Version 3 carries the execution binding; the cold worker is DD-only,
    /// so no earlier version is accepted.
    /// </summary>
    public const int ProtocolVersion = 3;

    /// <summary>The only command a protocol worker accepts; it takes no options.</summary>
    public const string WorkerCommand = "worker";

    /// <summary>
    /// Set by the parent on every worker it launches, to the launch marker (<see cref="WorkerLaunchMarker"/>). With
    /// this marker any command line other than exactly <see cref="WorkerCommand"/> refuses, so a protocol launch can
    /// never fall back to ordinary startup; the worker command refuses without a valid marker. Distinct from the R1
    /// marker, which still governs the v1 worker modes (policy).
    /// </summary>
    public const string ProtocolMarkerEnvironmentName = "ETLSQL_WORKER_PROTOCOL";

    /// <summary>Optional path where the worker durably records acceptance before starting effects.</summary>
    public const string AcceptanceMarkerPathEnvironmentName = "ETLSQL_WORKER_ACCEPTANCE_MARKER_PATH";
    public const string AcceptanceMarkerFileName = "accepted.marker";

    public const int HelloMaximumBytes = 1024;
    public const int AcceptedMaximumBytes = 1024;
    public const int RejectedMaximumBytes = 1024;
    public const int AssignmentMaximumBytes = 8 * 1024 * 1024;
    public const int ResultMaximumBytes = 16 * 1024 * 1024;

    /// <summary>JSON nesting limit for every frame.</summary>
    public const int MaximumDepth = 16;

    public const string PolicyStatusStandalone = "standalone";
    /// <summary>The assignment carries a frozen enterprise policy view (<see cref="WorkerPolicyView"/>).</summary>
    public const string PolicyStatusEnrolled = "enrolled";

    public const string KindHello = "hello";
    public const string KindAssignment = "assignment";
    public const string KindAccepted = "accepted";
    public const string KindRejected = "rejected";
    public const string KindResult = "result";

    public const string PhaseDeliveryPossible = "DeliveryPossible";
    public const string PhaseAccepted = "Accepted";

    /// <summary>Fixed one-line diagnostic for a marker launch that is not exactly <c>worker</c>.</summary>
    public const string DowngradeRefusedMessage =
        "ETL-SQL worker launch refused (W215): a protocol worker accepts only the worker command.";
}

/// <summary>
/// Fixed worker rejection codes (<c>W2nn</c>). A rejection never echoes a value, path or length.
/// </summary>
public enum WorkerRejectionCode
{
    /// <summary>The assignment frame was absent, truncated, oversized or late.</summary>
    Frame = 201,
    /// <summary>Invalid UTF-8, malformed or too-deep JSON, a duplicate or unknown member, or a wrong type.</summary>
    Syntax = 202,
    /// <summary>Wrong frame kind or protocol version.</summary>
    KindOrProtocol = 203,
    /// <summary>The configuration was built for another contract version.</summary>
    ContractVersion = 204,
    /// <summary>A count or length limit was exceeded.</summary>
    Limits = 205,
    /// <summary>Two variables name the same variable after normalization.</summary>
    DuplicateVariable = 206,
    /// <summary>The configuration failed revalidation against this build's contract.</summary>
    Configuration = 207,
    /// <summary>The assignment is not yet valid or has expired.</summary>
    Freshness = 208,
    /// <summary>Identity, tenant or job binding is missing, invalid or inconsistent.</summary>
    Identity = 209,
    /// <summary>The script could not be read once with the declared length and digest.</summary>
    Script = 210,
    /// <summary>Input arrived after the assignment frame.</summary>
    ExtraInput = 211,
    /// <summary>The assignment's policy state cannot be installed by this package (policy).</summary>
    PolicyUnsupported = 212,
    /// <summary>This platform cannot take exclusive ownership of the control channel.</summary>
    Platform = 213,
    /// <summary>Configuration or service construction failed before acceptance.</summary>
    Startup = 214,
    /// <summary>A protocol-marked launch with any command line other than exactly <c>worker</c>.</summary>
    CommandLine = 215,
    /// <summary>
    /// The run directory's workspace policy is unreadable, oversized or invalid, or a workspace policy
    /// exists above the run directory (policy).
    /// </summary>
    WorkspacePolicy = 216,
    /// <summary>The launch marker is missing, malformed, or asks for a claims version below this build's.</summary>
    LaunchMarker = 217,
    /// <summary>
    /// The execution binding does not hold: claims below the marker's minimum, an identifier that differs from the
    /// marker, or an inputs, policy or envelope digest that differs from what the worker consumed.
    /// </summary>
    Binding = 218,
}

/// <summary>A protocol input that must be refused; carries only the fixed code.</summary>
public sealed class WorkerProtocolException(WorkerRejectionCode code)
    : Exception($"Worker protocol input refused (W{(int)code}).")
{
    public WorkerRejectionCode Code { get; } = code;

    public static string Format(WorkerRejectionCode code) => $"W{(int)code}";
}

/// <summary>
/// Strict reading for protocol frames: valid UTF-8 without a byte order mark, no comments or trailing
/// commas, depth at most <see cref="WorkerProtocolConstants.MaximumDepth"/>, no duplicate property
/// names, every string decodable, and exactly the members of the frame's schema.
/// </summary>
/// <remarks>
/// Every way a frame can be malformed ends in <see cref="WorkerProtocolException"/>: absent, extra,
/// mistyped and undecodable members are all found here, so a reader never meets a missing property
/// or an undecodable string later, outside the fixed-code rejection path.
/// </remarks>
public static class WorkerProtocolJson
{
    private static readonly JsonDocumentOptions Options = new()
    {
        MaxDepth = WorkerProtocolConstants.MaximumDepth,
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    public static JsonDocument Parse(byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        if (!System.Text.Unicode.Utf8.IsValid(body))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        try
        {
            var document = JsonDocument.Parse(body, Options);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !IsDecodable(document.RootElement))
            {
                document.Dispose();
                throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
            }
            return document;
        }
        // The duplicate-name check decodes every property name while parsing, so an undecodable
        // name surfaces as InvalidOperationException rather than JsonException.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        }
    }

    /// <summary>
    /// <paramref name="element"/> is an object with exactly the members <paramref name="members"/>:
    /// each present (a nullable member is present as JSON <c>null</c>) and nothing else.
    /// </summary>
    public static void RequireMembers(JsonElement element, params string[] members)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        var count = 0;
        foreach (var property in element.EnumerateObject())
        {
            if (!members.Contains(property.Name, StringComparer.Ordinal))
                throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
            count++;
        }
        // Duplicates are refused by the parser, so equal counts mean every member is present.
        if (count != members.Length)
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
    }

    /// <summary>
    /// Every string value and property name decodes to UTF-16. Valid UTF-8 can still carry an
    /// escaped lone surrogate, which cannot be read as a string.
    /// </summary>
    private static bool IsDecodable(JsonElement element)
    {
        try
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        _ = property.Name;
                        if (!IsDecodable(property.Value)) return false;
                    }
                    return true;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        if (!IsDecodable(item)) return false;
                    }
                    return true;
                case JsonValueKind.String:
                    _ = element.GetString();
                    return true;
                default:
                    return true;
            }
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static JsonElement Member(JsonElement element, string name, JsonValueKind kind)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != kind)
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        return value;
    }

    public static string String(JsonElement element, string name, int maximumLength)
    {
        var value = Member(element, name, JsonValueKind.String).GetString()!;
        if (value.Length > maximumLength)
            throw new WorkerProtocolException(WorkerRejectionCode.Limits);
        return value;
    }

    /// <summary>A string member that may be JSON <c>null</c>; it must be present either way.</summary>
    public static string? NullableString(JsonElement element, string name, int maximumLength)
    {
        if (!element.TryGetProperty(name, out var value))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String)
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        var text = value.GetString()!;
        if (text.Length > maximumLength)
            throw new WorkerProtocolException(WorkerRejectionCode.Limits);
        return text;
    }

    public static bool Bool(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        return value.GetBoolean();
    }

    public static long Int64(JsonElement element, string name)
    {
        var value = Member(element, name, JsonValueKind.Number);
        // Integers only, in their plain spelling: no fraction or exponent.
        var raw = value.GetRawText();
        if (raw.Any(c => c is '.' or 'e' or 'E') || !value.TryGetInt64(out var number))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        return number;
    }

    /// <summary>An integer member that may be JSON <c>null</c>; it must be present either way.</summary>
    public static long? NullableInt64(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        return value.ValueKind == JsonValueKind.Null ? null : Int64(element, name);
    }

    public static Guid Guid(JsonElement element, string name)
    {
        var text = String(element, name, 36);
        if (!System.Guid.TryParseExact(text, "D", out var id) || id == System.Guid.Empty
            || !string.Equals(id.ToString("D"), text, StringComparison.Ordinal))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        return id;
    }

    public static DateTimeOffset Timestamp(JsonElement element, string name)
    {
        var text = String(element, name, 40);
        if (!DateTimeOffset.TryParseExact(text, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var value) || value.Offset != TimeSpan.Zero)
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        return value;
    }

    public static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    public static byte[] Write(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = WorkerProtocolConstants.MaximumDepth }))
            write(writer);
        return buffer.ToArray();
    }
}

/// <summary>
/// The tuple every worker frame after the assignment carries. A frame whose
/// tuple does not match the parent's attempt is not a rejection: it makes the outcome uncertain.
/// </summary>
public readonly record struct WorkerFrameCorrelation(Guid AttemptId, Guid AssignmentId, string Phase, long Sequence);

/// <summary>The worker's first frame.</summary>
public sealed record WorkerHelloFrame(int Protocol, string Build)
{
    public byte[] Serialize() => WorkerProtocolJson.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("kind", WorkerProtocolConstants.KindHello);
        writer.WriteNumber("protocol", Protocol);
        writer.WriteString("build", Build);
        writer.WriteEndObject();
    });

    public static WorkerHelloFrame Parse(byte[] body)
    {
        using var document = WorkerProtocolJson.Parse(body);
        var root = document.RootElement;
        WorkerProtocolJson.RequireMembers(root, "kind", "protocol", "build");
        if (WorkerProtocolJson.String(root, "kind", 16) != WorkerProtocolConstants.KindHello)
            throw new WorkerProtocolException(WorkerRejectionCode.KindOrProtocol);
        var protocol = WorkerProtocolJson.Int64(root, "protocol");
        return new WorkerHelloFrame(protocol is > 0 and <= int.MaxValue ? (int)protocol : 0,
            WorkerProtocolJson.String(root, "build", 256));
    }
}

/// <summary>
/// <c>accepted</c>, <c>rejected</c> and <c>result</c>: what the worker reports after the assignment.
/// A <c>rejected</c> frame written before the assignment could be read carries no correlation.
/// </summary>
public sealed record WorkerReportFrame(
    string Kind,
    WorkerFrameCorrelation? Correlation,
    string? RejectionCode = null,
    int? ExitCode = null,
    string? EnvelopeJson = null,
    WorkerAuditReport? Audit = null,
    WorkerJobStateDelta? State = null)
{
    public static WorkerReportFrame Accepted(Guid attemptId, Guid assignmentId) =>
        new(WorkerProtocolConstants.KindAccepted,
            new(attemptId, assignmentId, WorkerProtocolConstants.PhaseAccepted, 1));

    public static WorkerReportFrame Rejected(WorkerRejectionCode code, Guid? attemptId, Guid? assignmentId) =>
        new(WorkerProtocolConstants.KindRejected,
            attemptId is { } attempt && assignmentId is { } assignment
                ? new(attempt, assignment, WorkerProtocolConstants.PhaseDeliveryPossible, 1)
                : null,
            WorkerProtocolException.Format(code));

    /// <summary>
    /// The <c>result</c> frame. <paramref name="audit"/> is the worker's own report on its audit spool (PA P6 c2); there
    /// is no default, so a result never claims a clean spool by omission. <paramref name="state"/> is the run's job-state
    /// delta (durable dispatch C3), or null for a run with no orchestration state; the member is always present.
    /// </summary>
    public static WorkerReportFrame Result(Guid attemptId, Guid assignmentId, int exitCode, string? envelopeJson, WorkerAuditReport audit,
        WorkerJobStateDelta? state = null)
    {
        ArgumentNullException.ThrowIfNull(audit);
        return new(WorkerProtocolConstants.KindResult,
            new(attemptId, assignmentId, WorkerProtocolConstants.PhaseAccepted, 2),
            ExitCode: exitCode, EnvelopeJson: envelopeJson, Audit: audit, State: state);
    }

    public int MaximumBytes => Kind switch
    {
        WorkerProtocolConstants.KindAccepted => WorkerProtocolConstants.AcceptedMaximumBytes,
        WorkerProtocolConstants.KindRejected => WorkerProtocolConstants.RejectedMaximumBytes,
        _ => WorkerProtocolConstants.ResultMaximumBytes,
    };

    public byte[] Serialize() => WorkerProtocolJson.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("kind", Kind);
        if (Correlation is { } correlation)
        {
            writer.WriteString("attemptId", correlation.AttemptId.ToString("D"));
            writer.WriteString("assignmentId", correlation.AssignmentId.ToString("D"));
            writer.WriteString("phase", correlation.Phase);
            writer.WriteNumber("seq", correlation.Sequence);
        }
        else
        {
            writer.WriteNull("attemptId");
            writer.WriteNull("assignmentId");
            writer.WriteNull("phase");
            writer.WriteNull("seq");
        }
        if (Kind == WorkerProtocolConstants.KindRejected)
            writer.WriteString("code", RejectionCode);
        if (Kind == WorkerProtocolConstants.KindResult)
        {
            writer.WriteNumber("exitCode", ExitCode ?? 1);
            writer.WritePropertyName("envelope");
            if (EnvelopeJson is null)
                writer.WriteNullValue();
            else
            {
                using var envelope = JsonDocument.Parse(EnvelopeJson);
                envelope.RootElement.WriteTo(writer);
            }
            var audit = Audit ?? throw new InvalidOperationException("A result frame needs the worker's audit report.");
            writer.WriteStartObject("audit");
            writer.WriteBoolean("fault", audit.Fault);
            writer.WriteNumber("dropped", audit.Dropped);
            writer.WriteEndObject();
            WriteDelta(writer, State);
        }
        writer.WriteEndObject();
    });

    /// <summary>
    /// Parses a report frame strictly. Throws <see cref="WorkerProtocolException"/> for anything
    /// malformed; the parent treats that as an uncertain outcome, never as a rejection.
    /// </summary>
    public static WorkerReportFrame Parse(byte[] body)
    {
        using var document = WorkerProtocolJson.Parse(body);
        var root = document.RootElement;
        var kind = WorkerProtocolJson.String(root, "kind", 16);
        switch (kind)
        {
            case WorkerProtocolConstants.KindAccepted:
                WorkerProtocolJson.RequireMembers(root, "kind", "attemptId", "assignmentId", "phase", "seq");
                return new(kind, ReadCorrelation(root));
            case WorkerProtocolConstants.KindRejected:
                WorkerProtocolJson.RequireMembers(root, "kind", "attemptId", "assignmentId", "phase", "seq", "code");
                var code = WorkerProtocolJson.String(root, "code", 8);
                if (!IsRejectionCode(code))
                    throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
                return new(kind, root.GetProperty("attemptId").ValueKind == JsonValueKind.Null ? ReadNullCorrelation(root) : ReadCorrelation(root), code);
            case WorkerProtocolConstants.KindResult:
                WorkerProtocolJson.RequireMembers(root, "kind", "attemptId", "assignmentId", "phase", "seq", "exitCode", "envelope", "audit", "state");
                var exit = WorkerProtocolJson.Int64(root, "exitCode");
                if (exit is < int.MinValue or > int.MaxValue)
                    throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
                var envelope = root.GetProperty("envelope");
                if (envelope.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
                    throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
                var auditMember = WorkerProtocolJson.Member(root, "audit", JsonValueKind.Object);
                WorkerProtocolJson.RequireMembers(auditMember, "fault", "dropped");
                var audit = new WorkerAuditReport(WorkerProtocolJson.Bool(auditMember, "fault"), WorkerProtocolJson.Int64(auditMember, "dropped"));
                if (!audit.IsConsistent)
                    throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
                var state = ReadDelta(root);
                return new(kind, ReadCorrelation(root), ExitCode: (int)exit,
                    EnvelopeJson: envelope.ValueKind == JsonValueKind.Null ? null : envelope.GetRawText(), Audit: audit, State: state);
            default:
                throw new WorkerProtocolException(WorkerRejectionCode.KindOrProtocol);
        }
    }

    internal static void WriteDelta(Utf8JsonWriter writer, WorkerJobStateDelta? delta)
    {
        if (delta is null)
        {
            writer.WriteNull("state");
            return;
        }
        writer.WriteStartObject("state");
        writer.WriteNumber("baseRevision", delta.BaseRevision);
        writer.WriteStartArray("set");
        foreach (var entry in delta.Set)
        {
            writer.WriteStartObject();
            writer.WriteString("key", entry.Key);
            writer.WriteString("value", entry.Value);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteStartArray("remove");
        foreach (var key in delta.Remove)
            writer.WriteStringValue(key);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>The result's <c>state</c> member: null, or a canonical delta. Malformed is syntax; oversized is a limit.</summary>
    internal static WorkerJobStateDelta? ReadDelta(JsonElement root)
    {
        var member = root.GetProperty("state");
        if (member.ValueKind == JsonValueKind.Null) return null;
        if (member.ValueKind != JsonValueKind.Object)
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        WorkerProtocolJson.RequireMembers(member, "baseRevision", "set", "remove");
        var baseRevision = WorkerProtocolJson.Int64(member, "baseRevision");
        var setArray = WorkerProtocolJson.Member(member, "set", JsonValueKind.Array);
        var removeArray = WorkerProtocolJson.Member(member, "remove", JsonValueKind.Array);
        if (setArray.GetArrayLength() + removeArray.GetArrayLength() > WorkerJobState.MaximumEntries)
            throw new WorkerProtocolException(WorkerRejectionCode.Limits);
        var set = new List<WorkerJobStateEntry>();
        foreach (var item in setArray.EnumerateArray())
        {
            WorkerProtocolJson.RequireMembers(item, "key", "value");
            set.Add(new WorkerJobStateEntry(
                WorkerProtocolJson.String(item, "key", WorkerJobState.MaximumKeyLength),
                WorkerProtocolJson.String(item, "value", (int)WorkerJobState.MaximumBytes)));
        }
        var remove = new List<string>();
        foreach (var item in removeArray.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
            var key = item.GetString()!;
            if (key.Length > WorkerJobState.MaximumKeyLength)
                throw new WorkerProtocolException(WorkerRejectionCode.Limits);
            remove.Add(key);
        }
        return WorkerJobStateDelta.FromCanonical(baseRevision, set, remove) ?? throw new WorkerProtocolException(
            WorkerJobStateDelta.Size(set, remove) > WorkerJobState.MaximumBytes ? WorkerRejectionCode.Limits : WorkerRejectionCode.Syntax);
    }

    private static bool IsRejectionCode(string code) =>
        code.Length == 4 && code[0] == 'W' && int.TryParse(code.AsSpan(1), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var number) && Enum.IsDefined((WorkerRejectionCode)number);

    private static WorkerFrameCorrelation ReadCorrelation(JsonElement root)
    {
        var phase = WorkerProtocolJson.String(root, "phase", 32);
        var seq = WorkerProtocolJson.Int64(root, "seq");
        return new(WorkerProtocolJson.Guid(root, "attemptId"), WorkerProtocolJson.Guid(root, "assignmentId"), phase, seq);
    }

    private static WorkerFrameCorrelation? ReadNullCorrelation(JsonElement root)
    {
        foreach (var name in new[] { "attemptId", "assignmentId", "phase", "seq" })
        {
            if (root.GetProperty(name).ValueKind != JsonValueKind.Null)
                throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        }
        return null;
    }
}

/// <summary>Small helpers shared by the parent and the worker.</summary>
public static class WorkerProtocolText
{
    public static bool IsLowerHexSha256(string value) =>
        value.Length == 64 && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static IEnumerable<string> RejectionCodes() =>
        Enum.GetValues<WorkerRejectionCode>().Select(WorkerProtocolException.Format);
}
