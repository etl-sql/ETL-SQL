using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>Deterministic schedule arithmetic: cron +60 s, interval +1 h while enabled, none when disabled.</summary>
    internal sealed class FixedStepSchedule : IDispatchScheduleCalculator
    {
        public const long CronStepUs = 60_000_000;
        public const long IntervalStepUs = 3_600_000_000;

        public long? NextCronUs(string scheduleId, string cron, string timeZone, long afterUs) => afterUs + CronStepUs;

        public long? NextIntervalUs(JobScheduleState job, long resolvedAtUs) => job.Enabled ? resolvedAtUs + IntervalStepUs : null;
    }

    /// <summary>Per-test mutable hooks, forwarded by the store's fixed <see cref="DispatchHooks"/>.</summary>
    internal sealed class MutableHooks
    {
        public Func<string, DispatchHookPoint, CancellationToken, Task>? OnPoint { get; set; }

        public Func<string, CommitFault>? CommitFaultFor { get; set; }

        public Func<string, bool>? FailMarkWriteFor { get; set; }

        public DispatchHooks Build() => new()
        {
            OnPoint = (t, p, ct) => OnPoint?.Invoke(t, p, ct) ?? Task.CompletedTask,
            CommitFaultFor = t => CommitFaultFor?.Invoke(t) ?? CommitFault.None,
            FailMarkWriteFor = t => FailMarkWriteFor?.Invoke(t) ?? false,
        };
    }

    /// <summary>
    /// One isolated store: the existing Orchestrator schema (created by the existing store), the
    /// dispatch schema applied explicitly, one activated node, and an append-only effect counter.
    /// </summary>
    internal sealed class DispatchTestEnvironment : IAsyncDisposable
    {
        public const long LeaseUs = 600_000_000;
        private readonly Func<Task> _cleanup;

        private DispatchTestEnvironment(
            string connectionString, DispatchStoreProvider provider, RelationalJobHistoryStore legacy,
            DispatchAuthorityStore store, MutableHooks hooks, string nodeDirectory, Func<Task> cleanup)
        {
            ConnectionString = connectionString;
            Provider = provider;
            Legacy = legacy;
            Store = store;
            Hooks = hooks;
            NodeDirectory = nodeDirectory;
            NodeAuthority = new NodeAuthorityStore(nodeDirectory);
            Node = new DispatchNode("node-a", NodeAuthority);
            _cleanup = cleanup;
        }

        public string ConnectionString { get; }

        public DispatchStoreProvider Provider { get; }

        public RelationalJobHistoryStore Legacy { get; }

        public DispatchAuthorityStore Store { get; }

        public MutableHooks Hooks { get; }

        public string NodeDirectory { get; }

        public NodeAuthorityStore NodeAuthority { get; }

        public DispatchNode Node { get; }

        public static readonly ScriptBinding Script = new(new string('a', 64), 42, "r1-in-process");

        /// <summary>The only assessor the test policy trusts.</summary>
        public const string TrustedAssessor = "test-assessor";

        public static readonly ActivityAssessmentPolicy Policy = new(new[] { TrustedAssessor });

        public static async Task<DispatchTestEnvironment> CreateAsync(
            string connectionString, IOrchestratorStoreDialect dialect, DispatchStoreProvider provider, Func<Task> cleanup, bool activate = true)
        {
            var legacy = new RelationalJobHistoryStore(dialect);
            await legacy.InitializeAsync();
            var hooks = new MutableHooks();
            var store = new DispatchAuthorityStore(provider, new FixedStepSchedule(), hooks.Build()) { ActivityPolicy = Policy };
            var applied = await store.ApplySchemaAsync();
            Assert.True(applied.Kind == DispatchOutcomeKind.Acknowledged, applied + " " + applied.Error);
            var nodeDirectory = Path.Combine(Path.GetTempPath(), "etlsql-dd-node-" + Guid.NewGuid().ToString("N"));
            var env = new DispatchTestEnvironment(connectionString, provider, legacy, store, hooks, nodeDirectory, cleanup);
            await env.ExecAsync("CREATE TABLE test_effects (effect_id TEXT NOT NULL PRIMARY KEY, attempt_id TEXT NOT NULL);");
            if (activate)
            {
                var activation = await store.ActivateAsync(ActivationLevels.As1, "test-operator", "test activation", new[] { env.NodeAuthority });
                Assert.True(activation.Kind == DispatchOutcomeKind.Acknowledged, activation + " " + activation.Error);
            }

            return env;
        }

        public async ValueTask DisposeAsync()
        {
            await _cleanup();
            try
            {
                if (Directory.Exists(NodeDirectory)) Directory.Delete(NodeDirectory, recursive: true);
            }
            catch (IOException ex)
            {
                // A temp directory left behind is harmless; say which one so it can be removed.
                System.Diagnostics.Trace.TraceWarning($"durable dispatch node directory not deleted: {NodeDirectory}: {ex.Message}");
            }
        }

        // ---- raw access -------------------------------------------------------------------------------

        public async Task<int> ExecAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            await using var connection = await Provider.OpenAsync(CancellationToken.None);
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.AddParam(name, value);
            return await command.ExecuteNonQueryAsync();
        }

        public async Task<object?> ScalarAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            await using var connection = await Provider.OpenAsync(CancellationToken.None);
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.AddParam(name, value);
            var value2 = await command.ExecuteScalarAsync();
            return value2 is DBNull ? null : value2;
        }

        public async Task<long> CountAsync(string sql, params (string Name, object? Value)[] parameters) =>
            Convert.ToInt64(await ScalarAsync(sql, parameters) ?? 0L, CultureInfo.InvariantCulture);

        public async Task<string?> TextAsync(string sql, params (string Name, object? Value)[] parameters) =>
            await ScalarAsync(sql, parameters) is { } value ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;

        // ---- fixtures ---------------------------------------------------------------------------------

        public async Task<string> CreateJobAsync(string name, int maxRetries = 0, bool enabled = true)
        {
            await Legacy.SaveJobAsync(new JobDefinition(name, "RUN SCRIPT 'x.etlsql';", 1, "HOUR", null, null, null, enabled, MaxRetries: maxRetries));
            var job = await Legacy.GetJobAsync((string?)null, name);
            Assert.NotNull(job);
            return job!.Id.Value;
        }

        public async Task<long> LeaseAsync(string jobId, string owner = "owner-a")
        {
            var lease = await Store.ClaimJobLeaseAsync(jobId, owner, LeaseUs);
            Assert.True(lease.Kind == DispatchOutcomeKind.Acknowledged, lease + " " + lease.Error);
            return lease.Value;
        }

        public async Task<long> GenerationAsync(string jobId) =>
            await CountAsync("SELECT admission_generation FROM jobs WHERE id = @j;", ("@j", jobId));

        public async Task<AdmitResult> AdmitAsync(string jobId, long fence, string owner = "owner-a", string? opId = null)
        {
            var outcome = await Store.AdmitAsync(new AdmitRequest(
                opId ?? Guid.NewGuid().ToString("N"), "user:alice", "run-now", Script, jobId, owner, fence,
                await GenerationAsync(jobId)), Node);
            Assert.True(outcome.Kind == DispatchOutcomeKind.Acknowledged, outcome + " " + outcome.Error);
            return outcome.Value!;
        }

        public async Task<AuthorizationGrant> AuthorizeAsync(string attemptId)
        {
            var grant = await Store.AuthorizeR1Async(attemptId, new ExecutorProducer("r1-executor", "node-a#1", "pid:1"), Node);
            Assert.True(grant.Kind == DispatchOutcomeKind.Acknowledged, grant + " " + grant.Error);
            return grant.Value!;
        }

        /// <summary>
        /// The synthetic external effect, one append-only row per execution. It acts like a careless caller:
        /// it executes on an acknowledged outcome and also on any outcome that carries a grant payload, so a
        /// payload leaked through a withheld, unknown or refused outcome shows up as an effect.
        /// </summary>
        public async Task ExecuteIfGrantedAsync(DispatchOutcome<AuthorizationGrant> grant)
        {
            if (grant.Kind != DispatchOutcomeKind.Acknowledged && grant.Value is null) return;
            await ExecAsync("INSERT INTO test_effects (effect_id, attempt_id) VALUES (@e, @a);",
                ("@e", Guid.NewGuid().ToString("N")), ("@a", grant.Value?.AttemptId ?? "acknowledged-without-payload"));
        }

        /// <summary>The database clock, as the store reads it.</summary>
        public Task<long> NowUsAsync() => CountAsync(Provider.NowMicrosSql);

        /// <summary>A trusted, current assessment of one producer with one idle check per required source.</summary>
        public async Task<ActivityAssessment> IdleAssessmentAsync(string producerId, RetirementPart part = RetirementPart.Both)
        {
            var checks = new List<ActivityCheck>();
            foreach (var source in Policy.RequiredSources("r1-executor", part))
                checks.Add(new ActivityCheck(source, ActivityObserved: false, EvidenceAvailable: true, "Idle"));
            return new ActivityAssessment(producerId, TrustedAssessor, await NowUsAsync(), checks);
        }

        /// <summary>A trusted, current assessment of one producer with exactly the given checks.</summary>
        public async Task<ActivityAssessment> AssessmentAsync(string producerId, params ActivityCheck[] checks) =>
            new(producerId, TrustedAssessor, await NowUsAsync(), checks);

        /// <summary>The producer's positive statement that every handoff it made has been reported.</summary>
        public async Task CompleteAccountingAsync(string producerId)
        {
            var outcome = await Store.CompleteHandoffAccountingAsync(producerId, "producer ledger final");
            Assert.True(outcome.Kind == DispatchOutcomeKind.Acknowledged, outcome + " " + outcome.Error);
        }

        /// <summary>Retires the producer locally, completes its accounting and closes the attempt's producer set.</summary>
        public async Task RetireAndCloseAsync(string attemptId, string producerId)
        {
            var retire = await Store.RetireProducerLocalAsync(producerId, "R-a", "reaped");
            Assert.True(retire.Kind == DispatchOutcomeKind.Acknowledged, retire + " " + retire.Error);
            await CompleteAccountingAsync(producerId);
            var close = await Store.CloseProducerSetAsync(attemptId);
            Assert.True(close.Kind == DispatchOutcomeKind.Acknowledged, close + " " + close.Error);
        }

        public Task<long> EffectCountAsync() => CountAsync("SELECT COUNT(*) FROM test_effects;");

        /// <summary>Runs one attempt to a held (AMBIGUOUS) state and returns its IDs and hold.</summary>
        public async Task<(AdmitResult Admit, AuthorizationGrant Grant, string HoldId)> HeldAttemptAsync(string jobId, long fence)
        {
            var admit = await AdmitAsync(jobId, fence);
            var grant = await AuthorizeAsync(admit.AttemptId);
            var unresolved = await Store.RecordUnresolvedAsync(admit.AttemptId, "RESULT_UNVERIFIED");
            Assert.True(unresolved.Kind == DispatchOutcomeKind.Acknowledged, unresolved + " " + unresolved.Error);
            var holdId = await TextAsync("SELECT hold_id FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId));
            return (admit, grant, holdId!);
        }
    }
}
