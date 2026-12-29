using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using Microsoft.Data.Sqlite;

namespace ETL_SQL.Orchestrator.Execution.WorkerProtocol;

/// <summary>
/// The audit status of an attempt: <see cref="None"/> means "complete as reported",
/// never "complete", because a compromised worker can omit events with a healthy spool.
/// </summary>
public enum WorkerAuditGap
{
    None,
    /// <summary>The worker accepted the assignment and no spool exists.</summary>
    Missing,
    /// <summary>The spool could not be read, failed its integrity check, exceeded its capacity, or held an invalid event.</summary>
    Corrupt,
    /// <summary>A spool event could not be appended to the parent's enrolled outbox.</summary>
    ImportFailed,
    /// <summary>The worker reported a lost event or a failed readiness check, or accepted and reported nothing.</summary>
    WorkerFault,
    /// <summary>The parent could not append its own authoritative ingestion event.</summary>
    ParentAppendFailed,
}

/// <param name="AttemptId">The attempt the run directory belongs to; it keys the imported events.</param>
/// <param name="RunDirectory">The attempt's run directory, as the parent staged it.</param>
/// <param name="TenantId">The attempt's tenant, or null for a host job. Imported events carry it, whatever the worker wrote.</param>
/// <param name="Capacity">The capacity the assignment gave the spool; a larger spool is not the worker's.</param>
/// <param name="AcceptedObserved">The parent saw <c>accepted</c>: a spool must then exist.</param>
/// <param name="WorkerReport">The <c>result</c> frame's audit report, or null when no result arrived.</param>
/// <param name="QuarantineRoot">Owner-only directory that receives a run directory whose spool was not fully imported.</param>
public sealed record WorkerAuditIngestRequest(
    Guid AttemptId,
    string RunDirectory,
    string? TenantId,
    WorkerAuditCapacity Capacity,
    bool AcceptedObserved,
    WorkerAuditReport? WorkerReport,
    string QuarantineRoot);

/// <param name="Gap">The attempt's audit status.</param>
/// <param name="Imported">Spool events committed in the enrolled outbox, whether appended now or by an earlier import.</param>
/// <param name="Rejected">Spool rows that were not valid events and were not imported.</param>
/// <param name="Recorded">The parent's authoritative <see cref="SecurityEventType.AuditIngestion"/> event was appended.</param>
/// <param name="QuarantinedTo">Where the run directory was moved, when it was quarantined.</param>
/// <param name="ScratchRetained">
/// The parent's private copy of the spool could not be removed. It stays under the quarantine root, which already holds
/// retained audit evidence, and startup reconciliation removes it.
/// </param>
/// <param name="MayDeleteRunDirectory">
/// True only when every spool event is committed in the enrolled outbox and the parent recorded the outcome. Otherwise the
/// run directory is kept: quarantined, or left in place when even the quarantine move failed. It is never deleted.
/// </param>
public sealed record WorkerAuditIngestOutcome(
    WorkerAuditGap Gap,
    int Imported,
    int Rejected,
    bool Recorded,
    string? QuarantinedTo,
    bool MayDeleteRunDirectory,
    bool ScratchRetained = false);

/// <summary>
/// Parent side of audit survival (PA P6 c2; the design contract). Imports a cold worker's per-run spool into the
/// parent's enrolled outbox before the run directory may be deleted, records the outcome authoritatively, and quarantines the
/// run directory whenever the import is incomplete.
/// <list type="bullet">
/// <item>Idempotent: each imported event's id is derived from (attempt, spool sequence), so a repeat import, after a crash
/// or from startup reconciliation, appends nothing new, and a worker cannot choose an id that collides with another event.</item>
/// <item>Imported events are tagged <see cref="SecurityEventSources.WorkerReported"/> and carry the attempt's tenant.</item>
/// <item>Strict: the enrolled outbox is written directly, so a failed append is an import failure, never only a count.</item>
/// </list>
/// Dormant: no product caller runs a cold worker yet; the cold dispatcher calls this on every exit path at activation.
/// </summary>
public static class WorkerAuditIngestor
{
    public const string ImportedReason = "AUDIT_SPOOL_IMPORTED";
    /// <summary>
    /// Suffix of the parent's gap marker beside a quarantined run directory (<c>&lt;attempt N&gt;.gap</c>). It lies outside the
    /// moved directory, so nothing the worker wrote can name the gap.
    /// </summary>
    public const string GapMarkerSuffix = ".gap";

    /// <summary>Prefix of the parent's private spool copies under the quarantine root.</summary>
    public const string ScratchPrefix = ".import-";
    public const string FailedReasonPrefix = "AUDIT_INGEST_FAILED";
    private const string ParentActor = "orchestrator";

    public static WorkerAuditIngestOutcome Ingest(WorkerAuditIngestRequest request, ISecurityEventOutbox enrolled)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(enrolled);
        ArgumentException.ThrowIfNullOrEmpty(request.RunDirectory);
        ArgumentException.ThrowIfNullOrEmpty(request.QuarantineRoot);

        var spoolPath = WorkerAuditSpoolLayout.PathOf(request.RunDirectory);
        var imported = 0;
        var rejected = 0;
        var scratchRetained = false;
        WorkerAuditGap gap;
        // Presence of any entry, never following it: whatever the worker left there is examined below, not trusted.
        if (!EntryExists(WorkerAuditSpoolLayout.DirectoryOf(request.RunDirectory)))
        {
            // No spool and no acceptance: the worker refused before it opened one, so there is nothing to import.
            gap = request.AcceptedObserved ? WorkerAuditGap.Missing : WorkerAuditGap.None;
        }
        else
        {
            gap = ImportSpool(request, spoolPath, enrolled, ref imported, ref rejected, ref scratchRetained);
        }

        if (gap == WorkerAuditGap.None && request.AcceptedObserved && request.WorkerReport is not { Fault: false })
            gap = WorkerAuditGap.WorkerFault;

        // An unrecorded outcome is itself a gap, unless a more specific one that keeps the run directory is already known.
        var recorded = TryRecord(request, enrolled, gap, imported, rejected);
        if (!recorded && gap is WorkerAuditGap.None or WorkerAuditGap.WorkerFault)
            gap = WorkerAuditGap.ParentAppendFailed;

        // A recorded worker fault leaves nothing to keep: every spool event is committed. Every other gap keeps the evidence.
        if (recorded && gap is WorkerAuditGap.None or WorkerAuditGap.WorkerFault)
            return new(gap, imported, rejected, recorded, null, MayDeleteRunDirectory: true, scratchRetained);
        return new(gap, imported, rejected, recorded, TryQuarantine(request, gap), MayDeleteRunDirectory: false, scratchRetained);
    }

    /// <summary>The imported id of spool row <paramref name="sequence"/>: a name-based UUID (version 8) over the attempt and sequence.</summary>
    public static Guid ImportedEventId(Guid attemptId, long sequence)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"etlsql-worker-spool/v1\n{attemptId:D}\n{sequence}"));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    private static WorkerAuditGap ImportSpool(WorkerAuditIngestRequest request, string spoolPath, ISecurityEventOutbox enrolled,
        ref int imported, ref int rejected, ref bool scratchRetained)
    {
        IReadOnlyList<(long Sequence, string Payload)> rows;
        string? scratch = null;
        try
        {
            scratch = CopySpool(spoolPath, request.Capacity, request.QuarantineRoot);
            rows = ReadSpool(Path.Combine(scratch, WorkerAuditSpoolLayout.FileName), request.Capacity);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return WorkerAuditGap.Corrupt;
        }
        finally
        {
            if (scratch is not null) scratchRetained = !TryDeleteScratch(scratch);
        }

        foreach (var (sequence, payload) in rows)
        {
            SecurityEvent reported;
            try
            {
                reported = SecurityEventContract.Deserialize(payload);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or NotSupportedException)
            {
                rejected++;
                continue;
            }

            var securityEvent = reported with
            {
                EventId = ImportedEventId(request.AttemptId, sequence),
                Source = SecurityEventSources.WorkerReported,
                TenantId = request.TenantId,
            };
            try
            {
                // The outbox's append is idempotent by id: a repeat import of this row is a no-op.
                enrolled.Emit(securityEvent);
                imported++;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return WorkerAuditGap.ImportFailed;
            }
        }
        return rejected > 0 ? WorkerAuditGap.Corrupt : WorkerAuditGap.None;
    }

    /// <summary>
    /// Copies the spool and its write-ahead log out of the worker's directory into a new parent-private directory under the
    /// quarantine root, and returns that directory. The worker controls everything under <c>audit/</c>, so SQLite never
    /// opens a path there: each file is read once through <see cref="WorkerRunDirectory.ReadOnce"/>, which refuses a link,
    /// a reparse point, a hard-linked or non-regular file, or a <c>audit</c> directory that is itself a link, and bounds the
    /// size before reading. A forged log therefore can only ever be replayed into the parent's own copy.
    /// </summary>
    internal static string CopySpool(string spoolPath, WorkerAuditCapacity capacity, string quarantineRoot)
    {
        var bound = MaximumSpoolFileBytes(capacity);
        var database = WorkerRunDirectory.ReadOnce(spoolPath, bound);
        var walPath = spoolPath + "-wal";
        var wal = EntryExists(walPath) ? WorkerRunDirectory.ReadOnce(walPath, bound) : null;

        EnsureQuarantineRoot(quarantineRoot);
        var scratch = Path.Combine(quarantineRoot, ScratchPrefix + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(scratch);
        else Directory.CreateDirectory(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllBytes(Path.Combine(scratch, WorkerAuditSpoolLayout.FileName), database);
        if (wal is not null) File.WriteAllBytes(Path.Combine(scratch, WorkerAuditSpoolLayout.FileName + "-wal"), wal);
        return scratch;
    }

    /// <summary>
    /// The most bytes a spool file (database or log) may have: twice the payload capacity, for row and page overhead and the
    /// log's page copies, plus a fixed allowance for the schema, the index and one log checkpoint interval.
    /// </summary>
    public static long MaximumSpoolFileBytes(WorkerAuditCapacity capacity) => (2 * capacity.MaxBytes) + (32L * 1024 * 1024);

    /// <summary>
    /// Reads every row of a parent-private spool copy in sequence order. It must be an intact outbox database whose
    /// <c>security_events</c> is a table within the assignment's capacity, checked before any payload is read; anything
    /// else is <see cref="InvalidDataException"/>. The connection is not pooled, so no handle outlives the read.
    /// </summary>
    internal static IReadOnlyList<(long Sequence, string Payload)> ReadSpool(string spoolPath, WorkerAuditCapacity capacity)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = spoolPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        // The schema is the worker's: no value may be longer than the whole payload capacity, and no schema object may call a
        // function that is not innocuous.
        SQLitePCL.raw.sqlite3_limit(connection.Handle, SQLitePCL.raw.SQLITE_LIMIT_LENGTH,
            (int)Math.Min(int.MaxValue, Math.Max(capacity.MaxBytes, MinimumValueLimit)));

        using (var check = connection.CreateCommand())
        {
            check.CommandText = "PRAGMA trusted_schema = OFF;";
            check.ExecuteNonQuery();
            check.CommandText = "PRAGMA quick_check;";
            if (check.ExecuteScalar() is not "ok") throw new InvalidDataException("The audit spool failed its integrity check.");
            CheckSchema(check);
            check.CommandText = "SELECT count(*), coalesce(sum(length(CAST(payload_json AS BLOB))), 0), "
                + "coalesce(sum(typeof(payload_json) <> 'text'), 0) FROM security_events;";
            using var totals = check.ExecuteReader();
            totals.Read();
            if (totals.GetInt64(2) != 0) throw new InvalidDataException("An audit spool payload is not text.");
            if (totals.GetInt64(0) > capacity.MaxEvents || totals.GetInt64(1) > capacity.MaxBytes)
                throw new InvalidDataException("The audit spool exceeds the capacity its assignment gave it.");
        }

        // The totals above bound the read; the loop enforces the same capacity on the values actually decoded.
        var rows = new List<(long, string)>();
        long bytes = 0;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT rowid, payload_json FROM security_events ORDER BY rowid;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(1)) throw new InvalidDataException("An audit spool row has no payload.");
            var payload = reader.GetString(1);
            bytes += Encoding.UTF8.GetByteCount(payload);
            if (rows.Count >= capacity.MaxEvents || bytes > capacity.MaxBytes)
                throw new InvalidDataException("The audit spool exceeds the capacity its assignment gave it.");
            rows.Add((reader.GetInt64(0), payload));
        }
        return rows;
    }

    private const int MinimumValueLimit = 64 * 1024;

    /// <summary>The columns <see cref="SecurityEventOutbox"/> creates, in order.</summary>
    private static readonly string[] SpoolColumns =
    [
        "event_id", "payload_json", "payload_bytes", "severity", "status", "attempts", "next_attempt_utc", "locked_until_utc",
        "last_error", "created_utc", "updated_utc", "delivered_utc",
    ];

    /// <summary>
    /// The spool must hold exactly what the outbox creates: UTF-8 text, one ordinary table <c>security_events</c> with exactly
    /// its columns and none hidden or generated, its primary-key index and the delivery index, and nothing else (no view,
    /// trigger, virtual table or other table). Anything else is <see cref="InvalidDataException"/>.
    /// </summary>
    private static void CheckSchema(SqliteCommand check)
    {
        check.CommandText = "PRAGMA encoding;";
        if (check.ExecuteScalar() is not "UTF-8") throw new InvalidDataException("The audit spool is not UTF-8.");

        var objects = new List<(string Type, string Name, string? Sql)>();
        check.CommandText = "SELECT type, name, sql FROM sqlite_master ORDER BY type, name;";
        using (var reader = check.ExecuteReader())
        {
            while (reader.Read())
                objects.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }
        if (objects.Count != 3
            || objects[0] is not ("index", "ix_security_events_delivery", _)
            || objects[1] is not ("index", "sqlite_autoindex_security_events_1", null)
            || objects[2] is not ("table", "security_events", { } tableSql)
            || !tableSql.StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase)
            || tableSql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The audit spool's schema is not the outbox's.");

        var columns = new List<string>();
        check.CommandText = "SELECT name, hidden FROM pragma_table_xinfo('security_events') ORDER BY cid;";
        using (var reader = check.ExecuteReader())
        {
            while (reader.Read())
            {
                if (reader.GetInt64(1) != 0) throw new InvalidDataException("The audit spool has a hidden or generated column.");
                columns.Add(reader.GetString(0));
            }
        }
        if (!columns.SequenceEqual(SpoolColumns, StringComparer.Ordinal))
            throw new InvalidDataException("The audit spool's columns are not the outbox's.");
    }

    private static bool TryRecord(WorkerAuditIngestRequest request, ISecurityEventOutbox enrolled, WorkerAuditGap gap, int imported, int rejected)
    {
        var reason = gap == WorkerAuditGap.None
            ? $"{ImportedReason}: imported={imported}"
            : $"{FailedReasonPrefix}: gap={GapCode(gap)} imported={imported} rejected={rejected}";
        var securityEvent = SecurityEventContract.Create(
            gap == WorkerAuditGap.None ? SecurityEventSeverity.Information : SecurityEventSeverity.Error,
            SecurityEventType.AuditIngestion, ParentActor, ParentActor, $"attempt:{request.AttemptId:D}",
            gap == WorkerAuditGap.None ? SecurityEventDecision.Allowed : SecurityEventDecision.Failed, reason) with
        {
            TenantId = request.TenantId,
            CorrelationId = request.AttemptId.ToString("D"),
        };
        try
        {
            enrolled.Emit(securityEvent);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    internal static void EnsureQuarantineRoot(string quarantineRoot)
    {
        if (Directory.Exists(quarantineRoot)) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(quarantineRoot);
        else Directory.CreateDirectory(quarantineRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Removes a private spool copy; false when it could not be removed (it then stays under the quarantine root).</summary>
    private static bool TryDeleteScratch(string scratch)
    {
        try
        {
            Directory.Delete(scratch, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Anything at all at <paramref name="path"/>: a file, a directory or a link (even a dangling one).</summary>
    private static bool EntryExists(string path) =>
        File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    /// <summary>
    /// Payload totals and the oldest event of a spool, read only from a parent-private copy (as an import reads it) and
    /// bounded by <paramref name="capacity"/>. Throws when the spool is not an intact one within that capacity.
    /// </summary>
    internal static (long Events, long Bytes, DateTimeOffset? Oldest) MeasureSpool(string spoolPath, WorkerAuditCapacity capacity, string quarantineRoot)
    {
        var scratch = CopySpool(spoolPath, capacity, quarantineRoot);
        try
        {
            var rows = ReadSpool(Path.Combine(scratch, WorkerAuditSpoolLayout.FileName), capacity);
            long bytes = 0;
            DateTimeOffset? oldest = null;
            foreach (var (_, payload) in rows)
            {
                bytes += Encoding.UTF8.GetByteCount(payload);
                // An event the import would reject still counts as pending; its own time is then unknown.
                try
                {
                    var at = SecurityEventContract.Deserialize(payload).TimestampUtc;
                    if (oldest is null || at < oldest) oldest = at;
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or NotSupportedException)
                {
                    oldest ??= DateTimeOffset.MinValue;
                }
            }
            return (rows.Count, bytes, oldest);
        }
        finally
        {
            TryDeleteScratch(scratch);
        }
    }

    /// <summary>The fixed gap names of the design contract.</summary>
    public static string GapCode(WorkerAuditGap gap) => gap switch
    {
        WorkerAuditGap.None => "none",
        WorkerAuditGap.Missing => "missing",
        WorkerAuditGap.Corrupt => "corrupt",
        WorkerAuditGap.ImportFailed => "import_failed",
        WorkerAuditGap.WorkerFault => "worker_fault",
        WorkerAuditGap.ParentAppendFailed => "parent_append_failed",
        _ => throw new ArgumentOutOfRangeException(nameof(gap)),
    };

    /// <summary>
    /// Moves the run directory under the quarantine root, named by the attempt. Null when it could not be moved: the run
    /// directory then stays where it is, and the caller must still not delete it.
    /// </summary>
    private static string? TryQuarantine(WorkerAuditIngestRequest request, WorkerAuditGap gap)
    {
        if (!Directory.Exists(request.RunDirectory)) return null;
        var target = Path.Combine(request.QuarantineRoot, request.AttemptId.ToString("N"));
        try
        {
            EnsureQuarantineRoot(request.QuarantineRoot);
            // The latest gap, whether or not the directory moves now (a retry from the quarantine root moves nothing).
            File.WriteAllText(target + GapMarkerSuffix, GapCode(gap));
            if (Directory.Exists(target) || File.Exists(target)) return null;
            Directory.Move(request.RunDirectory, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
