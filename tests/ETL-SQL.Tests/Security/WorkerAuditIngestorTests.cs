using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// PA P6 c2, parent side: a cold worker's spool is imported into the enrolled outbox,
/// idempotently and tagged worker-reported; an incomplete import quarantines the run directory and is never reported as
/// complete; the outcome is recorded authoritatively.
/// </summary>
public sealed class WorkerAuditIngestorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "etlsql-ingest-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _attempt = Guid.NewGuid();

    public WorkerAuditIngestorTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        // Every connection to these files is closed: the spool reader is unpooled and the pools are cleared here.
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private string RunDirectory => Path.Combine(_root, "runs", "run-1");
    private string QuarantineRoot => Path.Combine(_root, "quarantine");

    private SecurityEventOutbox Enrolled(int maxEvents = 1000) =>
        new(new SecurityEventOutboxOptions { DatabasePath = Path.Combine(_root, "enrolled", "outbox.db"), MaxPendingEvents = maxEvents });

    private static SecurityEvent Event(string reason, string? tenant = null, Guid? id = null) =>
        SecurityEventContract.Create(SecurityEventSeverity.Warning, SecurityEventType.OverrideAttempt, "worker", "worker",
            "<setting>", SecurityEventDecision.Allowed, reason, eventId: id) with
        { TenantId = tenant };

    private void WriteSpool(params SecurityEvent[] events)
    {
        var spool = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = WorkerAuditSpoolLayout.PathOf(RunDirectory) });
        foreach (var securityEvent in events) spool.Emit(securityEvent);
        SqliteConnection.ClearAllPools();
    }

    private WorkerAuditIngestRequest Request(bool accepted = true, WorkerAuditReport? report = null, WorkerAuditCapacity? capacity = null,
        string? tenant = "tenant-a") =>
        new(_attempt, RunDirectory, tenant, capacity ?? WorkerAuditCapacity.Default, accepted,
            accepted ? report ?? WorkerAuditReport.Clean : report, QuarantineRoot);

    private static List<SecurityEvent> Contents(SecurityEventOutbox outbox) =>
        outbox.ClaimBatch(10_000, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)).Select(item => item.Event).ToList();

    private static List<SecurityEvent> Ingestions(List<SecurityEvent> events) =>
        events.Where(e => e.Type == SecurityEventType.AuditIngestion).ToList();

    private static List<SecurityEvent> Reported(List<SecurityEvent> events) =>
        events.Where(e => e.Source == SecurityEventSources.WorkerReported).ToList();

    // ── import ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ING_EveryEventIsImportedTaggedAndBoundToTheAttempt()
    {
        var enrolled = Enrolled();
        var parentOwn = Event("parent's own");
        enrolled.Emit(parentOwn);
        // The worker writes another tenant and reuses the id of an event it does not own.
        WriteSpool(Event("one", tenant: "tenant-b", id: parentOwn.EventId), Event("two"), Event("three"));

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        Assert.Equal(new WorkerAuditIngestOutcome(WorkerAuditGap.None, 3, 0, true, null, MayDeleteRunDirectory: true), outcome);
        var events = Contents(enrolled);
        var reported = Reported(events);
        Assert.Equal(["one", "two", "three"], reported.OrderBy(e => e.TimestampUtc).Select(e => e.Reason));
        Assert.All(reported, e => Assert.Equal("tenant-a", e.TenantId));
        Assert.Equal(
            Enumerable.Range(1, 3).Select(seq => WorkerAuditIngestor.ImportedEventId(_attempt, seq)).OrderBy(id => id),
            reported.Select(e => e.EventId).OrderBy(id => id));
        // The parent's own event is untouched and still its own.
        Assert.Single(events, e => e.EventId == parentOwn.EventId && e.Source is null && e.Reason == "parent's own");

        var ingestion = Assert.Single(Ingestions(events));
        Assert.Equal(SecurityEventDecision.Allowed, ingestion.Decision);
        Assert.Equal($"{WorkerAuditIngestor.ImportedReason}: imported=3", ingestion.Reason);
        Assert.Equal(_attempt.ToString("D"), ingestion.CorrelationId);
        Assert.Null(ingestion.Source);
        Assert.True(Directory.Exists(RunDirectory));
    }

    [Fact]
    public void ING_ARepeatImportAppendsNoEventTwice()
    {
        var enrolled = Enrolled();
        WriteSpool(Event("one"), Event("two"));

        WorkerAuditIngestor.Ingest(Request(), enrolled);
        var again = WorkerAuditIngestor.Ingest(Request(), enrolled);

        Assert.Equal(WorkerAuditGap.None, again.Gap);
        var events = Contents(enrolled);
        Assert.Equal(2, Reported(events).Count);
        Assert.Equal(2, Ingestions(events).Count);
    }

    [Fact]
    public void ING_ImportedIdsAreDeterministicPerAttemptAndSequence()
    {
        var other = Guid.NewGuid();
        Assert.Equal(WorkerAuditIngestor.ImportedEventId(_attempt, 1), WorkerAuditIngestor.ImportedEventId(_attempt, 1));
        Assert.NotEqual(WorkerAuditIngestor.ImportedEventId(_attempt, 1), WorkerAuditIngestor.ImportedEventId(_attempt, 2));
        Assert.NotEqual(WorkerAuditIngestor.ImportedEventId(_attempt, 1), WorkerAuditIngestor.ImportedEventId(other, 1));
        Assert.Equal(8, WorkerAuditIngestor.ImportedEventId(_attempt, 1).Version);
    }

    // ── no spool ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ING_NoSpoolBeforeAcceptanceIsNoGap()
    {
        var enrolled = Enrolled();
        Directory.CreateDirectory(RunDirectory);

        var outcome = WorkerAuditIngestor.Ingest(Request(accepted: false), enrolled);

        Assert.Equal(new WorkerAuditIngestOutcome(WorkerAuditGap.None, 0, 0, true, null, MayDeleteRunDirectory: true), outcome);
    }

    [Fact]
    public void ING_NoSpoolAfterAcceptanceIsAMissingGapAndTheRunDirectoryIsQuarantined()
    {
        var enrolled = Enrolled();
        Directory.CreateDirectory(RunDirectory);

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Missing);
        Assert.Equal($"{WorkerAuditIngestor.FailedReasonPrefix}: gap=missing imported=0 rejected=0",
            Assert.Single(Ingestions(Contents(enrolled))).Reason);
    }

    // ── corrupt spools ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ING_AnUnreadableSpoolIsCorruptAndQuarantinedNeverDeleted()
    {
        var enrolled = Enrolled();
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(RunDirectory));
        File.WriteAllText(WorkerAuditSpoolLayout.PathOf(RunDirectory), "not a database");

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        var ingestion = Assert.Single(Ingestions(Contents(enrolled)));
        Assert.Equal(SecurityEventDecision.Failed, ingestion.Decision);
        Assert.StartsWith($"{WorkerAuditIngestor.FailedReasonPrefix}: gap=corrupt", ingestion.Reason, StringComparison.Ordinal);
    }

    // Damage the row read never touches (the delivery index) still makes the spool untrustworthy: the integrity check refuses it.
    [Fact]
    public void ING_ASpoolThatFailsItsIntegrityCheckIsCorruptEvenWhenItsRowsRead()
    {
        var enrolled = Enrolled();
        WriteSpool(Event("one"), Event("two"));
        var path = WorkerAuditSpoolLayout.PathOf(RunDirectory);
        long pageSize, indexPage;
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode = DELETE;";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA page_size;";
            pageSize = (long)command.ExecuteScalar()!;
            command.CommandText = "SELECT rootpage FROM sqlite_master WHERE name = 'ix_security_events_delivery';";
            indexPage = (long)command.ExecuteScalar()!;
        }
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            file.Position = (indexPage - 1) * pageSize;
            file.Write(Enumerable.Repeat((byte)0xEE, 64).ToArray());
        }
        // The rows themselves still read, by the same rowid scan the import uses.
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT payload_json FROM security_events ORDER BY rowid;";
            using var reader = command.ExecuteReader();
            var rows = 0;
            while (reader.Read()) rows++;
            Assert.Equal(2, rows);
        }

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        Assert.Empty(Reported(Contents(enrolled)));
    }

    [Fact]
    public void ING_AnInvalidRowIsRejectedTheValidRowsAreImportedAndTheSpoolIsCorrupt()
    {
        var enrolled = Enrolled();
        WriteSpool(Event("one"), Event("two"));
        using (var connection = new SqliteConnection($"Data Source={WorkerAuditSpoolLayout.PathOf(RunDirectory)};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO security_events (event_id, payload_json, payload_bytes, severity, status, attempts, created_utc, updated_utc)
                VALUES ('forged', '{"schemaVersion":1,"source":"authoritative"}', 10, 0, 'Pending', 0, '2026-12-16', '2026-12-16');
                """;
            command.ExecuteNonQuery();
        }

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        Assert.Equal((2, 1), (outcome.Imported, outcome.Rejected));
        Assert.Equal(2, Reported(Contents(enrolled)).Count);
    }

    [Fact]
    public void ING_ASpoolBeyondItsAssignedCapacityIsCorrupt()
    {
        var enrolled = Enrolled();
        WriteSpool(Event("one"), Event("two"), Event("three"));

        var outcome = WorkerAuditIngestor.Ingest(Request(capacity: new WorkerAuditCapacity(WorkerAuditCapacity.MaximumBytes, 2)), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        Assert.Empty(Reported(Contents(enrolled)));
    }

    // ── the worker's files are never opened in place (automated review of fa2ea19dc) ──────────────

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkUnix(string existing, string link);

    private static void HardLink(string existing, string link) =>
        Assert.True(OperatingSystem.IsWindows() ? CreateHardLinkW(link, existing, IntPtr.Zero) : LinkUnix(existing, link) == 0, "hard link not created");

    private static string FileSha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    // A worker that links its spool to a parent-owned database gets nothing from it and changes nothing in it.
    [Fact]
    public void ING_AHardLinkedSpoolIsRefusedAndItsTargetIsNeitherReadNorChanged()
    {
        var enrolled = Enrolled();
        var parentFile = Path.Combine(_root, "parent-owned", "other.db");
        new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = parentFile }).Emit(Event("parent-owned event"));
        SqliteConnection.ClearAllPools();
        var before = FileSha256(parentFile);
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(RunDirectory));
        HardLink(parentFile, WorkerAuditSpoolLayout.PathOf(RunDirectory));

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        Assert.Empty(Reported(Contents(enrolled)));
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, FileSha256(parentFile));
    }

    // Kill the worker after N events: events committed only in its write-ahead log are imported too.
    [Fact]
    public void ING_EventsOnlyInTheWorkersLogAreImported()
    {
        var enrolled = Enrolled();
        var livePath = Path.Combine(_root, "live", WorkerAuditSpoolLayout.DirectoryName, WorkerAuditSpoolLayout.FileName);
        var live = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = livePath });
        live.Emit(Event("one"));
        live.Emit(Event("two"));
        live.Emit(Event("three"));
        // The pooled connection is still open, as in a killed worker: the events are in the log, not yet in the database.
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(RunDirectory));
        foreach (var suffix in new[] { "", "-wal" })
        {
            using var source = new FileStream(livePath + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = File.Create(WorkerAuditSpoolLayout.PathOf(RunDirectory) + suffix);
            source.CopyTo(copy);
        }
        Assert.True(new FileInfo(WorkerAuditSpoolLayout.PathOf(RunDirectory) + "-wal").Length > 0, "the events are in the log");

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        Assert.Equal(WorkerAuditGap.None, outcome.Gap);
        Assert.Equal(3, Reported(Contents(enrolled)).Count);
        Assert.False(outcome.ScratchRetained);
        Assert.Empty(Directory.GetDirectories(QuarantineRoot, WorkerAuditIngestor.ScratchPrefix + "*"));
    }

    // SQLite never opens the worker's directory: a shared-memory file the worker planted there, linked to a parent-owned
    // file, is neither used nor written, and the valid spool beside it imports normally from the parent's copy.
    [Fact]
    public void ING_ASharedMemoryFileTheWorkerPlantedIsNeverOpened()
    {
        var enrolled = Enrolled();
        var parentFile = Path.Combine(_root, "parent-owned", "state.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(parentFile)!);
        File.WriteAllBytes(parentFile, Enumerable.Repeat((byte)0x5A, 64 * 1024).ToArray());
        var before = FileSha256(parentFile);
        var livePath = Path.Combine(_root, "live-shm", WorkerAuditSpoolLayout.DirectoryName, WorkerAuditSpoolLayout.FileName);
        var live = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = livePath });
        live.Emit(Event("one"));
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(RunDirectory));
        foreach (var suffix in new[] { "", "-wal" })
        {
            using var source = new FileStream(livePath + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = File.Create(WorkerAuditSpoolLayout.PathOf(RunDirectory) + suffix);
            source.CopyTo(copy);
        }
        HardLink(parentFile, WorkerAuditSpoolLayout.PathOf(RunDirectory) + "-shm");

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        Assert.Equal(WorkerAuditGap.None, outcome.Gap);
        Assert.Single(Reported(Contents(enrolled)));
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, FileSha256(parentFile));
    }

    [Fact]
    public void ING_ASpoolFileBeyondItsSizeBoundIsRefusedBeforeItIsRead()
    {
        var enrolled = Enrolled();
        var capacity = new WorkerAuditCapacity(1024, 10);
        WriteSpool();
        using (var connection = new SqliteConnection($"Data Source={WorkerAuditSpoolLayout.PathOf(RunDirectory)};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // The dropped table's pages stay in the file (no vacuum): the file is too large, its schema is the outbox's.
            command.CommandText = "CREATE TABLE pad (b BLOB); INSERT INTO pad VALUES (zeroblob($size)); DROP TABLE pad; "
                + "PRAGMA wal_checkpoint(TRUNCATE);";
            command.Parameters.AddWithValue("$size", WorkerAuditIngestor.MaximumSpoolFileBytes(capacity) + 1);
            command.ExecuteNonQuery();
        }

        var outcome = WorkerAuditIngestor.Ingest(Request(capacity: capacity), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
    }

    [Fact]
    public void ING_AnEventViewInPlaceOfTheTableIsCorrupt()
    {
        var enrolled = Enrolled();
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(RunDirectory));
        using (var connection = new SqliteConnection($"Data Source={WorkerAuditSpoolLayout.PathOf(RunDirectory)};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE elsewhere (p TEXT);
                INSERT INTO elsewhere VALUES ($payload);
                CREATE VIEW security_events AS SELECT 1 AS rowid, p AS payload_json FROM elsewhere;
                """;
            command.Parameters.AddWithValue("$payload", SecurityEventContract.Serialize(Event("from a view")));
            command.ExecuteNonQuery();
        }

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        Assert.Empty(Reported(Contents(enrolled)));
    }

    [Fact]
    public void ING_ASpoolBeyondItsAssignedByteCapacityIsCorrupt()
    {
        var enrolled = Enrolled();
        WriteSpool(Event("one"));

        var outcome = WorkerAuditIngestor.Ingest(Request(capacity: new WorkerAuditCapacity(100, 10)), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        Assert.Empty(Reported(Contents(enrolled)));
    }

    // ── the spool's schema is the worker's (automated review of cdd1e93c2) ─────────────────────────

    private void OnSpool(string sql, Action<SqliteCommand>? parameters = null)
    {
        using var connection = new SqliteConnection($"Data Source={WorkerAuditSpoolLayout.PathOf(RunDirectory)};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        parameters?.Invoke(command);
        command.ExecuteNonQuery();
    }

    [Fact]
    public void ING_AGeneratedPayloadColumnIsCorrupt()
    {
        var enrolled = Enrolled();
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(RunDirectory));
        // Exactly the outbox's column names, but payload_json computed from another column at read time.
        OnSpool("CREATE TABLE security_events (event_id TEXT PRIMARY KEY, "
            + "payload_json TEXT GENERATED ALWAYS AS (last_error) VIRTUAL, payload_bytes INTEGER, severity INTEGER, status TEXT, "
            + "attempts INTEGER, next_attempt_utc TEXT, locked_until_utc TEXT, last_error TEXT, created_utc TEXT, updated_utc TEXT, "
            + "delivered_utc TEXT); CREATE INDEX ix_security_events_delivery ON security_events(status); "
            + "INSERT INTO security_events (event_id, last_error) VALUES ('x', $payload);",
            c => c.Parameters.AddWithValue("$payload", SecurityEventContract.Serialize(Event("generated"))));

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        Assert.Empty(Reported(Contents(enrolled)));
    }

    [Theory]
    [InlineData("CREATE VIEW extra AS SELECT 1;")]
    [InlineData("CREATE TRIGGER extra AFTER INSERT ON security_events BEGIN SELECT 1; END;")]
    [InlineData("CREATE TABLE extra (x);")]
    public void ING_AnyObjectBeyondTheOutboxsSchemaIsCorrupt(string extra)
    {
        var enrolled = Enrolled();
        WriteSpool(Event("one"));
        OnSpool(extra);

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        Assert.Empty(Reported(Contents(enrolled)));
    }

    [Fact]
    public void ING_AUtf16SpoolIsCorrupt()
    {
        var enrolled = Enrolled();
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(RunDirectory));
        OnSpool("PRAGMA encoding = 'UTF-16le'; CREATE TABLE seed (x); DROP TABLE seed;");
        WriteSpool(Event("one"));

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        Assert.Empty(Reported(Contents(enrolled)));
    }

    [Fact]
    public void ING_ANonTextPayloadIsCorrupt()
    {
        var enrolled = Enrolled();
        WriteSpool(Event("one"));
        OnSpool("INSERT INTO security_events (event_id, payload_json, payload_bytes, severity, status, attempts, created_utc, updated_utc) "
            + "VALUES ('blob', $payload, 0, 0, 'Pending', 0, '2026-12-16', '2026-12-16');",
            c => c.Parameters.AddWithValue("$payload", System.Text.Encoding.UTF8.GetBytes(SecurityEventContract.Serialize(Event("blob")))));

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.Corrupt);
        Assert.Empty(Reported(Contents(enrolled)));
    }

    // ── parent failures ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ING_AFullEnrolledOutboxIsAnImportFailureAndKeepsTheEvidence()
    {
        var enrolled = Enrolled(maxEvents: 1);
        WriteSpool(Event("one"), Event("two"));

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        // The outbox is full, so the outcome itself cannot be recorded either; the specific gap is kept.
        AssertQuarantined(outcome, WorkerAuditGap.ImportFailed, recorded: false);
        Assert.Equal(1, outcome.Imported);
    }

    [Fact]
    public void ING_AnUnrecordedCleanImportIsAParentAppendGap()
    {
        var enrolled = Enrolled(maxEvents: 2);
        WriteSpool(Event("one"), Event("two"));

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        AssertQuarantined(outcome, WorkerAuditGap.ParentAppendFailed, recorded: false);
        Assert.Equal(2, outcome.Imported);
    }

    // ── worker-reported faults ───────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ING_AWorkerFaultOrAMissingReportIsAGapButTheImportedSpoolMayBeDeleted(bool reportedFault)
    {
        var enrolled = Enrolled();
        WriteSpool(Event("one"));

        var outcome = WorkerAuditIngestor.Ingest(
            Request() with { WorkerReport = reportedFault ? new WorkerAuditReport(true, 1) : null }, enrolled);

        Assert.Equal(new WorkerAuditIngestOutcome(WorkerAuditGap.WorkerFault, 1, 0, true, null, MayDeleteRunDirectory: true), outcome);
        Assert.Equal($"{WorkerAuditIngestor.FailedReasonPrefix}: gap=worker_fault imported=1 rejected=0",
            Assert.Single(Ingestions(Contents(enrolled))).Reason);
    }

    // ── quarantine ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ING_AQuarantineThatCannotMoveLeavesTheRunDirectoryInPlace()
    {
        var enrolled = Enrolled();
        Directory.CreateDirectory(RunDirectory);
        Directory.CreateDirectory(Path.Combine(QuarantineRoot, _attempt.ToString("N")));

        var outcome = WorkerAuditIngestor.Ingest(Request(), enrolled);

        Assert.Equal(new WorkerAuditIngestOutcome(WorkerAuditGap.Missing, 0, 0, true, null, MayDeleteRunDirectory: false), outcome);
        Assert.True(Directory.Exists(RunDirectory));
    }

    private void AssertQuarantined(WorkerAuditIngestOutcome outcome, WorkerAuditGap gap, bool recorded = true)
    {
        Assert.Equal(gap, outcome.Gap);
        Assert.Equal(recorded, outcome.Recorded);
        Assert.False(outcome.MayDeleteRunDirectory);
        Assert.Equal(Path.Combine(QuarantineRoot, _attempt.ToString("N")), outcome.QuarantinedTo);
        Assert.False(Directory.Exists(RunDirectory));
        Assert.True(Directory.Exists(outcome.QuarantinedTo));
    }

    // ── the event contract ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void ING_TheContractCarriesOnlyAKnownSourceAndOmitsAnAbsentOne()
    {
        var own = Event("own");
        Assert.DoesNotContain("\"source\"", SecurityEventContract.Serialize(own), StringComparison.Ordinal);
        var reported = own with { Source = SecurityEventSources.WorkerReported };
        Assert.Equal(reported, SecurityEventContract.Deserialize(SecurityEventContract.Serialize(reported)));
        var forged = SecurityEventContract.Serialize(reported).Replace(SecurityEventSources.WorkerReported, "authoritative", StringComparison.Ordinal);
        Assert.Throws<System.Text.Json.JsonException>(() => SecurityEventContract.Deserialize(forged));
    }
}
