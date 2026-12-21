using System;
using System.IO;
using System.Text.Json;
using ETL_SQL.Core.Governance.WorkerProtocol;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// v3 execution-binding fixtures for the AT protocol suites. The legacy suites drive the worker with
/// frames they build or mutate themselves; they get the launch marker the parent would set for the frame's own
/// identifiers, so each case still fails (or passes) on the check it was written for. Binding cases build their
/// markers explicitly from the issued assignment instead.
/// </summary>
internal static class WorkerTestBindings
{
    public const string OccurrenceId = "occ-synthetic-1";

    /// <summary>
    /// The bytes the parent binds for an envelope path: the envelope the test wrote there, or, when the test never
    /// writes one, placeholder bytes. The worker then refuses on the envelope itself (W209), as before v3.
    /// </summary>
    public static byte[]? EnvelopeBytesAt(string? path) =>
        path is null ? null : File.Exists(path) ? File.ReadAllBytes(path) : System.Text.Encoding.UTF8.GetBytes("unwritten-envelope");

    /// <summary>A structurally valid binding for frames built by hand (reader and writer cases).</summary>
    public static WorkerExecutionBinding Placeholder(bool envelopePresent) => new()
    {
        ClaimsVersion = WorkerExecutionBindings.ClaimsVersion,
        Mode = WorkerExecutionBindings.ModeDispatch,
        OccurrenceId = OccurrenceId,
        InputsSha256 = new string('0', 64),
        EnvelopeSha256 = envelopePresent ? new string('e', 64) : null,
    };

    /// <summary>
    /// The marker for an assignment body or a length-prefixed frame, from its own identifiers; for input too broken to
    /// carry them, a well-formed marker for no assignment (the worker then refuses the frame itself, as before).
    /// </summary>
    public static string MarkerForBody(byte[] body) =>
        TryMarker(body)
        ?? (body.Length > WorkerFrameCodec.PrefixLength ? TryMarker(body[WorkerFrameCodec.PrefixLength..]) : null)
        ?? new WorkerLaunchMarker(WorkerExecutionBindings.ClaimsVersion, OccurrenceId, Guid.NewGuid(), Guid.NewGuid(), new string('0', 64)).Format();

    /// <summary>The marker from a bare assignment body; null when it does not parse.</summary>
    private static string? TryMarker(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var attempt = root.GetProperty("attempt");
            var jobName = attempt.TryGetProperty("jobName", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
            long? revision = attempt.TryGetProperty("jobRevision", out var rev) && rev.ValueKind == JsonValueKind.Number ? rev.GetInt64() : null;
            var adHoc = attempt.TryGetProperty("adHoc", out var ad) && ad.ValueKind == JsonValueKind.True;
            var occurrence = root.TryGetProperty("binding", out var binding) && binding.TryGetProperty("occurrenceId", out var occ)
                             && occ.ValueKind == JsonValueKind.String && WorkerExecutionBindings.IsValidOccurrenceId(occ.GetString())
                ? occ.GetString()!
                : OccurrenceId;
            return new WorkerLaunchMarker(WorkerExecutionBindings.ClaimsVersion, occurrence,
                Guid.Parse(root.GetProperty("attemptId").GetString()!), Guid.Parse(root.GetProperty("assignmentId").GetString()!),
                WorkerExecutionInputs.JobIdentityDigest(jobName, revision, adHoc)).Format();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException
                                       or ArgumentException or System.Collections.Generic.KeyNotFoundException)
        {
            return null;
        }
    }
}
