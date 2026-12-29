using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Verifies the single audited authority transition sequence (AS-0 -&gt; suspended AS-1 -&gt; AS-2):
/// exclusive ownership, fail-closed refusal on live workers or missing probe, intermediate
/// suspension invariant, interruption recovery at AS-1, and default-suspended completion.
/// </summary>
public sealed class ColdAuthorityTransitionTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"etlsql-trans-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    private async Task<(DispatchTestEnvironment Env, DispatchAuthorityStore Store, ColdCutoverOptions Options, SecurityEventOutbox Outbox)>
        CreateRigAsync()
    {
        var dbPath = Path.Combine(_root, $"store-{Guid.NewGuid():N}.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        var env = await DispatchTestEnvironment.CreateAsync(
            cs, new SqliteOrchestratorDialect(cs), DispatchStoreProvider.Sqlite(cs),
            () => SqliteFiles.DeleteAsync(dbPath));
        var runRoot = Directory.CreateDirectory(Path.Combine(_root, $"runs-{Guid.NewGuid():N}")).FullName;
        var quarantineRoot = Directory.CreateDirectory(Path.Combine(_root, $"quar-{Guid.NewGuid():N}")).FullName;
        var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions
        {
            DatabasePath = Path.Combine(_root, $"outbox-{Guid.NewGuid():N}", "events.db")
        });
        var store = new DispatchAuthorityStore(
            env.Provider, new FixedStepSchedule(), env.Hooks.Build(),
            coldRunRoot: runRoot, coldNodeId: env.Node.NodeId)
        {
            ActivityPolicy = DispatchTestEnvironment.Policy
        };
        var options = new ColdCutoverOptions
        {
            Enabled = true,
            NodeId = env.Node.NodeId,
            RunRoot = runRoot,
            QuarantineRoot = quarantineRoot,
        };
        return (env, store, options, outbox);
    }

    [Fact]
    public async Task FullTransition_SuspendsDuringAs1_ReachesAs2_AndStaysSuspendedByDefault()
    {
        var (env, store, options, outbox) = await CreateRigAsync();
        await using var _ = env;
        await env.ExecAsync("UPDATE orchestrator_store_compat SET activation_level = 'AS-0', dispatch_suspended = 0 WHERE id = 1;");
        var svc = new ColdAuthorityTransitionService(store, options);

        var sawAs1Suspended = false;
        var result = await svc.TransitionToAs2Async(
            "operator:alice", "cutover rehearsal", [env.NodeAuthority], outbox,
            hasLiveWorkers: _ => Task.FromResult(false),
            onIntermediateAs1Suspended: async ct =>
            {
                var mid = await store.ReadActivationStateAsync(ct);
                Assert.Equal(ActivationLevels.As1, mid.Value.Level);
                Assert.True(mid.Value.Suspended);
                sawAs1Suspended = true;
            });

        Assert.True(sawAs1Suspended);
        Assert.True(result.Completed);
        Assert.False(result.ResumedFromIntermediate);
        Assert.True(result.RemainedSuspended);
        Assert.Equal(ActivationLevels.As2, result.FinalLevel);
        Assert.True(result.FinalGeneration >= 2);
    }

    [Fact]
    public async Task InterruptedAtAs1_ResumesIdempotentlyAndCompletesAs2()
    {
        var (env, store, options, outbox) = await CreateRigAsync();
        await using var _ = env;
        await env.ExecAsync("UPDATE orchestrator_store_compat SET activation_level = 'AS-0', dispatch_suspended = 0 WHERE id = 1;");
        var svc = new ColdAuthorityTransitionService(store, options);

        // First attempt crashes at intermediate AS-1 suspended state.
        await Assert.ThrowsAsync<IOException>(() => svc.TransitionToAs2Async(
            "operator:alice", "cutover attempt 1", [env.NodeAuthority], outbox,
            hasLiveWorkers: _ => Task.FromResult(false),
            onIntermediateAs1Suspended: _ => throw new IOException("simulated crash at AS-1")));

        var paused = await store.ReadActivationStateAsync();
        Assert.Equal(ActivationLevels.As1, paused.Value.Level);
        Assert.True(paused.Value.Suspended);

        // Retry resumes cleanly from AS-1 suspended and reaches AS-2 suspended.
        var recovered = await svc.TransitionToAs2Async(
            "operator:alice", "cutover resume", [env.NodeAuthority], outbox,
            hasLiveWorkers: _ => Task.FromResult(false));

        Assert.True(recovered.Completed);
        Assert.True(recovered.ResumedFromIntermediate);
        Assert.True(recovered.RemainedSuspended);
        Assert.Equal(ActivationLevels.As2, recovered.FinalLevel);
    }

    [Fact]
    public async Task NullProbeOrLiveWorker_RefusesBeforeChangingActivationLevel()
    {
        var (env, store, options, outbox) = await CreateRigAsync();
        await using var _ = env;
        await env.ExecAsync("UPDATE orchestrator_store_compat SET activation_level = 'AS-0', dispatch_suspended = 0 WHERE id = 1;");
        var svc = new ColdAuthorityTransitionService(store, options);

        var before = await store.ReadActivationStateAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.TransitionToAs2Async(
            "operator:alice", "missing probe", [env.NodeAuthority], outbox, hasLiveWorkers: null!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.TransitionToAs2Async(
            "operator:alice", "live worker", [env.NodeAuthority], outbox, hasLiveWorkers: _ => Task.FromResult(true)));

        var after = await store.ReadActivationStateAsync();
        Assert.Equal(before.Value.Level, after.Value.Level);
        Assert.Equal(before.Value.Generation, after.Value.Generation);
    }

    [Fact]
    public async Task Transition_AlwaysEndsSuspended_AndRequiresSeparateAuditedOpenJobStarts()
    {
        var (env, store, options, outbox) = await CreateRigAsync();
        await using var _ = env;
        await env.ExecAsync("UPDATE orchestrator_store_compat SET activation_level = 'AS-0', dispatch_suspended = 0 WHERE id = 1;");
        var svc = new ColdAuthorityTransitionService(store, options);

        // Cannot open job starts before transition reaches suspended AS-2.
        var premature = await svc.OpenJobStartsAsync(
            "operator:alice", "too early", "op-open-early", [env.NodeAuthority], outbox,
            hasLiveWorkers: _ => Task.FromResult(false));
        Assert.Equal(DispatchOutcomeKind.Refused, premature.Kind);

        var result = await svc.TransitionToAs2Async(
            "operator:alice", "cutover rehearsal", [env.NodeAuthority], outbox,
            hasLiveWorkers: _ => Task.FromResult(false));
        Assert.True(result.Completed);
        Assert.True(result.RemainedSuspended);
        Assert.Equal(ActivationLevels.As2, result.FinalLevel);

        // Missing audit metadata is refused.
        await Assert.ThrowsAsync<ArgumentException>(() => svc.OpenJobStartsAsync(
            "", "reason", "op-open-bad", [env.NodeAuthority], outbox,
            hasLiveWorkers: _ => Task.FromResult(false)));

        // Valid separate audited operator action opens starts.
        var opened = await svc.OpenJobStartsAsync(
            "operator:alice", "transition verified", "op-open-ok", [env.NodeAuthority], outbox,
            hasLiveWorkers: _ => Task.FromResult(false));
        Assert.Equal(DispatchOutcomeKind.Acknowledged, opened.Kind);

        var finalState = await store.ReadActivationStateAsync();
        Assert.Equal(ActivationLevels.As2, finalState.Value.Level);
        Assert.False(finalState.Value.Suspended);
    }

    [Fact]
    public async Task MidTransition_RefusesUnsettledWorkAndCorruptNodeProof_AndBlocksRuntimeBarrier()
    {
        var (env, store, options, outbox) = await CreateRigAsync();
        await using var _ = env;
        // Seed a non-terminal held attempt while the store is still active at AS-2, then simulate AS-0 start.
        var job = await env.CreateJobAsync("in-flight-job");
        var fence = await env.LeaseAsync(job);
        await env.HeldAttemptAsync(job, fence);
        await env.Store.ReleaseJobLeaseAsync(job, "owner-a", fence);

        await env.ExecAsync("UPDATE orchestrator_store_compat SET activation_level = 'AS-0', dispatch_suspended = 0 WHERE id = 1;");
        var svc = new ColdAuthorityTransitionService(store, options);

        await Assert.ThrowsAsync<IOException>(() => svc.TransitionToAs2Async(
            "operator:alice", "attempt 1", [env.NodeAuthority], outbox,
            hasLiveWorkers: _ => Task.FromResult(false),
            onIntermediateAs1Suspended: _ => throw new IOException("stop at AS-1")));

        // Runtime startup barrier MUST refuse while suspended at AS-1.
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?> { ["Session:Root"] = Path.Combine(_root, "sessions") })
            .Build();
        var host = new ColdHost
        {
            RunRoot = options.RunRoot!,
            NodeIncarnation = env.Node.NodeId,
            LeaseOwner = $"{env.Node.NodeId}#cold",
            LeaseUs = DispatchTestEnvironment.LeaseUs,
            Executable = () => ETL_SQL.Orchestrator.Execution.WorkerProtocol.WorkerExecutableSelection.Resolve(AppContext.BaseDirectory),
            ExpectedBuild = null,
            Policies = new PolicyGate(EffectiveEnterprisePolicy.Standalone, new PolicyChange(DateTimeOffset.UtcNow, true, false, false), TimeProvider.System),
            Issuance = () => new ETL_SQL.Orchestrator.Execution.WorkerProtocol.WorkerIssuanceContext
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
        using (var rt = new ColdCutoverRuntime(options, store, dispatcher, hasExternalLiveWorkers: _ => Task.FromResult(false)))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => rt.RunStartupBarrierAsync(outbox));
            Assert.Equal(ColdCutoverRuntime.StartupBarrierPendingCode, (await rt.RunRetentionCycleAsync()).Code);
            Assert.Equal(ColdCutoverRuntime.StartupBarrierPendingCode,
                (await rt.TriggerAsync(new ColdJobStart(job, "user:a", OperationId: "op-mid"))).Code);
        }

        // Advancing AS-1 -> AS-2 MUST refuse while unsettled holds/attempts remain.
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.TransitionToAs2Async(
            "operator:alice", "resume with open hold", [env.NodeAuthority], outbox,
            hasLiveWorkers: _ => Task.FromResult(false)));

        // Corrupting the node activation proof file MUST refuse advancement.
        var actFile = Path.Combine(env.NodeAuthority.Directory, NodeAuthorityStore.ActivationFileName);
        await File.WriteAllTextAsync(actFile, "{corrupt");
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.TransitionToAs2Async(
            "operator:alice", "resume with corrupt proof", [env.NodeAuthority], outbox,
            hasLiveWorkers: _ => Task.FromResult(false)));

        var stuck = await store.ReadActivationStateAsync();
        Assert.Equal(ActivationLevels.As1, stuck.Value.Level);
        Assert.True(stuck.Value.Suspended);
    }
}
