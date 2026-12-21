using System;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>Store providers supported by the dispatch authority.</summary>
    internal enum DispatchProviderKind
    {
        Sqlite,
        Postgres,
    }

    /// <summary>
    /// Provider seam for the dormant dispatch authority. It is deliberately separate from
    /// <see cref="IOrchestratorStoreDialect"/>: the authority needs stricter connection settings
    /// (SQLite <c>synchronous=FULL</c> with read-back, <c>BEGIN IMMEDIATE</c>) and a statement clock,
    /// and none of that may change the behaviour of the active store while the authority is dormant.
    /// </summary>
    internal abstract class DispatchStoreProvider
    {
        protected DispatchStoreProvider() => ETL_SQL.Core.Data.OrchestrationStoreGuard.ThrowIfDenied(GetType());

        public abstract DispatchProviderKind Kind { get; }

        /// <summary>Opens a connection and applies and verifies the provider's durability settings.</summary>
        public abstract Task<DbConnection> OpenAsync(CancellationToken ct);

        /// <summary>Begins a dispatch transaction: SQLite <c>BEGIN IMMEDIATE</c>, PostgreSQL READ COMMITTED.</summary>
        public abstract Task<DbTransaction> BeginAsync(DbConnection connection, CancellationToken ct);

        /// <summary>
        /// SQL returning the database clock as BIGINT UTC microseconds, evaluated per statement.
        /// It is read after the lock statement, so a lock wait never yields a stale time.
        /// </summary>
        public abstract string NowMicrosSql { get; }

        /// <summary>True for an identified constraint violation (a definite rollback).</summary>
        public abstract bool IsConstraintViolation(Exception exception);

        /// <summary>Reads the raw store identity inside the open transaction.</summary>
        protected abstract Task<string> ReadRawStoreIdentityAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct);

        /// <summary>
        /// Store identity as a SHA-256 hex digest. PostgreSQL: system identifier plus the current insert
        /// timeline. SQLite: the creation nonce stored in the file (corroborating only, the design contract F-3).
        /// </summary>
        public async Task<string> ReadStoreIdentityAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
        {
            var raw = await ReadRawStoreIdentityAsync(connection, transaction, ct).ConfigureAwait(false);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        }

        /// <summary>Provider trigger DDL for the history ticket and companion protection.</summary>
        public abstract string TriggerDdl { get; }

        /// <summary>Every guard trigger <see cref="TriggerDdl"/> creates; schema validation requires each one, enabled.</summary>
        public abstract System.Collections.Generic.IReadOnlyList<string> TriggerNames { get; }

        /// <summary>Index name to its definition SQL, for the current schema.</summary>
        public abstract Task<System.Collections.Generic.Dictionary<string, string>> GetIndexDefinitionsAsync(
            DbConnection connection, DbTransaction transaction, CancellationToken ct);

        /// <summary>One spelling for an index definition, so that the stored one can be compared with the declared one.</summary>
        public string CanonicalIndex(string definition) =>
            string.Join(' ', IndexWords(definition)).Replace(" if not exists ", " ", StringComparison.Ordinal);

        /// <summary>The definition's words, in lower case except for quoted values, which stay whole.</summary>
        private protected virtual System.Collections.Generic.List<string> IndexWords(string definition) =>
            System.Text.RegularExpressions.Regex
                .Matches(definition, """'(?:[^']|'')*'|"(?:[^"]|"")*"|\w+|[^\s;]""", System.Text.RegularExpressions.RegexOptions.CultureInvariant)
                .Select(m => m.Value[0] == '\'' ? m.Value : m.Value.Trim('"').ToLowerInvariant())
                .ToList();

        /// <summary>Names of the triggers that fire in normal operation (a disabled trigger is not listed).</summary>
        public abstract Task<System.Collections.Generic.HashSet<string>> GetEnabledTriggerNamesAsync(
            DbConnection connection, DbTransaction transaction, CancellationToken ct);

        private protected static async Task<System.Collections.Generic.Dictionary<string, string>> ReadPairsAsync(
            DbConnection connection, DbTransaction transaction, string sql, CancellationToken ct)
        {
            var pairs = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                pairs[reader.GetString(0)] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            return pairs;
        }

        /// <summary>Turns an INSERT into one that yields the generated <paramref name="idColumn"/>.</summary>
        public abstract string InsertReturningId(string insertWithoutSemicolon, string idColumn);

        /// <summary>Returns the existing column names of a table, case-insensitively.</summary>
        public abstract Task<System.Collections.Generic.HashSet<string>> GetColumnNamesAsync(
            DbConnection connection, DbTransaction transaction, string table, CancellationToken ct);

        public static DispatchStoreProvider Sqlite(string connectionString) => new SqliteDispatchStoreProvider(connectionString);

        public static DispatchStoreProvider Postgres(string connectionString) => new PostgresDispatchStoreProvider(connectionString);
    }

    /// <summary>Raised when a provider durability self-check fails. Dispatch is refused.</summary>
    internal sealed class DispatchStoreSelfCheckException : Exception
    {
        public DispatchStoreSelfCheckException(string message) : base(message)
        {
        }
    }

    internal sealed class SqliteDispatchStoreProvider : DispatchStoreProvider
    {
        private readonly string _connectionString;

        public SqliteDispatchStoreProvider(string connectionString) => _connectionString = connectionString;

        public override DispatchProviderKind Kind => DispatchProviderKind.Sqlite;

        public override async Task<DbConnection> OpenAsync(CancellationToken ct)
        {
            var connection = new SqliteConnection(_connectionString);
            try
            {
                await connection.OpenAsync(ct).ConfigureAwait(false);
                // Applied on every open, pooled connections included: a pooled connection keeps whatever
                // settings an earlier user left, so the settings are set and then read back each time.
                using (var set = connection.CreateCommand())
                {
                    set.CommandText = "PRAGMA busy_timeout=5000; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;";
                    await set.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var synchronous = await ScalarAsync(connection, "PRAGMA synchronous;", ct).ConfigureAwait(false);
                var journal = await ScalarAsync(connection, "PRAGMA journal_mode;", ct).ConfigureAwait(false);
                // synchronous: 2 = FULL, 3 = EXTRA (stronger, accepted). journal_mode must be WAL.
                if (synchronous is not ("2" or "3"))
                    throw new DispatchStoreSelfCheckException($"SQLite synchronous read back as '{synchronous}', FULL required.");
                if (!string.Equals(journal, "wal", StringComparison.OrdinalIgnoreCase))
                    throw new DispatchStoreSelfCheckException($"SQLite journal_mode read back as '{journal}', WAL required.");
                return connection;
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static async Task<string?> ScalarAsync(DbConnection connection, string sql, CancellationToken ct)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToString(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        }

        public override Task<DbTransaction> BeginAsync(DbConnection connection, CancellationToken ct)
        {
            // deferred: false issues BEGIN IMMEDIATE, so the write lock is held from the first statement.
            DbTransaction transaction = ((SqliteConnection)connection).BeginTransaction(IsolationLevel.Serializable, deferred: false);
            return Task.FromResult(transaction);
        }

        // 'now' is fixed for the duration of one statement; %f is seconds with milliseconds.
        public override string NowMicrosSql =>
            "SELECT CAST(strftime('%s','now') AS INTEGER) * 1000000 + (CAST(strftime('%f','now') * 1000 AS INTEGER) % 1000) * 1000;";

        public override bool IsConstraintViolation(Exception exception) =>
            exception is SqliteException { SqliteErrorCode: 19 };

        protected override async Task<string> ReadRawStoreIdentityAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT nonce FROM dd_store_nonce WHERE id = 1;";
            var nonce = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (nonce is not string text || text.Length == 0)
                throw new DispatchStoreSelfCheckException("SQLite store nonce is missing.");
            return "sqlite:" + text;
        }

        public override string InsertReturningId(string insertWithoutSemicolon, string idColumn) =>
            insertWithoutSemicolon + "; SELECT last_insert_rowid();";

        public override async Task<System.Collections.Generic.HashSet<string>> GetColumnNamesAsync(
            DbConnection connection, DbTransaction transaction, string table, CancellationToken ct)
        {
            var columns = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"PRAGMA table_info(\"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\");";
            using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) columns.Add(reader.GetString(1));
            return columns;
        }

        public override Task<System.Collections.Generic.Dictionary<string, string>> GetIndexDefinitionsAsync(
            DbConnection connection, DbTransaction transaction, CancellationToken ct) =>
            ReadPairsAsync(connection, transaction, "SELECT name, sql FROM sqlite_master WHERE type = 'index' AND sql IS NOT NULL;", ct);

        // SQLite has no disabled-trigger state: a trigger that exists fires.
        public override async Task<System.Collections.Generic.HashSet<string>> GetEnabledTriggerNamesAsync(
            DbConnection connection, DbTransaction transaction, CancellationToken ct) =>
            new((await ReadPairsAsync(connection, transaction, "SELECT name, name FROM sqlite_master WHERE type = 'trigger';", ct).ConfigureAwait(false)).Keys,
                StringComparer.OrdinalIgnoreCase);

        public override System.Collections.Generic.IReadOnlyList<string> TriggerNames { get; } = new[]
        {
            "dd_history_ticket_update", "dd_history_ticket_delete", "dd_history_replace_insert", "dd_history_replace_rekey",
            "dd_attempt_delete", "dd_attempt_rebind", "dd_attempt_replace_insert", "dd_attempt_replace_update",
            "dd_hold_delete", "dd_hold_replace_insert", "dd_hold_replace_update",
            "dd_legacy_hold_delete", "dd_legacy_hold_rebind", "dd_legacy_hold_replace_insert", "dd_legacy_hold_replace_update",
            "dd_disposition_immutable", "dd_disposition_delete", "dd_disposition_replace_insert",
            "dd_producer_delete", "dd_producer_replace_insert", "dd_producer_replace_update",
        };

        // SQLite triggers. Every comparison is wrapped in COALESCE(..., 0) so a NULL ticket refuses
        // instead of silently passing.
        //
        // REPLACE guards. INSERT OR REPLACE and UPDATE OR REPLACE resolve a uniqueness
        // conflict by deleting the conflicting row, and with recursive_triggers off (the SQLite default, and
        // outside this provider's control on an alternate handle) that implicit delete fires no delete
        // trigger. So every protected table refuses, before the conflict check, any insert or update whose
        // unique keys collide with another row. A plain insert of such a row would fail anyway; only the
        // REPLACE resolution changes, from a silent delete to an abort.
        public override string TriggerDdl => """
            CREATE TRIGGER IF NOT EXISTS dd_history_ticket_update BEFORE UPDATE ON job_history
            WHEN EXISTS (SELECT 1 FROM dispatch_attempts a WHERE a.history_id = OLD.id)
              OR EXISTS (SELECT 1 FROM legacy_holds l WHERE l.source_history_id = OLD.id)
            BEGIN
              SELECT RAISE(ABORT, 'DD_HISTORY_TICKET_REQUIRED')
              WHERE NOT COALESCE((
                    NEW.id = OLD.id
                AND NEW.dd_version IS NOT NULL
                AND OLD.dd_version IS NOT NULL
                AND NEW.dd_version = OLD.dd_version + 1
                AND NEW.dd_version = COALESCE(
                      (SELECT a.history_version FROM dispatch_attempts a WHERE a.history_id = OLD.id),
                      (SELECT l.history_version FROM legacy_holds l WHERE l.source_history_id = OLD.id))
              ), 0);
            END;
            CREATE TRIGGER IF NOT EXISTS dd_history_ticket_delete BEFORE DELETE ON job_history
            WHEN EXISTS (SELECT 1 FROM dispatch_attempts a WHERE a.history_id = OLD.id)
              OR EXISTS (SELECT 1 FROM legacy_holds l WHERE l.source_history_id = OLD.id)
            BEGIN
              SELECT RAISE(ABORT, 'DD_HISTORY_DELETE_REFUSED')
              WHERE NOT COALESCE((
                    COALESCE((SELECT a.release_for_delete FROM dispatch_attempts a WHERE a.history_id = OLD.id), 1) = 1
                AND COALESCE((SELECT l.release_for_delete FROM legacy_holds l WHERE l.source_history_id = OLD.id), 1) = 1
              ), 0);
            END;
            CREATE TRIGGER IF NOT EXISTS dd_attempt_delete BEFORE DELETE ON dispatch_attempts
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_DELETE_REFUSED') WHERE COALESCE(OLD.release_for_delete, 0) <> 1;
            END;
            CREATE TRIGGER IF NOT EXISTS dd_attempt_rebind BEFORE UPDATE ON dispatch_attempts
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_REBIND_REFUSED')
              WHERE NOT COALESCE((NEW.history_id = OLD.history_id
                                  AND NEW.history_version >= OLD.history_version), 0);
            END;
            CREATE TRIGGER IF NOT EXISTS dd_hold_delete BEFORE DELETE ON holds
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_DELETE_REFUSED') WHERE COALESCE(OLD.release_for_delete, 0) <> 1;
            END;
            CREATE TRIGGER IF NOT EXISTS dd_legacy_hold_delete BEFORE DELETE ON legacy_holds
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_DELETE_REFUSED') WHERE COALESCE(OLD.release_for_delete, 0) <> 1;
            END;
            CREATE TRIGGER IF NOT EXISTS dd_legacy_hold_rebind BEFORE UPDATE ON legacy_holds
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_REBIND_REFUSED')
              WHERE NOT COALESCE((NEW.source_history_id = OLD.source_history_id
                                  AND NEW.history_version >= OLD.history_version), 0);
            END;
            CREATE TRIGGER IF NOT EXISTS dd_disposition_immutable BEFORE UPDATE ON reconciliation_dispositions
            BEGIN
              SELECT RAISE(ABORT, 'DD_DISPOSITION_APPEND_ONLY');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_disposition_delete BEFORE DELETE ON reconciliation_dispositions
            BEGIN
              SELECT RAISE(ABORT, 'DD_DISPOSITION_APPEND_ONLY');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_history_replace_insert BEFORE INSERT ON job_history
            WHEN NEW.id IS NOT NULL AND NEW.id > 0
             AND (EXISTS (SELECT 1 FROM dispatch_attempts a WHERE a.history_id = NEW.id)
               OR EXISTS (SELECT 1 FROM legacy_holds l WHERE l.source_history_id = NEW.id))
            BEGIN
              SELECT RAISE(ABORT, 'DD_HISTORY_REPLACE_REFUSED');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_history_replace_rekey BEFORE UPDATE OF id ON job_history
            WHEN NEW.id IS NOT OLD.id
             AND (EXISTS (SELECT 1 FROM dispatch_attempts a WHERE a.history_id = NEW.id)
               OR EXISTS (SELECT 1 FROM legacy_holds l WHERE l.source_history_id = NEW.id))
            BEGIN
              SELECT RAISE(ABORT, 'DD_HISTORY_REPLACE_REFUSED');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_attempt_replace_insert BEFORE INSERT ON dispatch_attempts
            WHEN EXISTS (SELECT 1 FROM dispatch_attempts x
                          WHERE x.attempt_id = NEW.attempt_id OR x.history_id = NEW.history_id OR x.assignment_id = NEW.assignment_id
                             OR (x.occurrence_id = NEW.occurrence_id AND x.attempt_seq = NEW.attempt_seq)
                             OR (NEW.phase IN ('Created','Reserved','DeliveryPossible') AND x.phase IN ('Created','Reserved','DeliveryPossible')
                                 AND (x.occurrence_id = NEW.occurrence_id OR (NEW.job_id IS NOT NULL AND x.job_id = NEW.job_id))))
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_REPLACE_REFUSED');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_attempt_replace_update BEFORE UPDATE ON dispatch_attempts
            WHEN EXISTS (SELECT 1 FROM dispatch_attempts x
                          WHERE x.attempt_id <> OLD.attempt_id
                            AND (x.attempt_id = NEW.attempt_id OR x.history_id = NEW.history_id OR x.assignment_id = NEW.assignment_id
                                 OR (x.occurrence_id = NEW.occurrence_id AND x.attempt_seq = NEW.attempt_seq)
                                 OR (NEW.phase IN ('Created','Reserved','DeliveryPossible') AND x.phase IN ('Created','Reserved','DeliveryPossible')
                                     AND (x.occurrence_id = NEW.occurrence_id OR (NEW.job_id IS NOT NULL AND x.job_id = NEW.job_id)))))
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_REPLACE_REFUSED');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_hold_replace_insert BEFORE INSERT ON holds
            WHEN EXISTS (SELECT 1 FROM holds x
                          WHERE x.hold_id = NEW.hold_id
                             OR (NEW.released_at_us IS NULL AND x.released_at_us IS NULL AND x.attempt_id = NEW.attempt_id))
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_REPLACE_REFUSED');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_hold_replace_update BEFORE UPDATE ON holds
            WHEN EXISTS (SELECT 1 FROM holds x
                          WHERE x.hold_id <> OLD.hold_id
                            AND (x.hold_id = NEW.hold_id
                                 OR (NEW.released_at_us IS NULL AND x.released_at_us IS NULL AND x.attempt_id = NEW.attempt_id)))
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_REPLACE_REFUSED');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_legacy_hold_replace_insert BEFORE INSERT ON legacy_holds
            WHEN EXISTS (SELECT 1 FROM legacy_holds x WHERE x.hold_id = NEW.hold_id OR x.source_history_id = NEW.source_history_id)
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_REPLACE_REFUSED');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_legacy_hold_replace_update BEFORE UPDATE ON legacy_holds
            WHEN EXISTS (SELECT 1 FROM legacy_holds x
                          WHERE x.hold_id <> OLD.hold_id AND (x.hold_id = NEW.hold_id OR x.source_history_id = NEW.source_history_id))
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_REPLACE_REFUSED');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_disposition_replace_insert BEFORE INSERT ON reconciliation_dispositions
            WHEN EXISTS (SELECT 1 FROM reconciliation_dispositions x WHERE x.disposition_id = NEW.disposition_id)
            BEGIN
              SELECT RAISE(ABORT, 'DD_DISPOSITION_APPEND_ONLY');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_producer_delete BEFORE DELETE ON producers
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_DELETE_REFUSED')
              WHERE COALESCE((SELECT a.release_for_delete FROM dispatch_attempts a WHERE a.attempt_id = OLD.attempt_id), 0) <> 1;
            END;
            CREATE TRIGGER IF NOT EXISTS dd_producer_replace_insert BEFORE INSERT ON producers
            WHEN EXISTS (SELECT 1 FROM producers x WHERE x.producer_id = NEW.producer_id)
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_REPLACE_REFUSED');
            END;
            CREATE TRIGGER IF NOT EXISTS dd_producer_replace_update BEFORE UPDATE ON producers
            WHEN EXISTS (SELECT 1 FROM producers x WHERE x.producer_id <> OLD.producer_id AND x.producer_id = NEW.producer_id)
            BEGIN
              SELECT RAISE(ABORT, 'DD_COMPANION_REPLACE_REFUSED');
            END;
            """;
    }

    internal sealed class PostgresDispatchStoreProvider : DispatchStoreProvider
    {
        private readonly string _connectionString;

        public PostgresDispatchStoreProvider(string connectionString) => _connectionString = connectionString;

        public override DispatchProviderKind Kind => DispatchProviderKind.Postgres;

        public override async Task<DbConnection> OpenAsync(CancellationToken ct)
        {
            var connection = new NpgsqlConnection(_connectionString);
            try
            {
                await connection.OpenAsync(ct).ConfigureAwait(false);
                // the design contract dispatch rule: every durability setting is read back on every open.
                // synchronous_commit=on is not durability when fsync is off (the WAL flush is a no-op), and
                // full_page_writes=off risks torn pages after a crash. None of them can be overridden per session.
                var synchronous = await ShowAsync(connection, "synchronous_commit", ct).ConfigureAwait(false);
                if (synchronous is not ("on" or "remote_write" or "remote_apply"))
                    throw new DispatchStoreSelfCheckException($"PostgreSQL synchronous_commit is '{synchronous}', a durable setting is required.");
                var fsync = await ShowAsync(connection, "fsync", ct).ConfigureAwait(false);
                if (fsync != "on")
                    throw new DispatchStoreSelfCheckException($"PostgreSQL fsync is '{fsync}', on is required.");
                var fullPageWrites = await ShowAsync(connection, "full_page_writes", ct).ConfigureAwait(false);
                if (fullPageWrites != "on")
                    throw new DispatchStoreSelfCheckException($"PostgreSQL full_page_writes is '{fullPageWrites}', on is required.");
                // No automatic failover: a standby is never a dispatch store, whatever its settings.
                using (var recovery = connection.CreateCommand())
                {
                    recovery.CommandText = "SELECT pg_is_in_recovery();";
                    if (await recovery.ExecuteScalarAsync(ct).ConfigureAwait(false) is not false)
                        throw new DispatchStoreSelfCheckException("PostgreSQL server is in recovery (a standby); dispatch is refused.");
                }

                return connection;
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static async Task<string?> ShowAsync(DbConnection connection, string setting, CancellationToken ct)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SHOW " + setting + ";";
            return Convert.ToString(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        }

        public override async Task<DbTransaction> BeginAsync(DbConnection connection, CancellationToken ct) =>
            await ((NpgsqlConnection)connection).BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);

        public override Task<System.Collections.Generic.Dictionary<string, string>> GetIndexDefinitionsAsync(
            DbConnection connection, DbTransaction transaction, CancellationToken ct) =>
            ReadPairsAsync(connection, transaction, """
                SELECT c.relname, pg_get_indexdef(i.indexrelid) FROM pg_index i
                  JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                 WHERE i.indisvalid AND i.indisready AND i.indislive AND n.nspname = current_schema();
                """, ct);

        // The server prints a definition in its own form: ON schema.table USING btree (column) WHERE ((a) AND (b = ANY (ARRAY['x'::text]))).
        // It prints IS NOT NULL only for that test, and a declared condition only joins its parts by AND, so parentheses say nothing more.
        private protected override System.Collections.Generic.List<string> IndexWords(string definition)
        {
            var words = base.IndexWords(definition);
            words.RemoveAll(word => word is "(" or ")");
            Replace(words, [":", ":", "text"], []);
            Replace(words, ["using", "btree"], []);
            Replace(words, ["=", "any", "array", "["], ["in"]);
            words.RemoveAll(word => word == "]");
            var on = words.IndexOf("on");
            if (on >= 0 && on + 2 < words.Count && words[on + 2] == ".") words.RemoveRange(on + 1, 2);
            return words;
        }

        private static void Replace(System.Collections.Generic.List<string> words, string[] from, string[] to)
        {
            for (var at = 0; at + from.Length <= words.Count; at++)
            {
                if (!words.Skip(at).Take(from.Length).SequenceEqual(from)) continue;
                words.RemoveRange(at, from.Length);
                words.InsertRange(at, to);
            }
        }

        // tgenabled: O fires in origin mode, A always; D is disabled and R fires only in replica mode.
        public override async Task<System.Collections.Generic.HashSet<string>> GetEnabledTriggerNamesAsync(
            DbConnection connection, DbTransaction transaction, CancellationToken ct) =>
            new((await ReadPairsAsync(connection, transaction, """
                SELECT t.tgname, t.tgname FROM pg_trigger t
                  JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                 WHERE NOT t.tgisinternal AND t.tgenabled IN ('O', 'A') AND n.nspname = current_schema();
                """, ct).ConfigureAwait(false)).Keys, StringComparer.OrdinalIgnoreCase);

        public override System.Collections.Generic.IReadOnlyList<string> TriggerNames { get; } = new[]
        {
            "dd_history_ticket", "dd_attempt_delete", "dd_hold_delete", "dd_legacy_hold_delete", "dd_producer_delete",
            "dd_attempt_rebind", "dd_legacy_hold_rebind", "dd_disposition_append_only",
            "dd_truncate_job_history", "dd_truncate_dispatch_attempts", "dd_truncate_holds", "dd_truncate_legacy_holds",
            "dd_truncate_reconciliation_dispositions", "dd_truncate_producers",
        };

        // clock_timestamp() advances within a transaction, unlike CURRENT_TIMESTAMP.
        public override string NowMicrosSql =>
            "SELECT (EXTRACT(EPOCH FROM clock_timestamp()) * 1000000)::bigint;";

        public override bool IsConstraintViolation(Exception exception) =>
            exception is PostgresException pg
            && (pg.SqlState.StartsWith("23", StringComparison.Ordinal) || pg.SqlState == "40001");

        protected override async Task<string> ReadRawStoreIdentityAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // The timeline is the first eight hex digits of the current insert WAL file name. On a
            // standby both functions raise, so an unpromoted replica can never pass this check.
            command.CommandText =
                "SELECT (SELECT system_identifier::text FROM pg_control_system()) || ':' || " +
                "substr(pg_walfile_name(pg_current_wal_insert_lsn()), 1, 8);";
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (value is not string text || text.Length == 0)
                throw new DispatchStoreSelfCheckException("PostgreSQL store identity could not be read.");
            return "pg:" + text;
        }

        public override string InsertReturningId(string insertWithoutSemicolon, string idColumn) =>
            insertWithoutSemicolon + " RETURNING " + idColumn + ";";

        public override async Task<System.Collections.Generic.HashSet<string>> GetColumnNamesAsync(
            DbConnection connection, DbTransaction transaction, string table, CancellationToken ct)
        {
            var columns = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                "SELECT column_name FROM information_schema.columns " +
                "WHERE table_schema = current_schema() AND lower(table_name) = lower(@table);";
            command.AddParam("@table", table);
            using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) columns.Add(reader.GetString(0));
            return columns;
        }

        public override string TriggerDdl => """
            CREATE OR REPLACE FUNCTION dd_history_ticket_guard() RETURNS trigger LANGUAGE plpgsql AS $fn$
            DECLARE
              a_found boolean; a_version bigint; a_release integer;
              l_found boolean; l_version bigint; l_release integer;
              owner_version bigint;
            BEGIN
              SELECT history_version, release_for_delete INTO a_version, a_release
                FROM dispatch_attempts WHERE history_id = OLD.id;
              a_found := FOUND;
              SELECT history_version, release_for_delete INTO l_version, l_release
                FROM legacy_holds WHERE source_history_id = OLD.id;
              l_found := FOUND;
              IF NOT a_found AND NOT l_found THEN
                IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
                RETURN NEW;
              END IF;
              IF TG_OP = 'DELETE' THEN
                IF (a_found AND COALESCE(a_release, 0) <> 1) OR (l_found AND COALESCE(l_release, 0) <> 1) THEN
                  RAISE EXCEPTION 'DD_HISTORY_DELETE_REFUSED';
                END IF;
                RETURN OLD;
              END IF;
              owner_version := CASE WHEN a_found THEN a_version ELSE l_version END;
              IF NOT COALESCE(
                     NEW.id = OLD.id
                 AND NEW.dd_version IS NOT NULL
                 AND OLD.dd_version IS NOT NULL
                 AND NEW.dd_version = OLD.dd_version + 1
                 AND NEW.dd_version = owner_version, false) THEN
                RAISE EXCEPTION 'DD_HISTORY_TICKET_REQUIRED';
              END IF;
              RETURN NEW;
            END
            $fn$;
            DROP TRIGGER IF EXISTS dd_history_ticket ON job_history;
            CREATE TRIGGER dd_history_ticket BEFORE UPDATE OR DELETE ON job_history
              FOR EACH ROW EXECUTE FUNCTION dd_history_ticket_guard();

            CREATE OR REPLACE FUNCTION dd_companion_delete_guard() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
              IF COALESCE(OLD.release_for_delete, 0) <> 1 THEN
                RAISE EXCEPTION 'DD_COMPANION_DELETE_REFUSED';
              END IF;
              RETURN OLD;
            END
            $fn$;
            DROP TRIGGER IF EXISTS dd_attempt_delete ON dispatch_attempts;
            CREATE TRIGGER dd_attempt_delete BEFORE DELETE ON dispatch_attempts
              FOR EACH ROW EXECUTE FUNCTION dd_companion_delete_guard();
            DROP TRIGGER IF EXISTS dd_hold_delete ON holds;
            CREATE TRIGGER dd_hold_delete BEFORE DELETE ON holds
              FOR EACH ROW EXECUTE FUNCTION dd_companion_delete_guard();
            DROP TRIGGER IF EXISTS dd_legacy_hold_delete ON legacy_holds;
            CREATE TRIGGER dd_legacy_hold_delete BEFORE DELETE ON legacy_holds
              FOR EACH ROW EXECUTE FUNCTION dd_companion_delete_guard();

            CREATE OR REPLACE FUNCTION dd_attempt_rebind_guard() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
              IF NOT COALESCE(NEW.history_id = OLD.history_id AND NEW.history_version >= OLD.history_version, false) THEN
                RAISE EXCEPTION 'DD_COMPANION_REBIND_REFUSED';
              END IF;
              RETURN NEW;
            END
            $fn$;
            DROP TRIGGER IF EXISTS dd_attempt_rebind ON dispatch_attempts;
            CREATE TRIGGER dd_attempt_rebind BEFORE UPDATE ON dispatch_attempts
              FOR EACH ROW EXECUTE FUNCTION dd_attempt_rebind_guard();

            CREATE OR REPLACE FUNCTION dd_legacy_rebind_guard() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
              IF NOT COALESCE(NEW.source_history_id = OLD.source_history_id AND NEW.history_version >= OLD.history_version, false) THEN
                RAISE EXCEPTION 'DD_COMPANION_REBIND_REFUSED';
              END IF;
              RETURN NEW;
            END
            $fn$;
            DROP TRIGGER IF EXISTS dd_legacy_hold_rebind ON legacy_holds;
            CREATE TRIGGER dd_legacy_hold_rebind BEFORE UPDATE ON legacy_holds
              FOR EACH ROW EXECUTE FUNCTION dd_legacy_rebind_guard();

            CREATE OR REPLACE FUNCTION dd_append_only_guard() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
              RAISE EXCEPTION 'DD_DISPOSITION_APPEND_ONLY';
            END
            $fn$;
            DROP TRIGGER IF EXISTS dd_disposition_append_only ON reconciliation_dispositions;
            CREATE TRIGGER dd_disposition_append_only BEFORE UPDATE OR DELETE ON reconciliation_dispositions
              FOR EACH ROW EXECUTE FUNCTION dd_append_only_guard();

            CREATE OR REPLACE FUNCTION dd_producer_delete_guard() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
              IF COALESCE((SELECT release_for_delete FROM dispatch_attempts WHERE attempt_id = OLD.attempt_id), 0) <> 1 THEN
                RAISE EXCEPTION 'DD_COMPANION_DELETE_REFUSED';
              END IF;
              RETURN OLD;
            END
            $fn$;
            DROP TRIGGER IF EXISTS dd_producer_delete ON producers;
            CREATE TRIGGER dd_producer_delete BEFORE DELETE ON producers
              FOR EACH ROW EXECUTE FUNCTION dd_producer_delete_guard();

            -- TRUNCATE fires no row trigger: a statement guard refuses it while any
            -- protected companion exists, and always for the append-only disposition log.
            CREATE OR REPLACE FUNCTION dd_truncate_guard() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
              IF EXISTS (SELECT 1 FROM dispatch_attempts WHERE COALESCE(release_for_delete, 0) <> 1)
                 OR EXISTS (SELECT 1 FROM holds WHERE COALESCE(release_for_delete, 0) <> 1)
                 OR EXISTS (SELECT 1 FROM legacy_holds WHERE COALESCE(release_for_delete, 0) <> 1)
                 OR (TG_TABLE_NAME = 'reconciliation_dispositions' AND EXISTS (SELECT 1 FROM reconciliation_dispositions)) THEN
                RAISE EXCEPTION 'DD_TRUNCATE_REFUSED';
              END IF;
              RETURN NULL;
            END
            $fn$;
            DROP TRIGGER IF EXISTS dd_truncate_job_history ON job_history;
            CREATE TRIGGER dd_truncate_job_history BEFORE TRUNCATE ON job_history
              FOR EACH STATEMENT EXECUTE FUNCTION dd_truncate_guard();
            DROP TRIGGER IF EXISTS dd_truncate_dispatch_attempts ON dispatch_attempts;
            CREATE TRIGGER dd_truncate_dispatch_attempts BEFORE TRUNCATE ON dispatch_attempts
              FOR EACH STATEMENT EXECUTE FUNCTION dd_truncate_guard();
            DROP TRIGGER IF EXISTS dd_truncate_holds ON holds;
            CREATE TRIGGER dd_truncate_holds BEFORE TRUNCATE ON holds
              FOR EACH STATEMENT EXECUTE FUNCTION dd_truncate_guard();
            DROP TRIGGER IF EXISTS dd_truncate_legacy_holds ON legacy_holds;
            CREATE TRIGGER dd_truncate_legacy_holds BEFORE TRUNCATE ON legacy_holds
              FOR EACH STATEMENT EXECUTE FUNCTION dd_truncate_guard();
            DROP TRIGGER IF EXISTS dd_truncate_reconciliation_dispositions ON reconciliation_dispositions;
            CREATE TRIGGER dd_truncate_reconciliation_dispositions BEFORE TRUNCATE ON reconciliation_dispositions
              FOR EACH STATEMENT EXECUTE FUNCTION dd_truncate_guard();
            DROP TRIGGER IF EXISTS dd_truncate_producers ON producers;
            CREATE TRIGGER dd_truncate_producers BEFORE TRUNCATE ON producers
              FOR EACH STATEMENT EXECUTE FUNCTION dd_truncate_guard();
            """;
    }
}
