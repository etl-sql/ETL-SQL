using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>
/// The wire contract by which an executor outside the Orchestrator (the Portal) runs a hosted attempt under the
/// Orchestrator's dispatch authority. The caller's principal and tenant are
/// never part of a message: the Orchestrator takes them from the verified caller.
/// </summary>
public static class RemoteAdmissionRoutes
{
    public const string Admit = "api/dispatch/remote/admit";
    public const string Renew = "api/dispatch/remote/renew";
    public const string Grant = "api/dispatch/remote/grant";
    public const string Report = "api/dispatch/remote/report";
}

/// <summary>One included script, by the canonical name it resolves to on the executing host.</summary>
public sealed record RemoteIncludeMessage(string Name, string Sha256, string Text);

/// <summary>How one literal RUN SCRIPT target resolves on the executing host, from the script that includes it (null at the top).</summary>
public sealed record RemoteResolutionMessage(string? From, string Target, string Name);

/// <summary>The exact script the executor intends to run, with the texts of what it includes.</summary>
public sealed record RemoteScriptMessage(string Script, IReadOnlyList<RemoteIncludeMessage> Includes, IReadOnlyList<RemoteResolutionMessage> Resolutions)
{
    public static RemoteScriptMessage Inline(string script) => new(script, [], []);
}

public sealed record RemoteAdmitMessage(string OperationId, string Kind, string ClientIncarnation, RemoteScriptMessage Script, string? Label = null);

public sealed record RemoteAdmittedMessage(bool Admitted, string? OccurrenceId, string? AttemptId, string? Code);

public sealed record RemoteRenewMessage(string OccurrenceId, string ClientIncarnation);

public sealed record RemoteRenewedMessage(bool Renewed, string? Code);

public sealed record RemoteGrantMessage(string AttemptId, string ClientIncarnation, string InvocationId, RemoteScriptMessage Script);

/// <summary>
/// The answer to a grant request. Only <see cref="Granted"/> carries authority: the producer the invocation was
/// registered as and the included scripts it must run, which are the only texts it may run for them.
/// </summary>
public sealed record RemoteGrantedMessage(
    bool Granted, string Status, string? ProducerId, IReadOnlyList<RemoteIncludeMessage>? Manifest, IReadOnlyList<string> Refusals, string? Code);

/// <summary>How the granted invocation ended. <see cref="Summary"/> is the register it sealed; null when none came back.</summary>
public sealed record RemoteReportMessage(
    string AttemptId, string ClientIncarnation, string ProducerId, string InvocationId, bool Success, EffectRegisterSummary? Summary);

public sealed record RemoteReportedMessage(bool Accepted, string? Ambiguity, string? Code);

/// <summary>The transport to the Orchestrator's remote admission (HTTP in the Portal, in memory in tests).</summary>
public interface IRemoteAdmissionChannel
{
    Task<RemoteAdmittedMessage> AdmitAsync(RemoteAdmitMessage message, CancellationToken cancellationToken);
    Task<RemoteRenewedMessage> RenewAsync(RemoteRenewMessage message, CancellationToken cancellationToken);
    Task<RemoteGrantedMessage> GrantAsync(RemoteGrantMessage message, CancellationToken cancellationToken);
    Task<RemoteReportedMessage> ReportAsync(RemoteReportMessage message, CancellationToken cancellationToken);
}

/// <summary>
/// How one remote admitted run ended, from the executor's side. <see cref="LeaseLost"/> says why the run was cancelled
/// when its occurrence lease could not be renewed; null when the lease held.
/// </summary>
public sealed record RemoteRunResult(
    bool Ran, bool Success, RemoteGrantedMessage? Grant, RemoteReportedMessage? Report, string? Code, string? LeaseLost = null);

/// <summary>
/// Runs one script as a remote hosted attempt, in this order: admit, take the single-use grant for a
/// fresh invocation, then run with the granted manifest attached (the only included texts it may run) and a register
/// attached to every send, renewing the occurrence lease while it runs; seal the register and report it. Nothing runs
/// without a grant. A run that throws is reported without a register, which the Orchestrator holds, and the exception
/// propagates. If the lease cannot be renewed, or renewing it fails, the run is cancelled, because recovery may already
/// have taken the attempt; the run is still reported, and the result says why the lease was lost.
/// </summary>
public sealed class RemoteAdmittedRun(IRemoteAdmissionChannel channel, string clientIncarnation, TimeSpan renewEvery)
{
    public async Task<RemoteRunResult> RunAsync(
        string kind, RemoteScriptMessage script, Func<CancellationToken, Task<bool>> execute, string? label = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(execute);
        var admitted = await channel.AdmitAsync(
            new RemoteAdmitMessage(Guid.NewGuid().ToString("N"), kind, clientIncarnation, script, label), cancellationToken).ConfigureAwait(false);
        if (!admitted.Admitted || admitted.AttemptId is null || admitted.OccurrenceId is null)
            return new(false, false, null, null, admitted.Code);

        var invocationId = Guid.NewGuid().ToString("N");
        var grant = await channel.GrantAsync(
            new RemoteGrantMessage(admitted.AttemptId, clientIncarnation, invocationId, script), cancellationToken).ConfigureAwait(false);
        if (!grant.Granted || grant.ProducerId is null || grant.Manifest is null)
            return new(false, false, grant, null, grant.Code);

        var manifest = new ArtifactBinding(grant.Manifest.Select(m => new BoundArtifact(m.Name, m.Sha256, m.Text)));
        var register = new EffectRegister();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewal = RenewWhileRunningAsync(admitted.OccurrenceId, run);
        bool success;
        try
        {
            using (ArtifactBinding.Attach(manifest))
            using (MutationGuard.Attach(register))
                success = await execute(run.Token).ConfigureAwait(false);
        }
        catch
        {
            await run.CancelAsync().ConfigureAwait(false);
            await renewal.ConfigureAwait(false);
            register.Seal();
            // No settled register came back: the Orchestrator holds the attempt.
            await channel.ReportAsync(new RemoteReportMessage(admitted.AttemptId, clientIncarnation, grant.ProducerId, invocationId, false, Summary: null),
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        await run.CancelAsync().ConfigureAwait(false);
        var leaseLost = await renewal.ConfigureAwait(false);
        var summary = register.Seal();
        var report = await channel.ReportAsync(
            new RemoteReportMessage(admitted.AttemptId, clientIncarnation, grant.ProducerId, invocationId, success, summary), CancellationToken.None).ConfigureAwait(false);
        return new(true, success, grant, report, report.Code, leaseLost);
    }

    /// <summary>
    /// Renews the occurrence lease every <c>renewEvery</c> until the run ends. Returns null when the run ended with the
    /// lease held; otherwise why it was lost, after cancelling the run. A renewal that throws is a lost lease too: the
    /// lease can no longer be shown to be held.
    /// </summary>
    private async Task<string?> RenewWhileRunningAsync(string occurrenceId, CancellationTokenSource run)
    {
        while (true)
        {
            await Task.Delay(renewEvery, run.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (run.IsCancellationRequested)
                return null;
            string? lost;
            try
            {
                var renewed = await channel.RenewAsync(new RemoteRenewMessage(occurrenceId, clientIncarnation), CancellationToken.None)
                    .ConfigureAwait(false);
                lost = renewed.Renewed ? null : renewed.Code ?? "LEASE_NOT_RENEWED";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                lost = "LEASE_RENEWAL_FAILED: " + ex.GetType().Name + ": " + ex.Message;
            }
            if (lost is null)
                continue;
            // Recovery may hold the attempt once the lease lapses. Stop sending under it.
            await run.CancelAsync().ConfigureAwait(false);
            return lost;
        }
    }
}
