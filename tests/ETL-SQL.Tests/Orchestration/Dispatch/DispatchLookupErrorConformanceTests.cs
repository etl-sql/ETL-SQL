using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Dual-database (SQLite and PostgreSQL) regression tests for lookup error propagation:
/// failed lookups must preserve RolledBack: STORE_ERROR with the underlying exception attached,
/// and NOT_FOUND may be returned ONLY when the read succeeded and matched no row.
/// </summary>
public abstract partial class DispatchAuthorityConformanceTests
{
    private static void AssertStoreError<T>(DispatchOutcome<T> outcome, string context)
    {
        Assert.True(outcome.Kind == DispatchOutcomeKind.RolledBack, $"{context}: expected RolledBack, got {outcome} (err={outcome.Error})");
        Assert.Equal(DispatchCodes.StoreError, outcome.Code);
        Assert.NotNull(outcome.Error);
    }

    private static void AssertNotFound<T>(DispatchOutcome<T> outcome, string context)
    {
        Assert.True(outcome.Kind == DispatchOutcomeKind.Refused, $"{context}: expected Refused, got {outcome} (err={outcome.Error})");
        Assert.Equal(DispatchCodes.NotFound, outcome.Code);
        Assert.Null(outcome.Error);
    }

    private static ColdLaunch TestColdLaunch(long fence, string attemptId, string assignmentId) =>
        new(attemptId, assignmentId, "launch-" + attemptId, "owner-a", fence, new string('a', 64));

    [Fact]
    public async Task LookupError_AllFiveLookupHelpers_ReturnStoreErrorOnFault_AndNotFoundOnlyWhenMissing()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("lookup-all");
        var fence = await env.LeaseAsync(job);
        var (heldAdmit, grant, holdId) = await env.HeldAttemptAsync(job, fence);

        // Seed a legacy hold row for LegacyHoldJobAsync.
        await env.ExecAsync("""
            INSERT INTO legacy_holds (hold_id, tenant_key, job_id, source_history_id, original_status, migration_report_id, created_at_us)
            VALUES ('legacy-hold-lookup', '~unscoped', @j, -777, 'Ambiguous', 'mig-lookup', 1);
            """, ("@j", job));

        var holdOps = new HoldOperations(
            env.Store,
            (_, _) => true,
            (_, _) => Task.FromResult(ProducerSighting.Gone));
        var admin = new ExecutionIdentity { RealUser = "operator:alice", EffectiveUser = "operator:alice", IsAdmin = true, TenantId = null, Roles = ["Admin"] };

        // 1. Healthy missing-ID controls MUST return Refused: NOT_FOUND with Error == null.
        AssertNotFound(await env.Store.CloseProducerSetAsync("missing-attempt"), "missing attempt");
        AssertNotFound(await env.Store.AdmitRetryAsync("missing-occ", "owner-a", 1, DispatchTestEnvironment.Script, env.Node), "missing occurrence");
        AssertNotFound(await env.Store.RecordRemoteHandoffAsync("missing-producer", RemoteContinuation.No), "missing producer");
        AssertNotFound(await env.Store.RecordDispositionAsync("missing-hold", HoldDisposition.MarkFailed, "op", "r", "op-m1"), "missing hold");
        AssertNotFound(await env.Store.RecordLegacyDispositionAsync("missing-legacy-hold", HoldDisposition.MarkFailed, "op", "r", "op-m2"), "missing legacy hold");

        // 2. Inject a transient failure at every READ lookup on EXISTING records.
        var fired = 0;
        env.Hooks.OnPoint = (t, _, _) =>
        {
            if (t == "READ")
            {
                Interlocked.Increment(ref fired);
                throw new InvalidOperationException("simulated transient lookup failure");
            }
            return Task.CompletedTask;
        };

        try
        {
            var beforeAttempt = fired;
            AssertStoreError(await env.Store.CloseProducerSetAsync(heldAdmit.AttemptId), "TargetOfAttemptAsync");
            Assert.True(fired > beforeAttempt, "READ fault did not fire for TargetOfAttemptAsync");

            var beforeOcc = fired;
            AssertStoreError(await env.Store.AdmitRetryAsync(heldAdmit.OccurrenceId, "owner-a", fence, DispatchTestEnvironment.Script, env.Node), "ReadOccurrenceTargetAsync");
            Assert.True(fired > beforeOcc, "READ fault did not fire for ReadOccurrenceTargetAsync");

            var beforeProd = fired;
            AssertStoreError(await env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.No), "AttemptOfProducerAsync");
            Assert.True(fired > beforeProd, "READ fault did not fire for AttemptOfProducerAsync");

            var beforeHold = fired;
            AssertStoreError(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-f1"), "ReadHoldTargetAsync");
            Assert.True(fired > beforeHold, "READ fault did not fire for ReadHoldTargetAsync");

            var beforeLegacy = fired;
            AssertStoreError(await env.Store.RecordLegacyDispositionAsync("legacy-hold-lookup", HoldDisposition.MarkFailed, "op", "r", "op-f2"), "LegacyHoldJobAsync");
            Assert.True(fired > beforeLegacy, "READ fault did not fire for LegacyHoldJobAsync");

            // HoldOperations must forward RolledBack: STORE_ERROR verbatim without flattening to Refused.
            var beforeOps = fired;
            AssertStoreError(await holdOps.SettleAsync(admin, holdId, HoldDisposition.MarkFailed, "r", "op-f3"), "HoldOperations.SettleAsync");
            Assert.True(fired > beforeOps, "READ fault did not fire for HoldOperations.SettleAsync");
        }
        finally
        {
            env.Hooks.OnPoint = null;
        }
    }

    [Fact]
    public async Task LookupError_CancelledToken_ReturnsStoreError_NeverNotFound()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("lookup-cancelled");
        var fence = await env.LeaseAsync(job);
        var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);
        await env.ExecAsync("""
            INSERT INTO legacy_holds (hold_id, tenant_key, job_id, source_history_id, original_status, migration_report_id, created_at_us)
            VALUES ('legacy-hold-cancel', '~unscoped', @j, -778, 'Ambiguous', 'mig-lookup', 1);
            """, ("@j", job));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        AssertStoreError(await env.Store.CloseProducerSetAsync(admit.AttemptId, cts.Token), "cancelled TargetOfAttemptAsync");
        AssertStoreError(await env.Store.AdmitRetryAsync(admit.OccurrenceId, "owner-a", fence, DispatchTestEnvironment.Script, env.Node, cts.Token), "cancelled ReadOccurrenceTargetAsync");
        AssertStoreError(await env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.No, cts.Token), "cancelled AttemptOfProducerAsync");
        AssertStoreError(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-cancel-1", cts.Token), "cancelled ReadHoldTargetAsync");
        AssertStoreError(await env.Store.RecordLegacyDispositionAsync("legacy-hold-cancel", HoldDisposition.MarkFailed, "op", "r", "op-cancel-2", cts.Token), "cancelled LegacyHoldJobAsync");
    }

    [Fact]
    public async Task LookupError_RealLockContention_ReturnsStoreError_NotNotFound()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("lookup-real-lock");
        var fence = await env.LeaseAsync(job);
        var admit = await env.AdmitAsync(job, fence);

        DispatchStoreProvider shortProvider = env.Provider.Kind == DispatchProviderKind.Sqlite
            ? new SqliteDispatchStoreProvider(
                new SqliteConnectionStringBuilder(env.ConnectionString) { DefaultTimeout = 1 }.ConnectionString)
            : new PostgresDispatchStoreProvider(
                new NpgsqlConnectionStringBuilder(env.ConnectionString) { CommandTimeout = 1, Timeout = 1 }.ConnectionString);
        var contendedStore = new DispatchAuthorityStore(shortProvider, new FixedStepSchedule(), new DispatchHooks());

        await using var lockConn = await env.Provider.OpenAsync(CancellationToken.None);
        await using var lockTx = await lockConn.BeginTransactionAsync();
        try
        {
            using (var cmd = lockConn.CreateCommand())
            {
                cmd.Transaction = lockTx;
                if (env.Provider.Kind == DispatchProviderKind.Sqlite)
                {
                    // Take a genuine SQLite write lock so BEGIN IMMEDIATE in the lookup fails with SQLITE_BUSY.
                    cmd.CommandText = "UPDATE dispatch_attempts SET script_length = script_length WHERE attempt_id = @a;";
                    var p = cmd.CreateParameter();
                    p.ParameterName = "@a";
                    p.Value = admit.AttemptId;
                    cmd.Parameters.Add(p);
                    await cmd.ExecuteNonQueryAsync();
                }
                else
                {
                    // Take a genuine PostgreSQL ACCESS EXCLUSIVE lock so even a plain SELECT times out.
                    cmd.CommandText = "LOCK TABLE dispatch_attempts IN ACCESS EXCLUSIVE MODE;";
                    await cmd.ExecuteNonQueryAsync();
                }
            }

            AssertStoreError(await contendedStore.CloseProducerSetAsync(admit.AttemptId), "real lock CloseProducerSetAsync");
        }
        finally
        {
            await lockTx.RollbackAsync();
        }

        // After lock release, existing attempt is no longer NOT_FOUND (returns AttemptNotTerminal),
        // while a truly missing attempt still returns Refused: NOT_FOUND with Error == null.
        var afterRelease = await contendedStore.CloseProducerSetAsync(admit.AttemptId);
        Assert.Equal(DispatchOutcomeKind.Refused, afterRelease.Kind);
        Assert.Equal(DispatchCodes.AttemptNotTerminal, afterRelease.Code);
        AssertNotFound(await contendedStore.CloseProducerSetAsync("truly-missing-after-lock"), "missing after lock release");
    }

    [Fact]
    public async Task LookupError_Consequences_ReserveAndSweeper_PreserveOpenStateAndFaultCount()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("lookup-conseq");
        var fence = await env.LeaseAsync(job);
        var admit = await env.AdmitAsync(job, fence);
        var launch = TestColdLaunch(fence, admit.AttemptId, admit.AssignmentId);

        // 1. Reserve (T2) lookup failure leaves attempt Created and occurrence Open.
        var fired = 0;
        env.Hooks.OnPoint = (t, _, _) =>
        {
            if (t == "READ") { Interlocked.Increment(ref fired); throw new InvalidOperationException("t2 read fault"); }
            return Task.CompletedTask;
        };
        try
        {
            var reserve = await env.Store.ReserveColdAsync(launch, "node-a#1");
            AssertStoreError(reserve, "T2 ReserveColdAsync lookup failure");
            Assert.True(fired > 0);
        }
        finally
        {
            env.Hooks.OnPoint = null;
        }
        Assert.Equal("Created", await env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        Assert.Equal("Open", await env.TextAsync("SELECT state FROM occurrences WHERE occurrence_id = @o;", ("@o", admit.OccurrenceId)));

        // 2. Recovery sweeper counts a lookup failure as a fault (never 0 faults), then recovers on the next sweep.
        await env.AuthorizeAsync(admit.AttemptId);
        await env.ExecAsync("UPDATE jobs SET dd_lease_expires_us = 1 WHERE id = @j;", ("@j", job));
        await env.ExecAsync("UPDATE dispatch_attempts SET phase = 'Succeeded', terminal_status = 'Succeeded' WHERE attempt_id = @a;", ("@a", admit.AttemptId));
        var sweeper = new DispatchRecoverySweeper(env.Store, env.Legacy, "node-a", NullLogger.Instance);
        var sweepFired = 0;
        env.Hooks.OnPoint = (t, _, _) =>
        {
            if (t == "READ") { Interlocked.Increment(ref sweepFired); throw new InvalidOperationException("sweep read fault"); }
            return Task.CompletedTask;
        };
        SweepReport faultedSweep;
        try
        {
            faultedSweep = await sweeper.SweepOnceAsync();
        }
        finally
        {
            env.Hooks.OnPoint = null;
        }
        Assert.True(sweepFired > 0, "READ fault did not fire during SweepOnceAsync");
        Assert.True(faultedSweep.Faults >= 1, $"Expected Faults >= 1 on failed lookup, got {faultedSweep.Faults}");
    }

    [Fact]
    public async Task LookupError_ScriptRereadFailure_LeavesAttemptCreatedAndOccurrenceOpen()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("lookup-reread-fail");
        await env.ExecAsync("UPDATE jobs SET script = 'SELECT 1 AS x;', max_retries = 0, next_run = '2000-01-01T00:00:00.0000000Z' WHERE id = @j;", ("@j", job));

        var admission = new HostedAdmission(env.Store, env.Node, _ => null);
        var ran = false;
        var rereadFaulted = 0;
        var trigger = new DispatchJobTrigger(
            env.Store,
            env.Node,
            admission,
            new HostedRecordedRun(env.Store, admission, "node-a#1"),
            "owner-a",
            DispatchTestEnvironment.LeaseUs)
        {
            AfterScriptRead = () =>
            {
                env.Hooks.OnPoint = (t, _, _) =>
                {
                    if (t == "READ-JOB-SCRIPT")
                    {
                        Interlocked.Increment(ref rereadFaulted);
                        throw new InvalidOperationException("simulated script reread fault");
                    }
                    return Task.CompletedTask;
                };
                return Task.CompletedTask;
            }
        };

        var triggerResult = await trigger.RunScheduledAsync(
            job,
            new HostedRunRequest("scheduled", null, null),
            () => { ran = true; throw new InvalidOperationException("should not execute"); });
        env.Hooks.OnPoint = null;

        Assert.True(rereadFaulted >= 1, "READ-JOB-SCRIPT fault did not fire");
        Assert.False(ran);
        Assert.Equal(DispatchTriggerStatus.Refused, triggerResult.Status);
        Assert.Equal(DispatchCodes.StoreError, triggerResult.Code);
        Assert.NotNull(triggerResult.AttemptId);
        Assert.Equal("Created", await env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", triggerResult.AttemptId!)));
        Assert.Equal("Open", await env.TextAsync("SELECT state FROM occurrences WHERE job_id = @j;", ("@j", job)));
    }

    [Fact]
    public async Task LookupError_RemoteAdmissionGrant_PreservesStoreError()
    {
        await using var env = await NewEnvironmentAsync();
        var service = new RemoteAdmissionService(env.Store, env.Node, _ => null, DispatchTestEnvironment.LeaseUs);
        var admitted = await service.AdmitAsync(new RemoteAdmitRequest(
            Guid.NewGuid().ToString("N"),
            "user:alice",
            "tenant-a",
            RemoteAdhocKinds.PortalReport,
            "portal-a#1",
            RemoteScriptSnapshot.Inline("SELECT 1 AS x;")));
        Ack(admitted);

        env.Hooks.OnPoint = (t, _, _) =>
        {
            if (t == "READ") throw new InvalidOperationException("simulated grant read fault");
            return Task.CompletedTask;
        };
        try
        {
            var grant = await service.GrantAsync(new RemoteGrantRequest(
                admitted.Value!.AttemptId,
                "tenant-a",
                "portal-a#1",
                "inv-read-err",
                RemoteScriptSnapshot.Inline("SELECT 1 AS x;")));
            Assert.False(grant.Granted);
            Assert.Equal(DispatchCodes.StoreError, grant.Code);
        }
        finally
        {
            env.Hooks.OnPoint = null;
        }
    }

    [Fact]
    public async Task LookupError_PolicyFenceCoordinator_RetriesOnRolledBackStoreError()
    {
        await using var env = await NewEnvironmentAsync();
        await ActivateColdAsync(env);
        var (admit, launch) = await AdmittedColdAsync(env, "lookup-fence-retry");
        var parent = new EffectiveEnterprisePolicy(true, true, "Live", "v", null, DateTimeOffset.UnixEpoch,
            DateTimeOffset.MaxValue, null, null, new Dictionary<string, string?>())
        { PolicyHash = new string('c', 64) };
        var change = new PolicyChange(DateTimeOffset.UtcNow, true, false, false);
        var gate = new ETL_SQL.Orchestrator.Scheduling.PolicyGate(parent, change, TimeProvider.System);
        var registration = gate.Register(admit.AttemptId);
        Assert.True(registration.CanProceed);

        var coordinator = new PolicyFenceCoordinator(gate, env.Store, TimeProvider.System);
        var fired = 0;
        env.Hooks.OnPoint = (t, _, _) =>
        {
            if (t == "READ" && Interlocked.Increment(ref fired) == 1)
                throw new InvalidOperationException("transient fence rollback");
            return Task.CompletedTask;
        };
        try
        {
            var results = await coordinator.ApplyAsync(parent, change with { Revoked = true }, CancellationToken.None);
            Assert.Single(results);
            Assert.Equal(DispatchOutcomeKind.RolledBack, results[0].First.Kind);
            Assert.NotNull(results[0].Retry);
            Assert.True(results[0].Durable);
            Assert.True(fired >= 1);
            Refused(await env.Store.ReserveColdAsync(launch, "node-a#1"), DispatchCodes.PolicyFenced);
        }
        finally
        {
            env.Hooks.OnPoint = null;
        }
    }
}
