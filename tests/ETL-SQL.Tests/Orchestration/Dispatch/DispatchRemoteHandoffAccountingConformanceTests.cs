using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Dual-database (SQLite and PostgreSQL) regression tests ensuring that when recording a remote
/// handoff fails persistently (whether at lookup or at commit), handoff accounting is NOT marked
/// complete and the producer set is NOT closed; that a single transient fault recovers via the
/// one-shot idempotent retry; that remote reporting never acknowledges uncommitted durability
/// writes; and that persistent failures block early hold release and pruning until audited remote
/// attestation completes.
/// </summary>
public abstract partial class DispatchAuthorityConformanceTests
{
    private static EffectRegisterSummary RemoteHandoffSummary() => new(
        Sealed: true,
        Overflowed: false,
        Begun: 0,
        Completed: 1,
        Uncertain: 0,
        RolledBack: 0,
        BegunAfterSeal: 0,
        RemoteContinuationOpen: 1,
        HandoffsAcknowledged: 1);

    [Theory]
    [InlineData("commit-fail")]
    [InlineData("lose-ack")]
    [InlineData("read-fail")]
    public async Task RemoteHandoffAccounting_HostedRecordedRun_PersistentFailure_LeavesAccountingOpenAndProducerSetUnclosed(string faultMode)
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("handoff-recorded-" + faultMode);
        var fence = await env.LeaseAsync(job);
        var admit = await env.AdmitAsync(job, fence);
        var grant = await env.AuthorizeAsync(admit.AttemptId);
        var admitted = new HostedAdmissionResult<ScriptExecutionResult>(HostedAdmissionStatus.Ran, null, []);

        var fired = 0;
        if (faultMode == "read-fail")
        {
            env.Hooks.OnPoint = (t, _, _) =>
            {
                if (t == "READ") { Interlocked.Increment(ref fired); throw new InvalidOperationException("persistent read fault on remote handoff"); }
                return Task.CompletedTask;
            };
        }
        else
        {
            env.Hooks.CommitFaultFor = t =>
            {
                if (t == "REMOTE-HANDOFF")
                {
                    Interlocked.Increment(ref fired);
                    return faultMode == "commit-fail" ? CommitFault.FailWithoutCommit : CommitFault.LoseAcknowledgement;
                }
                return CommitFault.None;
            };
        }

        HostedRunOutcome outcome;
        try
        {
            outcome = await HostedRecordedRun.AccountAsync(
                env.Store, admitted, admit.AttemptId, grant.ProducerId,
                success: true, RemoteHandoffSummary(), "test retirement", "test register");
        }
        finally
        {
            env.Hooks.OnPoint = null;
            env.Hooks.CommitFaultFor = null;
        }

        Assert.True(fired >= 2, $"Expected retry attempt for mode={faultMode}, fired={fired}");
        Assert.NotNull(outcome.RemoteHandoff);
        Assert.True(outcome.RemoteHandoff!.Kind is not (DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed));
        Assert.Null(outcome.Accounting);
        Assert.Null(outcome.ProducerSetClosure);
        Assert.Equal("Open", await env.TextAsync("SELECT handoff_accounting FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        Assert.Equal(0, await env.CountAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));

        if (faultMode == "read-fail")
        {
            Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.AttemptNotTerminal);
            Ack(await env.Store.RecordTerminalAsync(admit.AttemptId, TerminalEvidenceClass.Tte1Success, new string('e', 64)));
            Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.ProducersOutstanding);
            Ack(await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "retired after read recovery"));
            Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.HandoffAccountingIncomplete);
        }
        else
        {
            var closeAttempt = await env.Store.CloseProducerSetAsync(admit.AttemptId);
            Assert.Equal(DispatchOutcomeKind.Refused, closeAttempt.Kind);
            Assert.True(
                closeAttempt.Code is DispatchCodes.HandoffAccountingIncomplete or DispatchCodes.ProducersOutstanding,
                $"Unexpected CloseProducerSet code: {closeAttempt.Code}");
        }
        Assert.Equal(0, await env.CountAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }

    [Theory]
    [InlineData("commit-fail")]
    [InlineData("lose-ack")]
    [InlineData("read-fail")]
    public async Task RemoteHandoffAccounting_HostedRecordedRun_SingleTransientFailure_RecoversOnRetry(string faultMode)
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("handoff-retry-" + faultMode);
        var fence = await env.LeaseAsync(job);
        var admit = await env.AdmitAsync(job, fence);
        var grant = await env.AuthorizeAsync(admit.AttemptId);
        var admitted = new HostedAdmissionResult<ScriptExecutionResult>(HostedAdmissionStatus.Ran, null, []);

        var calls = 0;
        var faulted = 0;
        if (faultMode == "read-fail")
        {
            env.Hooks.OnPoint = (t, _, _) =>
            {
                if (t == "READ" && Interlocked.Increment(ref calls) == 1)
                {
                    Interlocked.Increment(ref faulted);
                    throw new InvalidOperationException("single transient read fault");
                }
                return Task.CompletedTask;
            };
        }
        else
        {
            env.Hooks.CommitFaultFor = t =>
            {
                if (t == "REMOTE-HANDOFF" && Interlocked.Increment(ref calls) == 1)
                {
                    Interlocked.Increment(ref faulted);
                    return faultMode == "commit-fail" ? CommitFault.FailWithoutCommit : CommitFault.LoseAcknowledgement;
                }
                return CommitFault.None;
            };
        }

        HostedRunOutcome outcome;
        try
        {
            outcome = await HostedRecordedRun.AccountAsync(
                env.Store, admitted, admit.AttemptId, grant.ProducerId,
                success: true, RemoteHandoffSummary(), "test retirement", "test register");
        }
        finally
        {
            env.Hooks.OnPoint = null;
            env.Hooks.CommitFaultFor = null;
        }

        Assert.Equal(1, faulted);
        Assert.True(calls >= 2, $"Expected retry call for {faultMode}, calls={calls}");
        Assert.NotNull(outcome.RemoteHandoff);
        Assert.True(
            outcome.RemoteHandoff!.Kind is DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed,
            $"Expected retry recovery for {faultMode}, got {outcome.RemoteHandoff}");
        Ack(outcome.Accounting!);
        Assert.Equal("Complete", await env.TextAsync("SELECT handoff_accounting FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        Assert.Equal("Unknown", await env.TextAsync("SELECT remote_continuation FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
    }

    [Fact]
    public async Task RemoteHandoffAccounting_HostedRecordedRun_AcknowledgedRemoteHandoff_CompletesAccountingAndKeepsUnknownOpen()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("handoff-recorded-ok");
        var fence = await env.LeaseAsync(job);
        var admit = await env.AdmitAsync(job, fence);
        var grant = await env.AuthorizeAsync(admit.AttemptId);
        var admitted = new HostedAdmissionResult<ScriptExecutionResult>(HostedAdmissionStatus.Ran, null, []);

        var outcome = await HostedRecordedRun.AccountAsync(
            env.Store, admitted, admit.AttemptId, grant.ProducerId,
            success: true, RemoteHandoffSummary(), "test retirement", "test register");

        Ack(outcome.RemoteHandoff!);
        Ack(outcome.Accounting!);
        Assert.Equal("Unknown", await env.TextAsync("SELECT remote_continuation FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        Assert.Equal("Complete", await env.TextAsync("SELECT handoff_accounting FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        Assert.Equal(0, await env.CountAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }

    [Fact]
    public async Task RemoteHandoffAccounting_ColdJobDispatcherAccount_PersistentFailure_LeavesAccountingOpenAndProducerSetUnclosed()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("handoff-cold-account");
        var fence = await env.LeaseAsync(job);
        var admit = await env.AdmitAsync(job, fence);
        var grant = await env.AuthorizeAsync(admit.AttemptId);
        Ack(await env.Store.RecordTerminalAsync(admit.AttemptId, TerminalEvidenceClass.Tte1Success, new string('d', 64)));

        var fired = 0;
        env.Hooks.CommitFaultFor = t =>
        {
            if (t == "REMOTE-HANDOFF") { Interlocked.Increment(ref fired); return CommitFault.FailWithoutCommit; }
            return CommitFault.None;
        };
        try
        {
            var outcome = new ColdWorkerOutcome(
                ColdWorkerObservation.Completed,
                ProcessExited: true,
                StandardErrorComplete: true,
                DiagnosticsReleased: true,
                ResultExitCode: 0)
            {
                ResultSha256 = new string('d', 64),
                DiagnosticsEnded = true
            };
            await ColdJobDispatcher.AccountCoreAsync(env.Store, admit.AttemptId, grant.ProducerId, outcome, effectFree: false);
        }
        finally
        {
            env.Hooks.CommitFaultFor = null;
        }

        Assert.True(fired >= 2, $"Expected retry attempt in ColdJobDispatcher.AccountCoreAsync, fired={fired}");
        Assert.Equal("None", await env.TextAsync("SELECT remote_continuation FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        Assert.Equal("Open", await env.TextAsync("SELECT handoff_accounting FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        Assert.Equal(0, await env.CountAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.HandoffAccountingIncomplete);
    }

    [Fact]
    public async Task RemoteHandoffAccounting_RemoteAdmissionReport_ReturnsNonAcknowledgedOnPersistentFailure()
    {
        await using var env = await NewEnvironmentAsync();
        var service = new RemoteAdmissionService(env.Store, env.Node, _ => null, DispatchTestEnvironment.LeaseUs);
        var endpoint = new RemoteAdmissionEndpoint(service);
        var admitted = await service.AdmitAsync(new RemoteAdmitRequest(
            Guid.NewGuid().ToString("N"),
            "user:alice",
            "tenant-a",
            RemoteAdhocKinds.PortalReport,
            "portal-a#1",
            RemoteScriptSnapshot.Inline("SELECT 1 AS x;")));
        Ack(admitted);
        var grant = await service.GrantAsync(new RemoteGrantRequest(
            admitted.Value!.AttemptId,
            "tenant-a",
            "portal-a#1",
            "inv-fail-report",
            RemoteScriptSnapshot.Inline("SELECT 1 AS x;")));
        Assert.True(grant.Granted);

        env.Hooks.CommitFaultFor = t => t == "REMOTE-HANDOFF" ? CommitFault.FailWithoutCommit : CommitFault.None;
        try
        {
            var msg = await endpoint.ReportAsync(
                new RemoteAdmissionCaller("user:alice", "tenant-a"),
                new RemoteReportMessage(
                    admitted.Value.AttemptId,
                    "portal-a#1",
                    grant.ProducerId!,
                    "inv-fail-report",
                    true,
                    RemoteHandoffSummary()));
            Assert.False(msg.Accepted);
            Assert.Equal(DispatchCodes.CommitUnknown, msg.Code);
        }
        finally
        {
            env.Hooks.CommitFaultFor = null;
        }
    }

    [Fact]
    public async Task RemoteHandoffAccounting_PersistentFailure_BlocksHoldReleaseAndPruning_UntilRemoteAttestation()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("handoff-recover-t10a");
        var fence = await env.LeaseAsync(job);
        var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);

        var fired = 0;
        env.Hooks.CommitFaultFor = t =>
        {
            if (t == "REMOTE-HANDOFF") { Interlocked.Increment(ref fired); return CommitFault.FailWithoutCommit; }
            return CommitFault.None;
        };
        try
        {
            var admitted = new HostedAdmissionResult<ScriptExecutionResult>(HostedAdmissionStatus.Ran, null, []);
            var outcome = await HostedRecordedRun.AccountAsync(
                env.Store, admitted, admit.AttemptId, grant.ProducerId,
                success: false, RemoteHandoffSummary(), "test retirement", "test register");
            Assert.Null(outcome.Accounting);
            Assert.Null(outcome.ProducerSetClosure);
        }
        finally
        {
            env.Hooks.CommitFaultFor = null;
        }

        Assert.True(fired >= 2);
        // Operator disposition alone cannot close producer set or release hold while accounting is Open.
        Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op:alice", "investigated", "op-disp-handoff"));
        Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.HandoffAccountingIncomplete);
        Refused(await env.Store.ReleaseAsync(job, new[] { holdId }, "op:alice", "early release blocked", "op-rel-blocked"), DispatchCodes.ProducersOutstanding);

        // Pruning refuses to remove the attempt row while its producer set is unclosed.
        var pruned = await env.Store.PruneRunsAsync(TimeSpan.FromTicks(1));
        Assert.Equal(DispatchOutcomeKind.Acknowledged, pruned.Kind);
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));

        // Audited T10-A remote attestation marks remote_attested = 1 AND handoff_accounting = 'Attested'.
        var assessment = await env.IdleAssessmentAsync(grant.ProducerId);
        Ack(await env.Store.AttestRetirementAsync(
            grant.ProducerId, RetirementPart.Remote, "op:alice", "verified remote idle", "ack-remote", assessment, "op-t10a-rem"));
        Assert.Equal("Attested", await env.TextAsync("SELECT handoff_accounting FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));

        Ack(await env.Store.CloseProducerSetAsync(admit.AttemptId));
        Assert.Equal(1, await env.CountAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }
}
