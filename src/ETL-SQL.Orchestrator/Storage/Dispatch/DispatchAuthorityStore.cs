using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>Durable attempt phases.</summary>
    internal static class AttemptPhases
    {
        public const string Created = "Created";
        public const string Reserved = "Reserved";
        public const string DeliveryPossible = "DeliveryPossible";
        public const string ClosedUndelivered = "ClosedUndelivered";
        public const string Succeeded = "Succeeded";
        public const string Failed = "Failed";
        public const string Rejected = "Rejected";
        public const string Ambiguous = "Ambiguous";

        public static bool IsTerminal(string? phase) =>
            phase is ClosedUndelivered or Succeeded or Failed or Rejected or Ambiguous;

        public const string NonTerminalSqlList = "('Created','Reserved','DeliveryPossible')";
    }

    /// <summary>Remote continuation of a producer's handoffs. Ordered: None &lt; No &lt; Unknown.</summary>
    internal static class RemoteContinuation
    {
        public const string None = "None";
        public const string No = "No";
        public const string Unknown = "Unknown";

        public static int Rank(string? value) => value switch
        {
            None => 0,
            No => 1,
            _ => 2,
        };
    }

    /// <summary>
    /// Current schedule-relevant state of a job, read under its lock.
    /// <paramref name="ManualOnly"/> is true when the job's <c>next_run</c> is the manual-only sentinel; the
    /// authority keeps that sentinel and never asks the calculator to replace it.
    /// </summary>
    internal sealed record JobScheduleState(string JobId, bool Enabled, long Interval, string Unit, string? AtTime, bool ManualOnly = false);

    /// <summary>Next-instant calculation. Supplied by the scheduler wiring (durable dispatch); the authority never reads host clocks.</summary>
    internal interface IDispatchScheduleCalculator
    {
        /// <summary>The next cron instant strictly after <paramref name="afterUs"/>, or null when there is none.</summary>
        long? NextCronUs(string scheduleId, string cron, string timeZone, long afterUs);

        /// <summary>The next interval run after a resolution at <paramref name="resolvedAtUs"/>, or null for none (disabled, manual-only).</summary>
        long? NextIntervalUs(JobScheduleState job, long resolvedAtUs);
    }

    internal readonly record struct LockTarget(string Kind, string? Id)
    {
        public static LockTarget Job(string id) => new("job", id);

        public static LockTarget Occurrence(string id) => new("occurrence", id);

        public static LockTarget None => new("none", null);
    }

    internal sealed record AuthorityRequirement(DispatchNode Node, string RequiredLevel);

    internal sealed record AuthorityContext(string ActivationId, long Generation, long NewSeq);

    /// <summary>
    /// The dormant dispatch authority (this subsystem-A, the design contract). Every transition runs in one
    /// transaction that locks the job row (or, for jobless work, the occurrence row) first, reads the
    /// database clock after the lock, evaluates its predicates, and classifies its commit outcome as
    /// acknowledged, definite rollback or unknown. Final authorizing transitions also
    /// check the activation level, suspension, the node's external activation record, the store identity
    /// and the node high-water mark (records 42b §3 AST-DD2-08, 42c F-1..F-3).
    /// No product execution path constructs this type while DD is dormant.
    /// </summary>
    internal sealed partial class DispatchAuthorityStore
    {
        private readonly DispatchStoreProvider _provider;
        private readonly IDispatchScheduleCalculator _schedule;
        private readonly DispatchHooks? _hooks;

        private readonly string? _coldRunRoot;
        private readonly string? _coldNodeId;

        public DispatchAuthorityStore(DispatchStoreProvider provider, IDispatchScheduleCalculator schedule,
            DispatchHooks? hooks = null, string? coldRunRoot = null, string? coldNodeId = null)
        {
            if (coldRunRoot is null ? coldNodeId is not null : string.IsNullOrWhiteSpace(coldNodeId))
                throw new ArgumentException("Configure a stable dispatch node ID and cold run root together.", nameof(coldNodeId));
            _coldNodeId = coldNodeId;
            if (coldRunRoot is not null && !System.IO.Path.IsPathFullyQualified(coldRunRoot))
                throw new ArgumentException("Cold runs require an absolute root.", nameof(coldRunRoot));
            _coldRunRoot = coldRunRoot is null ? null : System.IO.Path.GetFullPath(coldRunRoot);
            _provider = provider;
            _schedule = schedule;
            _hooks = hooks;
        }

        /// <summary>Lease margin required by authorizing transitions.</summary>
        public long LeaseMarginUs { get; init; } = 5_000_000;

        /// <summary>
        /// Which activity sources a T10-A attestation must cover, and which assessors are trusted. The default
        /// trusts no assessor, so T10-A refuses until the wiring package supplies the trusted assessment
        /// sources (a pre-activation gate, the design contract).
        /// </summary>
        public ActivityAssessmentPolicy ActivityPolicy { get; init; } = ActivityAssessmentPolicy.FailClosed;

        public DispatchStoreProvider Provider => _provider;

        // ---- schema ---------------------------------------------------------------------------------

        /// <summary>Applies the dispatch schema in its own transaction. M-2 (durable dispatch) uses <see cref="DispatchSchema"/> directly.</summary>
        public Task<DispatchOutcome<bool>> ApplySchemaAsync(CancellationToken ct = default) =>
            RunAsync("SCHEMA", LockTarget.None, null, async tx =>
            {
                try
                {
                    await DispatchSchema.ApplyAsync(_provider, tx.Connection, tx.Transaction, tx.NowUs, tx.Ct).ConfigureAwait(false);
                }
                catch (DispatchSchemaException)
                {
                    // An incompatible or malformed store is refused, and the whole apply rolls back.
                    return Decision<bool>.Refuse(DispatchCodes.SchemaInvalid);
                }

                return Decision<bool>.Accept(true);
            }, ct);

        // ---- runner ---------------------------------------------------------------------------------

        internal async Task<DispatchOutcome<T>> RunAsync<T>(
            string transition,
            LockTarget target,
            AuthorityRequirement? authority,
            Func<DispatchTx, Task<Decision<T>>> body,
            CancellationToken ct,
            Func<T?, string?>? reconciliationId = null)
        {
            DbConnection? connection = null;
            DbTransaction? transaction = null;
            try
            {
                connection = await _provider.OpenAsync(ct).ConfigureAwait(false);
                transaction = await _provider.BeginAsync(connection, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await DisposeAsync(transaction, connection).ConfigureAwait(false);
                return new(DispatchOutcomeKind.RolledBack, default, DispatchCodes.StoreError, ex);
            }

            var tx = new DispatchTx(_provider, connection, transaction, ct);
            Decision<T> decision;
            AuthorityContext? grant = null;
            string? suspendCode = null;
            try
            {
                if (!await LockAsync(tx, target).ConfigureAwait(false))
                {
                    decision = Decision<T>.Refuse(DispatchCodes.NotFound);
                }
                else
                {
                    await PointAsync(transition, DispatchHookPoint.AfterLock, ct).ConfigureAwait(false);
                    tx.NowUs = await ReadNowAsync(tx).ConfigureAwait(false);
                    var refusal = (string?)null;
                    if (authority is not null)
                    {
                        // Re-reads the clock after the authority lock, the last lock this transaction waits on.
                        (grant, refusal, suspendCode) = await CheckAuthorityAsync(tx, authority).ConfigureAwait(false);
                        tx.Authority = grant;
                    }

                    decision = refusal is not null ? Decision<T>.Refuse(refusal) : await body(tx).ConfigureAwait(false);
                }

                if (!decision.Commit)
                {
                    await transaction.RollbackAsync(ct).ConfigureAwait(false);
                    await DisposeAsync(transaction, connection).ConfigureAwait(false);
                    if (suspendCode is not null) await SuspendAfterRefusalAsync(suspendCode, ct).ConfigureAwait(false);
                    return decision.Replayed
                        ? new(DispatchOutcomeKind.Replayed, decision.Value, null, null)
                        : new(DispatchOutcomeKind.Refused, default, decision.Code, null);
                }

                await PointAsync(transition, DispatchHookPoint.BeforeCommit, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Nothing reached COMMIT, so this is a definite rollback. An identified constraint
                // violation is rolled back explicitly before the result is returned, because SQLite can
                // leave earlier statements of the transaction pending.
                var code = IsConstraint(ex) ? DispatchCodes.Constraint : DispatchCodes.StoreError;
                Exception reported = ex;
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackError)
                {
                    // The connection is discarded below, which also ends the transaction; keep both errors.
                    reported = new AggregateException(ex, rollbackError);
                }

                await DisposeAsync(transaction, connection).ConfigureAwait(false);
                return new(DispatchOutcomeKind.RolledBack, default, code, reported);
            }

            try
            {
                var fault = _hooks?.CommitFaultFor?.Invoke(transition) ?? CommitFault.None;
                if (fault == CommitFault.FailWithoutCommit)
                    throw new InjectedCommitFaultException($"{transition}: connection failed at COMMIT.");
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                if (fault == CommitFault.LoseAcknowledgement)
                    throw new InjectedCommitFaultException($"{transition}: COMMIT acknowledgement lost.");
            }
            catch (Exception ex)
            {
                await DisposeAsync(transaction, connection).ConfigureAwait(false);
                return new(DispatchOutcomeKind.Unknown, default, DispatchCodes.CommitUnknown, ex);
            }

            // The commit is acknowledged. A failure from here on is contained: it never escapes as an
            // exception and never yields a grant.
            try
            {
                await DisposeAsync(transaction, connection).ConfigureAwait(false);
                await PointAsync(transition, DispatchHookPoint.AfterCommit, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (grant is not null) return Withheld(decision.Value, DispatchCodes.PostCommitFailure, ex, reconciliationId);
                // Not an authorizing transition: the committed state stands and there is nothing to grant.
                return new(DispatchOutcomeKind.Acknowledged, decision.Value, DispatchCodes.PostCommitFailure, ex);
            }

            if (grant is not null && authority is not null)
            {
                // The node mark is persisted after the acknowledgement and before any local grant is
                // issued. If it cannot be written, no grant is issued; T8 recovers the attempt (42b §2.3).
                try
                {
                    if (_hooks?.FailMarkWriteFor?.Invoke(transition) == true)
                        throw new System.IO.IOException($"{transition}: injected node-mark write failure.");
                    authority.Node.Authority.AdvanceMark(grant.ActivationId, grant.Generation, grant.NewSeq);
                }
                catch (Exception ex)
                {
                    return Withheld(decision.Value, DispatchCodes.MarkWriteFailed, ex, reconciliationId);
                }
            }

            return new(DispatchOutcomeKind.Acknowledged, decision.Value, null, null);
        }

        /// <summary>A withheld grant: no value at all, only the identifier of what must be reconciled.</summary>
        private static DispatchOutcome<T> Withheld<T>(T? value, string code, Exception error, Func<T?, string?>? reconciliationId) =>
            new(DispatchOutcomeKind.GrantWithheld, default, code, error, reconciliationId?.Invoke(value));

        private Task<long> ReadNowAsync(DispatchTx tx) => ReadNowAsync(tx, _provider);

        private static async Task<long> ReadNowAsync(DispatchTx tx, DispatchStoreProvider provider) =>
            Convert.ToInt64(await tx.ScalarAsync(provider.NowMicrosSql).ConfigureAwait(false), CultureInfo.InvariantCulture);

        private bool IsConstraint(Exception ex)
        {
            for (var current = ex; current is not null; current = current.InnerException)
                if (_provider.IsConstraintViolation(current)) return true;
            return false;
        }

        private static async Task DisposeAsync(DbTransaction? transaction, DbConnection? connection)
        {
            if (transaction is not null) await transaction.DisposeAsync().ConfigureAwait(false);
            if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
        }

        private Task PointAsync(string transition, DispatchHookPoint point, CancellationToken ct) =>
            _hooks?.OnPoint?.Invoke(transition, point, ct) ?? Task.CompletedTask;

        private static async Task<bool> LockAsync(DispatchTx tx, LockTarget target)
        {
            switch (target.Kind)
            {
                case "job":
                    return await tx.ExecAsync(
                        "UPDATE jobs SET lease_fence_token = lease_fence_token WHERE id = @id;", ("@id", target.Id)).ConfigureAwait(false) == 1;
                case "occurrence":
                    return await tx.ExecAsync(
                        "UPDATE occurrences SET state = state WHERE occurrence_id = @id;", ("@id", target.Id)).ConfigureAwait(false) == 1;
                default:
                    return true;
            }
        }

        /// <summary>
        /// Locks several job rows in the normative order (ascending ordinal ID, the design contract D-I3), so
        /// writers that touch more than one job cannot deadlock against each other or against admission.
        /// </summary>
        internal static async Task<IReadOnlyList<string>> LockJobsInOrderAsync(DispatchTx tx, IEnumerable<string> jobIds)
        {
            var ordered = jobIds.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
            var locked = new List<string>(ordered.Count);
            foreach (var id in ordered)
            {
                if (await tx.ExecAsync("UPDATE jobs SET lease_fence_token = lease_fence_token WHERE id = @id;", ("@id", id)).ConfigureAwait(false) == 1)
                    locked.Add(id);
            }

            return locked;
        }

        // ---- authority ------------------------------------------------------------------------------

        private async Task<(AuthorityContext? Grant, string? Refusal, string? SuspendCode)> CheckAuthorityAsync(
            DispatchTx tx, AuthorityRequirement requirement)
        {
            if (_coldNodeId is not null && _coldNodeId != requirement.Node.NodeId)
                return (null, DispatchCodes.WrongTarget, null);

            // Lock the compat row first by advancing the sequence, then read it. Reading before the lock
            // would let two concurrent final authorizing transactions (on different jobs) race on the
            // same sequence value under READ COMMITTED. Any refusal below rolls the increment back.
            // Lock order stays job row, then compat row, everywhere.
            if (await tx.ExecAsync(
                    "UPDATE orchestrator_store_compat SET authority_seq = authority_seq + 1, updated_at_us = @now WHERE id = 1;",
                    ("@now", tx.NowUs)).ConfigureAwait(false) != 1)
                return (null, DispatchCodes.ActivationUnknown, null);
            // The compat row lock may have been a wait: every time predicate after this uses the clock as it is now.
            tx.NowUs = await ReadNowAsync(tx).ConfigureAwait(false);
            var compat = await tx.SingleAsync(
                "SELECT activation_level, dispatch_suspended, authority_generation, activation_id, identity_hash, authority_seq " +
                "FROM orchestrator_store_compat WHERE id = 1;").ConfigureAwait(false);
            if (compat is null) return (null, DispatchCodes.ActivationUnknown, null);

            var level = compat.Str("activation_level");
            var rank = ActivationLevels.Rank(level);
            var required = ActivationLevels.Rank(requirement.RequiredLevel);
            if (rank is null || required is null) return (null, DispatchCodes.ActivationUnknown, null);
            if (rank < required) return (null, DispatchCodes.ActivationInsufficient, null);
            if (compat.LongOr("dispatch_suspended", 1) != 0) return (null, DispatchCodes.Suspended, null);

            var activationId = compat.Str("activation_id");
            var generation = compat.LongOr("authority_generation", 0);
            var record = requirement.Node.Authority.ReadActivation();
            if (record.State != NodeFileState.Valid || record.Value is null || activationId is null)
                return (null, DispatchCodes.ActivationRecordInvalid, null);
            if (record.Value.Generation > generation)
                return (null, DispatchCodes.ActivationMismatch, DispatchCodes.ActivationMismatch); // the store is older than the node
            if (record.Value.Generation < generation)
                return (null, DispatchCodes.ActivationMismatch, null); // this node was not reprovisioned
            if (!string.Equals(record.Value.ActivationId, activationId, StringComparison.Ordinal))
                return (null, DispatchCodes.ActivationMismatch, DispatchCodes.ActivationMismatch);

            var identity = await _provider.ReadStoreIdentityAsync(tx.Connection, tx.Transaction, tx.Ct).ConfigureAwait(false);
            if (!string.Equals(identity, compat.Str("identity_hash"), StringComparison.Ordinal)
                || !string.Equals(identity, record.Value.StoreIdentity, StringComparison.Ordinal))
                return (null, DispatchCodes.StoreIdentityMismatch, DispatchCodes.StoreIdentityMismatch);

            var newSeq = compat.LongOr("authority_seq", 0);
            var mark = requirement.Node.Authority.ReadMark(activationId, generation);
            if (mark.State != NodeFileState.Valid) return (null, DispatchCodes.NodeMarkInvalid, null);
            if (mark.Value > newSeq - 1) return (null, DispatchCodes.StoreBehindNodeMark, DispatchCodes.StoreBehindNodeMark);
            return (new AuthorityContext(activationId, generation, newSeq), null, null);
        }

        /// <summary>
        /// A detected identity or continuity failure suspends dispatch in its own committed transaction,
        /// after the refused transaction has rolled back. If the suspension
        /// cannot be committed, the refusal still stands and the next transition repeats the check.
        /// </summary>
        private async Task SuspendAfterRefusalAsync(string reason, CancellationToken ct) =>
            await SuspendAsync(reason, ct).ConfigureAwait(false);

        /// <summary>Reads the current activation level, suspension flag, and authority generation.</summary>
        internal Task<DispatchOutcome<(string Level, bool Suspended, long Generation)>> ReadActivationStateAsync(CancellationToken ct = default) =>
            RunAsync("READ-ACTIVATION", LockTarget.None, null, async tx =>
            {
                var row = await tx.SingleAsync(
                    "SELECT activation_level, dispatch_suspended, authority_generation FROM orchestrator_store_compat WHERE id = 1;")
                    .ConfigureAwait(false);
                if (row is null)
                    return Decision<(string, bool, long)>.Refuse(DispatchCodes.ActivationUnknown);
                return Decision<(string, bool, long)>.Replay((
                    row.Str("activation_level") ?? string.Empty,
                    row.LongOr("dispatch_suspended", 0) != 0,
                    row.LongOr("authority_generation", 0)));
            }, ct);

        /// <summary>Sets <c>dispatch_suspended</c>. Not a final authorizing transition: it needs no activation.</summary>
        public Task<DispatchOutcome<bool>> SuspendAsync(string reason, CancellationToken ct = default) =>
            RunAsync("SUSPEND", LockTarget.None, null, async tx =>
            {
                await tx.ExecExactAsync(1,
                    "UPDATE orchestrator_store_compat SET dispatch_suspended = 1, suspend_reason = @reason, updated_at_us = @now WHERE id = 1;",
                    ("@reason", reason), ("@now", tx.NowUs)).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);

        /// <summary>
        /// Audited activation: a new activation ID and generation, the store
        /// identity stamped, suspension cleared, then the external record and a reset mark written to
        /// every provisioned node. A node without the new record refuses.
        /// </summary>
        public async Task<DispatchOutcome<NodeActivationRecord>> ActivateAsync(
            string level, string actor, string reason, IReadOnlyList<NodeAuthorityStore> nodes,
            CancellationToken ct = default, bool keepSuspended = false)
        {
            if (ActivationLevels.Rank(level) is null)
                return new(DispatchOutcomeKind.Refused, null, DispatchCodes.ActivationUnknown, null);
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason))
                return new(DispatchOutcomeKind.Refused, null, DispatchCodes.AcknowledgementRequired, null);

            long seq = 0;
            var outcome = await RunAsync("ACTIVATE", LockTarget.None, null, async tx =>
            {
                // Lock the compat row before reading the generation, so concurrent activations serialize and
                // each gets its own generation.
                if (await tx.ExecAsync("UPDATE orchestrator_store_compat SET updated_at_us = updated_at_us WHERE id = 1;").ConfigureAwait(false) != 1)
                    return Decision<NodeActivationRecord>.Refuse(DispatchCodes.ActivationUnknown);
                tx.NowUs = await ReadNowAsync(tx).ConfigureAwait(false);
                var problems = await DispatchSchema.ValidateAsync(_provider, tx.Connection, tx.Transaction, tx.Ct).ConfigureAwait(false);
                if (problems.Count > 0) return Decision<NodeActivationRecord>.Refuse(DispatchCodes.SchemaInvalid);
                var compat = await tx.SingleAsync("SELECT authority_generation, authority_seq FROM orchestrator_store_compat WHERE id = 1;").ConfigureAwait(false);
                if (compat is null) return Decision<NodeActivationRecord>.Refuse(DispatchCodes.ActivationUnknown);
                var identity = await _provider.ReadStoreIdentityAsync(tx.Connection, tx.Transaction, tx.Ct).ConfigureAwait(false);
                var record = new NodeActivationRecord(Guid.NewGuid().ToString("N"), compat.LongOr("authority_generation", 0) + 1, identity, tx.NowUs);
                seq = compat.LongOr("authority_seq", 0);
                var suspendReason = keepSuspended ? (object)$"AUTHORITY_TRANSITION_HOLD: {reason}" : DBNull.Value;
                await tx.ExecExactAsync(1, """
                    UPDATE orchestrator_store_compat
                       SET activation_level = @level, dispatch_suspended = @suspended, suspend_reason = @suspendReason,
                           authority_generation = @generation, activation_id = @activation, identity_hash = @identity,
                           updated_at_us = @now
                     WHERE id = 1;
                    """,
                    ("@level", level), ("@suspended", keepSuspended ? 1 : 0), ("@suspendReason", suspendReason),
                    ("@generation", record.Generation), ("@activation", record.ActivationId),
                    ("@identity", identity), ("@now", tx.NowUs)).ConfigureAwait(false);
                await AppendDispositionAsync(tx, Guid.NewGuid().ToString("N"), "ACTIVATE", null, null, null, actor, reason,
                    null, string.Create(CultureInfo.InvariantCulture, $"level={level};generation={record.Generation}")).ConfigureAwait(false);
                return Decision<NodeActivationRecord>.Accept(record);
            }, ct).ConfigureAwait(false);

            if (outcome.Kind == DispatchOutcomeKind.Acknowledged && outcome.Value is not null)
            {
                // Node writes are monotonic under the node lock: a slower, older activation never replaces a
                // newer record already provisioned by a concurrent activation.
                foreach (var node in nodes)
                    node.ProvisionIfNewer(outcome.Value, seq);
            }

            return outcome;
        }

        /// <summary>
        /// Counts unsettled work that blocks advancing an authority transition or opening job starts:
        /// non-terminal dispatch attempts and unreleased holds (including legacy holds).
        /// </summary>
        internal Task<DispatchOutcome<int>> CountUnsettledTransitionWorkAsync(CancellationToken ct = default) =>
            RunAsync("TRANSITION-UNSETTLED-COUNT", LockTarget.None, null, async tx =>
            {
                var attempts = await CountAsync(tx,
                    "SELECT COUNT(*) FROM dispatch_attempts WHERE phase NOT IN ('SUCCEEDED', 'FAILED', 'REJECTED', 'CANCELLED');")
                    .ConfigureAwait(false);
                var openHolds = await CountAsync(tx,
                    "SELECT COUNT(*) FROM holds WHERE released_at_us IS NULL;")
                    .ConfigureAwait(false);
                var openLegacyHolds = await CountAsync(tx,
                    "SELECT COUNT(*) FROM legacy_holds WHERE released_at_us IS NULL;")
                    .ConfigureAwait(false);
                return Decision<int>.Replay((int)(attempts + openHolds + openLegacyHolds));
            }, ct);

        /// <summary>
        /// Separate audited operator action that opens job starts after an authority transition has
        /// reached suspended <c>AS-2</c>. Refuses if the schema is invalid, the store is not at
        /// suspended <c>AS-2</c>, any unsettled attempt or hold remains, or any node lacks a valid
        /// matching activation proof.
        /// </summary>
        internal Task<DispatchOutcome<bool>> OpenJobStartsAsync(
            string actor, string reason, string operationId, IReadOnlyList<NodeAuthorityStore> nodes,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(operationId))
                return Task.FromResult(new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.AcknowledgementRequired, null));
            if (nodes is null || nodes.Count == 0)
                return Task.FromResult(new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.WrongTarget, null));

            return RunAsync("AUTHORITY-OPEN-STARTS", LockTarget.None, null, async tx =>
            {
                if (await tx.ExecAsync("UPDATE orchestrator_store_compat SET updated_at_us = updated_at_us WHERE id = 1;").ConfigureAwait(false) != 1)
                    return Decision<bool>.Refuse(DispatchCodes.ActivationUnknown);
                var problems = await DispatchSchema.ValidateAsync(_provider, tx.Connection, tx.Transaction, tx.Ct).ConfigureAwait(false);
                if (problems.Count > 0)
                    return Decision<bool>.Refuse(DispatchCodes.SchemaInvalid);

                var compat = await tx.SingleAsync(
                    "SELECT activation_level, dispatch_suspended, activation_id, authority_generation, identity_hash FROM orchestrator_store_compat WHERE id = 1;")
                    .ConfigureAwait(false);
                if (compat is null)
                    return Decision<bool>.Refuse(DispatchCodes.ActivationUnknown);

                var level = compat.Str("activation_level");
                var suspended = compat.LongOr("dispatch_suspended", 0) != 0;
                if (!string.Equals(level, ActivationLevels.As2, StringComparison.Ordinal) || !suspended)
                    return Decision<bool>.Refuse(DispatchCodes.WrongTarget);

                var activationId = compat.Str("activation_id");
                var generation = compat.LongOr("authority_generation", 0);
                var identity = compat.Str("identity_hash");
                if (string.IsNullOrWhiteSpace(activationId) || generation <= 0 || string.IsNullOrWhiteSpace(identity))
                    return Decision<bool>.Refuse(DispatchCodes.ActivationUnknown);

                foreach (var node in nodes)
                {
                    var read = node.ReadActivation();
                    if (read.State != NodeFileState.Valid || read.Value is null
                        || !string.Equals(read.Value.ActivationId, activationId, StringComparison.Ordinal)
                        || read.Value.Generation != generation
                        || !string.Equals(read.Value.StoreIdentity, identity, StringComparison.Ordinal))
                    {
                        return Decision<bool>.Refuse(DispatchCodes.WrongTarget);
                    }
                }

                var unsettled =
                    await CountAsync(tx, "SELECT COUNT(*) FROM dispatch_attempts WHERE phase NOT IN ('SUCCEEDED', 'FAILED', 'REJECTED', 'CANCELLED');").ConfigureAwait(false)
                    + await CountAsync(tx, "SELECT COUNT(*) FROM holds WHERE released_at_us IS NULL;").ConfigureAwait(false)
                    + await CountAsync(tx, "SELECT COUNT(*) FROM legacy_holds WHERE released_at_us IS NULL;").ConfigureAwait(false);
                if (unsettled > 0)
                    return Decision<bool>.Refuse(DispatchCodes.ProducersOutstanding);

                await tx.ExecExactAsync(1, """
                    UPDATE orchestrator_store_compat
                       SET dispatch_suspended = 0, suspend_reason = NULL, updated_at_us = @now
                     WHERE id = 1;
                    """, ("@now", tx.NowUs)).ConfigureAwait(false);
                await AppendDispositionAsync(tx, operationId, "AUTHORITY-OPEN-STARTS", null, null, null, actor, reason,
                    null, string.Create(CultureInfo.InvariantCulture, $"level={level};generation={generation}")).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);
        }

        /// <summary>Records an audited operator clear of an orphaned worker liveness record.</summary>
        internal Task<DispatchOutcome<bool>> RecordWorkerLivenessClearAsync(
            string targetRecord, string actor, string reason, string operationId, string details,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(operationId))
                return Task.FromResult(new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.AcknowledgementRequired, null));
            if (string.IsNullOrWhiteSpace(targetRecord))
                return Task.FromResult(new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.NotFound, null));

            return RunAsync("WORKER-LIVENESS-CLEAR", LockTarget.None, null, async tx =>
            {
                await AppendDispositionAsync(
                    tx, operationId, "WORKER-LIVENESS-CLEAR", null, null, null, actor, reason,
                    null, $"record={targetRecord};{details}").ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);
        }

        /// <summary>Reads the full activation record currently stored in <c>orchestrator_store_compat</c>.</summary>
        internal Task<DispatchOutcome<(string Level, bool Suspended, string? ActivationId, long Generation, string? StoreIdentity)>>
            ReadFullActivationRecordAsync(CancellationToken ct = default) =>
            RunAsync("READ-ACTIVATION-FULL", LockTarget.None, null, async tx =>
            {
                var row = await tx.SingleAsync(
                    "SELECT activation_level, dispatch_suspended, activation_id, authority_generation, identity_hash FROM orchestrator_store_compat WHERE id = 1;")
                    .ConfigureAwait(false);
                if (row is null)
                    return Decision<(string, bool, string?, long, string?)>.Refuse(DispatchCodes.ActivationUnknown);
                return Decision<(string, bool, string?, long, string?)>.Replay((
                    row.Str("activation_level") ?? ActivationLevels.As0,
                    row.LongOr("dispatch_suspended", 0) != 0,
                    row.Str("activation_id"),
                    row.LongOr("authority_generation", 0),
                    row.Str("identity_hash")));
            }, ct);

        // ---- shared helpers ---------------------------------------------------------------------------

        internal static string Iso(long micros) =>
            DateTimeOffset.FromUnixTimeMilliseconds(micros / 1000).AddTicks((micros % 1000) * 10).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

        internal static long? ParseMicros(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var value = DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal);
            return (value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
        }

        private static Task<Dictionary<string, object?>?> ReadJobAsync(DispatchTx tx, string jobId) =>
            tx.SingleAsync("""
                SELECT id, tenant_id, name, is_enabled, version, state_revision, max_retries, lease_owner, lease_fence_token,
                       dd_lease_expires_us, deleted_at_us, admission_generation, occurrence_seq,
                       interval_pending_occurrence, next_run, "interval" AS interval_value, unit, at_time
                  FROM jobs WHERE id = @id;
                """, ("@id", jobId));

        private static async Task<Dictionary<string, object?>?> ReadAttemptAsync(DispatchTx tx, string attemptId) =>
            await tx.SingleAsync("SELECT * FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attemptId)).ConfigureAwait(false);

        private static async Task<long> CountAsync(DispatchTx tx, string sql, params (string Name, object? Value)[] parameters) =>
            Convert.ToInt64(await tx.ScalarAsync(sql, parameters).ConfigureAwait(false) ?? 0L, CultureInfo.InvariantCulture);

        private static Task<long> OpenHoldCountAsync(DispatchTx tx, string jobId) =>
            CountAsync(tx,
                "SELECT (SELECT COUNT(*) FROM holds WHERE job_id = @j AND released_at_us IS NULL) " +
                "     + (SELECT COUNT(*) FROM legacy_holds WHERE job_id = @j AND released_at_us IS NULL);",
                ("@j", jobId));

        private static Task<long> NonTerminalAttemptCountAsync(DispatchTx tx, string jobId, string? exceptAttemptId = null) =>
            CountAsync(tx,
                $"SELECT COUNT(*) FROM dispatch_attempts WHERE job_id = @j AND phase IN {AttemptPhases.NonTerminalSqlList} AND attempt_id <> @except;",
                ("@j", jobId), ("@except", exceptAttemptId ?? string.Empty));

        private static Task<long> ActiveProducerCountAsync(DispatchTx tx, string jobId) =>
            CountAsync(tx,
                "SELECT COUNT(*) FROM producers p JOIN dispatch_attempts a ON a.attempt_id = p.attempt_id " +
                "WHERE a.job_id = @j AND p.local_state = 'Active';",
                ("@j", jobId));

        internal static string TenantKeyOf(string? tenantId) => string.IsNullOrEmpty(tenantId) ? "~unscoped" : tenantId;

        /// <summary>Anything at or after this instant is the manual-only sentinel (year 9000 in any offset).</summary>
        private static readonly long ManualOnlyFloorUs =
            (new DateTimeOffset(8999, 12, 30, 0, 0, 0, TimeSpan.Zero).UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;

        internal static bool IsManualOnly(string? nextRun) => ParseMicros(nextRun) is { } next && next >= ManualOnlyFloorUs;

        private static JobScheduleState ScheduleStateOf(Dictionary<string, object?> job) => new(
            job.Str("id")!,
            job.LongOr("is_enabled", 0) != 0,
            job.LongOr("interval_value", 0),
            job.Str("unit") ?? string.Empty,
            job.Str("at_time"),
            IsManualOnly(job.Str("next_run")));

        /// <summary>
        /// The next interval <c>next_run</c> after a resolution or release. A manual-only job keeps its sentinel:
        /// the calculator is never asked to replace it.
        /// </summary>
        private string? NextIntervalRunIso(Dictionary<string, object?> job, long atUs)
        {
            var state = ScheduleStateOf(job);
            if (state.ManualOnly) return job.Str("next_run");
            var next = _schedule.NextIntervalUs(state, atUs);
            return next is null ? null : Iso(next.Value);
        }

        /// <summary>
        /// Baseline eligibility, preserved from the existing lease claim (SQLiteJobHistoryStore lease predicates):
        /// the job is neither deleted nor disabled, the tenant's shared lifecycle is Active, and no portability
        /// cutover fences the tenant's work here.
        /// </summary>
        private static async Task<string?> JobEligibilityRefusalAsync(DispatchTx tx, Dictionary<string, object?> job)
        {
            if (job.Long("deleted_at_us") is not null) return DispatchCodes.JobDeleted;
            if (job.LongOr("is_enabled", 0) == 0) return DispatchCodes.JobDisabled;
            if (await QuarantinedAsync(tx, QuarantineScopes.Job, job.Str("id")!).ConfigureAwait(false)) return DispatchCodes.AuthorityRecovery;
            return await TenantEligibilityRefusalAsync(tx, job.Str("tenant_id")).ConfigureAwait(false);
        }

        private static async Task<string?> TenantEligibilityRefusalAsync(DispatchTx tx, string? tenantId)
        {
            if (string.IsNullOrEmpty(tenantId) || tenantId == "~unscoped") return null;
            if (await CountAsync(tx, "SELECT COUNT(*) FROM shared_tenant_control_planes WHERE tenant_id = @t AND state <> 'Active';",
                    ("@t", tenantId)).ConfigureAwait(false) > 0)
                return DispatchCodes.TenantInactive;
            if (await CountAsync(tx, """
                    SELECT COUNT(*) FROM tenant_portability_cutovers
                     WHERE tenant_id = @t AND (authority <> 'Source' OR source_schedules_enabled = 0);
                    """, ("@t", tenantId)).ConfigureAwait(false) > 0)
                return DispatchCodes.PortabilityFenced;
            return null;
        }

        /// <summary>A lease is live when it has an owner and an expiry after <paramref name="nowUs"/> (one predicate for T8 and T9).</summary>
        private static bool LeaseLive(string? owner, long? expiresUs, long nowUs) =>
            owner is not null && expiresUs is { } expires && expires > nowUs;

        /// <summary>
        /// History write through the ticket: bump the owner's <c>history_version</c>, then update the row
        /// with the matching <c>dd_version</c>. Each must affect exactly one row.
        /// </summary>
        private static async Task WriteHistoryAsync(DispatchTx tx, string attemptId, string status, string? message, bool setEnd)
        {
            var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Attempt vanished under its lock.");
            var current = attempt.LongOr("history_version", 0);
            var next = current + 1;
            await tx.ExecExactAsync(1,
                "UPDATE dispatch_attempts SET history_version = @next WHERE attempt_id = @a AND history_version = @current;",
                ("@next", next), ("@a", attemptId), ("@current", current)).ConfigureAwait(false);
            var sql = setEnd
                ? "UPDATE job_history SET status = @status, error_message = @message, end_time = @end, dd_version = @next WHERE id = @h AND dd_version = @current;"
                : "UPDATE job_history SET status = @status, dd_version = @next WHERE id = @h AND dd_version = @current;";
            await tx.ExecExactAsync(1, sql,
                ("@status", status), ("@message", message), ("@end", Iso(tx.NowUs)), ("@next", next),
                ("@h", attempt.Long("history_id")), ("@current", current)).ConfigureAwait(false);
        }

        /// <summary>
        /// Resolves an occurrence. For an interval job whose pending pointer names this occurrence, the
        /// next run is computed from the job row as it is now, under the lock.
        /// </summary>
        internal const string AmbiguousResolutionPrefix = "AMBIGUOUS:";

        private async Task ResolveOccurrenceAsync(DispatchTx tx, string occurrenceId, string resolution, string? attemptId)
        {
            var rows = await tx.ExecAsync(
                "UPDATE occurrences SET state = 'Resolved', resolution = @r, resolved_at_us = @now WHERE occurrence_id = @o AND state = 'Open';",
                ("@r", resolution), ("@now", tx.NowUs), ("@o", occurrenceId)).ConfigureAwait(false);
            if (rows == 0) return;

            // A held occurrence keeps its key mappings without expiry until its hold is released.
            if (!resolution.StartsWith(AmbiguousResolutionPrefix, StringComparison.Ordinal))
                await StartKeyRetentionAsync(tx, occurrenceId).ConfigureAwait(false);
            if (attemptId is not null && CompletionStatusFor(resolution) is { } status)
                await PublishCompletionAsync(tx, occurrenceId, attemptId, status).ConfigureAwait(false);

            var jobId = await tx.TextAsync("SELECT job_id FROM occurrences WHERE occurrence_id = @o;", ("@o", occurrenceId)).ConfigureAwait(false);
            if (string.IsNullOrEmpty(jobId)) return;
            var job = await ReadJobAsync(tx, jobId).ConfigureAwait(false);
            if (job is null || !string.Equals(job.Str("interval_pending_occurrence"), occurrenceId, StringComparison.Ordinal)) return;

            await tx.ExecExactAsync(1,
                "UPDATE jobs SET interval_pending_occurrence = NULL, next_run = @next WHERE id = @j AND interval_pending_occurrence = @o;",
                ("@next", NextIntervalRunIso(job, tx.NowUs)), ("@j", jobId), ("@o", occurrenceId)).ConfigureAwait(false);
        }

        private static Task AppendDispositionAsync(
            DispatchTx tx, string opId, string kind, string? holdId, string? attemptId, string? producerId,
            string actor, string reason, string? acknowledgement, string? details) =>
            tx.ExecExactAsync(1, """
                INSERT INTO reconciliation_dispositions
                    (disposition_id, op_id, kind, hold_id, attempt_id, producer_id, actor, reason, acknowledgement, details, created_at_us)
                VALUES (@id, @op, @kind, @hold, @attempt, @producer, @actor, @reason, @ack, @details, @now);
                """,
                ("@id", Guid.NewGuid().ToString("N")), ("@op", opId), ("@kind", kind), ("@hold", holdId), ("@attempt", attemptId),
                ("@producer", producerId), ("@actor", actor), ("@reason", reason), ("@ack", acknowledgement),
                ("@details", details), ("@now", tx.NowUs));

        /// <summary>A recorded operation. <see cref="Matches"/> is false when the ID was reused for something else.</summary>
        private sealed record RecordedOperation(bool Matches, string Result);

        /// <summary>SHA-256 of the request's canonical JSON, so a reused operation ID cannot replay another request.</summary>
        private static string RequestHash(params object?[] parts) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parts)))).ToLowerInvariant();

        /// <summary>
        /// Looks an operation ID up. A replay is allowed only for the same kind, target and request hash;
        /// anything else is a reuse and the caller refuses it (it never returns another request's result).
        /// </summary>
        private static async Task<RecordedOperation?> RecordedOperationAsync(DispatchTx tx, string opId, string kind, string target, string requestHash)
        {
            var row = await tx.SingleAsync("SELECT kind, target, request_sha256, result FROM dispatch_operations WHERE op_id = @op;", ("@op", opId)).ConfigureAwait(false);
            if (row is null) return null;
            var matches = string.Equals(row.Str("kind"), kind, StringComparison.Ordinal)
                          && string.Equals(row.Str("target"), target, StringComparison.Ordinal)
                          && string.Equals(row.Str("request_sha256"), requestHash, StringComparison.Ordinal);
            return new RecordedOperation(matches, row.Str("result") ?? string.Empty);
        }

        private static Task RecordOperationAsync(DispatchTx tx, string opId, string kind, string target, string requestHash, string result) =>
            tx.ExecExactAsync(1,
                "INSERT INTO dispatch_operations (op_id, kind, target, request_sha256, result, created_at_us) VALUES (@op, @kind, @target, @hash, @result, @now);",
                ("@op", opId), ("@kind", kind), ("@target", target), ("@hash", requestHash), ("@result", result), ("@now", tx.NowUs));

        /// <summary>
        /// Forwards a non-Replayed lookup outcome (such as RolledBack: STORE_ERROR or Refused: NOT_FOUND)
        /// preserving its exact kind, code, exception, and reconciliation identifier.
        /// </summary>
        private static DispatchOutcome<TOut> ForwardFailure<TIn, TOut>(DispatchOutcome<TIn> outcome) =>
            new(outcome.Kind, default, outcome.Code, outcome.Error, outcome.ReconciliationAttemptId);

        /// <summary>
        /// Reads the job or occurrence lock target an attempt is bound to (immutable after T1), preserving
        /// store failures verbatim so only a successful read with no matching row returns NOT_FOUND.
        /// </summary>
        private Task<DispatchOutcome<LockTarget>> TargetOfAttemptAsync(string attemptId, CancellationToken ct) =>
            RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var row = await tx.SingleAsync("SELECT job_id, occurrence_id FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attemptId)).ConfigureAwait(false);
                if (row is null) return Decision<LockTarget>.Refuse(DispatchCodes.NotFound);
                var jobId = row.Str("job_id");
                return Decision<LockTarget>.Replay(string.IsNullOrEmpty(jobId) ? LockTarget.Occurrence(row.Str("occurrence_id")!) : LockTarget.Job(jobId));
            }, ct);
    }
}
