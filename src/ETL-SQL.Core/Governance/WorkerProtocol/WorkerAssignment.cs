using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Execution.Effects;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>Distinguishes an ordinary script assignment from an authorized empty-script report job.</summary>
public enum WorkerJobKind
{
    Script = 0,
    Report = 1
}

/// <summary>One run variable, in the v1 <c>@name</c> form.</summary>
public sealed record WorkerAssignmentVariable(string Name, string Value);

/// <summary>
/// The single assignment frame of a cold v3 worker. Everything the worker needs arrives here; nothing comes from its argv,
/// environment or configuration files. Built by the parent; on the worker side it exists only after
/// <see cref="WorkerAssignmentReader.Read"/> has revalidated it.
/// </summary>
public sealed record WorkerAssignment
{
    public required Guid AssignmentId { get; init; }
    public required Guid AttemptId { get; init; }

    /// <summary>The saved job's name, or null for an ad-hoc run.</summary>
    public string? JobName { get; init; }

    /// <summary>
    /// The saved job's revision as the parent issued it, or null. The member is required in the frame
    /// (present, possibly null) and must be non-negative when set. That is all the protocol checks:
    /// neither the reader nor the worker verifies it against any store, so it is correlation, not
    /// revision authority.
    /// </summary>
    public long? JobRevision { get; init; }

    /// <summary>
    /// The job's canonical identity (<see cref="WorkerJobIds"/>), independent of its name, or null for an ad-hoc run
    /// with no orchestration state (durable dispatch C1; the design contract).
    /// </summary>
    public string? JobId { get; init; }

    /// <summary>
    /// The job's committed state as of dispatch and its base revision, or null when the run has no orchestration state.
    /// Requires <see cref="JobId"/>. Bound by the inputs digest.
    /// </summary>
    public WorkerJobState? State { get; init; }

    public required int AttemptNumber { get; init; }
    public required bool AdHoc { get; init; }
    public WorkerJobKind JobKind { get; init; } = WorkerJobKind.Script;

    public required string TenantPartition { get; init; }
    public string? TenantId { get; init; }
    public required bool ExplicitlyUnscoped { get; init; }

    public required string ScriptPath { get; init; }
    public required string ScriptSha256 { get; init; }
    public required long ScriptLength { get; init; }

    public string? EnvelopePath { get; init; }
    public string? IdentityKey { get; init; }

    public IReadOnlyList<WorkerAssignmentVariable> Variables { get; init; } = [];

    /// <summary>
    /// The scripts this run may include, with the texts admission captured, in canonical order. The worker runs these
    /// texts and no others, so an empty list means that the run includes nothing.
    /// </summary>
    public IReadOnlyList<BoundArtifact> Includes { get; init; } = [];
    public required WorkerConfigurationProjection Configuration { get; init; }
    public required string PolicyStatus { get; init; }

    /// <summary>
    /// The serialized frozen enterprise policy view (<see cref="WorkerPolicyView"/>) when <see cref="PolicyStatus"/> is
    /// enrolled; null when standalone. These are the exact bytes the binding digests and the worker parses.
    /// </summary>
    public byte[]? PolicyView { get; init; }

    public required string SessionId { get; init; }
    public required bool Resume { get; init; }

    /// <summary>The per-run audit spool's capacity; bound by the inputs digest.</summary>
    public WorkerAuditCapacity Audit { get; init; } = WorkerAuditCapacity.Default;

    public required DateTimeOffset IssuedAt { get; init; }
    public required DateTimeOffset NotAfter { get; init; }

    /// <summary>The v3 execution binding.</summary>
    public required WorkerExecutionBinding Binding { get; init; }
}

/// <summary>Writes an assignment frame (parent side).</summary>
public static class WorkerAssignmentWriter
{
    public static byte[] Serialize(WorkerAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var body = WorkerProtocolJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("kind", WorkerProtocolConstants.KindAssignment);
            writer.WriteNumber("protocol", WorkerProtocolConstants.ProtocolVersion);
            writer.WriteString("assignmentId", assignment.AssignmentId.ToString("D"));
            writer.WriteString("attemptId", assignment.AttemptId.ToString("D"));

            writer.WriteStartObject("attempt");
            if (assignment.JobName is null) writer.WriteNull("jobName"); else writer.WriteString("jobName", assignment.JobName);
            if (assignment.JobRevision is { } revision) writer.WriteNumber("jobRevision", revision); else writer.WriteNull("jobRevision");
            if (assignment.JobId is null) writer.WriteNull("jobId"); else writer.WriteString("jobId", assignment.JobId);
            writer.WriteNumber("attemptNumber", assignment.AttemptNumber);
            writer.WriteBoolean("adHoc", assignment.AdHoc);
            // Omitted for Script so existing assignments remain byte-for-byte identical.
            if (assignment.JobKind == WorkerJobKind.Report)
                writer.WriteString("jobKind", "report");
            writer.WriteEndObject();

            writer.WriteStartObject("tenant");
            writer.WriteString("partition", assignment.TenantPartition);
            if (assignment.TenantId is null) writer.WriteNull("tenantId"); else writer.WriteString("tenantId", assignment.TenantId);
            writer.WriteBoolean("explicitlyUnscoped", assignment.ExplicitlyUnscoped);
            writer.WriteEndObject();

            writer.WriteStartObject("script");
            writer.WriteString("path", assignment.ScriptPath);
            writer.WriteString("sha256", assignment.ScriptSha256);
            writer.WriteNumber("length", assignment.ScriptLength);
            if (assignment.Includes.Count > 0)
            {
                writer.WriteStartArray("includes");
                foreach (var include in assignment.Includes)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", include.CanonicalName);
                    writer.WriteString("sha256", include.Sha256);
                    writer.WriteString("text", include.Text);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();

            writer.WriteStartObject("identity");
            if (assignment.EnvelopePath is null) writer.WriteNull("envelopePath"); else writer.WriteString("envelopePath", assignment.EnvelopePath);
            if (assignment.IdentityKey is null) writer.WriteNull("identityKey"); else writer.WriteString("identityKey", assignment.IdentityKey);
            writer.WriteEndObject();

            writer.WriteStartArray("variables");
            foreach (var variable in assignment.Variables)
            {
                writer.WriteStartObject();
                writer.WriteString("name", variable.Name);
                writer.WriteString("value", variable.Value);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WritePropertyName("configuration");
            WorkerConfigurationTransport.Write(writer, assignment.Configuration);

            writer.WriteStartObject("policy");
            writer.WriteString("status", assignment.PolicyStatus);
            if (assignment.PolicyView is { } view)
                writer.WriteBase64String("view", view);
            writer.WriteEndObject();

            writer.WriteStartObject("session");
            writer.WriteString("id", assignment.SessionId);
            writer.WriteBoolean("resume", assignment.Resume);
            writer.WriteEndObject();

            writer.WriteStartObject("audit");
            writer.WriteNumber("maxBytes", assignment.Audit.MaxBytes);
            writer.WriteNumber("maxEvents", assignment.Audit.MaxEvents);
            writer.WriteEndObject();

            WriteState(writer, assignment.State);

            writer.WriteString("issuedAt", WorkerProtocolJson.FormatTimestamp(assignment.IssuedAt));
            writer.WriteString("notAfter", WorkerProtocolJson.FormatTimestamp(assignment.NotAfter));

            var binding = assignment.Binding;
            writer.WriteStartObject("binding");
            writer.WriteNumber("claimsVersion", binding.ClaimsVersion);
            writer.WriteString("mode", binding.Mode);
            writer.WriteString("occurrenceId", binding.OccurrenceId);
            writer.WriteString("inputsSha256", binding.InputsSha256);
            writer.WriteStartObject("policy");
            if (binding.PolicyGovernedAbsent)
            {
                writer.WriteString("state", WorkerExecutionBindings.StateGovernedAbsent);
            }
            else
            {
                writer.WriteString("state", WorkerExecutionBindings.StatePresent);
                writer.WriteString("sha256", binding.PolicySha256);
                writer.WriteNumber("length", binding.PolicyLength!.Value);
            }
            writer.WriteEndObject();
            writer.WriteStartObject("enterprisePolicy");
            if (binding.EnterprisePolicyStandalone)
            {
                writer.WriteString("state", WorkerExecutionBindings.StateStandalone);
            }
            else
            {
                writer.WriteString("state", WorkerExecutionBindings.StatePresent);
                writer.WriteString("sha256", binding.EnterprisePolicySha256);
                writer.WriteNumber("length", binding.EnterprisePolicyLength!.Value);
            }
            writer.WriteEndObject();
            writer.WriteStartObject("envelope");
            if (binding.EnvelopeUnscopedAbsent)
            {
                writer.WriteString("state", WorkerExecutionBindings.StateUnscopedAbsent);
            }
            else
            {
                writer.WriteString("state", WorkerExecutionBindings.StatePresent);
                writer.WriteString("sha256", binding.EnvelopeSha256);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
        if (body.Length > WorkerProtocolConstants.AssignmentMaximumBytes)
            throw new WorkerProtocolException(WorkerRejectionCode.Limits);
        return body;
    }

    /// <summary>The <c>state</c> member: null, or the canonical snapshot (durable dispatch C1).</summary>
    internal static void WriteState(Utf8JsonWriter writer, WorkerJobState? state)
    {
        if (state is null)
        {
            writer.WriteNull("state");
            return;
        }
        writer.WriteStartObject("state");
        writer.WriteNumber("baseRevision", state.BaseRevision);
        writer.WriteStartArray("entries");
        foreach (var entry in state.Entries)
        {
            writer.WriteStartObject();
            writer.WriteString("key", entry.Key);
            if (entry.Value is null) writer.WriteNull("value"); else writer.WriteString("value", entry.Value);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}

/// <summary>
/// Reads and validates an assignment frame in the worker, before anything else.
/// Every check here is structural or self-consistency; the script digest and the identity envelope
/// are checked by the worker afterwards, against the bytes it reads once.
/// </summary>
public static class WorkerAssignmentReader
{
    public const int MaximumVariables = 1024;
    /// <summary>SHA-256 digest of a zero-byte script, used to bind authorized report jobs.</summary>
    public const string EmptyScriptSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    /// <summary>
    /// Most UTF-16 code units (<see cref="string.Length"/> of the decoded JSON string) in a job name,
    /// partition, tenant id, identity key or variable name. A resource bound only: each value's own
    /// validation still applies.
    /// </summary>
    public const int MaximumNameLength = 256;

    /// <summary>
    /// Most UTF-16 code units (<see cref="string.Length"/> of the decoded JSON string) in a protocol
    /// path (script, identity envelope). A resource bound only: every other requirement still applies.
    /// The reader requires a fully qualified path without control or invalid characters; the worker
    /// then opens a staged file only as a singly linked regular file inside the run directory, without
    /// following a link, and checks the script digest. The platform may refuse a shorter path.
    /// </summary>
    public const int MaximumPathLength = 4096;
    /// <summary>All variable values together: v1's cap (<see cref="WorkerRunInputs.MaximumChars"/>).</summary>
    public const int MaximumVariableChars = WorkerRunInputs.MaximumChars;
    public const long MaximumScriptBytes = 64L * 1024 * 1024;
    public const int MaximumIncludes = 1024;
    /// <summary>All included texts together, in characters. JSON can need six bytes for one, and the frame has room for that.</summary>
    public const int MaximumIncludeChars = 512 * 1024;
    /// <summary>An assignment is valid at most this long after it is issued.</summary>
    public static readonly TimeSpan MaximumLifetime = TimeSpan.FromMinutes(10);

    public static WorkerAssignment Read(byte[] body, DateTimeOffset now)
    {
        using var document = WorkerProtocolJson.Parse(body);
        var root = document.RootElement;
        WorkerProtocolJson.RequireMembers(root, "kind", "protocol", "assignmentId", "attemptId", "attempt", "tenant",
            "script", "identity", "variables", "configuration", "policy", "session", "audit", "state", "issuedAt", "notAfter", "binding");

        if (WorkerProtocolJson.String(root, "kind", 16) != WorkerProtocolConstants.KindAssignment
            || WorkerProtocolJson.Int64(root, "protocol") != WorkerProtocolConstants.ProtocolVersion)
            throw new WorkerProtocolException(WorkerRejectionCode.KindOrProtocol);

        var assignmentId = WorkerProtocolJson.Guid(root, "assignmentId");
        var attemptId = WorkerProtocolJson.Guid(root, "attemptId");

        var attempt = WorkerProtocolJson.Member(root, "attempt", JsonValueKind.Object);
        var hasJobKind = attempt.TryGetProperty("jobKind", out _);
        WorkerProtocolJson.RequireMembers(attempt,
            hasJobKind
                ? ["jobName", "jobRevision", "jobId", "attemptNumber", "adHoc", "jobKind"]
                : ["jobName", "jobRevision", "jobId", "attemptNumber", "adHoc"]);
        var jobName = WorkerProtocolJson.NullableString(attempt, "jobName", MaximumNameLength);
        var jobRevision = WorkerProtocolJson.NullableInt64(attempt, "jobRevision");
        var jobId = WorkerProtocolJson.NullableString(attempt, "jobId", WorkerJobIds.MaximumLength);
        if (jobId is not null && !WorkerJobIds.IsValid(jobId))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        var attemptNumber = WorkerProtocolJson.Int64(attempt, "attemptNumber");
        var adHoc = WorkerProtocolJson.Bool(attempt, "adHoc");
        var jobKind = WorkerJobKind.Script;
        if (hasJobKind)
        {
            var rawKind = WorkerProtocolJson.String(attempt, "jobKind", 16);
            jobKind = rawKind switch
            {
                "script" => WorkerJobKind.Script,
                "report" => WorkerJobKind.Report,
                _ => throw new WorkerProtocolException(WorkerRejectionCode.Syntax)
            };
        }
        if (attemptNumber is < 1 or > int.MaxValue || jobRevision is < 0
            || (jobName is not null && !WorkerJobNames.IsValid(jobName))
            || (!adHoc && jobName is null))
            throw new WorkerProtocolException(WorkerRejectionCode.Identity);
        if (jobKind == WorkerJobKind.Report && (adHoc || jobId is null || jobName is null))
            throw new WorkerProtocolException(WorkerRejectionCode.Identity);

        var tenant = WorkerProtocolJson.Member(root, "tenant", JsonValueKind.Object);
        WorkerProtocolJson.RequireMembers(tenant, "partition", "tenantId", "explicitlyUnscoped");
        var partition = WorkerProtocolJson.String(tenant, "partition", MaximumNameLength);
        var tenantId = WorkerProtocolJson.NullableString(tenant, "tenantId", MaximumNameLength);
        var explicitlyUnscoped = WorkerProtocolJson.Bool(tenant, "explicitlyUnscoped");
        CheckTenant(partition, tenantId, explicitlyUnscoped);

        var script = WorkerProtocolJson.Member(root, "script", JsonValueKind.Object);
        // A run that includes nothing has no list, so each assignment has one form.
        var listed = script.TryGetProperty("includes", out _);
        WorkerProtocolJson.RequireMembers(script, listed ? ["path", "sha256", "length", "includes"] : ["path", "sha256", "length"]);
        var scriptPath = WorkerProtocolJson.String(script, "path", MaximumPathLength);
        var scriptSha256 = WorkerProtocolJson.String(script, "sha256", 64);
        var scriptLength = WorkerProtocolJson.Int64(script, "length");
        if (!IsAbsolutePath(scriptPath) || !WorkerProtocolText.IsLowerHexSha256(scriptSha256))
            throw new WorkerProtocolException(WorkerRejectionCode.Script);
        IReadOnlyList<BoundArtifact> includes = listed ? ReadIncludes(WorkerProtocolJson.Member(script, "includes", JsonValueKind.Array)) : [];
        if (scriptLength == 0)
        {
            if (jobKind != WorkerJobKind.Report)
                throw new WorkerProtocolException(WorkerRejectionCode.Limits);
            if (adHoc || jobId is null || jobName is null
                || includes.Count != 0
                || !WorkerExecutionBindings.DigestEquals(scriptSha256, EmptyScriptSha256))
            {
                throw new WorkerProtocolException(WorkerRejectionCode.Script);
            }
        }
        else if (scriptLength is < 0 or > MaximumScriptBytes)
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Limits);
        }

        var identity = WorkerProtocolJson.Member(root, "identity", JsonValueKind.Object);
        WorkerProtocolJson.RequireMembers(identity, "envelopePath", "identityKey");
        var envelopePath = WorkerProtocolJson.NullableString(identity, "envelopePath", MaximumPathLength);
        var identityKey = WorkerProtocolJson.NullableString(identity, "identityKey", MaximumNameLength);
        if ((envelopePath is null) != (identityKey is null)
            || (envelopePath is not null && !IsAbsolutePath(envelopePath))
            || (identityKey is not null && string.IsNullOrWhiteSpace(identityKey)))
            throw new WorkerProtocolException(WorkerRejectionCode.Identity);
        // The envelope is a staged file of this run: it lives in the run directory beside the script.
        if (envelopePath is not null
            && (!PathsEqual(Path.GetDirectoryName(envelopePath), RunDirectoryOf(scriptPath))
                || PathsEqual(envelopePath, scriptPath)))
            throw new WorkerProtocolException(WorkerRejectionCode.Identity);
        // A scoped job runs only under a verified identity.
        if (tenantId is not null && envelopePath is null)
            throw new WorkerProtocolException(WorkerRejectionCode.Identity);

        var variables = ReadVariables(WorkerProtocolJson.Member(root, "variables", JsonValueKind.Array));

        var configuration = WorkerConfigurationTransport.Read(
            WorkerProtocolJson.Member(root, "configuration", JsonValueKind.Object));
        var expectedKind = tenantId is null ? WorkerAssignmentKind.HostJob : WorkerAssignmentKind.TenantJob;
        if (configuration.AssignmentKind != expectedKind)
            throw new WorkerProtocolException(WorkerRejectionCode.Configuration);

        var policy = WorkerProtocolJson.Member(root, "policy", JsonValueKind.Object);
        var policyStatus = policy.TryGetProperty("status", out _) ? WorkerProtocolJson.String(policy, "status", 32) : null;
        byte[]? policyView = null;
        if (string.Equals(policyStatus, WorkerProtocolConstants.PolicyStatusStandalone, StringComparison.Ordinal))
        {
            WorkerProtocolJson.RequireMembers(policy, "status");
        }
        else if (string.Equals(policyStatus, WorkerProtocolConstants.PolicyStatusEnrolled, StringComparison.Ordinal))
        {
            // The view is opaque here: the worker hashes these bytes against the binding before it parses them.
            WorkerProtocolJson.RequireMembers(policy, "status", "view");
            var view = policy.GetProperty("view");
            if (view.ValueKind != JsonValueKind.String || !view.TryGetBytesFromBase64(out policyView)
                || policyView.Length is 0 or > WorkerPolicyView.MaximumBytes)
                throw new WorkerProtocolException(WorkerRejectionCode.PolicyUnsupported);
        }
        else
        {
            throw new WorkerProtocolException(WorkerRejectionCode.PolicyUnsupported);
        }

        var session = WorkerProtocolJson.Member(root, "session", JsonValueKind.Object);
        WorkerProtocolJson.RequireMembers(session, "id", "resume");
        var sessionId = WorkerProtocolJson.String(session, "id", 128);
        var resume = WorkerProtocolJson.Bool(session, "resume");
        if (sessionId.Length == 0 || !sessionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);

        var auditMember = WorkerProtocolJson.Member(root, "audit", JsonValueKind.Object);
        WorkerProtocolJson.RequireMembers(auditMember, "maxBytes", "maxEvents");
        var auditMaxBytes = WorkerProtocolJson.Int64(auditMember, "maxBytes");
        var auditMaxEvents = WorkerProtocolJson.Int64(auditMember, "maxEvents");
        if (auditMaxEvents is < 1 or > WorkerAuditCapacity.MaximumEvents)
            throw new WorkerProtocolException(WorkerRejectionCode.Limits);
        var audit = new WorkerAuditCapacity(auditMaxBytes, (int)auditMaxEvents);
        if (!audit.IsValid)
            throw new WorkerProtocolException(WorkerRejectionCode.Limits);

        var state = ReadState(root);
        if (state is not null && jobId is null)
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);

        var issuedAt = WorkerProtocolJson.Timestamp(root, "issuedAt");
        var notAfter = WorkerProtocolJson.Timestamp(root, "notAfter");
        if (notAfter <= issuedAt || notAfter - issuedAt > MaximumLifetime || now < issuedAt || now > notAfter)
            throw new WorkerProtocolException(WorkerRejectionCode.Freshness);

        var binding = ReadBinding(WorkerProtocolJson.Member(root, "binding", JsonValueKind.Object),
            envelopePath, identityKey, tenantId, explicitlyUnscoped, policyView);

        return new WorkerAssignment
        {
            AssignmentId = assignmentId,
            AttemptId = attemptId,
            JobName = jobName,
            JobRevision = jobRevision,
            JobId = jobId,
            State = state,
            AttemptNumber = (int)attemptNumber,
            AdHoc = adHoc,
            JobKind = jobKind,
            TenantPartition = partition,
            TenantId = tenantId,
            ExplicitlyUnscoped = explicitlyUnscoped,
            ScriptPath = scriptPath,
            ScriptSha256 = scriptSha256,
            ScriptLength = scriptLength,
            Includes = includes,
            EnvelopePath = envelopePath,
            IdentityKey = identityKey,
            Variables = variables,
            Configuration = configuration,
            PolicyStatus = policyStatus!,
            PolicyView = policyView,
            SessionId = sessionId,
            Resume = resume,
            Audit = audit,
            IssuedAt = issuedAt,
            NotAfter = notAfter,
            Binding = binding,
        };
    }

    /// <summary>
    /// The binding's structure and its agreement with the frame's identity fields. The claims version is only read
    /// here: the worker compares it with the launch marker's minimum, never with anything in the frame.
    /// An unscoped-absent envelope is refused whenever the run has a tenant or an identity (no scoped-to-unscoped
    /// downgrade); a present envelope needs the staged envelope. The enterprise policy state agrees with the frame's
    /// policy: standalone with no view, present with a view of the bound length.
    /// </summary>
    private static WorkerExecutionBinding ReadBinding(
        JsonElement element, string? envelopePath, string? identityKey, string? tenantId, bool explicitlyUnscoped, byte[]? policyView)
    {
        WorkerProtocolJson.RequireMembers(element, "claimsVersion", "mode", "occurrenceId", "inputsSha256", "policy", "enterprisePolicy", "envelope");
        var claimsVersion = WorkerProtocolJson.Int64(element, "claimsVersion");
        var mode = WorkerProtocolJson.String(element, "mode", 16);
        var occurrenceId = WorkerProtocolJson.String(element, "occurrenceId", WorkerExecutionBindings.MaximumOccurrenceIdLength);
        var inputsSha256 = WorkerProtocolJson.String(element, "inputsSha256", 64);
        if (claimsVersion is < 1 or > int.MaxValue
            || !string.Equals(mode, WorkerExecutionBindings.ModeDispatch, StringComparison.Ordinal)
            || !WorkerExecutionBindings.IsValidOccurrenceId(occurrenceId)
            || !WorkerProtocolText.IsLowerHexSha256(inputsSha256))
            throw new WorkerProtocolException(WorkerRejectionCode.Binding);

        string? policySha256 = null;
        long? policyLength = null;
        var policy = WorkerProtocolJson.Member(element, "policy", JsonValueKind.Object);
        var policyState = policy.TryGetProperty("state", out _) ? WorkerProtocolJson.String(policy, "state", 32) : null;
        if (string.Equals(policyState, WorkerExecutionBindings.StateGovernedAbsent, StringComparison.Ordinal))
        {
            WorkerProtocolJson.RequireMembers(policy, "state");
        }
        else if (string.Equals(policyState, WorkerExecutionBindings.StatePresent, StringComparison.Ordinal))
        {
            WorkerProtocolJson.RequireMembers(policy, "state", "sha256", "length");
            policySha256 = WorkerProtocolJson.String(policy, "sha256", 64);
            policyLength = WorkerProtocolJson.Int64(policy, "length");
            if (!WorkerProtocolText.IsLowerHexSha256(policySha256) || policyLength is < 0 or > WorkerRunDirectory.WorkspacePolicyMaximumBytes)
                throw new WorkerProtocolException(WorkerRejectionCode.Binding);
        }
        else
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Binding);
        }

        string? enterpriseSha256 = null;
        long? enterpriseLength = null;
        var enterprise = WorkerProtocolJson.Member(element, "enterprisePolicy", JsonValueKind.Object);
        var enterpriseState = enterprise.TryGetProperty("state", out _) ? WorkerProtocolJson.String(enterprise, "state", 32) : null;
        if (string.Equals(enterpriseState, WorkerExecutionBindings.StateStandalone, StringComparison.Ordinal))
        {
            WorkerProtocolJson.RequireMembers(enterprise, "state");
            if (policyView is not null) throw new WorkerProtocolException(WorkerRejectionCode.Binding);
        }
        else if (string.Equals(enterpriseState, WorkerExecutionBindings.StatePresent, StringComparison.Ordinal))
        {
            WorkerProtocolJson.RequireMembers(enterprise, "state", "sha256", "length");
            enterpriseSha256 = WorkerProtocolJson.String(enterprise, "sha256", 64);
            enterpriseLength = WorkerProtocolJson.Int64(enterprise, "length");
            if (!WorkerProtocolText.IsLowerHexSha256(enterpriseSha256) || policyView is null || enterpriseLength != policyView.LongLength)
                throw new WorkerProtocolException(WorkerRejectionCode.Binding);
        }
        else
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Binding);
        }

        string? envelopeSha256 = null;
        var envelope = WorkerProtocolJson.Member(element, "envelope", JsonValueKind.Object);
        var envelopeState = envelope.TryGetProperty("state", out _) ? WorkerProtocolJson.String(envelope, "state", 32) : null;
        if (string.Equals(envelopeState, WorkerExecutionBindings.StateUnscopedAbsent, StringComparison.Ordinal))
        {
            WorkerProtocolJson.RequireMembers(envelope, "state");
            if (envelopePath is not null || identityKey is not null || tenantId is not null || !explicitlyUnscoped)
                throw new WorkerProtocolException(WorkerRejectionCode.Binding);
        }
        else if (string.Equals(envelopeState, WorkerExecutionBindings.StatePresent, StringComparison.Ordinal))
        {
            WorkerProtocolJson.RequireMembers(envelope, "state", "sha256");
            envelopeSha256 = WorkerProtocolJson.String(envelope, "sha256", 64);
            if (!WorkerProtocolText.IsLowerHexSha256(envelopeSha256) || envelopePath is null)
                throw new WorkerProtocolException(WorkerRejectionCode.Binding);
        }
        else
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Binding);
        }

        return new WorkerExecutionBinding
        {
            ClaimsVersion = (int)claimsVersion,
            Mode = mode,
            OccurrenceId = occurrenceId,
            InputsSha256 = inputsSha256,
            PolicySha256 = policySha256,
            PolicyLength = policyLength,
            EnterprisePolicySha256 = enterpriseSha256,
            EnterprisePolicyLength = enterpriseLength,
            EnvelopeSha256 = envelopeSha256,
        };
    }

    /// <summary>
    /// Reads the correlation ids alone, for a rejection written after a later check fails. Null when
    /// the frame does not carry two well-formed ids.
    /// </summary>
    public static (Guid AttemptId, Guid AssignmentId)? TryReadCorrelation(byte[] body)
    {
        try
        {
            using var document = WorkerProtocolJson.Parse(body);
            var root = document.RootElement;
            return (WorkerProtocolJson.Guid(root, "attemptId"), WorkerProtocolJson.Guid(root, "assignmentId"));
        }
        catch (WorkerProtocolException)
        {
            return null;
        }
    }

    /// <summary>
    /// The run directory: the directory the parent staged the script in. Every staged file the
    /// worker consumes (script, envelope, workspace policy) is a direct child of it.
    /// </summary>
    public static string RunDirectoryOf(string scriptPath) =>
        Path.GetDirectoryName(scriptPath) ?? throw new WorkerProtocolException(WorkerRejectionCode.Script);

    private static bool PathsEqual(string? left, string? right) =>
        left is not null && right is not null
        && string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void CheckTenant(string partition, string? tenantId, bool explicitlyUnscoped)
    {
        if (tenantId is null)
        {
            // A missing tenant is never read as "unscoped": the parent must say so explicitly.
            if (!explicitlyUnscoped
                || !string.Equals(partition, WorkerAssignmentTenants.UnscopedPartition, StringComparison.Ordinal))
                throw new WorkerProtocolException(WorkerRejectionCode.Identity);
            return;
        }
        if (explicitlyUnscoped
            || !ETL_SQL.Core.Multitenancy.TenantId.TryParse(tenantId, out var parsed)
            || !string.Equals(parsed.Value, tenantId, StringComparison.Ordinal)
            || !string.Equals(partition, parsed.Value, StringComparison.Ordinal))
            throw new WorkerProtocolException(WorkerRejectionCode.Identity);
    }

    internal static WorkerJobState? ReadState(JsonElement root)
    {
        if (!root.TryGetProperty("state", out var member))
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        if (member.ValueKind == JsonValueKind.Null) return null;
        if (member.ValueKind != JsonValueKind.Object)
            throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
        WorkerProtocolJson.RequireMembers(member, "baseRevision", "entries");
        var baseRevision = WorkerProtocolJson.Int64(member, "baseRevision");
        var array = WorkerProtocolJson.Member(member, "entries", JsonValueKind.Array);
        if (array.GetArrayLength() > WorkerJobState.MaximumEntries)
            throw new WorkerProtocolException(WorkerRejectionCode.Limits);
        var entries = new List<WorkerJobStateEntry>();
        foreach (var item in array.EnumerateArray())
        {
            WorkerProtocolJson.RequireMembers(item, "key", "value");
            entries.Add(new WorkerJobStateEntry(
                WorkerProtocolJson.String(item, "key", WorkerJobState.MaximumKeyLength),
                WorkerProtocolJson.NullableString(item, "value", (int)WorkerJobState.MaximumBytes)));
        }
        // Not canonical (negative revision, empty, duplicate or unordered keys) is malformed; too large is a limit.
        return WorkerJobState.FromCanonical(baseRevision, entries) ?? throw new WorkerProtocolException(
            entries.Sum(e => (long)Encoding.UTF8.GetByteCount(e.Key) + (e.Value is { } v ? Encoding.UTF8.GetByteCount(v) : 0)) > WorkerJobState.MaximumBytes
                ? WorkerRejectionCode.Limits
                : WorkerRejectionCode.Syntax);
    }

    private static List<BoundArtifact> ReadIncludes(JsonElement array)
    {
        var includes = new List<BoundArtifact>();
        var names = new HashSet<string>(ArtifactBinding.NameComparer);
        long chars = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (includes.Count >= MaximumIncludes)
                throw new WorkerProtocolException(WorkerRejectionCode.Limits);
            WorkerProtocolJson.RequireMembers(item, "name", "sha256", "text");
            var name = WorkerProtocolJson.String(item, "name", MaximumPathLength);
            var sha256 = WorkerProtocolJson.String(item, "sha256", 64);
            var text = WorkerProtocolJson.String(item, "text", MaximumIncludeChars);
            chars += text.Length;
            if (chars > MaximumIncludeChars)
                throw new WorkerProtocolException(WorkerRejectionCode.Limits);
            if (!IsCanonicalInclude(name) || !names.Add(name)
                || (includes.Count > 0 && string.CompareOrdinal(includes[^1].CanonicalName, name) >= 0)
                || !WorkerExecutionBindings.DigestEquals(ArtifactBinding.DigestOf(text), sha256))
                throw new WorkerProtocolException(WorkerRejectionCode.Script);
            includes.Add(new BoundArtifact(name, sha256, text));
        }
        return includes.Count > 0 ? includes : throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
    }

    /// <summary>A bundle address, or a full path in the one form that the run compares.</summary>
    private static bool IsCanonicalInclude(string name) =>
        name.Contains("://", StringComparison.Ordinal)
            ? !name.Any(char.IsControl)
            : IsAbsolutePath(name) && string.Equals(Path.GetFullPath(name), name, StringComparison.Ordinal);

    private static List<WorkerAssignmentVariable> ReadVariables(JsonElement array)
    {
        var variables = new List<WorkerAssignmentVariable>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long chars = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (variables.Count >= MaximumVariables)
                throw new WorkerProtocolException(WorkerRejectionCode.Limits);
            WorkerProtocolJson.RequireMembers(item, "name", "value");
            var name = WorkerProtocolJson.String(item, "name", MaximumNameLength);
            var value = WorkerProtocolJson.String(item, "value", MaximumVariableChars);
            chars += value.Length;
            if (chars > MaximumVariableChars)
                throw new WorkerProtocolException(WorkerRejectionCode.Limits);
            if (!WorkerRunInputs.IsValidVariableName(name))
                throw new WorkerProtocolException(WorkerRejectionCode.Syntax);
            // "@a" and "A" name one variable: refused, never last-wins.
            if (!seen.Add(WorkerRunInputs.NormalizeVariableName(name)))
                throw new WorkerProtocolException(WorkerRejectionCode.DuplicateVariable);
            variables.Add(new WorkerAssignmentVariable(WorkerRunInputs.NormalizeVariableName(name), value));
        }
        return variables;
    }

    private static bool IsAbsolutePath(string path) =>
        path.Length > 0 && !path.Any(char.IsControl) && path.IndexOfAny(Path.GetInvalidPathChars()) < 0
        && Path.IsPathFullyQualified(path);
}

/// <summary>
/// The job name an assignment binds (AT-C3). R1 trims a job name before it becomes the run's
/// identity, so a canonical name has no surrounding white space; the protocol checks that form and
/// never trims or normalizes. Null means a jobless (ad-hoc) run and is decided by the caller.
/// </summary>
public static class WorkerJobNames
{
    /// <summary>Longest job name, in UTF-16 code units (the assignment's name limit).</summary>
    public const int MaximumLength = WorkerAssignmentReader.MaximumNameLength;

    /// <summary>
    /// 1 to <see cref="MaximumLength"/> UTF-16 code units of well-formed text, no control
    /// characters, and no white space at either end (so never white space only).
    /// </summary>
    public static bool IsValid(string? name) =>
        name is { Length: > 0 and <= MaximumLength }
        && !char.IsWhiteSpace(name[0])
        && !char.IsWhiteSpace(name[^1])
        && !name.Any(char.IsControl)
        && ETL_SQL.Common.WorkerConfiguration.WorkerConfigurationProjector.IsWellFormedUtf16(name);
}

/// <summary>The tenant partition a run without a tenant uses (matches the v1 executor).</summary>
public static class WorkerAssignmentTenants
{
    public const string UnscopedPartition = "_unscoped";
}
