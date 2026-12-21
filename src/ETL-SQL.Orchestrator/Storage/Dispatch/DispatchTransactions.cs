using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// The three commit outcomes of the design contract plus the refusal and replay forms of a definite result.
    /// Execution authority exists only in an <see cref="Acknowledged"/> outcome of a final authorizing
    /// transition, and only in its <see cref="DispatchOutcome{T}.Value"/>. Every other kind carries no
    /// usable grant: a withheld, unknown or rolled-back authorization has a null value, and a replay
    /// returns a recorded decision, never a fresh grant.
    /// </summary>
    internal enum DispatchOutcomeKind
    {
        /// <summary>The commit was acknowledged. For a final authorizing transition, this is the only grant.</summary>
        Acknowledged,

        /// <summary>
        /// The operation ID was already recorded; the recorded decision is returned and nothing re-executes.
        /// A replayed decision is a record for reconciliation, not execution authority.
        /// </summary>
        Replayed,

        /// <summary>A predicate failed after the lock. Definite rollback.</summary>
        Refused,

        /// <summary>An exception before COMMIT was sent, or an identified constraint violation. Definite rollback.</summary>
        RolledBack,

        /// <summary>Anything at or after COMMIT. Grants nothing and refuses nothing: only a later locked transition decides.</summary>
        Unknown,

        /// <summary>
        /// The commit was acknowledged but the node mark could not be persisted, or the transaction could not
        /// be completed cleanly after COMMIT, so no local grant is issued. The value is null; the attempt to
        /// reconcile is named separately in <see cref="DispatchOutcome{T}.ReconciliationAttemptId"/>.
        /// </summary>
        GrantWithheld,
    }

    /// <param name="ReconciliationAttemptId">
    /// For a withheld authorization, the attempt that T8 or an operator must reconcile. An identifier only:
    /// it confers no execution authority.
    /// </param>
    internal sealed record DispatchOutcome<T>(DispatchOutcomeKind Kind, T? Value, string? Code, Exception? Error, string? ReconciliationAttemptId = null)
    {
        public bool IsDefinite => Kind is DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed
            or DispatchOutcomeKind.Refused or DispatchOutcomeKind.RolledBack;

        public override string ToString() =>
            Code is null ? Kind.ToString() : string.Create(CultureInfo.InvariantCulture, $"{Kind}:{Code}");
    }

    /// <summary>Refusal codes. Fixed strings, so callers and tests compare exact values.</summary>
    internal static class DispatchCodes
    {
        public const string NotFound = "NOT_FOUND";
        public const string NotDue = "NOT_DUE";
        public const string AttemptInProgress = "ATTEMPT_IN_PROGRESS";
        public const string Held = "HELD";
        public const string JobDeleted = "JOB_DELETED";
        public const string JobDisabled = "JOB_DISABLED";
        public const string RevisionChanged = "REVISION_CHANGED";
        public const string StaleGeneration = "STALE_ADMISSION_GENERATION";
        public const string LeaseNotHeld = "LEASE_NOT_HELD";
        public const string LeaseHeld = "LEASE_HELD";
        public const string RecoveryRequired = "RECOVERY_REQUIRED";
        public const string ProducerActive = "PRODUCER_ACTIVE";
        public const string ProducerSetClosed = "PRODUCER_SET_CLOSED";
        public const string ProducersOutstanding = "PRODUCERS_OUTSTANDING";
        public const string AttemptNotTerminal = "ATTEMPT_NOT_TERMINAL";
        public const string PolicyFenced = "POLICY_FENCED";
        public const string PolicyFencedAfterEffects = "POLICY_FENCED_AFTER_EFFECTS";
        public const string WrongPhase = "WRONG_PHASE";
        public const string CancelRecorded = "CANCEL_RECORDED";
        public const string RetryNotPermitted = "RETRY_NOT_PERMITTED";
        public const string HoldNotOpen = "HOLD_NOT_OPEN";
        public const string HoldNotDisposed = "HOLD_NOT_DISPOSED";
        public const string OtherHoldsOpen = "OTHER_HOLDS_OPEN";
        public const string ReceiptRequired = "RECEIPT_REQUIRED";
        public const string AcknowledgementRequired = "ACKNOWLEDGEMENT_REQUIRED";
        /// <summary>An operation ID was reused for a different kind, target or request: never replayed.</summary>
        public const string OperationIdReused = "OPERATION_ID_REUSED";
        /// <summary>T10-A needs at least one activity check for the selection.</summary>
        public const string ActivityCheckRequired = "ACTIVITY_CHECK_REQUIRED";
        public const string ActivityObserved = "PRODUCER_ACTIVITY_OBSERVED";
        public const string ConflictingEvidence = "CONFLICTING_EVIDENCE";
        public const string ActivationUnknown = "ACTIVATION_LEVEL_UNKNOWN";
        public const string ActivationInsufficient = "ACTIVATION_LEVEL_INSUFFICIENT";
        public const string Suspended = "DISPATCH_SUSPENDED";
        public const string ActivationRecordInvalid = "ACTIVATION_RECORD_INVALID";
        public const string ActivationMismatch = "ACTIVATION_MISMATCH";
        public const string StoreIdentityMismatch = "STORE_IDENTITY_MISMATCH";
        public const string NodeMarkInvalid = "NODE_MARK_INVALID";
        public const string StoreBehindNodeMark = "STORE_BEHIND_NODE_MARK";
        public const string Constraint = "CONSTRAINT";
        public const string StoreError = "STORE_ERROR";
        public const string CommitUnknown = "COMMIT_UNKNOWN";
        public const string MarkWriteFailed = "NODE_MARK_WRITE_FAILED";
        /// <summary>The commit was acknowledged but closing the transaction or a post-commit step failed; no grant.</summary>
        public const string PostCommitFailure = "POST_COMMIT_FAILURE";
        /// <summary>The store was reactivated after the attempt was admitted.</summary>
        public const string ActivationChanged = "ACTIVATION_CHANGED";
        /// <summary>The operation addresses the wrong lock target (for example occurrence recovery of a saved job).</summary>
        public const string WrongTarget = "WRONG_TARGET";
        /// <summary>A producer has not given positive evidence that its handoff accounting is complete (dispatch rule).</summary>
        public const string HandoffAccountingIncomplete = "HANDOFF_ACCOUNTING_INCOMPLETE";
        /// <summary>This notification delivery was already claimed; it is never sent again automatically.</summary>
        public const string DeliveryAlreadyClaimed = "DELIVERY_ALREADY_CLAIMED";
        /// <summary>A remote script snapshot names one include twice, or resolves one target twice; nothing in it is bound.</summary>
        public const string SnapshotInvalid = "SNAPSHOT_INVALID";
        /// <summary>R-b needs the executor's children bound to its process; no executor binds them yet.</summary>
        public const string ChildBindingUnproven = "CHILD_BINDING_UNPROVEN";
        /// <summary>The scope is quarantined after a restore or promotion until reconciled and released.</summary>
        public const string AuthorityRecovery = "AUTHORITY_RECOVERY";
        /// <summary>A recovery step that may run only while dispatch is suspended.</summary>
        public const string NotSuspended = "DISPATCH_NOT_SUSPENDED";
        /// <summary>A loss interval that does not end after it starts, or ends in the future.</summary>
        public const string IntervalInvalid = "RECOVERY_INTERVAL_INVALID";
        /// <summary>The operation needs a store provider feature this provider lacks (PostgreSQL roles on SQLite).</summary>
        public const string ProviderUnsupported = "PROVIDER_UNSUPPORTED";
        /// <summary>A role name that is not a plain identifier, or the role this store connects as.</summary>
        public const string RoleInvalid = "ROLE_INVALID";
        /// <summary>Sessions of a retired role were still present when verification ended; the retirement is not complete.</summary>
        public const string SessionsRemain = "SESSIONS_REMAIN";
        /// <summary>The legacy migration (M-2) runs only before activation: the store must be suspended at AS-0.</summary>
        public const string MigrationAfterActivation = "MIGRATION_AFTER_ACTIVATION";
        /// <summary>A legacy migration with another report id was already recorded; the inventory is taken once.</summary>
        public const string AlreadyMigrated = "ALREADY_MIGRATED";
        /// <summary>M-1: the migration needs the verification receipt of a backup taken before it.</summary>
        public const string BackupReceiptRequired = "BACKUP_RECEIPT_REQUIRED";
        /// <summary>M-3: the recorded holds and dispositions do not cover the legacy inventory, or the report hash differs.</summary>
        public const string MigrationCoverageInvalid = "MIGRATION_COVERAGE_INVALID";
        /// <summary>T2/T3: the launch, reservation or binding presented is not the one recorded for the attempt.</summary>
        public const string ReservationInvalid = "RESERVATION_INVALID";
        /// <summary>T3: the reservation's durable expiry has passed.</summary>
        public const string ReservationExpired = "RESERVATION_EXPIRED";
        /// <summary>T2: the lease leaves too little time for startup and the gate.</summary>
        public const string LeaseMarginInsufficient = "LEASE_MARGIN_INSUFFICIENT";
        /// <summary>The activity assessment does not cover every source the producer's route requires (dispatch rule).</summary>
        public const string AssessmentInsufficient = "ACTIVITY_ASSESSMENT_INSUFFICIENT";
        /// <summary>The activity assessment is not from a trusted assessor, is stale, or names another producer.</summary>
        public const string AssessmentUntrusted = "ACTIVITY_ASSESSMENT_UNTRUSTED";
        /// <summary>The persistent dispatch schema is not the finalized version or shape.</summary>
        public const string SchemaInvalid = "SCHEMA_INVALID";
        /// <summary>The tenant's shared lifecycle is not Active (baseline lease predicate).</summary>
        public const string TenantInactive = "TENANT_LIFECYCLE_INACTIVE";
        /// <summary>A portability cutover fences the tenant's work on this store (baseline lease predicate).</summary>
        public const string PortabilityFenced = "TENANT_PORTABILITY_FENCED";
        /// <summary>A client key needs a verified caller or a configured service scope.</summary>
        public const string IdempotencyRequiresVerifiedCaller = "IDEMPOTENCY_REQUIRES_VERIFIED_CALLER";
        /// <summary>The key's tenant or principal is not the admitted work's.</summary>
        public const string IdempotencyScopeMismatch = "IDEMPOTENCY_SCOPE_MISMATCH";
        /// <summary>A live key already names a different request.</summary>
        public const string IdempotencyKeyReused = "IDEMPOTENCY_KEY_REUSED";
        /// <summary>A live key was recorded under another request canonicalization version.</summary>
        public const string IdempotencyCanonChanged = "IDEMPOTENCY_CANONICALIZATION_CHANGED";
        /// <summary>The key, its request hash or its canonicalization version is malformed.</summary>
        public const string IdempotencyKeyInvalid = "IDEMPOTENCY_KEY_INVALID";
        /// <summary>The completion consumer ID is empty.</summary>
        public const string ConsumerInvalid = "COMPLETION_CONSUMER_INVALID";
        /// <summary>The completion consumer is not registered, or has been deregistered.</summary>
        public const string ConsumerNotRegistered = "COMPLETION_CONSUMER_NOT_REGISTERED";
        /// <summary>A deregistered consumer ID is never registered again.</summary>
        public const string ConsumerDeregistered = "COMPLETION_CONSUMER_DEREGISTERED";
        /// <summary>A service operation's id, name or request hash is malformed.</summary>
        public const string ServiceRequestInvalid = "SERVICE_REQUEST_INVALID";
        /// <summary>No operation of that name is registered.</summary>
        public const string ServiceOperationUnknown = "SERVICE_OPERATION_UNKNOWN";
        /// <summary>The operation was claimed and has no recorded outcome: it may have had its effect, so it is never run again.</summary>
        public const string ServiceOperationUnresolved = "SERVICE_OPERATION_UNRESOLVED";
        /// <summary>The operation finished, but its result was not kept (it may be secret), so it cannot be repeated.</summary>
        public const string ServiceResultNotKept = "SERVICE_RESULT_NOT_KEPT";
        /// <summary>The attempt used all the service operations one attempt may claim.</summary>
        public const string ServiceOperationLimit = "SERVICE_OPERATION_LIMIT";
        /// <summary>The run was admitted for nobody, so it may not ask for changes.</summary>
        public const string ServiceIdentityRequired = "SERVICE_IDENTITY_REQUIRED";
        /// <summary>The identity the parent supplied is not of the attempt's tenant.</summary>
        public const string ServiceIdentityMismatch = "SERVICE_IDENTITY_MISMATCH";
    }

    /// <summary>Activation levels. Unknown levels fail closed.</summary>
    internal static class ActivationLevels
    {
        public const string As0 = "AS-0";
        public const string As1 = "AS-1";
        public const string As2 = "AS-2";

        public static int? Rank(string? level) => level switch
        {
            As0 => 0,
            As1 => 1,
            As2 => 2,
            _ => null,
        };
    }

    /// <summary>Barrier and fault points for real-provider concurrency tests. Production passes none.</summary>
    internal enum DispatchHookPoint
    {
        AfterLock,
        BeforeCommit,
        AfterCommit,
    }

    /// <summary>How a test makes the commit outcome unknown.</summary>
    internal enum CommitFault
    {
        None,

        /// <summary>COMMIT is sent and acknowledged, then the acknowledgement is lost.</summary>
        LoseAcknowledgement,

        /// <summary>The connection fails at COMMIT without the transaction committing.</summary>
        FailWithoutCommit,
    }

    internal sealed class DispatchHooks
    {
        public Func<string, DispatchHookPoint, CancellationToken, Task>? OnPoint { get; init; }

        public Func<string, CommitFault>? CommitFaultFor { get; init; }

        /// <summary>Makes the node-mark write fail after an acknowledged commit.</summary>
        public Func<string, bool>? FailMarkWriteFor { get; init; }
    }

    /// <summary>Raised by <see cref="DispatchHooks"/> commit faults; it stands for a lost connection at COMMIT.</summary>
    internal sealed class InjectedCommitFaultException : Exception
    {
        public InjectedCommitFaultException(string message) : base(message)
        {
        }
    }

    /// <summary>What a transition body decided. Refusals roll back.</summary>
    internal readonly record struct Decision<T>(bool Commit, T? Value, string? Code, bool Replayed)
    {
        public static Decision<T> Accept(T value) => new(true, value, null, false);

        public static Decision<T> Refuse(string code) => new(false, default, code, false);

        public static Decision<T> Replay(T value) => new(false, value, null, true);
    }

    /// <summary>One open dispatch transaction: connection, transaction and the statement clock.</summary>
    internal sealed class DispatchTx
    {
        public DispatchTx(DispatchStoreProvider provider, DbConnection connection, DbTransaction transaction, CancellationToken ct)
        {
            Provider = provider;
            Connection = connection;
            Transaction = transaction;
            Ct = ct;
        }

        public DispatchStoreProvider Provider { get; }

        public DbConnection Connection { get; }

        public DbTransaction Transaction { get; }

        public CancellationToken Ct { get; }

        /// <summary>The database clock, read after the last lock wait (the authority lock, where there is one).</summary>
        public long NowUs { get; internal set; }

        /// <summary>The authority context of a final authorizing transition, set after the authority check passed.</summary>
        public AuthorityContext? Authority { get; internal set; }

        public DbCommand Command(string sql, params (string Name, object? Value)[] parameters)
        {
            var command = Connection.CreateCommand();
            command.Transaction = Transaction;
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.AddParam(name, value);
            return command;
        }

        public async Task<int> ExecAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            using var command = Command(sql, parameters);
            return await command.ExecuteNonQueryAsync(Ct).ConfigureAwait(false);
        }

        /// <summary>Executes a protected mutation whose row count is part of the invariant.</summary>
        public async Task ExecExactAsync(int expectedRows, string sql, params (string Name, object? Value)[] parameters)
        {
            var rows = await ExecAsync(sql, parameters).ConfigureAwait(false);
            if (rows != expectedRows)
                throw new DispatchRowCountException(sql, expectedRows, rows);
        }

        public async Task<object?> ScalarAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            using var command = Command(sql, parameters);
            var value = await command.ExecuteScalarAsync(Ct).ConfigureAwait(false);
            return value is DBNull ? null : value;
        }

        /// <summary>Scalar as text; null stays null (Convert.ToString would turn it into an empty string).</summary>
        public async Task<string?> TextAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            var value = await ScalarAsync(sql, parameters).ConfigureAwait(false);
            return value is null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        public async Task<List<Dictionary<string, object?>>> QueryAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            using var command = Command(sql, parameters);
            using var reader = await command.ExecuteReaderAsync(Ct).ConfigureAwait(false);
            var rows = new List<Dictionary<string, object?>>();
            while (await reader.ReadAsync(Ct).ConfigureAwait(false))
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < reader.FieldCount; i++)
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }

            return rows;
        }

        public async Task<Dictionary<string, object?>?> SingleAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            var rows = await QueryAsync(sql, parameters).ConfigureAwait(false);
            return rows.Count == 0 ? null : rows[0];
        }
    }

    /// <summary>A protected mutation affected an unexpected number of rows; the whole transaction rolls back.</summary>
    internal sealed class DispatchRowCountException : Exception
    {
        public DispatchRowCountException(string sql, int expected, int actual)
            : base(string.Create(CultureInfo.InvariantCulture, $"Expected {expected} row(s), affected {actual}: {sql}"))
        {
        }
    }

    /// <summary>The node identity used by final authorizing transitions.</summary>
    internal sealed record DispatchNode(string NodeId, NodeAuthorityStore Authority);

    internal static class Row
    {
        public static string? Str(this Dictionary<string, object?> row, string column) =>
            row.TryGetValue(column, out var value) && value is not null ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;

        public static long? Long(this Dictionary<string, object?> row, string column) =>
            row.TryGetValue(column, out var value) && value is not null ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : null;

        public static long LongOr(this Dictionary<string, object?> row, string column, long fallback) =>
            row.Long(column) ?? fallback;
    }
}
