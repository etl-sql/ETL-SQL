using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// Additive schema for the dispatch authority (records 42 §4, 42b §4, 42c §7). Nothing in the active
    /// product calls <see cref="ApplyAsync"/>: the migration tool (durable dispatch, step M-2) applies it in the same
    /// transaction as the legacy inventory and its holds. Applying it leaves the store suspended at AS-0.
    /// Every DD time column is BIGINT UTC microseconds on both providers.
    /// <para>
    /// Version 1 is the finalized initial persistent schema. There is no upgrade path from the
    /// obsolete development shapes: a store with another version, a missing column, index or guard is
    /// refused at apply and at activation, never repaired in place.
    /// </para>
    /// <para>
    /// durable dispatch adds two nullable columns to version 1, before any persistent store exists:
    /// <c>dispatch_attempts.base_state_revision</c>, the job-state revision the parent read with the dispatch snapshot
    /// (a state commit compares against it, never against a worker-supplied value); and
    /// <c>dispatch_receipts.state_revision</c>, the revision a committed state delta produced (null for a refusal or an
    /// attempt without orchestration state). The receipt stays the attempt's one durable receipt.
    /// </para>
    /// <para>
    /// The service channel adds <c>dispatch_service_operations</c>, also before any persistent store exists: one row per operation
    /// a worker asked its parent to perform, keyed by attempt and operation id.
    /// </para>
    /// </summary>
    internal static class DispatchSchema
    {
        public const int SchemaVersion = 2;

        /// <summary>Tables of the existing store that the dispatch schema and its predicates depend on.</summary>
        private static readonly string[] RequiredExistingTables =
        {
            "jobs", "job_history", "schedules", "job_schedules", "shared_tenant_control_planes", "tenant_portability_cutovers",
        };

        internal const string SchemaSql = Tables;

        private const string Tables = """
            CREATE TABLE IF NOT EXISTS orchestrator_store_compat (
                id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                schema_version INTEGER NOT NULL,
                activation_level TEXT NOT NULL,
                dispatch_suspended INTEGER NOT NULL,
                suspend_reason TEXT,
                authority_generation BIGINT NOT NULL,
                activation_id TEXT,
                identity_hash TEXT,
                authority_seq BIGINT NOT NULL,
                updated_at_us BIGINT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS dd_store_nonce (
                id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                nonce TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS occurrences (
                occurrence_id TEXT NOT NULL PRIMARY KEY,
                tenant_key TEXT NOT NULL,
                job_id TEXT,
                occurrence_seq BIGINT,
                adhoc_kind TEXT,
                trigger_kind TEXT NOT NULL,
                principal_key TEXT NOT NULL,
                covered_links TEXT,
                due_at_us BIGINT,
                resume_of_attempt_id TEXT,
                max_attempts INTEGER NOT NULL,
                state TEXT NOT NULL,
                resolution TEXT,
                lease_owner TEXT,
                lease_expires_us BIGINT,
                admission_generation BIGINT NOT NULL DEFAULT 0,
                created_at_us BIGINT NOT NULL,
                resolved_at_us BIGINT,
                UNIQUE (job_id, occurrence_seq)
            );
            CREATE INDEX IF NOT EXISTS idx_dd_occ_job_state ON occurrences(job_id, state);
            CREATE UNIQUE INDEX IF NOT EXISTS ux_dd_occ_job_open ON occurrences(job_id) WHERE job_id IS NOT NULL AND state = 'Open';
            CREATE TABLE IF NOT EXISTS dispatch_attempts (
                attempt_id TEXT NOT NULL PRIMARY KEY,
                occurrence_id TEXT NOT NULL,
                attempt_seq INTEGER NOT NULL,
                tenant_key TEXT NOT NULL,
                job_id TEXT,
                history_id BIGINT NOT NULL UNIQUE,
                assignment_id TEXT NOT NULL UNIQUE,
                job_revision BIGINT,
                script_sha256 TEXT NOT NULL,
                script_length BIGINT NOT NULL,
                executor_kind TEXT NOT NULL,
                lease_owner TEXT,
                lease_fence_token BIGINT,
                phase TEXT NOT NULL,
                close_reason TEXT,
                retryable INTEGER NOT NULL DEFAULT 0,
                terminal_status TEXT,
                terminal_reason TEXT,
                created_at_us BIGINT NOT NULL,
                authorized_at_us BIGINT,
                terminal_at_us BIGINT,
                producer_set_closed INTEGER NOT NULL DEFAULT 0,
                producer_set_closed_at_us BIGINT,
                history_version BIGINT NOT NULL DEFAULT 0,
                release_for_delete INTEGER NOT NULL DEFAULT 0,
                original_status TEXT,
                admission_generation BIGINT NOT NULL DEFAULT 0,
                activation_generation BIGINT NOT NULL DEFAULT 0,
                activation_id TEXT,
                base_state_revision BIGINT,
                UNIQUE (occurrence_id, attempt_seq)
            );
            CREATE INDEX IF NOT EXISTS idx_dd_attempt_job_phase ON dispatch_attempts(job_id, phase);
            CREATE UNIQUE INDEX IF NOT EXISTS ux_dd_attempt_job_active ON dispatch_attempts(job_id) WHERE job_id IS NOT NULL AND phase IN ('Created','Reserved','DeliveryPossible');
            CREATE UNIQUE INDEX IF NOT EXISTS ux_dd_attempt_occurrence_active ON dispatch_attempts(occurrence_id) WHERE phase IN ('Created','Reserved','DeliveryPossible');
            CREATE TABLE IF NOT EXISTS dispatch_reservations (
                reservation_id TEXT NOT NULL PRIMARY KEY,
                attempt_id TEXT NOT NULL,
                assignment_id TEXT NOT NULL,
                launch_id TEXT NOT NULL,
                lease_owner TEXT NOT NULL,
                lease_fence_token BIGINT NOT NULL,
                binding_sha256 TEXT NOT NULL,
                state TEXT NOT NULL,
                expires_at_us BIGINT NOT NULL,
                created_at_us BIGINT NOT NULL,
                consumed_at_us BIGINT,
                closed_at_us BIGINT,
                close_reason TEXT
            );
            CREATE TABLE IF NOT EXISTS dispatch_cancels (
                attempt_id TEXT NOT NULL PRIMARY KEY,
                requested_by TEXT NOT NULL,
                op_id TEXT NOT NULL,
                requested_at_us BIGINT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS dispatch_receipts (
                attempt_id TEXT NOT NULL PRIMARY KEY,
                evidence_class TEXT NOT NULL,
                result_sha256 TEXT NOT NULL,
                disposition TEXT NOT NULL,
                recorded_at_us BIGINT NOT NULL,
                state_revision BIGINT
            );
            CREATE TABLE IF NOT EXISTS dispatch_evidence (
                evidence_id TEXT NOT NULL PRIMARY KEY,
                attempt_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                detail TEXT,
                recorded_at_us BIGINT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS holds (
                hold_id TEXT NOT NULL PRIMARY KEY,
                tenant_key TEXT NOT NULL,
                job_id TEXT,
                occurrence_id TEXT NOT NULL,
                attempt_id TEXT NOT NULL,
                reason_code TEXT NOT NULL,
                created_at_us BIGINT NOT NULL,
                disposition TEXT,
                disposition_op_id TEXT,
                disposed_at_us BIGINT,
                released_at_us BIGINT,
                release_op_id TEXT,
                release_for_delete INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_dd_holds_job ON holds(job_id, released_at_us);
            CREATE UNIQUE INDEX IF NOT EXISTS ux_dd_holds_attempt_open ON holds(attempt_id) WHERE released_at_us IS NULL;
            CREATE TABLE IF NOT EXISTS legacy_holds (
                hold_id TEXT NOT NULL PRIMARY KEY,
                tenant_key TEXT NOT NULL,
                job_id TEXT NOT NULL,
                source_history_id BIGINT NOT NULL UNIQUE,
                original_status TEXT NOT NULL,
                migration_report_id TEXT NOT NULL,
                history_version BIGINT NOT NULL DEFAULT 0,
                disposition TEXT,
                released_at_us BIGINT,
                release_for_delete INTEGER NOT NULL DEFAULT 0,
                created_at_us BIGINT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_dd_legacy_holds_job ON legacy_holds(job_id, released_at_us);
            CREATE TABLE IF NOT EXISTS reconciliation_dispositions (
                disposition_id TEXT NOT NULL PRIMARY KEY,
                op_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                hold_id TEXT,
                attempt_id TEXT,
                producer_id TEXT,
                actor TEXT NOT NULL,
                reason TEXT NOT NULL,
                acknowledgement TEXT,
                details TEXT,
                created_at_us BIGINT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS dispatch_operations (
                op_id TEXT NOT NULL PRIMARY KEY,
                kind TEXT NOT NULL,
                target TEXT NOT NULL,
                request_sha256 TEXT NOT NULL,
                result TEXT NOT NULL,
                created_at_us BIGINT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS producers (
                producer_id TEXT NOT NULL PRIMARY KEY,
                attempt_id TEXT NOT NULL,
                producer_kind TEXT NOT NULL,
                node_incarnation TEXT NOT NULL,
                handle TEXT,
                local_state TEXT NOT NULL,
                local_retired_by TEXT,
                local_retired_at_us BIGINT,
                remote_continuation TEXT NOT NULL,
                remote_attested INTEGER NOT NULL DEFAULT 0,
                handoff_accounting TEXT NOT NULL DEFAULT 'Open',
                accounting_evidence TEXT,
                registered_at_us BIGINT NOT NULL,
                evidence TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_dd_producers_attempt ON producers(attempt_id);
            CREATE TABLE IF NOT EXISTS idem_keys (
                tenant_key TEXT NOT NULL,
                principal_key TEXT NOT NULL,
                idem_key TEXT NOT NULL,
                generation BIGINT NOT NULL,
                occurrence_id TEXT NOT NULL,
                request_sha256 TEXT NOT NULL,
                canon_version INTEGER NOT NULL,
                retain_until_us BIGINT,
                PRIMARY KEY (tenant_key, principal_key, idem_key)
            );
            CREATE TABLE IF NOT EXISTS completion_outbox (
                completion_id TEXT NOT NULL PRIMARY KEY,
                tenant_key TEXT NOT NULL,
                job_id TEXT,
                occurrence_id TEXT NOT NULL,
                status TEXT NOT NULL,
                resolved_at_us BIGINT NOT NULL,
                retain_until_us BIGINT
            );
            CREATE INDEX IF NOT EXISTS idx_dd_outbox_resolved ON completion_outbox(resolved_at_us);
            CREATE TABLE IF NOT EXISTS completion_consumers (
                consumer_id TEXT NOT NULL PRIMARY KEY,
                registered_at_us BIGINT NOT NULL,
                deregistered_at_us BIGINT
            );
            CREATE TABLE IF NOT EXISTS completion_acks (
                consumer_id TEXT NOT NULL,
                completion_id TEXT NOT NULL,
                acked_at_us BIGINT NOT NULL,
                PRIMARY KEY (consumer_id, completion_id)
            );
            CREATE TABLE IF NOT EXISTS notification_deliveries (
                attempt_id TEXT NOT NULL,
                notification_id TEXT NOT NULL,
                recipient TEXT NOT NULL,
                state TEXT NOT NULL,
                claimed_at_us BIGINT NOT NULL,
                completed_at_us BIGINT,
                PRIMARY KEY (attempt_id, notification_id, recipient)
            );
            CREATE TABLE IF NOT EXISTS dispatch_service_operations (
                attempt_id TEXT NOT NULL,
                operation_id TEXT NOT NULL,
                operation TEXT NOT NULL,
                request_sha256 TEXT NOT NULL,
                state TEXT NOT NULL,
                result TEXT,
                claimed_at_us BIGINT NOT NULL,
                completed_at_us BIGINT,
                PRIMARY KEY (attempt_id, operation_id)
            );
            CREATE TABLE IF NOT EXISTS dispatch_quarantines (
                quarantine_id TEXT NOT NULL PRIMARY KEY,
                scope_kind TEXT NOT NULL,
                scope_id TEXT NOT NULL,
                reason_code TEXT NOT NULL,
                interval_start_us BIGINT NOT NULL,
                interval_end_us BIGINT NOT NULL,
                created_at_us BIGINT NOT NULL,
                released_at_us BIGINT,
                release_op_id TEXT
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_dd_quarantine_open ON dispatch_quarantines(scope_kind, scope_id) WHERE released_at_us IS NULL;
            """;

        private static readonly (string Table, string Column, string Definition)[] AddedColumns =
        {
            ("dispatch_attempts", "spool_path", "TEXT"),
            ("dispatch_attempts", "spool_node_id", "TEXT"),
            ("dispatch_attempts", "spool_max_bytes", "BIGINT"),
            ("dispatch_attempts", "spool_max_events", "BIGINT"),
            ("dispatch_attempts", "audit_quarantine_path", "TEXT"),
            ("dispatch_attempts", "audit_source_path", "TEXT"),
            ("dispatch_attempts", "audit_status", "TEXT"),
            ("dispatch_attempts", "audit_fault", "BIGINT"),
            ("dispatch_attempts", "audit_dropped", "BIGINT"),
            ("dispatch_attempts", "policy_generation", "BIGINT"),
            ("dispatch_attempts", "policy_hash", "TEXT"),
            ("dispatch_attempts", "policy_fenced_at_us", "BIGINT"),
            ("jobs", "occurrence_seq", "BIGINT NOT NULL DEFAULT 0"),
            ("jobs", "interval_pending_occurrence", "TEXT"),
            ("jobs", "deleted_at_us", "BIGINT"),
            ("jobs", "admission_generation", "BIGINT NOT NULL DEFAULT 0"),
            ("jobs", "dd_lease_expires_us", "BIGINT"),
            ("job_history", "dd_version", "BIGINT"),
        };

        /// <summary>
        /// Applies the schema inside <paramref name="transaction"/>. The existing store schema
        /// (<c>jobs</c>, <c>job_history</c>, <c>schedules</c>, <c>job_schedules</c>) must already exist.
        /// Idempotent: re-applying keeps the compat row, the nonce and the triggers.
        /// </summary>
        public static async Task ApplyAsync(
            DispatchStoreProvider provider, DbConnection connection, DbTransaction transaction, long nowUs, CancellationToken ct)
        {
            foreach (var table in RequiredExistingTables)
            {
                if ((await provider.GetColumnNamesAsync(connection, transaction, table, ct).ConfigureAwait(false)).Count == 0)
                    throw new DispatchSchemaException($"Dispatch schema requires the existing '{table}' table.");
            }

            // An existing compat row of another version is an incompatible store: refused, never upgraded.
            var existingVersion = await StoredVersionAsync(provider, connection, transaction, ct).ConfigureAwait(false);
            if (existingVersion is { } stored && stored != SchemaVersion)
                throw new DispatchSchemaException($"Dispatch schema version {stored} is not the supported version {SchemaVersion}.");

            await ExecuteAsync(connection, transaction, Tables, ct).ConfigureAwait(false);

            foreach (var (table, column, definition) in AddedColumns)
            {
                var columns = await provider.GetColumnNamesAsync(connection, transaction, table, ct).ConfigureAwait(false);
                if (columns.Count == 0)
                    throw new InvalidOperationException($"Dispatch schema requires the existing '{table}' table.");
                if (!columns.Contains(column))
                    await ExecuteAsync(connection, transaction, $"ALTER TABLE {table} ADD COLUMN {column} {definition};", ct).ConfigureAwait(false);
            }

            await ExecuteAsync(connection, transaction, provider.TriggerDdl, ct).ConfigureAwait(false);

            using (var compat = connection.CreateCommand())
            {
                compat.Transaction = transaction;
                // A new store starts suspended at AS-0. ON CONFLICT keeps an
                // existing row untouched, so re-applying never reopens a suspended store.
                compat.CommandText = """
                    INSERT INTO orchestrator_store_compat
                        (id, schema_version, activation_level, dispatch_suspended, suspend_reason,
                         authority_generation, activation_id, identity_hash, authority_seq, updated_at_us)
                    VALUES (1, @version, 'AS-0', 1, 'SCHEMA_APPLIED', 0, NULL, NULL, 0, @now)
                    ON CONFLICT (id) DO NOTHING;
                    """;
                compat.AddParam("@version", SchemaVersion);
                compat.AddParam("@now", nowUs);
                await compat.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            using (var nonce = connection.CreateCommand())
            {
                nonce.Transaction = transaction;
                nonce.CommandText = "INSERT INTO dd_store_nonce (id, nonce) VALUES (1, @nonce) ON CONFLICT (id) DO NOTHING;";
                nonce.AddParam("@nonce", Guid.NewGuid().ToString("N"));
                await nonce.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // CREATE ... IF NOT EXISTS leaves an older table shape in place, so the result is validated, not assumed.
            var problems = await ValidateAsync(provider, connection, transaction, ct).ConfigureAwait(false);
            if (problems.Count > 0)
                throw new DispatchSchemaException("Dispatch schema is not the finalized shape: " + string.Join("; ", problems));
        }

        /// <summary>
        /// Checks the persistent schema against the finalized version 1: the compat row's version, every
        /// table's columns, every index's whole definition and every guard trigger, enabled.
        /// Returns the problems found; empty means valid.
        /// </summary>
        public static async Task<IReadOnlyList<string>> ValidateAsync(
            DispatchStoreProvider provider, DbConnection connection, DbTransaction transaction, CancellationToken ct)
        {
            var problems = new List<string>();
            var version = await StoredVersionAsync(provider, connection, transaction, ct).ConfigureAwait(false);
            if (version != SchemaVersion) problems.Add($"schema_version is {version?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing"}");

            foreach (var (table, columns) in ExpectedTables.Value)
            {
                var actual = await provider.GetColumnNamesAsync(connection, transaction, table, ct).ConfigureAwait(false);
                if (actual.Count == 0)
                {
                    problems.Add($"table {table} missing");
                    continue;
                }

                problems.AddRange(columns.Where(c => !actual.Contains(c)).Select(c => $"column {table}.{c} missing"));
            }

            foreach (var (table, column, _) in AddedColumns)
            {
                if (!(await provider.GetColumnNamesAsync(connection, transaction, table, ct).ConfigureAwait(false)).Contains(column))
                    problems.Add($"column {table}.{column} missing");
            }

            var indexes = await provider.GetIndexDefinitionsAsync(connection, transaction, ct).ConfigureAwait(false);
            foreach (var expected in ExpectedIndexes.Value)
            {
                if (!indexes.TryGetValue(expected.Name, out var definition))
                {
                    problems.Add($"index {expected.Name} missing");
                    continue;
                }

                // Compared whole: an index of the right name over other columns or rows guards something else.
                if (provider.CanonicalIndex(definition) != provider.CanonicalIndex(expected.Definition))
                    problems.Add($"index {expected.Name} has another definition");
            }

            var triggers = await provider.GetEnabledTriggerNamesAsync(connection, transaction, ct).ConfigureAwait(false);
            problems.AddRange(provider.TriggerNames.Where(t => !triggers.Contains(t)).Select(t => $"guard {t} missing or disabled"));
            return problems;
        }

        private static async Task<long?> StoredVersionAsync(
            DispatchStoreProvider provider, DbConnection connection, DbTransaction transaction, CancellationToken ct)
        {
            if ((await provider.GetColumnNamesAsync(connection, transaction, "orchestrator_store_compat", ct).ConfigureAwait(false)).Count == 0)
                return null;
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT schema_version FROM orchestrator_store_compat WHERE id = 1;";
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        private sealed record ExpectedIndex(string Name, string Definition);

        /// <summary>Table columns, read from the DDL above so the expectation cannot drift from what is created.</summary>
        private static readonly Lazy<IReadOnlyList<(string Table, string[] Columns)>> ExpectedTables = new(() =>
            Statements()
                .Where(s => s.StartsWith("CREATE TABLE IF NOT EXISTS ", StringComparison.Ordinal))
                .Select(s =>
                {
                    var name = s["CREATE TABLE IF NOT EXISTS ".Length..s.IndexOf('(', StringComparison.Ordinal)].Trim();
                    var body = s[(s.IndexOf('(', StringComparison.Ordinal) + 1)..s.LastIndexOf(')')];
                    var columns = body.Split('\n')
                        .Select(l => l.Trim().TrimEnd(','))
                        .Where(l => l.Length > 0 && !l.StartsWith("UNIQUE", StringComparison.Ordinal) && !l.StartsWith("PRIMARY KEY", StringComparison.Ordinal))
                        .Select(l => l.Split(' ')[0])
                        .ToArray();
                    return (name, columns);
                })
                .ToList());

        private static readonly Lazy<IReadOnlyList<ExpectedIndex>> ExpectedIndexes = new(() =>
            Statements()
                .Where(s => s.StartsWith("CREATE INDEX IF NOT EXISTS ", StringComparison.Ordinal)
                            || s.StartsWith("CREATE UNIQUE INDEX IF NOT EXISTS ", StringComparison.Ordinal))
                .Select(s =>
                {
                    var rest = s[s.IndexOf("EXISTS ", StringComparison.Ordinal)..]["EXISTS ".Length..];
                    return new ExpectedIndex(rest[..rest.IndexOf(' ', StringComparison.Ordinal)], s);
                })
                .ToList());

        private static IEnumerable<string> Statements() =>
            Tables.Replace("\r\n", "\n", StringComparison.Ordinal).Split(';').Select(s => s.Trim()).Where(s => s.Length > 0);

        internal static async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, string sql, CancellationToken ct)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>The persistent dispatch schema is missing, of another version or of another shape. Refused, never repaired.</summary>
    internal sealed class DispatchSchemaException : Exception
    {
        public DispatchSchemaException(string message) : base(message)
        {
        }
    }
}
