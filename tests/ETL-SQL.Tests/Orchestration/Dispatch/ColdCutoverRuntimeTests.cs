using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Mechanical verification of the inactive-by-default durable dispatch cutover runtime:
/// options default-off validation, startup audit-recovery barrier with fail-closed live-worker
/// probe, operator hold permissions/tenant isolation/effects-unknown handling, admin fence and
/// schema verification, completion outbox delivery/acknowledgement discipline, and backup table
/// classification completeness.
/// </summary>
public sealed class ColdCutoverRuntimeTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"etlsql-cutover-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private async Task<(DispatchTestEnvironment Env, DispatchAuthorityStore Store, ColdJobDispatcher Dispatcher, ColdCutoverOptions Options, string OutboxPath)>
        CreateRigAsync(bool enabled = true)
    {
        var dbPath = Path.Combine(_root, $"store-{Guid.NewGuid():N}.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        var env = await DispatchTestEnvironment.CreateAsync(
            cs, new SqliteOrchestratorDialect(cs), DispatchStoreProvider.Sqlite(cs),
            () => SqliteFiles.DeleteAsync(dbPath));

        var runRoot = Directory.CreateDirectory(Path.Combine(_root, $"runs-{Guid.NewGuid():N}")).FullName;
        var quarantineRoot = Directory.CreateDirectory(Path.Combine(_root, $"quar-{Guid.NewGuid():N}")).FullName;
        var outboxPath = Path.Combine(_root, $"outbox-{Guid.NewGuid():N}", "events.db");

        var store = new DispatchAuthorityStore(
            env.Provider, new FixedStepSchedule(), env.Hooks.Build(),
            coldRunRoot: runRoot, coldNodeId: env.Node.NodeId)
        {
            ActivityPolicy = HoldOperations.Policy
        };

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Session:Root"] = Path.Combine(_root, "sessions") }).Build();
        var context = new WorkerIssuanceContext
        {
            Policy = EffectiveEnterprisePolicy.Standalone,
            ServiceRequiresToolUseGrants = true,
            ParentConfiguration = configuration,
            Layers = []
        };
        var host = new ColdHost
        {
            RunRoot = runRoot,
            NodeIncarnation = env.Node.NodeId,
            LeaseOwner = $"{env.Node.NodeId}#cold",
            LeaseUs = DispatchTestEnvironment.LeaseUs,
            Executable = () => WorkerExecutableSelection.Resolve(AppContext.BaseDirectory),
            ExpectedBuild = null,
            Policies = new PolicyGate(EffectiveEnterprisePolicy.Standalone, new PolicyChange(DateTimeOffset.UtcNow, true, false, false), TimeProvider.System),
            Issuance = () => context,
            RetryDelay = _ => TimeSpan.Zero,
        };
        var dispatcher = new ColdJobDispatcher(
            store, env.Node,
            new HostedAdmission(store, env.Node, _ => null, (_, _) => null),
            new HostedServices(env.Legacy, null, null, null, configuration),
            host);

        var options = new ColdCutoverOptions
        {
            Enabled = enabled,
            NodeId = env.Node.NodeId,
            RunRoot = runRoot,
            QuarantineRoot = quarantineRoot,
        };

        return (env, store, dispatcher, options, outboxPath);
    }

    private static ExecutionIdentity Operator(string name, string? tenant = null) =>
        new() { EffectiveUser = "user:" + name, RealUser = "user:" + name, IsAdmin = false, TenantId = tenant, Roles = [] };

    private static bool Permitted(ExecutionIdentity who, string permission) => who.RealUser switch
    {
        "user:attester" => true,
        "user:reconciler" => permission == HoldOperations.ReconcilePermission,
        _ => false
    };

    [Fact]
    public void Options_DefaultToDisabled_AndRejectInvalidEnabledConfigurations()
    {
        var defaults = new ColdCutoverOptions();
        Assert.False(defaults.Enabled);
        defaults.ValidateWhenEnabled(); // no-op when disabled

        var missingNode = new ColdCutoverOptions { Enabled = true, RunRoot = _root, QuarantineRoot = Path.Combine(_root, "q") };
        Assert.Throws<InvalidOperationException>(() => missingNode.ValidateWhenEnabled());

        var overlapping = new ColdCutoverOptions
        {
            Enabled = true,
            NodeId = "n1",
            RunRoot = _root,
            QuarantineRoot = Path.Combine(_root, "nested-quarantine")
        };
        Assert.Throws<InvalidOperationException>(() => overlapping.ValidateWhenEnabled());

        var relative = new ColdCutoverOptions
        {
            Enabled = true,
            NodeId = "n1",
            RunRoot = "relative/runs",
            QuarantineRoot = Path.Combine(_root, "q")
        };
        Assert.Throws<InvalidOperationException>(() => relative.ValidateWhenEnabled());
    }

    [Fact]
    public async Task Runtime_WhenDisabled_RefusesOperationsAndHealthReportsDisabled()
    {
        var (env, store, dispatcher, options, outboxPath) = await CreateRigAsync(enabled: false);
        await using var _ = env;
        var runtime = new ColdCutoverRuntime(options, store, dispatcher);
        var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });

        Assert.False(runtime.IsEnabled);
        Assert.False(runtime.StartupBarrierComplete);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunStartupBarrierAsync(outbox));

        var trigger = await runtime.TriggerAsync(new ColdJobStart("job-1", "user:alice", OperationId: "op-1"));
        Assert.Equal(DispatchTriggerStatus.Refused, trigger.Status);
        Assert.Equal(ColdCutoverRuntime.DisabledCode, trigger.Code);

        var sched = await runtime.RunScheduledAsync("job-1");
        Assert.Equal(DispatchTriggerStatus.Refused, sched.Status);
        Assert.Equal(ColdCutoverRuntime.DisabledCode, sched.Code);

        var adHoc = await runtime.RunAdHocAsync(new ColdAdHocStart("ad-hoc", "user:alice", Operator("alice"), "PRINT 'hi';", OperationId: "op-2"));
        Assert.Equal(DispatchTriggerStatus.Refused, adHoc.Status);
        Assert.Equal(ColdCutoverRuntime.DisabledCode, adHoc.Code);

        var cancel = await runtime.CancelAsync("att-1", "user:alice", "op-3");
        Assert.Equal(DispatchOutcomeKind.Refused, cancel.Kind);
        Assert.Equal(ColdCutoverRuntime.DisabledCode, cancel.Code);

        var prune = await runtime.RunRetentionCycleAsync();
        Assert.Equal(DispatchOutcomeKind.Refused, prune.Kind);
        Assert.Equal(ColdCutoverRuntime.DisabledCode, prune.Code);

        var health = await runtime.GetHealthSnapshotAsync();
        Assert.False(health.Enabled);
        Assert.False(health.StartupBarrierComplete);
        Assert.Equal(DispatchSchema.SchemaVersion, health.SchemaVersion);
    }

    [Fact]
    public async Task Runtime_StartupBarrier_BlocksUntilPassed_AndFailsClosedOnLiveWorkerOrError()
    {
        var (env, store, dispatcher, options, outboxPath) = await CreateRigAsync(enabled: true);
        await using var _ = env;
        var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });

        // 0. Configuration setting alone must NOT open the barrier without active unsuspended AS-2.
        using (var unactivatedRuntime = new ColdCutoverRuntime(
            options, store, dispatcher,
            hasExternalLiveWorkers: _ => Task.FromResult(false)))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => unactivatedRuntime.RunStartupBarrierAsync(outbox));
            Assert.False(unactivatedRuntime.StartupBarrierComplete);
        }

        // Suspended AS-2 must also refuse the barrier.
        Assert.Equal(DispatchOutcomeKind.Acknowledged,
            (await store.ActivateAsync(ActivationLevels.As2, "op-act-susp", "cutover-test", [env.NodeAuthority], keepSuspended: true)).Kind);
        using (var suspendedRuntime = new ColdCutoverRuntime(
            options, store, dispatcher,
            hasExternalLiveWorkers: _ => Task.FromResult(false)))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => suspendedRuntime.RunStartupBarrierAsync(outbox));
            Assert.False(suspendedRuntime.StartupBarrierComplete);
        }

        // Activate AS-2 unsuspended so remaining barrier checks test their specific guards.
        Assert.Equal(DispatchOutcomeKind.Acknowledged,
            (await store.ActivateAsync(ActivationLevels.As2, "op-act-live", "cutover-test", [env.NodeAuthority])).Kind);

        // 0b. Missing explicit liveness evidence must fail closed.
        using (var noEvidenceRuntime = new ColdCutoverRuntime(options, store, dispatcher))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => noEvidenceRuntime.RunStartupBarrierAsync(outbox));
            Assert.False(noEvidenceRuntime.StartupBarrierComplete);
        }

        // 1. Live worker probe reports true -> barrier MUST refuse, and retention before barrier MUST refuse.
        using (var liveRuntime = new ColdCutoverRuntime(
            options, store, dispatcher,
            hasExternalLiveWorkers: _ => Task.FromResult(true)))
        {
            var beforeBarrier = await liveRuntime.TriggerAsync(new ColdJobStart("job-1", "user:alice", OperationId: "op-before"));
            Assert.Equal(DispatchTriggerStatus.Refused, beforeBarrier.Status);
            Assert.Equal(ColdCutoverRuntime.StartupBarrierPendingCode, beforeBarrier.Code);
            var pruneBeforeBarrier = await liveRuntime.RunRetentionCycleAsync();
            Assert.Equal(DispatchOutcomeKind.Refused, pruneBeforeBarrier.Kind);
            Assert.Equal(ColdCutoverRuntime.StartupBarrierPendingCode, pruneBeforeBarrier.Code);
            await Assert.ThrowsAnyAsync<Exception>(() => liveRuntime.RunStartupBarrierAsync(outbox));
            Assert.False(liveRuntime.StartupBarrierComplete);
        }

        // 2. Live worker probe throws -> barrier MUST fail closed.
        using (var throwingRuntime = new ColdCutoverRuntime(
            options, store, dispatcher,
            hasExternalLiveWorkers: _ => throw new IOException("probe unavailable")))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => throwingRuntime.RunStartupBarrierAsync(outbox));
            Assert.False(throwingRuntime.StartupBarrierComplete);
        }

        // 2b. Registry entry for a live worker under a different node identity still blocks startup.
        var registry = new ColdWorkerLivenessRegistry(options.RunRoot!);
        var psi = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("powershell", ["-NoProfile", "-Command", "Start-Sleep 30"])
            : new System.Diagnostics.ProcessStartInfo("sh", ["-c", "sleep 30"]);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        using (var child = System.Diagnostics.Process.Start(psi)!)
        {
            try
            {
                registry.RecordBeforeLaunch(ColdWorkerLivenessRecord.FromProcess(
                    "att-prior",
                    "other-node#1",
                    Path.Combine(options.RunRoot!, "att-prior"),
                    child,
                    OperatingSystem.IsWindows() ? "powershell.exe" : "sh"));
                using var blockedByRegistry = new ColdCutoverRuntime(
                    options, store, dispatcher,
                    hasExternalLiveWorkers: _ => Task.FromResult(false));
                await Assert.ThrowsAnyAsync<Exception>(() => blockedByRegistry.RunStartupBarrierAsync(outbox));
                Assert.False(blockedByRegistry.StartupBarrierComplete);
            }
            finally
            {
                try { if (!child.HasExited) child.Kill(entireProcessTree: true); child.WaitForExit(); } catch { }
                registry.RemoveAfterRetirement("att-prior");
            }
        }

        // 3. Live worker probe reports false -> barrier passes, health reflects completion,
        //    and exclusive root ownership stays held until Dispose().
        using (var cleanRuntime = new ColdCutoverRuntime(
            options, store, dispatcher,
            hasExternalLiveWorkers: _ => Task.FromResult(false)))
        {
            var sweep = await cleanRuntime.RunStartupBarrierAsync(outbox);
            Assert.True(cleanRuntime.StartupBarrierComplete);
            Assert.Equal(0, sweep.Orphans);
            Assert.Equal(0, sweep.Faults);

            var health = await cleanRuntime.GetHealthSnapshotAsync();
            Assert.True(health.Enabled);
            Assert.True(health.StartupBarrierComplete);
            Assert.Equal(DispatchSchema.SchemaVersion, health.SchemaVersion);
            Assert.Equal(0, health.ActiveWorkers);
            Assert.Equal(0, health.PendingAudits);
            Assert.Equal(0, health.OpenHolds);
            Assert.Equal(0, health.ActiveQuarantines);
            Assert.False(health.CapacitySaturated);

            // Second runtime on the same roots MUST be refused while cleanRuntime lives.
            using var competingRuntime = new ColdCutoverRuntime(
                options, store, dispatcher,
                hasExternalLiveWorkers: _ => Task.FromResult(false));
            await Assert.ThrowsAnyAsync<Exception>(() => competingRuntime.RunStartupBarrierAsync(outbox));
            Assert.False(competingRuntime.StartupBarrierComplete);
        }

        // After cleanRuntime.Dispose(), a successor runtime can acquire the roots and pass.
        using (var successorRuntime = new ColdCutoverRuntime(
            options, store, dispatcher,
            hasExternalLiveWorkers: _ => Task.FromResult(false)))
        {
            var sweep = await successorRuntime.RunStartupBarrierAsync(outbox);
            Assert.True(successorRuntime.StartupBarrierComplete);
            Assert.Equal(0, sweep.Faults);
        }
    }

    [Fact]
    public async Task OperatorService_EnforcesPermissions_TenantIsolation_AndEffectsUnknownProducesNoCompletion()
    {
        var (env, store, dispatcher, _, _) = await CreateRigAsync(enabled: true);
        await using var _ = env;
        var holds = new HoldOperations(store, Permitted, (_, _) => Task.FromResult(ProducerSighting.Gone));
        var ops = new ColdCutoverOperatorService(store, holds);

        var job = await env.CreateJobAsync("cutover-held");
        var fence = await env.LeaseAsync(job);
        var (_, grant, hold) = await env.HeldAttemptAsync(job, fence);
        Assert.Equal(DispatchOutcomeKind.Acknowledged, (await env.Store.ReleaseJobLeaseAsync(job, "owner-a", fence)).Kind);

        var unauthorized = Operator("outsider");
        var reconciler = Operator("reconciler");
        var attester = Operator("attester");
        var otherTenant = Operator("reconciler", tenant: "tenant-other");

        // Unauthorized denied.
        Assert.Equal(HoldOperations.NotPermitted, (await ops.ListHoldsAsync(unauthorized)).Code);
        // Separate permission: reconciler cannot attest.
        Assert.Equal(HoldOperations.NotPermitted,
            (await ops.AttestHoldAsync(reconciler, hold, grant.ProducerId, RetirementPart.Both, "r", "ack", "op-attest-deny")).Code);
        // Tenant isolation: another tenant cannot see the hold.
        Assert.Equal(DispatchOutcomeKind.Refused, (await ops.GetHoldAsync(otherTenant, hold)).Kind);

        // EffectsUnknown settlement succeeds without emitting a completion_outbox row.
        var beforeCompletions = await env.CountAsync("SELECT COUNT(*) FROM completion_outbox;");
        var settled = await ops.SettleHoldAsync(reconciler, hold, HoldDisposition.EffectsUnknown, "ambiguous outcome", "op-settle-eu");
        Assert.Equal(DispatchOutcomeKind.Acknowledged, settled.Kind);
        var afterCompletions = await env.CountAsync("SELECT COUNT(*) FROM completion_outbox;");
        Assert.Equal(beforeCompletions, afterCompletions);

        // Attester can attest after reconciler check.
        var attested = await ops.AttestHoldAsync(attester, hold, grant.ProducerId, RetirementPart.Both, "confirmed gone", "ack-gone", "op-attest-ok");
        Assert.Equal(DispatchOutcomeKind.Acknowledged, attested.Kind);

        // Verify schema reports 0 problems.
        await using var conn = await env.Provider.OpenAsync(CancellationToken.None);
        await using var tx = await env.Provider.BeginAsync(conn, CancellationToken.None);
        var schemaProblems = await ops.VerifySchemaAsync(env.Provider, conn, tx);
        Assert.Empty(schemaProblems);
        await tx.CommitAsync();

        // Admin fence & recovery interval.
        var fenced = await ops.FenceAsync([(env.Node.NodeId, env.NodeAuthority)], "admin-op", "cutover drill");
        Assert.Equal(DispatchOutcomeKind.Acknowledged, fenced.Kind);
        var interval = await ops.ReadRecoveryIntervalAsync();
        Assert.Equal(DispatchOutcomeKind.Replayed, interval.Kind);
        Assert.True(interval.Value!.FencedAtUs >= interval.Value.LastAuthorityUs);
    }

    [Fact]
    public async Task CompletionCoordinator_SkipsUnverified_AcksDeliveredOnce_AndLeavesUncertainUnacked()
    {
        var (env, store, _, _, _) = await CreateRigAsync(enabled: true);
        await using var _ = env;
        var coordinator = new ColdCompletionSubscriptionCoordinator(store, "portal-sub");
        Assert.Equal(DispatchOutcomeKind.Acknowledged, (await coordinator.RegisterConsumerAsync()).Kind);

        var nowUs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
        await env.ExecAsync("""
            INSERT INTO completion_outbox(completion_id, tenant_key, job_id, occurrence_id, status, resolved_at_us, retain_until_us)
            VALUES
              ('c-ok', 'default', 'j1', 'o1', @ok, @now, @later),
              ('c-uncertain', 'default', 'j2', 'o2', @ok, @now, @later),
              ('c-unverified', 'default', 'j3', 'o3', 'EFFECTS_UNKNOWN', @now, @later);
            """, ("@ok", CompletionStatuses.Success), ("@now", nowUs), ("@later", nowUs + 86_400_000_000L));

        var calls = new List<string>();
        var first = await coordinator.DeliverPendingAsync((rec, _) =>
        {
            calls.Add(rec.CompletionId);
            return Task.FromResult(rec.CompletionId == "c-ok"
                ? CompletionDeliveryState.Delivered
                : CompletionDeliveryState.Uncertain);
        });

        Assert.Equal(1, first.Delivered);
        Assert.Equal(1, first.Uncertain);
        Assert.Equal(1, first.SkippedUnverified);
        Assert.Equal(0, first.Failed);
        Assert.DoesNotContain("c-unverified", calls);

        // Second pass (even on a brand-new coordinator instance after restart):
        // c-ok is already acknowledged and c-uncertain is durably held — NEITHER is resent automatically.
        var restarted = new ColdCompletionSubscriptionCoordinator(store, "portal-sub");
        var retried = new List<string>();
        var second = await restarted.DeliverPendingAsync((rec, _) =>
        {
            retried.Add(rec.CompletionId);
            return Task.FromResult(CompletionDeliveryState.Delivered);
        });
        Assert.Empty(retried);
        Assert.Equal(0, second.Delivered);
        Assert.Equal(1, second.SkippedUnverified);
        Assert.Equal(1, second.HeldCount);
    }

    [Fact]
    public async Task HeldCompletionDeliveries_CanBeListed_RequireAudit_AndSettleCleanly()
    {
        var (env, store, _, _, _) = await CreateRigAsync(enabled: true);
        await using var _ = env;
        var ops = new ColdCutoverOperatorService(store, new HoldOperations(store, Permitted, (_, _) => Task.FromResult(ProducerSighting.Gone)));
        var coordinator = new ColdCompletionSubscriptionCoordinator(store, "portal-sub");
        Assert.Equal(DispatchOutcomeKind.Acknowledged, (await coordinator.RegisterConsumerAsync()).Kind);

        var nowUs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
        await env.ExecAsync("""
            INSERT INTO completion_outbox(completion_id, tenant_key, job_id, occurrence_id, status, resolved_at_us, retain_until_us)
            VALUES
              ('c-confirm', 'default', 'j1', 'o1', @ok, @now, @later),
              ('c-abandon', 'default', 'j2', 'o2', @ok, @now, @later),
              ('c-retry',   'default', 'j3', 'o3', @ok, @now, @later);
            """, ("@ok", CompletionStatuses.Success), ("@now", nowUs), ("@later", nowUs + 86_400_000_000L));

        var first = await coordinator.DeliverPendingAsync((_, _) => Task.FromResult(CompletionDeliveryState.Uncertain));
        Assert.Equal(3, first.HeldCount);

        var held = await ops.ListHeldDeliveriesAsync("portal-sub");
        Assert.Equal(DispatchOutcomeKind.Replayed, held.Kind);
        Assert.Equal(3, held.Value!.Count);

        var heldAll = await ops.ListHeldDeliveriesAsync(null);
        Assert.Equal(DispatchOutcomeKind.Replayed, heldAll.Kind);
        Assert.Equal(3, heldAll.Value!.Count);

        // Unaudited settlement MUST be refused.
        var denied = await ops.SettleHeldDeliveryAsync(
            "portal-sub", "c-confirm", HeldDeliveryResolution.ConfirmDelivered, "", "missing actor", "op-bad");
        Assert.Equal(DispatchOutcomeKind.Refused, denied.Kind);
        Assert.Equal(DispatchCodes.AcknowledgementRequired, denied.Code);

        // ConfirmDelivered and Abandon clear held entries without resending.
        Assert.Equal(DispatchOutcomeKind.Acknowledged,
            (await ops.SettleHeldDeliveryAsync("portal-sub", "c-confirm", HeldDeliveryResolution.ConfirmDelivered,
                "operator:alice", "confirmed by receipt", "op-confirm")).Kind);
        Assert.Equal(DispatchOutcomeKind.Acknowledged,
            (await ops.SettleHeldDeliveryAsync("portal-sub", "c-abandon", HeldDeliveryResolution.Abandon,
                "operator:alice", "recipient decommissioned", "op-abandon")).Kind);

        // ReleaseForRetry allows one explicit operator-authorized retry.
        Assert.Equal(DispatchOutcomeKind.Acknowledged,
            (await ops.SettleHeldDeliveryAsync("portal-sub", "c-retry", HeldDeliveryResolution.ReleaseForRetry,
                "operator:alice", "transient outage cleared", "op-retry")).Kind);

        var resent = new List<string>();
        var second = await coordinator.DeliverPendingAsync((rec, _) =>
        {
            resent.Add(rec.CompletionId);
            return Task.FromResult(CompletionDeliveryState.Delivered);
        });
        Assert.Equal(["c-retry"], resent);
        Assert.Equal(1, second.Delivered);
        Assert.Equal(0, second.HeldCount);
        Assert.Empty((await ops.ListHeldDeliveriesAsync("portal-sub")).Value!);
    }

    [Fact]
    public async Task ActiveDelivery_IsNotListedOrSettledWhileSending_AndCannotBeSentTwice()
    {
        var (env, store, _, _, _) = await CreateRigAsync(enabled: true);
        await using var _ = env;
        var ops = new ColdCutoverOperatorService(store, new HoldOperations(store, Permitted, (_, _) => Task.FromResult(ProducerSighting.Gone)));
        var coordinator = new ColdCompletionSubscriptionCoordinator(store, "portal-sub");
        Assert.Equal(DispatchOutcomeKind.Acknowledged, (await coordinator.RegisterConsumerAsync()).Kind);

        var nowUs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
        await env.ExecAsync("""
            INSERT INTO completion_outbox(completion_id, tenant_key, job_id, occurrence_id, status, resolved_at_us, retain_until_us)
            VALUES ('c-inflight', 'default', 'j1', 'o1', @ok, @now, @later);
            """, ("@ok", CompletionStatuses.Success), ("@now", nowUs), ("@later", nowUs + 86_400_000_000L));

        var sent = 0;
        var settledWhileSending = DispatchOutcomeKind.Acknowledged;
        IReadOnlyList<HeldCompletionDelivery>? listedWhileSending = null;

        await coordinator.DeliverPendingAsync(async (_, _) =>
        {
            sent++;
            listedWhileSending = (await ops.ListHeldDeliveriesAsync(null)).Value;
            settledWhileSending = (await ops.SettleHeldDeliveryAsync(
                "portal-sub", "c-inflight", HeldDeliveryResolution.ReleaseForRetry,
                "operator:alice", "premature retry", "op-premature")).Kind;
            await coordinator.DeliverPendingAsync((_, _) =>
            {
                sent++;
                return Task.FromResult(CompletionDeliveryState.Delivered);
            });
            return CompletionDeliveryState.Delivered;
        });

        Assert.Equal(1, sent);
        Assert.Empty(listedWhileSending!);
        Assert.Equal(DispatchOutcomeKind.Refused, settledWhileSending);
    }

    [Fact]
    public void BackupClassification_CoversEveryDispatchSchemaTable_AndEnforcesFrozenVersion()
    {
        var tables = DispatchTableBackupClassification.ExtractSchemaTables();
        Assert.Equal(20, tables.Count);
        var problems = DispatchTableBackupClassification.ValidateCompleteness(tables);
        Assert.Empty(problems);

        Assert.Equal(2, DispatchSchema.SchemaVersion);
        DispatchTableBackupClassification.VerifyFrozenSchemaVersion(DispatchSchema.SchemaVersion);
        Assert.Throws<InvalidOperationException>(() => DispatchTableBackupClassification.VerifyFrozenSchemaVersion(1));
        Assert.Throws<InvalidOperationException>(() => DispatchTableBackupClassification.VerifyFrozenSchemaVersion(99));

        var inventoryByTable = ETL_SQL.Core.Portability.SharedBackupSurfaceInventory.Surfaces
            .Where(s => s.Host == ETL_SQL.Core.Portability.SurfaceHost.Orchestrator)
            .ToDictionary(s => s.PhysicalName, StringComparer.OrdinalIgnoreCase);
        foreach (var table in tables)
        {
            Assert.True(inventoryByTable.TryGetValue(table, out var surface),
                $"Dispatch table '{table}' is missing from SharedBackupSurfaceInventory.");
            Assert.Equal(ETL_SQL.Core.Portability.SurfaceBackupDisposition.Excluded, surface.BackupDisposition);
        }
        Assert.DoesNotContain(
            ETL_SQL.Core.Portability.SharedBackupSurfaceInventory.Surfaces,
            s => s.PhysicalName.Contains("dispatch-activation", StringComparison.OrdinalIgnoreCase)
                 && s.BackupDisposition != ETL_SQL.Core.Portability.SurfaceBackupDisposition.Excluded);

        var withExtra = tables.Append("unclassified_future_table").ToArray();
        Assert.Contains(DispatchTableBackupClassification.ValidateCompleteness(withExtra),
            p => p.Contains("unclassified_future_table", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LegacyPruneHistory_SkipsDispatchProtectedRows_AndPrunesOlderUnprotectedRows()
    {
        var (env, _, _, _, _) = await CreateRigAsync(enabled: true);
        await using var _ = env;

        var oldStart = DateTime.Now.AddDays(-60).ToString("O");
        var protectedJob = await env.CreateJobAsync("protected-legacy");
        var fence = await env.LeaseAsync(protectedJob);
        var (attempt, _, _) = await env.HeldAttemptAsync(protectedJob, fence);
        await env.Store.ReleaseJobLeaseAsync(protectedJob, "owner-a", fence);

        var protectedHistoryId = await env.CountAsync(
            "SELECT history_id FROM dispatch_attempts WHERE attempt_id = @a;",
            ("@a", attempt.AttemptId));

        // Age both the protected history row (via valid version ticket) and an unrelated unprotected legacy row past retention.
        await env.ExecAsync(
            "UPDATE dispatch_attempts SET history_version = COALESCE(history_version, 0) + 1 WHERE attempt_id = @a;",
            ("@a", attempt.AttemptId));
        await env.ExecAsync(
            "UPDATE job_history SET status = 'SUCCESS', start_time = @t, dd_version = COALESCE(dd_version, 0) + 1 WHERE id = @id;",
            ("@t", oldStart), ("@id", protectedHistoryId));
        await env.ExecAsync("""
            INSERT INTO job_history (tenant_id, job_id, job_name, status, start_time, end_time)
            VALUES ('default', 'legacy-unprotected', 'legacy-unprotected', 'SUCCESS', @t, @t);
            """, ("@t", oldStart));

        var beforeUnprotected = await env.CountAsync(
            "SELECT COUNT(*) FROM job_history WHERE job_id = 'legacy-unprotected';");
        Assert.Equal(1, beforeUnprotected);

        var pruned = await env.Legacy.PruneHistoryAsync(TimeSpan.FromDays(30));
        Assert.Equal(1, pruned);
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM job_history WHERE job_id = 'legacy-unprotected';"));
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM job_history WHERE id = @id;", ("@id", protectedHistoryId)));
    }

    [Fact]
    public async Task OrphanedLivenessRecord_RequiresAuditedOperatorClear_AndRefusesLiveLocalWorker()
    {
        var (env, store, dispatcher, options, outboxPath) = await CreateRigAsync(enabled: true);
        await using var _ = env;
        var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        var ops = new ColdCutoverOperatorService(store, new HoldOperations(store, Permitted, (_, _) => Task.FromResult(ProducerSighting.Gone)));
        var registry = new ColdWorkerLivenessRegistry(options.RunRoot!);

        Assert.Equal(DispatchOutcomeKind.Acknowledged,
            (await store.ActivateAsync(ActivationLevels.As2, "op-act", "liveness-clear", [env.NodeAuthority])).Kind);

        // Record a foreign-container orphan (blocks startup barrier fail-closed).
        registry.RecordBeforeLaunch(new ColdWorkerLivenessRecord(
            "att-orphan", env.Node.NodeId, options.RunRoot!, 999999, DateTimeOffset.UtcNow.Ticks, "etl-sql",
            HostIdentity: ColdWorkerLivenessRegistry.GetCurrentHostIdentity(),
            ContainerIdentity: "container:gone-container"));

        using (var blocked = new ColdCutoverRuntime(options, store, dispatcher, hasExternalLiveWorkers: _ => Task.FromResult(false)))
            await Assert.ThrowsAnyAsync<Exception>(() => blocked.RunStartupBarrierAsync(outbox));

        var listed = ops.ListWorkerLivenessRecords(options.RunRoot!);
        Assert.Single(listed);
        Assert.Equal("foreign-container", listed[0].Reason);

        // Unaudited clear MUST be refused.
        Assert.Equal(DispatchCodes.AcknowledgementRequired,
            (await ops.ClearOrphanedWorkerLivenessRecordAsync(options.RunRoot!, "att-orphan", "", "r", "op-bad")).Code);

        // Confirmed live local worker MUST be refused even with audit fields.
        var psi = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("powershell", ["-NoProfile", "-Command", "Start-Sleep 30"])
            : new System.Diagnostics.ProcessStartInfo("sh", ["-c", "sleep 30"]);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        using (var child = System.Diagnostics.Process.Start(psi)!)
        {
            try
            {
                registry.RecordBeforeLaunch(ColdWorkerLivenessRecord.FromProcess(
                    "att-local-live", env.Node.NodeId, options.RunRoot!, child, "shell"));
                var refuseLive = await ops.ClearOrphanedWorkerLivenessRecordAsync(
                    options.RunRoot!, "att-local-live", "operator:alice", "try clear live", "op-live");
                Assert.Equal(DispatchOutcomeKind.Refused, refuseLive.Kind);
                Assert.Equal(DispatchCodes.ProducersOutstanding, refuseLive.Code);
            }
            finally
            {
                try { if (!child.HasExited) child.Kill(entireProcessTree: true); child.WaitForExit(); } catch { }
                registry.RemoveAfterRetirement("att-local-live");
            }
        }

        // Audited clear removes the foreign-container orphan and unblocks startup.
        var cleared = await ops.ClearOrphanedWorkerLivenessRecordAsync(
            options.RunRoot!, "att-orphan", "operator:alice", "confirmed container exited", "op-clear-orphan");
        Assert.Equal(DispatchOutcomeKind.Acknowledged, cleared.Kind);
        Assert.Empty(ops.ListWorkerLivenessRecords(options.RunRoot!));

        using var clean = new ColdCutoverRuntime(options, store, dispatcher, hasExternalLiveWorkers: _ => Task.FromResult(false));
        await clean.RunStartupBarrierAsync(outbox);
        Assert.True(clean.StartupBarrierComplete);
    }

    [Fact]
    public async Task SR4_ApplyPolicyChangeAsync_FencesCancelsAndBlocksDisabledRuntime()
    {
        var (env, store, dispatcher, options, _) = await CreateRigAsync(enabled: true);
        await using var _ = env;

        var job = await env.CreateJobAsync("sr4-job");
        var fence = await env.LeaseAsync(job);
        var admit = await env.AdmitAsync(job, fence);
        var gate = dispatcher.PolicyGate;
        var reg = gate.Register(admit.AttemptId);
        Assert.True(reg.CanProceed);

        var parent = new EffectiveEnterprisePolicy(true, true, "Live", "v", null, DateTimeOffset.UnixEpoch,
            DateTimeOffset.MaxValue, null, null, new Dictionary<string, string?>())
        { PolicyHash = new string('f', 64) };
        var revoked = new PolicyChange(DateTimeOffset.UtcNow, true, false, false) { Revoked = true };

        // Disabled runtime must be a strict no-op.
        using (var disabledRuntime = new ColdCutoverRuntime(new ColdCutoverOptions { Enabled = false }, store, dispatcher))
        {
            var disabledActions = await disabledRuntime.ApplyPolicyChangeAsync(parent, revoked, "operator:sec", "sr4-off");
            Assert.Empty(disabledActions);
            Assert.True(reg.CanProceed);
        }

        // Enabled runtime fences via coordinator and sends cancel for every affected attempt.
        using var runtime = new ColdCutoverRuntime(options, store, dispatcher);
        var actions = await runtime.ApplyPolicyChangeAsync(parent, revoked, "operator:sec", "sr4-on");
        var action = Assert.Single(actions);
        Assert.Equal(admit.AttemptId, action.AttemptId);
        Assert.True(action.FenceDurable);
        Assert.False(reg.CanProceed);
        Assert.Equal(DispatchOutcomeKind.Acknowledged, action.CancelOutcome.Kind);
        Assert.NotNull(await env.TextAsync(
            "SELECT policy_fenced_at_us FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }
}
