using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>
/// The verified caller of a remote admission request: who it acts for and which tenant its object names resolve in.
/// Both come from the request's verified identity, never from the message.
/// </summary>
internal sealed record RemoteAdmissionCaller(string PrincipalKey, string TenantKey);

/// <summary>
/// Serves the remote admission wire contract (<see cref="RemoteAdmissionRoutes"/>) from <see cref="RemoteAdmissionService"/>:
/// it translates each message, with the verified caller, into the service's request and the answer back. Every check
/// is the service's; this adds none and drops none. Dormant: no route is mapped to it until activation.
/// </summary>
internal sealed class RemoteAdmissionEndpoint(RemoteAdmissionService service)
{
    public async Task<RemoteAdmittedMessage> AdmitAsync(RemoteAdmissionCaller caller, RemoteAdmitMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(message);
        var outcome = await service.AdmitAsync(new RemoteAdmitRequest(
            message.OperationId, caller.PrincipalKey, caller.TenantKey, message.Kind, message.ClientIncarnation,
            Snapshot(message.Script), message.Label), ct).ConfigureAwait(false);
        return outcome is { Kind: DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed, Value: { } admitted }
            ? new(true, admitted.OccurrenceId, admitted.AttemptId, null)
            : new(false, null, null, outcome.Code);
    }

    public async Task<RemoteRenewedMessage> RenewAsync(RemoteAdmissionCaller caller, RemoteRenewMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(message);
        var outcome = await service.RenewAsync(message.OccurrenceId, caller.TenantKey, message.ClientIncarnation, ct).ConfigureAwait(false);
        return new(outcome.Kind == DispatchOutcomeKind.Acknowledged, outcome.Code);
    }

    public async Task<RemoteGrantedMessage> GrantAsync(RemoteAdmissionCaller caller, RemoteGrantMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(message);
        var grant = await service.GrantAsync(new RemoteGrantRequest(
            message.AttemptId, caller.TenantKey, message.ClientIncarnation, message.InvocationId, Snapshot(message.Script)), ct).ConfigureAwait(false);
        var refusals = grant.Refusals.Select(r => $"{r.Route} at line {r.Line}: {r.Subject}").ToArray();
        return grant.Granted
            ? new(true, grant.Status.ToString(), grant.ProducerId,
                grant.Manifest!.Select(m => new RemoteIncludeMessage(m.CanonicalName, m.Sha256, m.Text!)).ToArray(), refusals, null)
            : new(false, grant.Status.ToString(), null, null, refusals, grant.Code);
    }

    public async Task<RemoteReportedMessage> ReportAsync(RemoteAdmissionCaller caller, RemoteReportMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(message);
        var outcome = await service.ReportAsync(new RemoteReport(
            message.AttemptId, caller.TenantKey, message.ClientIncarnation, message.ProducerId, message.InvocationId,
            message.Success, message.Summary), ct).ConfigureAwait(false);
        return outcome is { Kind: DispatchOutcomeKind.Acknowledged, Value: { } accounted }
            ? new(true, accounted.Ambiguity.ToString(), null)
            : new(false, null, outcome.Code);
    }

    private static RemoteScriptSnapshot Snapshot(RemoteScriptMessage script)
    {
        ArgumentNullException.ThrowIfNull(script);
        // A sent digest that does not match its text names a text other than the one sent: the include is dropped, so
        // anything that reaches it is refused as unresolved.
        var includes = (script.Includes ?? [])
            .Where(i => i is not null && string.Equals(i.Sha256, ArtifactBinding.DigestOf(i.Text ?? ""), StringComparison.OrdinalIgnoreCase))
            .Select(i => new RemoteIncludedScript(i.Name, i.Text))
            .ToArray();
        var resolutions = (script.Resolutions ?? []).Where(r => r is not null).Select(r => new RemoteResolution(r.From, r.Target, r.Name)).ToArray();
        return new RemoteScriptSnapshot(script.Script ?? "", includes, resolutions);
    }
}
