using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Interfaces;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>The jobless occurrence kinds a remote executor (the Portal) may admit.</summary>
internal static class RemoteAdhocKinds
{
    public const string PortalReport = "portal-report";
    public const string PortalDesigner = "portal-designer";
    public const string DataQualityReplay = "dq-replay";
    public const string DataQualityPreview = "dq-preview";

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
        { PortalReport, PortalDesigner, DataQualityReplay, DataQualityPreview };

    public static bool IsKnown(string? kind) => kind is not null && Known.Contains(kind);
}

/// <summary>One script the remote executor will run in place of reading it, by the canonical name it resolves to there.</summary>
internal sealed record RemoteIncludedScript(string CanonicalName, string Text);

/// <summary>How the remote executor resolves one literal <c>RUN SCRIPT</c> target, from the script that includes it (null for the top level).</summary>
internal sealed record RemoteResolution(string? IncludedFrom, string Target, string CanonicalName);

/// <summary>
/// The exact script a remote executor intends to run, with the texts of the scripts it includes. The Orchestrator
/// classifies and binds these texts; the executor runs them from the manifest it is granted, never from its disk.
/// </summary>
internal sealed record RemoteScriptSnapshot(
    string Script, IReadOnlyList<RemoteIncludedScript> Includes, IReadOnlyList<RemoteResolution> Resolutions)
{
    public static RemoteScriptSnapshot Inline(string script) => new(script, [], []);

    internal ReadOnlyMemory<byte> Bytes => Encoding.UTF8.GetBytes(Script);

    /// <summary>
    /// A snapshot is usable only when each include name and each resolution is unique. Names are compared ignoring
    /// case and separator style, because the executing host may fold them together; two entries it would fold into one
    /// could make it run a text other than the one classified here.
    /// </summary>
    internal bool IsWellFormed()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Includes.Any(include => string.IsNullOrWhiteSpace(include.CanonicalName) || !names.Add(include.CanonicalName.Replace('\\', '/'))))
            return false;
        var resolutions = new HashSet<(string?, string)>();
        return Resolutions.All(r => resolutions.Add((r.IncludedFrom, r.Target)));
    }

    internal ResolvedInclude? Resolve(string target, string? includedFrom)
    {
        var resolution = Resolutions.FirstOrDefault(r =>
            string.Equals(r.IncludedFrom, includedFrom, StringComparison.Ordinal) && string.Equals(r.Target, target, StringComparison.Ordinal));
        if (resolution is null) return null;
        var included = Includes.FirstOrDefault(i => string.Equals(i.CanonicalName, resolution.CanonicalName, StringComparison.Ordinal));
        return included is null ? null : new ResolvedInclude(included.CanonicalName, included.Text);
    }
}

internal sealed record RemoteAdmitRequest(
    string OperationId, string PrincipalKey, string TenantKey, string AdhocKind, string ClientIncarnation, RemoteScriptSnapshot Script,
    string? Label = null);

/// <summary>A grant request. <paramref name="TenantKey"/> comes from the verified caller, never from the message.</summary>
internal sealed record RemoteGrantRequest(string AttemptId, string TenantKey, string ClientIncarnation, string InvocationId, RemoteScriptSnapshot Script);

/// <summary>
/// The answer to a grant request. Only <see cref="HostedAdmissionStatus.Ran"/> carries a grant: the producer the
/// invocation was registered as, and the included scripts it must run, under the names the client gave them. The
/// client builds its own <see cref="ArtifactBinding"/> from them, so names are canonicalized by the host that runs the
/// script, not by the Orchestrator's.
/// </summary>
internal sealed record RemoteGrant(
    HostedAdmissionStatus Status, string? ProducerId, string? AssignmentId, IReadOnlyList<BoundArtifact>? Manifest,
    IReadOnlyList<RouteRefusal> Refusals, string? Code = null)
{
    public bool Granted => Status == HostedAdmissionStatus.Ran && ProducerId is not null;
}

/// <summary>
/// How a granted remote invocation ended. <paramref name="Summary"/> is the register the executor sealed; null when
/// the invocation faulted and no register came back.
/// </summary>
internal sealed record RemoteReport(
    string AttemptId, string TenantKey, string ClientIncarnation, string ProducerId, string InvocationId, bool Success, EffectRegisterSummary? Summary);

/// <summary>
/// durable dispatch remote admission: how an executor outside the Orchestrator
/// process, the Portal, runs a hosted attempt under the one dispatch authority. In order:
/// <list type="number">
/// <item><b>Admit</b> (T1): a jobless occurrence of a known remote kind, leased to the client instance. Its binding is
/// composed by the Orchestrator from the script and included texts the client sent.</item>
/// <item><b>Grant</b> (T3-R1 through <see cref="HostedAdmission"/>): only the occurrence's lease owner, only for the
/// admitted script and texts, refused on any unsupported route. The grant is single-use and bound to one
/// executor-invocation ID, registered as the producer's handle. It returns the manifest the executor must attach.</item>
/// <item><b>Report</b>: only for the invocation the grant was bound to. The outcome is settled from the register the
/// executor sealed, by the same rule as an in-process run (E-5); a run with no register is held.</item>
/// </list>
/// A client that never reports loses its lease, and the recovery sweeper holds the attempt (T8). Dormant: no endpoint
/// or client calls it yet.
/// </summary>
internal sealed class RemoteAdmissionService(
    DispatchAuthorityStore store, DispatchNode node, Func<string, string?> connectorTypeOf, long leaseUs)
{
    /// <summary>The executor kind recorded on remote attempts.</summary>
    public const string ExecutorKind = "remote";

    /// <summary>The producer kind of a remote invocation: <c>remote:</c> followed by the occurrence kind.</summary>
    public static string ProducerKind(string adhocKind) => "remote:" + adhocKind;

    public async Task<DispatchOutcome<AdmitResult>> AdmitAsync(RemoteAdmitRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!RemoteAdhocKinds.IsKnown(request.AdhocKind) || string.IsNullOrWhiteSpace(request.ClientIncarnation))
            return new(DispatchOutcomeKind.Refused, null, DispatchCodes.AcknowledgementRequired, null);
        if (!request.Script.IsWellFormed())
            return new(DispatchOutcomeKind.Refused, null, DispatchCodes.SnapshotInvalid, null);
        var binding = Admission(request.Script).BindingOf(request.Script.Bytes, ExecutorKind);
        return await store.AdmitAsync(new AdmitRequest(
            request.OperationId, request.PrincipalKey, "adhoc", binding,
            TenantKey: request.TenantKey, AdhocKind: request.AdhocKind, AdhocLabel: request.Label,
            OccurrenceLeaseOwner: request.ClientIncarnation, OccurrenceLeaseUs: leaseUs), node, ct).ConfigureAwait(false);
    }

    /// <summary>Extends the client's occurrence lease, within the caller's tenant, while its invocation runs.</summary>
    public Task<DispatchOutcome<bool>> RenewAsync(string occurrenceId, string tenantKey, string clientIncarnation, CancellationToken ct = default) =>
        store.RenewOccurrenceLeaseAsync(occurrenceId, tenantKey, clientIncarnation, leaseUs, ct);

    public async Task<RemoteGrant> GrantAsync(RemoteGrantRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.InvocationId))
            return new(HostedAdmissionStatus.NotAuthorized, null, null, null, [], DispatchCodes.AcknowledgementRequired);
        if (!request.Script.IsWellFormed())
            return new(HostedAdmissionStatus.NotAuthorized, null, null, null, [], DispatchCodes.SnapshotInvalid);

        var read = await store.ReadRemoteAttemptAsync(request.AttemptId, producerId: null, ct).ConfigureAwait(false);
        if (read.Kind != DispatchOutcomeKind.Replayed)
            return new(HostedAdmissionStatus.NotAuthorized, null, null, null, [], read.Code ?? DispatchCodes.StoreError);
        if (read.Value is not { } attempt
            || !string.Equals(attempt.TenantKey, request.TenantKey, StringComparison.Ordinal))
            return new(HostedAdmissionStatus.NotAuthorized, null, null, null, [], DispatchCodes.NotFound);
        if (!RemoteAdhocKinds.IsKnown(attempt.AdhocKind) || attempt.Script.ExecutorKind != ExecutorKind)
            return new(HostedAdmissionStatus.NotAuthorized, null, null, null, [], DispatchCodes.WrongTarget);
        // Only the client the occurrence is leased to may take its grant. T3-R1 re-checks the rest under the lock.
        if (!string.Equals(attempt.OccurrenceLeaseOwner, request.ClientIncarnation, StringComparison.Ordinal))
            return new(HostedAdmissionStatus.NotAuthorized, null, null, null, [], DispatchCodes.LeaseNotHeld);

        var executor = new ExecutorProducer(ProducerKind(attempt.AdhocKind!), request.ClientIncarnation, request.InvocationId);
        // Exactly the texts handed to classification, in the client's names: only those are handed back to run.
        var reached = new Dictionary<string, string>(StringComparer.Ordinal);
        var admission = new HostedAdmission(store, node, connectorTypeOf, (target, from) =>
        {
            var resolved = request.Script.Resolve(target, from);
            if (resolved is not null) reached[resolved.CanonicalName] = resolved.Text;
            return resolved;
        });
        var admitted = await admission.RunAsync(request.AttemptId, attempt.Script, request.Script.Bytes, executor,
            (grant, _, _) => Task.FromResult(grant), enforcesManifest: true, ct).ConfigureAwait(false);
        if (admitted is not { Status: HostedAdmissionStatus.Ran, Value: { } granted })
            return new(admitted.Status, null, null, null, admitted.Refusals, admitted.Authorization?.Code);
        var manifest = reached
            .Select(entry => new BoundArtifact(entry.Key, ArtifactBinding.DigestOf(entry.Value), entry.Value))
            .ToArray();
        return new(HostedAdmissionStatus.Ran, granted.ProducerId, granted.AssignmentId, manifest, []);
    }

    public async Task<DispatchOutcome<HostedRunOutcome>> ReportAsync(RemoteReport report, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        var read = await store.ReadRemoteAttemptAsync(report.AttemptId, report.ProducerId, ct).ConfigureAwait(false);
        if (read.Kind != DispatchOutcomeKind.Replayed)
            return new(read.Kind, null, read.Code, read.Error, read.ReconciliationAttemptId);
        if (read.Value is not { } attempt
            || !string.Equals(attempt.TenantKey, report.TenantKey, StringComparison.Ordinal))
            return new(DispatchOutcomeKind.Refused, null, DispatchCodes.NotFound, null);
        // A report speaks only for the invocation its grant was bound to, from the client instance that took it. Both
        // were registered on the producer at the grant and never change.
        if (attempt.ProducerKind is null || !attempt.ProducerKind.StartsWith("remote:", StringComparison.Ordinal)
            || !string.Equals(attempt.ProducerHandle, report.InvocationId, StringComparison.Ordinal)
            || !string.Equals(attempt.ProducerIncarnation, report.ClientIncarnation, StringComparison.Ordinal))
            return new(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongTarget, null);

        var admitted = new HostedAdmissionResult<ScriptExecutionResult>(HostedAdmissionStatus.Ran, null, []);
        var outcome = await HostedRecordedRun.AccountAsync(store, admitted, report.AttemptId, report.ProducerId, report.Success,
            report.Summary,
            report.Summary is null ? "remote invocation returned without a sealed register" : "remote invocation returned; register sealed",
            "remote register sealed").ConfigureAwait(false);
        if (FirstUncommittedOutcome(outcome) is { } failed)
            return new(failed.Kind, outcome, failed.Code ?? DispatchCodes.StoreError, failed.Error);
        return new(DispatchOutcomeKind.Acknowledged, outcome, null, null);
    }

    private static (DispatchOutcomeKind Kind, string? Code, Exception? Error)? FirstUncommittedOutcome(HostedRunOutcome outcome)
    {
        if (outcome.LocalRetirement is { Kind: DispatchOutcomeKind.RolledBack or DispatchOutcomeKind.Unknown } r)
            return (r.Kind, r.Code, r.Error);
        if (outcome.RemoteHandoff is { Kind: DispatchOutcomeKind.RolledBack or DispatchOutcomeKind.Unknown } h)
            return (h.Kind, h.Code, h.Error);
        if (outcome.Accounting is { Kind: DispatchOutcomeKind.RolledBack or DispatchOutcomeKind.Unknown } a)
            return (a.Kind, a.Code, a.Error);
        if (outcome.Terminal is { Kind: DispatchOutcomeKind.RolledBack or DispatchOutcomeKind.Unknown } t)
            return (t.Kind, t.Code, t.Error);
        if (outcome.ProducerSetClosure is { Kind: DispatchOutcomeKind.RolledBack or DispatchOutcomeKind.Unknown } c)
            return (c.Kind, c.Code, c.Error);
        return null;
    }

    private HostedAdmission Admission(RemoteScriptSnapshot script) =>
        new(store, node, connectorTypeOf, script.Resolve);
}
