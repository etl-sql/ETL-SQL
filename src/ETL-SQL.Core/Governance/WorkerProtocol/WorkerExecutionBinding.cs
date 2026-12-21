using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ETL_SQL.Common.WorkerConfiguration;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>
/// The v3 execution binding an assignment carries. The worker checks each field
/// against the bytes it consumes and against the launch marker, never against itself.
/// </summary>
public sealed record WorkerExecutionBinding
{
    /// <summary>The claims version the parent issued. The worker compares it with the marker's minimum only.</summary>
    public required int ClaimsVersion { get; init; }

    /// <summary>The dispatch mode. Only <see cref="WorkerExecutionBindings.ModeDispatch"/> exists: the cold worker is DD-only.</summary>
    public required string Mode { get; init; }

    /// <summary>The DD occurrence the attempt belongs to.</summary>
    public required string OccurrenceId { get; init; }

    /// <summary>SHA-256 over the canonical effective inputs (<see cref="WorkerExecutionInputs.Digest"/>).</summary>
    public required string InputsSha256 { get; init; }

    /// <summary>SHA-256 and length of the workspace policy bytes the worker consumes; both null for governed absence.</summary>
    public string? PolicySha256 { get; init; }
    public long? PolicyLength { get; init; }

    /// <summary>SHA-256 of the identity envelope bytes the worker consumes; null for an explicitly unscoped run without one.</summary>
    public string? EnvelopeSha256 { get; init; }

    /// <summary>
    /// SHA-256 and length of the serialized frozen enterprise policy view the assignment carries
    /// (<see cref="WorkerPolicyView"/>; PA P5 c3, dispatch policy-15 property 5); both null for a standalone assignment.
    /// </summary>
    public string? EnterprisePolicySha256 { get; init; }
    public long? EnterprisePolicyLength { get; init; }

    public bool PolicyGovernedAbsent => PolicySha256 is null;
    public bool EnterprisePolicyStandalone => EnterprisePolicySha256 is null;
    public bool EnvelopeUnscopedAbsent => EnvelopeSha256 is null;
}

public static class WorkerExecutionBindings
{
    /// <summary>The claims version this build issues and requires.</summary>
    public const int ClaimsVersion = 3;
    public const string ModeDispatch = "dd";
    public const string StatePresent = "present";
    public const string StateGovernedAbsent = "governed-absent";
    public const string StateUnscopedAbsent = "unscoped-absent";
    public const string StateStandalone = "standalone";

    /// <summary>Most characters in an occurrence id. Occurrence ids are opaque ASCII letters, digits, '-' and '_'.</summary>
    public const int MaximumOccurrenceIdLength = 128;

    public static bool IsValidOccurrenceId(string? value) =>
        value is { Length: > 0 and <= MaximumOccurrenceIdLength } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Lowercase hex SHA-256 of <paramref name="bytes"/>.</summary>
    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>Constant-time comparison of two lowercase hex digests.</summary>
    public static bool DigestEquals(string? left, string? right) =>
        left is not null && right is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));
}

/// <summary>
/// The canonical digests a v3 binding uses. Parent and worker compute them with this one function, over the values
/// the parent issued and the values the worker consumed, so any difference in what runs changes the digest.
/// </summary>
public static class WorkerExecutionInputs
{
    /// <summary>
    /// SHA-256 over the effective execution inputs: variables in order, the name and digest of
    /// each script the run may include (when there is one), the configuration
    /// projection, the policy status, the session id, the resume flag, the audit spool's capacity (PA P6 c2), and the
    /// job identity and dispatch state snapshot (durable dispatch C1), written as one canonical JSON object.
    /// </summary>
    public static string Digest(WorkerAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var body = WorkerProtocolJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("variables");
            foreach (var variable in assignment.Variables)
            {
                writer.WriteStartObject();
                writer.WriteString("name", variable.Name);
                writer.WriteString("value", variable.Value);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            if (assignment.Includes.Count > 0)
            {
                writer.WriteStartArray("includes");
                foreach (var include in assignment.Includes)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", include.CanonicalName);
                    writer.WriteString("sha256", include.Sha256);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WritePropertyName("configuration");
            WorkerConfigurationTransport.Write(writer, assignment.Configuration);
            writer.WriteString("policyStatus", assignment.PolicyStatus);
            writer.WriteString("sessionId", assignment.SessionId);
            writer.WriteBoolean("resume", assignment.Resume);
            writer.WriteNumber("auditMaxBytes", assignment.Audit.MaxBytes);
            writer.WriteNumber("auditMaxEvents", assignment.Audit.MaxEvents);
            if (assignment.JobId is null) writer.WriteNull("jobId"); else writer.WriteString("jobId", assignment.JobId);
            if (assignment.JobKind == WorkerJobKind.Report) writer.WriteString("jobKind", "report");
            WorkerAssignmentWriter.WriteState(writer, assignment.State);
            writer.WriteEndObject();
        });
        return WorkerExecutionBindings.Sha256(body);
    }

    /// <summary>
    /// SHA-256 of the job identity: the saved job's name and revision, or the ad-hoc identity. Carried in the launch
    /// marker as a digest so a job name never has to be escaped into an environment value.
    /// </summary>
    public static string JobIdentityDigest(
        string? jobName, long? jobRevision, bool adHoc, WorkerJobKind jobKind = WorkerJobKind.Script)
    {
        var text = adHoc && jobName is null
            ? "adhoc"
            : string.Create(CultureInfo.InvariantCulture,
                $"job\n{(adHoc ? "adhoc" : "saved")}\n{jobName}\n{(jobRevision is { } revision ? revision.ToString(CultureInfo.InvariantCulture) : "-")}");
        if (jobKind == WorkerJobKind.Report)
            text += "\nreport";
        return WorkerExecutionBindings.Sha256(Encoding.UTF8.GetBytes(text));
    }
}

/// <summary>
/// The launch marker the parent sets in the worker's creation environment:
/// the minimum claims version and the launch expectations. It is the only source of the claims minimum; tenant
/// input and the assignment never set it. Format: <c>3;claims-min=3;occurrence=…;attempt=…;assignment=…;job=…</c>.
/// </summary>
public sealed record WorkerLaunchMarker(int ClaimsMin, string OccurrenceId, Guid AttemptId, Guid AssignmentId, string JobSha256)
{
    private const string Prefix = "3";

    /// <summary>The marker for <paramref name="assignment"/>, as the parent sets it.</summary>
    public static WorkerLaunchMarker For(WorkerAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        return new(WorkerExecutionBindings.ClaimsVersion, assignment.Binding.OccurrenceId, assignment.AttemptId, assignment.AssignmentId,
            WorkerExecutionInputs.JobIdentityDigest(assignment.JobName, assignment.JobRevision, assignment.AdHoc, assignment.JobKind));
    }

    public string Format() => string.Create(CultureInfo.InvariantCulture,
        $"{Prefix};claims-min={ClaimsMin};occurrence={OccurrenceId};attempt={AttemptId:D};assignment={AssignmentId:D};job={JobSha256}");

    /// <summary>
    /// Parses the marker. A missing or malformed marker, or one whose claims minimum is below the version this build
    /// requires, refuses with <see cref="WorkerRejectionCode.LaunchMarker"/>.
    /// </summary>
    public static WorkerLaunchMarker Parse(string? value)
    {
        if (value is null || value.Length > 512) throw new WorkerProtocolException(WorkerRejectionCode.LaunchMarker);
        var parts = value.Split(';');
        if (parts.Length != 6 || parts[0] != Prefix) throw new WorkerProtocolException(WorkerRejectionCode.LaunchMarker);
        string Field(int index, string name) =>
            parts[index].StartsWith(name + "=", StringComparison.Ordinal)
                ? parts[index][(name.Length + 1)..]
                : throw new WorkerProtocolException(WorkerRejectionCode.LaunchMarker);

        var claimsText = Field(1, "claims-min");
        var occurrence = Field(2, "occurrence");
        var attemptText = Field(3, "attempt");
        var assignmentText = Field(4, "assignment");
        var job = Field(5, "job");
        if (claimsText.Length is < 1 or > 4 || !claimsText.All(char.IsAsciiDigit)
            || !int.TryParse(claimsText, NumberStyles.None, CultureInfo.InvariantCulture, out var claimsMin)
            || claimsMin < WorkerExecutionBindings.ClaimsVersion
            || !WorkerExecutionBindings.IsValidOccurrenceId(occurrence)
            || !Guid.TryParseExact(attemptText, "D", out var attempt) || attempt == Guid.Empty
            || !Guid.TryParseExact(assignmentText, "D", out var assignment) || assignment == Guid.Empty
            || !WorkerProtocolText.IsLowerHexSha256(job))
            throw new WorkerProtocolException(WorkerRejectionCode.LaunchMarker);
        return new(claimsMin, occurrence, attempt, assignment, job);
    }
}
