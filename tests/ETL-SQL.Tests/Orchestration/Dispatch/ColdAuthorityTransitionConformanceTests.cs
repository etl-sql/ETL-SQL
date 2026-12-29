using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Dual-database (SQLite and PostgreSQL) verification that interrupting the audited authority
/// transition after every durable write leaves job starts suspended, refuses runtime startup
/// and retention until resolved, resumes idempotently, and requires a separate audited action
/// to open job starts.
/// </summary>
public abstract partial class DispatchAuthorityConformanceTests
{
    private static ColdCutoverRuntime CreateTransitionRuntime(
        DispatchTestEnvironment env,
        DispatchAuthorityStore store,
        ColdCutoverOptions options,
        string sessionRoot)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Session:Root"] = sessionRoot })
            .Build();
        var host = new ColdHost
        {
            RunRoot = options.RunRoot!,
            NodeIncarnation = env.Node.NodeId,
            LeaseOwner = $"{env.Node.NodeId}#cold",
            LeaseUs = DispatchTestEnvironment.LeaseUs,
            Executable = () => WorkerExecutableSelection.Resolve(AppContext.BaseDirectory),
            ExpectedBuild = null,
            Policies = new PolicyGate(
                EffectiveEnterprisePolicy.Standalone,
                new PolicyChange(DateTimeOffset.UtcNow, true, false, false),
                TimeProvider.System),
            Issuance = () => new WorkerIssuanceContext
            {
                Policy = EffectiveEnterprisePolicy.Standalone,
                ServiceRequiresToolUseGrants = true,
                ParentConfiguration = config,
                Layers = []
            },
            RetryDelay = _ => TimeSpan.Zero,
        };
        var dispatcher = new ColdJobDispatcher(
            store, env.Node,
            new HostedAdmission(store, env.Node, _ => null, (_, _) => null),
            new HostedServices(env.Legacy, null, null, null, config),
            host);
        return new ColdCutoverRuntime(options, store, dispatcher, hasExternalLiveWorkers: _ => Task.FromResult(false));
    }

    [Theory]
    [InlineData("after-initial-suspend", "AS-0")]
    [InlineData("after-as1-activate", "AS-1")]
    [InlineData("after-as1-barrier", "AS-1")]
    [InlineData("after-as2-activate", "AS-2")]
    public async Task Transition_InterruptedAtDurableWrite_StaysSuspended_AndResumesCleanly(string checkpoint, string expectedInterruptedLevel)
    {
        await using var env = await NewEnvironmentAsync();
        var root = Directory.CreateTempSubdirectory("etlsql-t5-").FullName;
        try
        {
            var runRoot = Directory.CreateDirectory(Path.Combine(root, "run")).FullName;
            var quarantineRoot = Directory.CreateDirectory(Path.Combine(root, "quar")).FullName;
            var sessionRoot = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
            var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions
            {
                DatabasePath = Path.Combine(root, "outbox", "events.db")
            });
            var store = new DispatchAuthorityStore(
                env.Provider, new FixedStepSchedule(), env.Hooks.Build(),
                coldRunRoot: runRoot, coldNodeId: env.Node.NodeId)
            {
                ActivityPolicy = HoldOperations.Policy
            };
            var options = new ColdCutoverOptions
            {
                Enabled = true,
                NodeId = env.Node.NodeId,
                RunRoot = runRoot,
                QuarantineRoot = quarantineRoot,
            };

            await env.ExecAsync("UPDATE orchestrator_store_compat SET activation_level = 'AS-0', dispatch_suspended = 0 WHERE id = 1;");
            var svc = new ColdAuthorityTransitionService(store, options);
            Func<CancellationToken, Task<bool>> none = _ => Task.FromResult(false);

            await Assert.ThrowsAsync<IOException>(() => svc.TransitionToAs2Async(
                "operator:alice", "interruption drill", [env.NodeAuthority], outbox, none,
                onTransitionCheckpoint: (cp, _) =>
                    cp == checkpoint ? throw new IOException($"simulated stop at {cp}") : Task.CompletedTask));

            var interrupted = (await store.ReadActivationStateAsync()).Value;
            Assert.True(interrupted.Suspended, $"Expected suspended state after {checkpoint}, got level={interrupted.Level}, suspended={interrupted.Suspended}");
            Assert.Equal(expectedInterruptedLevel, interrupted.Level);

            using (var runtime = CreateTransitionRuntime(env, store, options, sessionRoot))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunStartupBarrierAsync(outbox));
                Assert.Equal(ColdCutoverRuntime.StartupBarrierPendingCode, (await runtime.RunRetentionCycleAsync()).Code);
            }

            // Resuming completes at suspended AS-2; opening starts remains a separate audited action.
            var resumed = await svc.TransitionToAs2Async(
                "operator:alice", "resume after interruption", [env.NodeAuthority], outbox, none);
            Assert.True(resumed.Completed);
            Assert.True(resumed.RemainedSuspended);
            Assert.Equal(ActivationLevels.As2, resumed.FinalLevel);

            var opened = await svc.OpenJobStartsAsync(
                "operator:alice", "verified resumed transition", $"op-open-{checkpoint}", [env.NodeAuthority], outbox, none);
            Assert.Equal(DispatchOutcomeKind.Acknowledged, opened.Kind);

            var finalState = (await store.ReadActivationStateAsync()).Value;
            Assert.Equal(ActivationLevels.As2, finalState.Level);
            Assert.False(finalState.Suspended);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task OpenJobStarts_RefusesCorruptNodeProofAndUnsettledHold()
    {
        await using var env = await NewEnvironmentAsync();
        var root = Directory.CreateTempSubdirectory("etlsql-t5-neg-").FullName;
        try
        {
            var runRoot = Directory.CreateDirectory(Path.Combine(root, "run")).FullName;
            var quarantineRoot = Directory.CreateDirectory(Path.Combine(root, "quar")).FullName;
            var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions
            {
                DatabasePath = Path.Combine(root, "outbox", "events.db")
            });
            var store = new DispatchAuthorityStore(
                env.Provider, new FixedStepSchedule(), env.Hooks.Build(),
                coldRunRoot: runRoot, coldNodeId: env.Node.NodeId)
            {
                ActivityPolicy = HoldOperations.Policy
            };
            var options = new ColdCutoverOptions
            {
                Enabled = true,
                NodeId = env.Node.NodeId,
                RunRoot = runRoot,
                QuarantineRoot = quarantineRoot,
            };

            // Seed an open hold before suspending at AS-2.
            var job = await env.CreateJobAsync("held-before-open");
            var fence = await env.LeaseAsync(job);
            await env.HeldAttemptAsync(job, fence);
            await env.Store.ReleaseJobLeaseAsync(job, "owner-a", fence);
            Assert.Equal(DispatchOutcomeKind.Acknowledged,
                (await store.ActivateAsync(ActivationLevels.As2, "op", "suspended as2", [env.NodeAuthority], keepSuspended: true)).Kind);

            var svc = new ColdAuthorityTransitionService(store, options);
            Func<CancellationToken, Task<bool>> none = _ => Task.FromResult(false);

            var refusedUnsettled = await svc.OpenJobStartsAsync(
                "operator:alice", "try open with hold", "op-open-held", [env.NodeAuthority], outbox, none);
            Assert.Equal(DispatchOutcomeKind.Refused, refusedUnsettled.Kind);
            Assert.Equal(DispatchCodes.ProducersOutstanding, refusedUnsettled.Code);

            // Corrupt node proof file -> refused even if hold check weren't hit first.
            var proofFile = Path.Combine(env.NodeAuthority.Directory, NodeAuthorityStore.ActivationFileName);
            await File.WriteAllTextAsync(proofFile, "{corrupt");
            var refusedProof = await svc.OpenJobStartsAsync(
                "operator:alice", "try open with corrupt proof", "op-open-proof", [env.NodeAuthority], outbox, none);
            Assert.Equal(DispatchOutcomeKind.Refused, refusedProof.Kind);
            Assert.Equal(DispatchCodes.WrongTarget, refusedProof.Code);

            Assert.True((await store.ReadActivationStateAsync()).Value.Suspended);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
