using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Verifies audit spool import after confirmed local process termination (without closing
/// remote continuation or producer_set_closed), refusal of unretired or ambiguous attempts,
/// retention protection, and fail-closed startup live-worker probing.
/// </summary>
public sealed class AuditImportLocalRetirementTests
{
    private static async Task<DispatchTestEnvironment> CreateEnvAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql-audit-local-{Guid.NewGuid():N}.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        return await DispatchTestEnvironment.CreateAsync(cs, new SqliteOrchestratorDialect(cs),
            DispatchStoreProvider.Sqlite(cs), () => SqliteFiles.DeleteAsync(path));
    }

    private static (string RunRoot, string QuarantineRoot, string OutboxPath) CreateRoots(DispatchTestEnvironment env) =>
        (Directory.CreateDirectory(Path.Combine(env.NodeDirectory, "runs")).FullName,
         Directory.CreateDirectory(Path.Combine(env.NodeDirectory, "quarantine")).FullName,
         Path.Combine(env.NodeDirectory, "parent", "outbox.db"));

    private static DispatchAuthorityStore StoreFor(DispatchTestEnvironment env, string runRoot) =>
        new(env.Provider, new FixedStepSchedule(), env.Hooks.Build(), coldRunRoot: runRoot, coldNodeId: env.Node.NodeId)
        {
            ActivityPolicy = DispatchTestEnvironment.Policy,
        };

    private static async Task<AdmitResult> SeedTerminalAttemptAsync(
        DispatchTestEnvironment env,
        DispatchAuthorityStore store,
        string runRoot,
        string phase,
        bool producerSetClosed,
        bool addProducer,
        bool localRetired,
        string remoteContinuation = "Unknown",
        bool corruptSpool = false,
        bool createValidSpool = true)
    {
        var activated = await env.Store.ActivateAsync(ActivationLevels.As2, "test-operator", "cold dispatch", new[] { env.NodeAuthority });
        Assert.Equal(DispatchOutcomeKind.Acknowledged, activated.Kind);
        var job = await env.CreateJobAsync($"job-{Guid.NewGuid():N}"[..16], maxRetries: 1);
        var lease = await store.ClaimJobLeaseAsync(job, "owner-a", DispatchTestEnvironment.LeaseUs);
        Assert.Equal(DispatchOutcomeKind.Acknowledged, lease.Kind);
        var script = "PRINT 'audit';"u8.ToArray();
        var binding = new ScriptBinding(WorkerExecutionBindings.Sha256(script), script.Length, "cold");
        var admit = await store.AdmitAsync(
            new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", binding, job, "owner-a",
                lease.Value, await env.GenerationAsync(job)),
            env.Node);
        Assert.Equal(DispatchOutcomeKind.Acknowledged, admit.Kind);
        var value = admit.Value!;

        var runDir = Directory.CreateDirectory(Path.Combine(runRoot, value.AttemptId)).FullName;
        var spoolDir = Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(runDir)).FullName;
        var spoolPath = WorkerAuditSpoolLayout.PathOf(runDir);
        if (corruptSpool)
        {
            await File.WriteAllBytesAsync(spoolPath, "not-a-valid-sqlite-database"u8.ToArray());
        }
        else if (createValidSpool)
        {
            var spool = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = spoolPath });
            spool.Emit(SecurityEventContract.Create(
                SecurityEventSeverity.Information,
                SecurityEventType.ExecutionCompleted,
                actorIdentity: "user:alice",
                effectiveIdentity: "user:alice",
                sanitizedTarget: "job:audit",
                decision: SecurityEventDecision.Allowed,
                reason: "local-audit-event"));
            SqliteConnection.ClearAllPools();
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
        await env.ExecAsync("UPDATE dispatch_attempts SET phase = @p, producer_set_closed = @c, spool_max_bytes = @mb, spool_max_events = @me WHERE attempt_id = @a;",
            ("@p", phase), ("@c", producerSetClosed ? 1 : 0),
            ("@mb", WorkerAuditCapacity.Default.MaxBytes), ("@me", WorkerAuditCapacity.Default.MaxEvents),
            ("@a", value.AttemptId));
        await env.ExecAsync("UPDATE occurrences SET state = 'Resolved', resolved_at_us = @t WHERE occurrence_id = @o;",
            ("@t", now - TimeSpan.FromDays(40).Ticks / 10), ("@o", value.OccurrenceId));

        if (addProducer)
        {
            await env.ExecAsync("""
                INSERT INTO producers(
                    producer_id, attempt_id, producer_kind, node_incarnation, local_state,
                    local_retired_by, local_retired_at_us, remote_continuation, registered_at_us)
                VALUES (@pid, @a, 'cold-worker', @node, @state, @by, @at, @remote, @reg);
                """,
                ("@pid", $"prod-{Guid.NewGuid():N}"[..20]),
                ("@a", value.AttemptId),
                ("@node", env.Node.NodeId),
                ("@state", localRetired ? "Retired" : "Running"),
                ("@by", localRetired ? (object)"R-a" : DBNull.Value),
                ("@at", localRetired ? (object)now : DBNull.Value),
                ("@remote", remoteContinuation),
                ("@reg", now));
        }

        return value;
    }

    private static void ClearSqlitePool(string dbPath)
    {
        if (!File.Exists(dbPath)) return;
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = true,
        }.ToString());
        SqliteConnection.ClearPool(conn);
    }

    [Fact]
    public async Task LocallyRetiredTerminalAttempt_ImportsAudit_WithoutClosingRemoteState_AndBlocksPruning()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var store = StoreFor(env, runRoot);
        var enrolled = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        try
        {
            var attempt = await SeedTerminalAttemptAsync(
                env, store, runRoot, AttemptPhases.Succeeded,
                producerSetClosed: false, addProducer: true, localRetired: true, remoteContinuation: "Unknown");

            var sweep = await store.RecoverAuditsAsync(quarantineRoot, enrolled, startup: false);

            var status = await env.TextAsync("SELECT audit_status FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attempt.AttemptId));
            Assert.True(sweep.Imported == 1, $"Expected Imported=1, got sweep={sweep}, audit_status={status}");
            Assert.Equal(0, sweep.Deferred);
            Assert.Equal(0, sweep.Faults);
            Assert.Equal("complete as reported", status);
            Assert.Equal("0",
                await env.TextAsync("SELECT CAST(producer_set_closed AS TEXT) FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attempt.AttemptId)));
            Assert.Equal("Unknown",
                await env.TextAsync("SELECT remote_continuation FROM producers WHERE attempt_id = @a;", ("@a", attempt.AttemptId)));

            // Run directory cleanup works inside the sweep right after confirmed import.
            Assert.Equal(1, sweep.Removed);
            Assert.False(Directory.Exists(Path.Combine(runRoot, attempt.AttemptId)));
            var followup = await store.RecoverAuditsAsync(quarantineRoot, enrolled, startup: false);
            Assert.Equal(new AuditSweep(0, 0, 0, 0, 0), followup);

            // Retention MUST still refuse to prune while producer_set_closed = 0.
            var pruned = await store.PruneRunsAsync(TimeSpan.FromDays(1));
            Assert.Equal(DispatchOutcomeKind.Acknowledged, pruned.Kind);
            Assert.Equal(0, pruned.Value);
        }
        finally
        {
            ClearSqlitePool(outboxPath);
        }
    }

    [Fact]
    public async Task UnretiredLocalProducer_IsRefusedWithProducersOutstanding()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var store = StoreFor(env, runRoot);
        var enrolled = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        try
        {
            var attempt = await SeedTerminalAttemptAsync(
                env, store, runRoot, AttemptPhases.Succeeded,
                producerSetClosed: false, addProducer: true, localRetired: false);

            var outcome = await store.IngestFinishedAuditAsync(Guid.ParseExact(attempt.AttemptId, "N"), runRoot, quarantineRoot, enrolled);
            Assert.Equal(DispatchOutcomeKind.Refused, outcome.Kind);
            Assert.Equal(DispatchCodes.ProducersOutstanding, outcome.Code);
        }
        finally
        {
            ClearSqlitePool(outboxPath);
        }
    }

    [Fact]
    public async Task TerminalSucceededWithoutProducerRows_IsRefusedWithProducersOutstanding()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var store = StoreFor(env, runRoot);
        var enrolled = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        try
        {
            var attempt = await SeedTerminalAttemptAsync(
                env, store, runRoot, AttemptPhases.Succeeded,
                producerSetClosed: false, addProducer: false, localRetired: false);

            var outcome = await store.IngestFinishedAuditAsync(Guid.ParseExact(attempt.AttemptId, "N"), runRoot, quarantineRoot, enrolled);
            Assert.Equal(DispatchOutcomeKind.Refused, outcome.Kind);
            Assert.Equal(DispatchCodes.ProducersOutstanding, outcome.Code);
        }
        finally
        {
            ClearSqlitePool(outboxPath);
        }
    }

    [Fact]
    public async Task NonTerminalAttempt_EvenWithRetiredProducer_IsRefused()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var store = StoreFor(env, runRoot);
        var enrolled = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        try
        {
            var attempt = await SeedTerminalAttemptAsync(
                env, store, runRoot, AttemptPhases.DeliveryPossible,
                producerSetClosed: false, addProducer: true, localRetired: true);

            var outcome = await store.IngestFinishedAuditAsync(Guid.ParseExact(attempt.AttemptId, "N"), runRoot, quarantineRoot, enrolled);
            Assert.Equal(DispatchOutcomeKind.Refused, outcome.Kind);
            Assert.Equal(DispatchCodes.ProducersOutstanding, outcome.Code);
        }
        finally
        {
            ClearSqlitePool(outboxPath);
        }
    }

    [Fact]
    public async Task LocallyRetiredAttemptWithCorruptSpool_RecordsGapAndQuarantines()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var store = StoreFor(env, runRoot);
        var enrolled = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        try
        {
            var attempt = await SeedTerminalAttemptAsync(
                env, store, runRoot, AttemptPhases.Failed,
                producerSetClosed: false, addProducer: true, localRetired: true, corruptSpool: true);

            var outcome = await store.IngestFinishedAuditAsync(Guid.ParseExact(attempt.AttemptId, "N"), runRoot, quarantineRoot, enrolled);
            Assert.Equal(DispatchOutcomeKind.Acknowledged, outcome.Kind);
            Assert.False(outcome.Value!.MayDeleteRunDirectory);
            Assert.Equal("GAP(corrupt)",
                await env.TextAsync("SELECT audit_status FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attempt.AttemptId)));
        }
        finally
        {
            ClearSqlitePool(outboxPath);
        }
    }

    [Fact]
    public async Task ColdHostLiveWorkerProbe_FailsClosedOnLiveOrError_AndAllowsOnlyPositiveZero()
    {
        var liveProbe = ColdHostLiveWorkerProbe.Create(dispatcher: null, _ => Task.FromResult(true));
        Assert.True(await liveProbe(CancellationToken.None));

        var faultProbe = ColdHostLiveWorkerProbe.Create(dispatcher: null, _ => throw new IOException("process table unavailable"));
        Assert.True(await faultProbe(CancellationToken.None));

        var clearProbe = ColdHostLiveWorkerProbe.Create(dispatcher: null, _ => Task.FromResult(false));
        Assert.False(await clearProbe(CancellationToken.None));
    }

    [Fact]
    public async Task PruneOrdinaryHistory_DeletesHistoryAfterLocalRetirementAndAudit_PreservingProtectedRecords()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var store = StoreFor(env, runRoot);
        var enrolled = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        try
        {
            var attempt = await SeedTerminalAttemptAsync(
                env, store, runRoot, AttemptPhases.Succeeded,
                producerSetClosed: false, addProducer: true, localRetired: true, remoteContinuation: "Unknown");

            // Before audit import, ordinary history MUST NOT be pruned.
            var beforeAudit = await store.PruneOrdinaryHistoryAsync(TimeSpan.FromDays(30));
            Assert.Equal(DispatchOutcomeKind.Acknowledged, beforeAudit.Kind);
            Assert.Equal(0, beforeAudit.Value);

            var imported = await store.IngestFinishedAuditAsync(Guid.ParseExact(attempt.AttemptId, "N"), runRoot, quarantineRoot, enrolled);
            Assert.Equal(DispatchOutcomeKind.Acknowledged, imported.Kind);

            // After local retirement + verified audit import, history row is pruned while durable
            // attempt/occurrence/producer records (including remote_continuation='Unknown') stay intact.
            var pruned = await store.PruneOrdinaryHistoryAsync(TimeSpan.FromDays(30));
            Assert.Equal(DispatchOutcomeKind.Acknowledged, pruned.Kind);
            Assert.Equal(1, pruned.Value);

            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM job_history WHERE id = (SELECT history_id FROM dispatch_attempts WHERE attempt_id = @a);", ("@a", attempt.AttemptId)));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts WHERE attempt_id = @a AND producer_set_closed = 0;", ("@a", attempt.AttemptId)));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE occurrence_id = @o;", ("@o", attempt.OccurrenceId)));
            Assert.Equal("Unknown", await env.TextAsync("SELECT remote_continuation FROM producers WHERE attempt_id = @a;", ("@a", attempt.AttemptId)));

            // Full-run prune still preserves the row because remote state is not closed.
            var fullPrune = await store.PruneRunsAsync(TimeSpan.FromDays(30));
            Assert.Equal(DispatchOutcomeKind.Acknowledged, fullPrune.Kind);
            Assert.Equal(0, fullPrune.Value);
        }
        finally
        {
            ClearSqlitePool(outboxPath);
        }
    }

    [Fact]
    public async Task PruneOrdinaryHistory_RefusesUnretiredOrMissingProducer()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, _, _) = CreateRoots(env);
        var store = StoreFor(env, runRoot);

        var unretired = await SeedTerminalAttemptAsync(
            env, store, runRoot, AttemptPhases.Succeeded,
            producerSetClosed: false, addProducer: true, localRetired: false);
        await env.ExecAsync("UPDATE dispatch_attempts SET audit_status = 'complete as reported' WHERE attempt_id = @a;", ("@a", unretired.AttemptId));

        var pruned = await store.PruneOrdinaryHistoryAsync(TimeSpan.FromDays(30));
        Assert.Equal(DispatchOutcomeKind.Acknowledged, pruned.Kind);
        Assert.Equal(0, pruned.Value);
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM job_history WHERE id = (SELECT history_id FROM dispatch_attempts WHERE attempt_id = @a);", ("@a", unretired.AttemptId)));
    }
}
