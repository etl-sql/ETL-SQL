using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

public abstract partial class DispatchAuthorityConformanceTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false, null, true)]
    [InlineData(false, false, false, null, false, true)]
    [InlineData(false, false, false, null, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, false, "margin-lost")]
    [InlineData(true, false, false, "margin-missing")]
    [InlineData(false, false, false, "reserve-retired")]
    [InlineData(false, false, false, "reserve-lost")]
    [InlineData(false, false, false, "reserve-missing")]
    [InlineData(false, false, false, "terminal-lost")]
    [InlineData(false, false, false, "terminal-missing")]
    [InlineData(false, false, false, "terminal-persistent")]
    [InlineData(false, false, false, "terminal-recovery-lost")]
    [InlineData(false, false, false, "terminal-recovery-missing")]
    [InlineData(false, false, false, "cancel-early")]
    [InlineData(false, false, false, "cancel-concurrent")]
    [InlineData(false, false, false, "cancel-lost")]
    [InlineData(false, false, false, "cancel-missing")]
    [InlineData(false, false, false, "cancel-unknown")]
    [InlineData(false, false, false, "cancel-rollback")]
    [InlineData(false, false, false, "provider-short")]
    [InlineData(false, false, false, "provider-normal")]
    [InlineData(false, false, false, "services")]
    [InlineData(false, false, false, "no-start")]
    [InlineData(false, false, false, "reject")]
    [InlineData(false, false, false, "timeout")]
    [InlineData(false, false, false, "revision")]
    [InlineData(false, false, false, "fence")]
    [InlineData(false, false, false, "rollback")]
    [InlineData(false, false, false, "lost-ack")]
    public async Task C3_RealWorkerDeltaReachesOneTerminalReceipt(bool insufficientMargin, bool missingReport, bool retry,
        string? confirmationFault = null, bool missingRun = false, bool sweep = false)
    {
        // An ordinary run, with a service channel offered.
        var services = confirmationFault == "services";
        if (services) confirmationFault = null;
        await using var env = await NewEnvironmentAsync();
        await ActivateColdAsync(env);
        const string name = "state-receipt";
        var job = await env.CreateJobAsync(name, maxRetries: 1);
        var id = JobId.From(job);
        await env.Legacy.SetJobStateAsync(id, "watermark", "initial");
        var lease = await env.Store.ClaimJobLeaseAsync(job, "owner-a", insufficientMargin ? 80_000_000 : DispatchTestEnvironment.LeaseUs);
        Ack(lease);
        var fence = lease.Value;
        var script = "SELECT SET_JOB_STATE('watermark', 'next');"u8.ToArray();
        var binding = new ScriptBinding(WorkerExecutionBindings.Sha256(script), script.Length, "cold");
        var rootPath = Path.Combine(env.NodeDirectory, "runs");
        DispatchAuthorityStore StoreFor(string path, string? nodeId) =>
            new(env.Provider, new FixedStepSchedule(), env.Hooks.Build(), coldRunRoot: path, coldNodeId: nodeId) { ActivityPolicy = DispatchTestEnvironment.Policy };
        Assert.Throws<ArgumentException>(() => StoreFor("relative", env.Node.NodeId));
        Assert.Throws<ArgumentException>(() => StoreFor(rootPath, null));
        Assert.Throws<ArgumentException>(() => StoreFor(rootPath, " "));
        var store = StoreFor(rootPath, env.Node.NodeId);
        var otherNode = StoreFor(rootPath, "node-b");
        var requestToAdmit = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice",
            "run-now", binding, job, "owner-a", fence, await env.GenerationAsync(job));
        Refused(await otherNode.AdmitAsync(requestToAdmit, env.Node), DispatchCodes.WrongTarget);
        var admission = await store.AdmitAsync(requestToAdmit, env.Node);
        Ack(admission);
        var admit = admission.Value!;
        var snapshot = await env.Legacy.ReadJobStateSnapshotAsync(id);
        Assert.NotNull(snapshot);

        var directory = Directory.CreateDirectory(rootPath);
        try
        {
            Assert.Equal(WorkerAuditSpoolLayout.PathOf(Path.Combine(rootPath, admit.AttemptId)),
                await env.TextAsync("SELECT spool_path FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Assert.Equal(env.Node.NodeId, await env.TextAsync(
                "SELECT spool_node_id FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            var run = directory.CreateSubdirectory(admit.AttemptId);
            var path = Path.Combine(run.FullName, "job.etlsql");
            await File.WriteAllBytesAsync(path, script);
            using var configuration = (ConfigurationRoot)new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Session:Root"] = directory.FullName }).Build();
            var assignment = WorkerAssignmentFactory.Create(new WorkerRoute
            {
                Scope = WorkerRouteScope.Unscoped,
                JobName = name,
                JobId = job,
                JobRevision = await env.CountAsync("SELECT job_revision FROM dispatch_attempts WHERE attempt_id = @a;",
                    ("@a", admit.AttemptId)),
                State = snapshot,
                AttemptId = Guid.ParseExact(admit.AttemptId, "N"),
                AssignmentId = Guid.ParseExact(admit.AssignmentId, "N"),
                OccurrenceId = admit.OccurrenceId,
                ScriptPath = path,
                ScriptBytes = script
            }, new WorkerIssuanceContext
            {
                Policy = EffectiveEnterprisePolicy.Standalone,
                ServiceRequiresToolUseGrants = true,
                ParentConfiguration = configuration,
                Layers = []
            }, DateTimeOffset.UtcNow);
            using var executable = WorkerExecutableSelection.Resolve(AppContext.BaseDirectory);
            var callerVariables = new List<WorkerAssignmentVariable>(assignment.Variables);
            var request = new ColdWorkerLaunchRequest
            {
                Executable = executable,
                Assignment = assignment with { Variables = callerVariables },
                GateTimeout = confirmationFault == "timeout" ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30),
                ExpectedBuild = executable.Build
            };
            var now = DateTimeOffset.UtcNow;
            var policies = new PolicyGate(EffectiveEnterprisePolicy.Standalone,
                new PolicyChange(now, true, false, false), TimeProvider.System);
            var registration = policies.Register(admit.AttemptId);
            var unavailable = new PolicyGate(EffectiveEnterprisePolicy.Standalone with { IsEnrolled = true, Status = "Unavailable" },
                new PolicyChange(now, false, false, false), TimeProvider.System);
            Assert.Throws<InvalidOperationException>(() => new PreparedColdLaunch(store, env.Node, request,
                "owner-a", fence, unavailable.Register(admit.AttemptId), now));
            Assert.Throws<InvalidOperationException>(() => new PreparedColdLaunch(store, env.Node, request,
                "owner-a", fence, policies.Register("wrong-attempt"), now));
            var duration = TimeSpan.FromMinutes(10);
            var allowance = TimeSpan.FromSeconds(5);
            if (insufficientMargin)
            {
                foreach (var (candidate, configuredLease, commit, constraint) in new[]
                {
                    (request, TimeSpan.FromSeconds(30), allowance, "F-1"),
                    (request with { StartupTimeout = duration }, duration, allowance, "F-1"),
                    (request with { GateTimeout = duration }, duration, allowance, "F-1"),
                    (request with { DeliveryTimeout = duration }, duration, allowance, "F-1"),
                    (request, duration, TimeSpan.FromSeconds(101), "F-2"),
                    (request, duration, TimeSpan.Zero, "duration")
                })
                {
                    var infeasible = new PreparedColdLaunch(store, env.Node, candidate, "owner-a", fence, registration, now);
                    Assert.Null(await infeasible.RunWithTestAllowanceAsync("node-a#1", configuredLease, commit, default));
                    Assert.Equal("DD_TIMING_INFEASIBLE", infeasible.Assessment?.Refusal);
                    Assert.Equal(constraint, infeasible.Assessment?.FailedConstraint);
                    Assert.Null(infeasible.Reservation);
                    Assert.Null(infeasible.MarginClosure);
                    Assert.Null(infeasible.Gate);
                    Assert.Equal(AttemptPhases.Created, await PhaseAsync(env, admit.AttemptId));
                    Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_reservations WHERE attempt_id = @a;",
                        ("@a", admit.AttemptId)));
                }
            }
            var prepared = new PreparedColdLaunch(store, env.Node, request, "owner-a", fence, registration, now,
                services ? new ServiceOperationRegistry([]) : null);
            callerVariables.Add(new WorkerAssignmentVariable("changed-after-preparation", "changed"));
            var launch = prepared.Launch;
            Refused(await store.ReserveColdAsync(launch with { Identity = null }, "node-a#1"),
                DispatchCodes.ReservationInvalid);
            Refused(await env.Store.ReserveColdAsync(launch, "node-a#1"), DispatchCodes.ReservationInvalid);
            Refused(await otherNode.ReserveColdAsync(launch, "node-b#1"), DispatchCodes.ReservationInvalid);
            var differentRoot = StoreFor(run.FullName, env.Node.NodeId);
            Refused(await differentRoot.ReserveColdAsync(launch, "node-a#1"), DispatchCodes.ReservationInvalid);
            Assert.Equal(WorkerExecutionBindings.Sha256(WorkerAssignmentWriter.Serialize(assignment)), launch.BindingSha256);
            var identity = Assert.IsType<ColdAssignmentIdentity>(launch.Identity);
            foreach (var mismatch in new[]
            {
                identity with { SpoolPath = WorkerAuditSpoolLayout.PathOf(directory.FullName) },
                identity with { OccurrenceId = "wrong" },
                identity with { AttemptNumber = identity.AttemptNumber + 1 },
                identity with { TenantId = "other" },
                identity with { JobId = "other" },
                identity with { JobRevision = identity.JobRevision + 1 },
                identity with { ScriptSha256 = new string('0', 64) },
                identity with { ScriptLength = identity.ScriptLength + 1 }
            })
                Refused(await store.ReserveColdAsync(launch with { Identity = mismatch }, "node-a#1"),
                    DispatchCodes.ReservationInvalid);

            if (insufficientMargin)
            {
                var commits = 0;
                if (confirmationFault is not null)
                    env.Hooks.CommitFaultFor = transition => transition != "T4" || ++commits > 1 ? CommitFault.None
                        : confirmationFault == "margin-lost" ? CommitFault.LoseAcknowledgement : CommitFault.FailWithoutCommit;
                var before = ColdWorkerLauncher.GateCapacity.Saturations;
                Assert.Null(await prepared.RunWithTestAllowanceAsync("node-a#1", duration, allowance, default));
                Assert.Equal(ColdTiming.Default, prepared.Assessment?.Timing);
                Refused(prepared.Reservation!, DispatchCodes.LeaseMarginInsufficient);
                env.Hooks.CommitFaultFor = null;
                if (confirmationFault == "margin-lost")
                    Assert.Equal(DispatchOutcomeKind.Replayed, prepared.MarginClosure!.Kind);
                else
                    Ack(prepared.MarginClosure!);
                if (confirmationFault == "margin-missing") Assert.Equal(2, commits);
                Assert.True(ColdWorkerLauncher.GateCapacity.Saturations > before);
                Assert.Equal(AttemptPhases.ClosedUndelivered, await PhaseAsync(env, admit.AttemptId));
                Assert.Null(prepared.Gate);
                Assert.Equal(0, await OpenHoldsOfAsync(env, job));
                Assert.Equal("initial", await StateOfAsync(env, job, "watermark"));
                return;
            }

            if (confirmationFault is "reserve-lost" or "reserve-missing" or "reserve-retired")
            {
                if (confirmationFault == "reserve-retired")
                    env.Hooks.OnPoint = (transition, point, _) =>
                    {
                        if (transition == "T2" && point == DispatchHookPoint.BeforeCommit) policies.Retire(registration);
                        return Task.CompletedTask;
                    };
                var count = 0;
                env.Hooks.CommitFaultFor = transition => transition switch
                {
                    "T2" => confirmationFault == "reserve-missing" ? CommitFault.FailWithoutCommit : CommitFault.LoseAcknowledgement,
                    "T4" when ++count == 1 => CommitFault.LoseAcknowledgement,
                    _ => CommitFault.None
                };
                Assert.Null(await prepared.RunWithTestAllowanceAsync("node-a#1", duration, allowance, default));
                env.Hooks.CommitFaultFor = null;
                Assert.Equal(DispatchOutcomeKind.Unknown, prepared.Reservation!.Kind);
                Assert.Null(prepared.Gate);
                Assert.Equal(AttemptPhases.ClosedUndelivered, await PhaseAsync(env, admit.AttemptId));
                // A replay reads the existing disposition under lock without a second commit.
                Assert.Equal(1, count);
                Assert.Equal(DispatchOutcomeKind.Replayed, prepared.Terminal!.Kind);
                Assert.Equal(confirmationFault == "reserve-retired" ? 0 : 1, await env.CountAsync(
                    "SELECT COUNT(*) FROM dispatch_attempts WHERE attempt_id = @a AND retryable = 1;", ("@a", admit.AttemptId)));
                if (confirmationFault == "reserve-missing")
                {
                    Assert.Equal(0, await env.CountAsync(
                        "SELECT COUNT(*) FROM dispatch_reservations WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
                }
                return;
            }

            if (confirmationFault?.StartsWith("terminal-", StringComparison.Ordinal) == true)
            {
                var count = 0;
                env.Hooks.CommitFaultFor = transition =>
                {
                    if (transition != "T7") return CommitFault.None;
                    if (++count > 1 && confirmationFault is ("terminal-lost" or "terminal-missing")) return CommitFault.None;
                    return confirmationFault == "terminal-lost" ? CommitFault.LoseAcknowledgement : CommitFault.FailWithoutCommit;
                };
                var completed = await prepared.RunWithTestAllowanceAsync("node-a#1", duration, allowance, default);
                env.Hooks.CommitFaultFor = null;
                Assert.Equal(ColdWorkerObservation.Completed, completed?.Observation);
                Assert.Equal(confirmationFault == "terminal-lost" ? 1 : 2, count);
                Assert.Equal(confirmationFault switch
                {
                    "terminal-lost" => DispatchOutcomeKind.Replayed,
                    "terminal-missing" => DispatchOutcomeKind.Acknowledged,
                    _ => DispatchOutcomeKind.Unknown
                }, prepared.Terminal!.Kind);
                if (prepared.Terminal.Kind == DispatchOutcomeKind.Unknown)
                {
                    Assert.Equal(0, await env.CountAsync(
                        "SELECT COUNT(*) FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
                    Assert.Equal("initial", await StateOfAsync(env, job, "watermark"));
                    Assert.Equal(AttemptPhases.DeliveryPossible, await PhaseAsync(env, admit.AttemptId));
                    await VerifyRestartAsync(env, job, admit.AttemptId, completed!, confirmationFault);
                    return;
                }
                Assert.Equal(1, await env.CountAsync(
                    "SELECT COUNT(*) FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
                Assert.Equal("next", await StateOfAsync(env, job, "watermark"));
                Assert.Equal(2, await RevisionOfAsync(env, job));
                return;
            }

            if (confirmationFault?.StartsWith("cancel-", StringComparison.Ordinal) == true)
            {
                var early = confirmationFault == "cancel-early";
                var count = 0;
                DispatchOutcome<bool>? decision = null;
                var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                env.Hooks.CommitFaultFor = transition =>
                {
                    if (transition != "T5") return CommitFault.None;
                    if (++count > 1 && confirmationFault != "cancel-unknown") return CommitFault.None;
                    return confirmationFault switch
                    {
                        "cancel-lost" or "cancel-unknown" => CommitFault.LoseAcknowledgement,
                        "cancel-missing" => CommitFault.FailWithoutCommit,
                        _ => CommitFault.None
                    };
                };
                env.Hooks.OnPoint = async (transition, point, _) =>
                {
                    if (transition == "T5" && point == DispatchHookPoint.AfterCommit &&
                        confirmationFault == "cancel-concurrent" && acknowledged.TrySetResult())
                        await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    if (transition == "T5" && point == DispatchHookPoint.BeforeCommit && confirmationFault == "cancel-rollback")
                        throw new InvalidOperationException("Injected cancellation rollback");
                    if (transition == (early ? "T2" : "T3") && point == DispatchHookPoint.AfterCommit)
                    {
                        var first = prepared.CancelAsync("operator", "cancel-one", default);
                        if (confirmationFault == "cancel-concurrent")
                        {
                            await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10));
                            Assert.False(first.IsCompleted);
                            var second = prepared.CancelAsync("operator", "cancel-two", default);
                            release.SetResult();
                            var both = await Task.WhenAll(first, second);
                            Assert.All(both, item => Assert.True(item.Value));
                        }
                        decision = await first;
                    }
                };
                var observed = await prepared.RunWithTestAllowanceAsync("node-a#1", duration, allowance, default).WaitAsync(TimeSpan.FromSeconds(90));
                env.Hooks.OnPoint = null;
                env.Hooks.CommitFaultFor = null;
                Assert.NotNull(decision);
                Assert.Equal(confirmationFault switch
                {
                    "cancel-rollback" => DispatchOutcomeKind.RolledBack,
                    "cancel-unknown" => DispatchOutcomeKind.Unknown,
                    _ => DispatchOutcomeKind.Acknowledged
                }, decision.Kind);
                Assert.Equal(confirmationFault switch
                {
                    "cancel-early" => 1,
                    "cancel-rollback" => 0,
                    _ => 2
                }, count);
                var signalled = confirmationFault is "cancel-lost" or "cancel-missing" or "cancel-concurrent";
                Assert.Equal(signalled, observed!.Cancelled);
                Assert.Equal(early || confirmationFault == "cancel-rollback" ? 0 : 1, await env.CountAsync(
                    "SELECT COUNT(*) FROM dispatch_cancels WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
                var expectedPhase = confirmationFault switch
                {
                    "cancel-early" => AttemptPhases.ClosedUndelivered,
                    "cancel-rollback" => AttemptPhases.Succeeded,
                    "cancel-unknown" => AttemptPhases.Failed,
                    _ => AttemptPhases.Ambiguous
                };
                Assert.Equal(expectedPhase, await PhaseAsync(env, admit.AttemptId));
                // T5 can win durably even when neither acknowledgement reaches the caller.
                if (confirmationFault == "cancel-unknown")
                    Assert.Equal("CANCELLED", await DispositionOfAsync(env, admit.AttemptId));
                Assert.Equal(confirmationFault == "cancel-rollback" ? "next" : "initial",
                    await StateOfAsync(env, job, "watermark"));
                Assert.Equal(signalled ? 1 : 0, await OpenHoldsOfAsync(env, job));
                return;
            }

            if (confirmationFault is "provider-short" or "provider-normal")
            {
                var feasible = confirmationFault == "provider-normal";
                var configuredLease = feasible ? duration : TimeSpan.FromSeconds(30);
                var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
                var observed = await prepared.RunCheckedAsync("node-a#1", configuredLease, logger, default);
                Assert.Equal(feasible, prepared.Preflight!.Healthy);
                Assert.True(prepared.Preflight.CommitAllowance > TimeSpan.Zero);
                Assert.Same(prepared.Preflight.Assessment, prepared.Assessment);
                await Assert.ThrowsAsync<InvalidOperationException>(() => prepared.RunWithTestAllowanceAsync("node-a#1", duration, allowance, default));
                if (feasible)
                {
                    Assert.Equal(ColdWorkerObservation.Completed, observed!.Observation);
                    Assert.Equal(AttemptPhases.Succeeded, prepared.Terminal!.Value!.Phase);
                }
                else
                {
                    Assert.Null(observed);
                    Assert.Null(prepared.Reservation);
                    Assert.Null(prepared.Gate);
                    Assert.Equal("DD_TIMING_INFEASIBLE", prepared.Assessment!.Refusal);
                    Assert.Equal("F-1", prepared.Assessment.FailedConstraint);
                    Assert.Equal(AttemptPhases.Created, await PhaseAsync(env, admit.AttemptId));
                }
                return;
            }

            if (confirmationFault == "no-start")
            {
                executable.Dispose();
                var absent = await prepared.RunWithTestAllowanceAsync("node-a#1", duration, allowance, default);
                Assert.Equal(ColdWorkerObservation.NotLaunched, absent?.Observation);
                Assert.False(absent!.ProcessExited);
                Ack(prepared.Terminal!);
                Assert.Equal("Active", await env.TextAsync(
                    "SELECT local_state FROM producers WHERE producer_id = @p;", ("@p", prepared.Reservation!.Value!.ProducerId)));
                Refused(await store.ResolveAuditAsync(assignment.AttemptId, directory.FullName), DispatchCodes.ProducersOutstanding);
                Ack(await store.RetireProducerLocalAsync(prepared.Reservation.Value.ProducerId, "R-a", "fixture never launched"));
                Refused(await store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.HandoffAccountingIncomplete);
                Ack(await store.CompleteHandoffAccountingAsync(prepared.Reservation.Value.ProducerId, "fixture never launched or handed off work"));
                Ack(await store.CloseProducerSetAsync(admit.AttemptId));
                var undelivered = await store.ResolveAuditAsync(assignment.AttemptId, directory.FullName);
                Ack(undelivered);
                Assert.False(undelivered.Value!.AcceptedObserved);
                Assert.Null(undelivered.Value.WorkerReport);
                return;
            }

            if (confirmationFault == "reject")
            {
                await File.WriteAllBytesAsync(path, Array.Empty<byte>());
                var rejected = await prepared.RunWithTestAllowanceAsync("node-a#1", duration, allowance, default).WaitAsync(TimeSpan.FromSeconds(90));
                Assert.Equal(ColdWorkerObservation.Rejected, rejected?.Observation);
                Ack(prepared.Terminal!);
                Assert.Equal(AttemptPhases.Rejected, prepared.Terminal!.Value!.Phase);
                Assert.NotNull(rejected!.RejectionSha256);
                Assert.Equal("Active", await env.TextAsync(
                    "SELECT local_state FROM producers WHERE producer_id = @p;", ("@p", prepared.Reservation!.Value!.ProducerId)));
                Assert.Equal(rejected.RejectionSha256, await env.TextAsync(
                    "SELECT result_sha256 FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
                Assert.Equal("initial", await StateOfAsync(env, job, "watermark"));
                return;
            }

            if (confirmationFault is not null)
            {
                var committed = confirmationFault == "lost-ack";
                var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                env.Hooks.OnPoint = async (transition, point, token) =>
                {
                    if (transition == "T3" && point == DispatchHookPoint.AfterLock && confirmationFault == "timeout")
                        await waiting.Task.WaitAsync(token);
                    if (transition != "T2" || point != DispatchHookPoint.AfterCommit) return;
                    if (confirmationFault == "revision")
                        await env.ExecAsync("UPDATE jobs SET version = version + 1 WHERE id = @j;", ("@j", job));
                    if (confirmationFault == "fence")
                        Ack(await store.FencePolicyAsync(admit.AttemptId));
                };
                if (confirmationFault is "rollback" or "lost-ack")
                    env.Hooks.CommitFaultFor = transition => transition != "T3" ? CommitFault.None
                        : committed ? CommitFault.LoseAcknowledgement : CommitFault.FailWithoutCommit;
                var stopped = await prepared.RunWithTestAllowanceAsync("node-a#1", duration, allowance, default).WaitAsync(TimeSpan.FromSeconds(90));
                env.Hooks.CommitFaultFor = null;
                env.Hooks.OnPoint = null;
                Assert.Equal(ColdWorkerObservation.NotDelivered, stopped?.Observation);
                Assert.Equal("Active", await env.TextAsync(
                    "SELECT local_state FROM producers WHERE producer_id = @p;", ("@p", prepared.Reservation!.Value!.ProducerId)));
                if (confirmationFault == "timeout") Assert.Equal(ColdWorkerReasons.DeliveryGateTimeout, stopped!.Reason);
                if (confirmationFault == "revision") Assert.Equal(DispatchCodes.RevisionChanged, prepared.Gate?.Outcome?.Code);
                if (confirmationFault == "fence") Assert.Equal(DispatchCodes.PolicyFenced, prepared.Gate?.Outcome?.Code);
                if (confirmationFault is "rollback" or "lost-ack")
                    Assert.Equal(DispatchOutcomeKind.Unknown, prepared.Gate?.Outcome?.Kind);
                var canRetry = !committed && confirmationFault != "fence";
                Assert.Equal(canRetry ? 1 : 0, await env.CountAsync(
                    "SELECT COUNT(*) FROM dispatch_attempts WHERE attempt_id = @a AND retryable = 1;", ("@a", admit.AttemptId)));
                if (!committed)
                    Assert.Equal(canRetry, await env.TextAsync("SELECT state FROM occurrences WHERE occurrence_id = @o;",
                        ("@o", admit.OccurrenceId)) == "Open");
                Ack(prepared.Terminal!);
                Assert.Equal(committed ? AttemptPhases.Ambiguous : AttemptPhases.ClosedUndelivered,
                    await PhaseAsync(env, admit.AttemptId));
                Assert.Equal(committed ? 1 : 0, await OpenHoldsOfAsync(env, job));
                Assert.Equal("initial", await StateOfAsync(env, job, "watermark"));
                return;
            }

            var result = await prepared.RunCheckedAsync("node-a#1", duration,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default).WaitAsync(TimeSpan.FromSeconds(90));
            Assert.NotNull(result);
            Assert.Equal(ColdWorkerObservation.Completed, result.Observation);
            await Assert.ThrowsAsync<InvalidOperationException>(() => prepared.RunWithTestAllowanceAsync("node-a#1", duration, allowance, default));
            Assert.Equal(0, result.ResultExitCode);
            Assert.Equal(DispatchOutcomeKind.Acknowledged, prepared.Gate?.Outcome?.Kind);
            Assert.NotNull(result.ResultAudit);
            Assert.NotNull(result.ResultState);
            var report = WorkerReportFrame.Result(assignment.AttemptId, assignment.AssignmentId, 0,
                result.ResultEnvelopeJson, result.ResultAudit, result.ResultState);
            var digest = WorkerExecutionBindings.Sha256(report.Serialize());
            Assert.Equal(digest, result.ResultSha256);
            Ack(prepared.Terminal!);
            Assert.Equal(AttemptPhases.Succeeded, prepared.Terminal!.Value!.Phase);
            Assert.Equal(services ? ServiceSessionEnd.WorkerClosed : ServiceSessionEnd.None, prepared.ServiceEnd);
            Assert.Equal("next", await StateOfAsync(env, job, "watermark"));
            var replay = await store.RecordTerminalWithStateAsync(admit.AttemptId,
                TerminalEvidenceClass.Tte1Success, result.ResultSha256!, result.ResultState);
            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);
            Assert.Equal(AttemptPhases.Succeeded, replay.Value!.Phase);
            var attempt = assignment.AttemptId;
            var root = directory.FullName;
            Refused(await store.ResolveAuditAsync(attempt, root), DispatchCodes.ProducersOutstanding);
            Assert.True(result.ProcessExited);
            Assert.Equal("Active", await env.TextAsync(
                "SELECT local_state FROM producers WHERE producer_id = @p;", ("@p", prepared.Reservation!.Value!.ProducerId)));
            var producer = prepared.Reservation!.Value!.ProducerId;
            Ack(await store.CompleteHandoffAccountingAsync(producer, "isolated state fixture, no remote work"));
            // Direct exit alone cannot prove tree reap and channel closure. Supply separate synthetic evidence.
            Ack(await store.RetireProducerLocalAsync(producer, "R-a", "fixture tree reaped and channels closed"));
            Ack(await store.CloseProducerSetAsync(admit.AttemptId));
            Refused(await store.ResolveAuditAsync(attempt, run.FullName), DispatchCodes.WrongTarget);
            Refused(await store.ResolveAuditAsync(attempt, root, report with { ExitCode = 9 }), DispatchCodes.WrongTarget);
            var unknown = await store.ResolveAuditAsync(attempt, root);
            Ack(unknown);
            Assert.True(unknown.Value!.AcceptedObserved);
            Assert.Null(unknown.Value.WorkerReport);
            if (!missingReport) Ack(await store.ResolveAuditAsync(attempt, root, report));
            var restarted = StoreFor(root, env.Node.NodeId);
            Refused(await otherNode.ResolveAuditAsync(attempt, root, report), DispatchCodes.WrongTarget);
            Refused(await differentRoot.ResolveAuditAsync(attempt, root), DispatchCodes.WrongTarget);
            var recovered = await restarted.ResolveAuditAsync(attempt, root);
            Ack(recovered);
            Assert.Equal(assignment.Audit, recovered.Value!.Capacity);
            Assert.Equal(missingReport ? null : result.ResultAudit, recovered.Value.WorkerReport);
            Assert.Null(recovered.Value.TenantId);
            var pending = await restarted.PendingAuditsAsync();
            Ack(pending);
            Assert.Equal(attempt, Assert.Single(pending.Value!));
            Assert.Empty((await restarted.PendingAuditsAsync(attempt)).Value!);
            Assert.Empty((await otherNode.PendingAuditsAsync()).Value!);
            Refused(await differentRoot.PendingAuditsAsync(), DispatchCodes.WrongTarget);
            var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = Path.Combine(root, "parent", "outbox.db") });
            var quarantine = Path.Combine(env.NodeDirectory, "quarantine");
            var held = Path.Combine(quarantine, attempt.ToString("N"));
            Refused(await otherNode.IngestFinishedAuditAsync(attempt, root, quarantine, outbox), DispatchCodes.WrongTarget);
            if (sweep)
            {
                Directory.CreateDirectory(quarantine);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    restarted.RecoverAuditsAsync(run.FullName, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false)));
                Assert.Equal(1, (await otherNode.RecoverAuditsAsync(quarantine, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false))).Faults);
                Assert.True(Directory.Exists(run.FullName));
                if (missingRun)
                {
                    await File.WriteAllBytesAsync(WorkerAuditSpoolLayout.PathOf(run.FullName), [1, 2, 3]);
                    env.Hooks.CommitFaultFor = transition => transition == "AuditStatus" ? CommitFault.FailWithoutCommit : CommitFault.None;
                    var lost = await restarted.IngestFinishedAuditAsync(attempt, root, quarantine, outbox);
                    Assert.Equal(DispatchOutcomeKind.Unknown, lost.Kind);
                    Assert.True(Directory.Exists(held));
                    env.Hooks.CommitFaultFor = null;
                    var retention = await restarted.RecoverAuditsAsync(quarantine, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false));
                    Assert.Equal(0, retention.Removed);
                    Assert.True(Directory.Exists(held));
                    Assert.Equal("GAP(corrupt)", await env.TextAsync(
                        "SELECT audit_status FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
                    Assert.Empty((await restarted.PendingAuditsAsync()).Value!);
                    return;
                }
                var orphan = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N")));
                Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(orphan.FullName));
                var fullOutbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outbox.DatabasePath, MaxBytes = 1 });
                // A crash during an import leaves the parent's private spool copy. Only startup removes it: a later
                // sweep can't tell it from a copy that is in use.
                var scratch = Path.Combine(quarantine, WorkerAuditIngestor.ScratchPrefix + "left");
                Directory.CreateDirectory(scratch);
                await File.WriteAllTextAsync(Path.Combine(scratch, "spool.db"), "copy");
                var startup = await restarted.RecoverAuditsAsync(quarantine, fullOutbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false));
                Assert.Equal(1, startup.ScratchRemoved);
                Assert.False(Directory.Exists(scratch));
                Directory.CreateDirectory(scratch);
                Assert.Equal(1, startup.Orphans);
                Assert.Equal(0, startup.Removed);
                Assert.True(Directory.Exists(held));
                Assert.True(Directory.Exists(Path.Combine(quarantine, WorkerSpoolReconciler.OrphanPrefix + orphan.Name)));
                var retried = await restarted.RecoverAuditsAsync(quarantine, outbox, startup: false);
                Assert.Equal(new AuditSweep(1, 1, 0, 0, 0), retried);
                Assert.True(Directory.Exists(scratch));
                Directory.Delete(scratch);
                Assert.False(Directory.Exists(held));
                Assert.False(File.Exists(held + WorkerAuditIngestor.GapMarkerSuffix));
                using var stop = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                await using var sweeps = restarted.AuditSweepsAsync(quarantine, outbox, TimeSpan.FromMilliseconds(10), stop.Token,
                    hasLiveWorkers: _ => Task.FromResult(false))
                    .GetAsyncEnumerator();
                Assert.True(await sweeps.MoveNextAsync());
                Assert.Equal(new AuditSweep(0, 0, 0, 0, 0), sweeps.Current);
                Assert.True(await sweeps.MoveNextAsync());
                Assert.Equal(new AuditSweep(0, 0, 0, 0, 0), sweeps.Current);
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweeps.MoveNextAsync().AsTask());
                return;
            }
            if (missingRun)
            {
                Directory.Move(run.FullName, Path.Combine(env.NodeDirectory, "held"));
                env.Hooks.CommitFaultFor = transition => transition == "AuditStatus" ? CommitFault.FailWithoutCommit : CommitFault.None;
                var failedWrite = await restarted.IngestFinishedAuditAsync(attempt, root, quarantine, outbox);
                Assert.Equal(DispatchOutcomeKind.Unknown, failedWrite.Kind);
                Assert.Null(failedWrite.Value);
                Assert.Equal(attempt, Assert.Single((await restarted.PendingAuditsAsync()).Value!));
                env.Hooks.CommitFaultFor = null;
                var missing = await restarted.IngestFinishedAuditAsync(attempt, root, quarantine, outbox);
                Ack(missing);
                Assert.True(missing.Value!.Recorded);
                Assert.Equal(WorkerAuditGap.Missing, missing.Value.Gap);
                Assert.False(missing.Value.MayDeleteRunDirectory);
                Assert.Equal("GAP(missing)", await env.TextAsync(
                    "SELECT audit_status FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
                Assert.Empty((await restarted.PendingAuditsAsync()).Value!);
                Refused(await restarted.IngestFinishedAuditAsync(attempt, root, quarantine, outbox), DispatchCodes.WrongPhase);
                return;
            }
            if (retry && !missingReport)
            {
                var blockedMarker = Directory.CreateDirectory(held + WorkerAuditIngestor.GapMarkerSuffix);
                var limited = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outbox.DatabasePath, MaxBytes = 1 });
                var retained = await restarted.IngestFinishedAuditAsync(attempt, root, quarantine, limited);
                Ack(retained);
                blockedMarker.Delete();
                Assert.False(retained.Value!.MayDeleteRunDirectory);
                Assert.True(Directory.Exists(run.FullName));
                Assert.Equal(attempt, Assert.Single((await restarted.PendingAuditsAsync()).Value!));
            }
            if (retry)
            {
                var full = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outbox.DatabasePath, MaxBytes = 1 });
                if (missingReport)
                {
                    env.Hooks.CommitFaultFor = transition => transition == "AuditStatus" ? CommitFault.FailWithoutCommit : CommitFault.None;
                    var rolledBack = await store.IngestFinishedAuditAsync(attempt, root, quarantine, full);
                    Assert.Equal(DispatchOutcomeKind.Unknown, rolledBack.Kind);
                    Assert.Null(rolledBack.Value);
                    Assert.True(Directory.Exists(held));
                    env.Hooks.CommitFaultFor = null;
                    Refused(await store.ResolveAuditAsync(attempt, root, report), DispatchCodes.WrongPhase);
                }
                var failed = await store.IngestFinishedAuditAsync(attempt, root, quarantine, full);
                Ack(failed);
                Assert.False(failed.Value!.MayDeleteRunDirectory);
                Assert.True(failed.Value.Gap is WorkerAuditGap.ImportFailed or WorkerAuditGap.ParentAppendFailed);
                Assert.Equal(held, failed.Value.QuarantinedTo);
                var duplicate = Directory.CreateDirectory(run.FullName);
                Refused(await restarted.IngestFinishedAuditAsync(attempt, root, quarantine, outbox), DispatchCodes.WrongTarget);
                duplicate.Delete();
                var marker = held + WorkerAuditIngestor.GapMarkerSuffix;
                var prior = await File.ReadAllTextAsync(marker);
                await File.WriteAllTextAsync(marker, "corrupt");
                Refused(await store.IngestFinishedAuditAsync(attempt, root, quarantine, outbox), DispatchCodes.WrongPhase);
                await File.WriteAllTextAsync(marker, prior);
                Refused(await store.IngestFinishedAuditAsync(attempt, root, run.FullName, outbox), DispatchCodes.WrongTarget);
                if (missingReport) Refused(await store.ResolveAuditAsync(attempt, root, report), DispatchCodes.WrongPhase);
            }
            env.Hooks.CommitFaultFor = transition => transition == "AuditStatus" ? CommitFault.LoseAcknowledgement : CommitFault.None;
            var uncertain = await store.IngestFinishedAuditAsync(attempt, root, quarantine, outbox);
            Assert.Equal(DispatchOutcomeKind.Unknown, uncertain.Kind);
            Assert.Null(uncertain.Value);
            Assert.True(Directory.Exists(retry ? held : run.FullName));
            env.Hooks.CommitFaultFor = null;
            var ingested = await store.IngestFinishedAuditAsync(attempt, root, quarantine, outbox);
            Ack(ingested);
            Assert.Equal(missingReport ? WorkerAuditGap.WorkerFault : WorkerAuditGap.None, ingested.Value!.Gap);
            Assert.True(ingested.Value.MayDeleteRunDirectory);
            Assert.Equal(retry ? held : null, ingested.Value.QuarantinedTo);
            if (missingReport)
            {
                Refused(await store.ResolveAuditAsync(attempt, root, report), DispatchCodes.WrongPhase);
                Assert.Null((await store.ResolveAuditAsync(attempt, root)).Value!.WorkerReport);
            }
            Assert.Empty((await restarted.PendingAuditsAsync()).Value!);
            Directory.CreateDirectory(quarantine);
            // The same attempt under both roots: nothing shows which copy was imported, so neither is removed.
            var imported = retry ? held : run.FullName;
            var copy = Path.Combine(retry ? root : quarantine, Path.GetFileName(imported));
            Directory.CreateDirectory(copy);
            await File.WriteAllTextAsync(Path.Combine(copy, "kept.txt"), "kept");
            var importedFiles = Directory.GetFiles(imported, "*", SearchOption.AllDirectories).Order().ToArray();
            foreach (var startup in new[] { true, false })
            {
                Assert.Equal(new AuditSweep(0, 0, 0, 0, 1), await restarted.RecoverAuditsAsync(quarantine, outbox, startup, hasLiveWorkers: _ => Task.FromResult(false)));
                Assert.Equal(importedFiles, Directory.GetFiles(imported, "*", SearchOption.AllDirectories).Order());
                Assert.Equal("kept", await File.ReadAllTextAsync(Path.Combine(copy, "kept.txt")));
            }
            Directory.Delete(copy, recursive: true);
            Assert.Equal(new AuditSweep(0, 1, 0, 0, 0), await restarted.RecoverAuditsAsync(quarantine, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false)));
            Assert.False(Directory.Exists(retry ? held : run.FullName));
            Assert.Equal(1, await env.ExecAsync(
                "UPDATE dispatch_attempts SET spool_node_id = NULL WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Refused(await restarted.ResolveAuditAsync(attempt, root), DispatchCodes.WrongTarget);
            Assert.Equal(missingReport ? "GAP(worker_fault)" : "complete as reported", await env.TextAsync(
                "SELECT audit_status FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Assert.Equal("next", await StateOfAsync(env, job, "watermark"));
            Assert.Equal(2, await RevisionOfAsync(env, job));
            Assert.Equal(digest, await env.TextAsync(
                "SELECT result_sha256 FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }
        finally
        {
            using var outboxConnection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "parent", "outbox.db"),
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true
            }.ToString());
            SqliteConnection.ClearPool(outboxConnection);
            directory.Delete(recursive: true);
        }
    }

    private static async Task VerifyRestartAsync(DispatchTestEnvironment env, string job, string attempt,
        ColdWorkerOutcome completed, string fault)
    {
        // Reopen the store with no launcher or in-memory decision. Only durable facts survive.
        var hooks = new MutableHooks();
        var reopened = new DispatchAuthorityStore(env.Provider, new FixedStepSchedule(), hooks.Build())
        {
            ActivityPolicy = DispatchTestEnvironment.Policy
        };
        var sweeper = new DispatchRecoverySweeper(reopened, env.Legacy, "recovery-node",
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.Equal(0, (await sweeper.SweepOnceAsync()).AttemptsRecovered);
        Assert.Equal(AttemptPhases.DeliveryPossible, await PhaseAsync(env, attempt));
        await env.ExecAsync("UPDATE jobs SET dd_lease_expires_us = 1 WHERE id = @j;", ("@j", job));
        var lost = fault == "terminal-recovery-lost";
        var missing = fault == "terminal-recovery-missing";
        hooks.CommitFaultFor = transition => transition != "T8" ? CommitFault.None
            : lost ? CommitFault.LoseAcknowledgement : missing ? CommitFault.FailWithoutCommit : CommitFault.None;
        var first = await sweeper.SweepOnceAsync();
        Assert.Equal(lost || missing ? 1 : 0, first.Faults);
        Assert.Equal(missing ? 0 : 1, await OpenHoldsOfAsync(env, job));
        hooks.CommitFaultFor = null;
        var retry = await sweeper.SweepOnceAsync();
        Assert.Equal(missing ? 1 : 0, retry.AttemptsRecovered);
        Assert.Equal(0, retry.Faults);
        Assert.Equal(AttemptPhases.Ambiguous, await PhaseAsync(env, attempt));
        var late = await reopened.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success,
            completed.ResultSha256!, completed.ResultState);
        Ack(late);
        Assert.True(late.Value!.Conflict);
        Assert.Equal(1, await env.CountAsync(
            "SELECT COUNT(*) FROM dispatch_evidence WHERE attempt_id = @a AND kind = 'CONFLICTING_TERMINAL';", ("@a", attempt)));
        Assert.Equal(1, await OpenHoldsOfAsync(env, job));
        Assert.Equal("initial", await StateOfAsync(env, job, "watermark"));
        Assert.Equal(1, await RevisionOfAsync(env, job));
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", attempt)));
    }

}
