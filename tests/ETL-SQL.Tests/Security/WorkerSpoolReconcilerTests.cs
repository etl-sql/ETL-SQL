using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// PA P6 c3: spools left by an earlier parent are imported at startup, orphans are kept,
/// quarantined imports whose gap can heal are retried, and the parent's gate sees the spool backlog.
/// </summary>
public sealed class WorkerSpoolReconcilerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "etlsql-reconcile-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<Guid, WorkerAuditAttemptContext> _attempts = [];

    public WorkerSpoolReconcilerTests() => Directory.CreateDirectory(RunRoot);

    public void Dispose()
    {
        // Every connection to these files is closed: the spool reader is unpooled and the pools are cleared here.
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private string RunRoot => Path.Combine(_root, "runs");
    private string QuarantineRoot => Path.Combine(_root, "quarantine");

    private SecurityEventOutbox Outbox(string name, int maxEvents = 1000) =>
        new(new SecurityEventOutboxOptions { DatabasePath = Path.Combine(_root, name, "outbox.db"), MaxPendingEvents = maxEvents });

    private WorkerAuditAttemptContext? Resolve(Guid attemptId) => _attempts.GetValueOrDefault(attemptId);

    private static SecurityEvent Event(string reason, DateTimeOffset? at = null) =>
        SecurityEventContract.Create(SecurityEventSeverity.Warning, SecurityEventType.OverrideAttempt, "worker", "worker",
            "<setting>", SecurityEventDecision.Allowed, reason, timestampUtc: at);

    /// <summary>A run directory named by a known attempt, with a spool holding <paramref name="events"/>.</summary>
    private (Guid Attempt, string Directory) KnownRun(WorkerAuditReport? report, params SecurityEvent[] events)
    {
        var attempt = Guid.NewGuid();
        _attempts[attempt] = new WorkerAuditAttemptContext(attempt, "tenant-a", WorkerAuditCapacity.Default, true, report);
        var directory = Path.Combine(RunRoot, attempt.ToString("N"));
        WriteSpool(directory, events);
        return (attempt, directory);
    }

    private static void WriteSpool(string runDirectory, params SecurityEvent[] events)
    {
        var spool = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = WorkerAuditSpoolLayout.PathOf(runDirectory) });
        foreach (var securityEvent in events) spool.Emit(securityEvent);
        SqliteConnection.ClearAllPools();
    }

    private static List<SecurityEvent> Contents(SecurityEventOutbox outbox) =>
        outbox.ClaimBatch(10_000, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)).Select(item => item.Event).ToList();

    private static int Reported(SecurityEventOutbox outbox) => Reported(Contents(outbox));

    private static int Reported(List<SecurityEvent> events) => events.Count(e => e.Source == SecurityEventSources.WorkerReported);

    // ── startup ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void REC_StartupImportsAKnownRunsSpoolAndThenDeletesTheRunDirectory()
    {
        var enrolled = Outbox("enrolled");
        var (_, directory) = KnownRun(WorkerAuditReport.Clean, Event("one"), Event("two"));

        var result = WorkerSpoolReconciler.ReconcileAtStartup(RunRoot, QuarantineRoot, Resolve, enrolled);

        Assert.Equal(new WorkerSpoolReconciliation(1, 0, 0, 0, 0), result);
        Assert.False(Directory.Exists(directory));
        Assert.Equal(2, Reported(enrolled));
    }

    // After a restart the parent may not know what the worker reported: the spool is imported, never "complete as reported".
    [Fact]
    public void REC_AnUnknownWorkerReportIsAGapButTheSpoolIsImported()
    {
        var enrolled = Outbox("enrolled");
        KnownRun(report: null, Event("one"));

        WorkerSpoolReconciler.ReconcileAtStartup(RunRoot, QuarantineRoot, Resolve, enrolled);

        // Claimed once: a claim leases what it returns.
        var events = Contents(enrolled);
        Assert.Equal(1, Reported(events));
        Assert.Contains(events, e => e.Type == SecurityEventType.AuditIngestion
            && e.Reason.StartsWith($"{WorkerAuditIngestor.FailedReasonPrefix}: gap=worker_fault", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(" aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void REC_NoncanonicalRetryCannotClaimAKnownAttempt(string name)
    {
        var id = Guid.Parse("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        _attempts[id] = new(id, "tenant-a", WorkerAuditCapacity.Default, true, WorkerAuditReport.Clean);
        var path = Path.Combine(QuarantineRoot, name);
        WriteSpool(path, Event("one"));
        File.WriteAllText(path + WorkerAuditIngestor.GapMarkerSuffix, "import_failed");
        var enrolled = Outbox("enrolled");

        Assert.Equal(0, WorkerSpoolReconciler.RetryQuarantined(QuarantineRoot, Resolve, enrolled).Retried);
        Assert.True(Directory.Exists(path));
        Assert.Equal(0, Reported(enrolled));
    }

    [Theory]
    [InlineData(" aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void REC_NoncanonicalDirectoryCannotClaimAKnownAttempt(string name)
    {
        var id = Guid.Parse("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        _attempts[id] = new(id, "tenant-a", WorkerAuditCapacity.Default, true, WorkerAuditReport.Clean);
        WriteSpool(Path.Combine(RunRoot, name), Event("one"));
        var enrolled = Outbox("enrolled");

        Assert.Equal(1, WorkerSpoolReconciler.Measure(RunRoot, QuarantineRoot, attempt => attempt == id).PendingEvents);
        var result = WorkerSpoolReconciler.ReconcileAtStartup(RunRoot, QuarantineRoot, Resolve, enrolled);
        Assert.Equal(new WorkerSpoolReconciliation(0, 0, 1, 0, 0), result);
        Assert.Equal(0, Reported(enrolled));
    }

    [Theory]
    [InlineData("not-an-attempt")]
    [InlineData("unknown-attempt")]
    public void REC_AnOrphanSpoolIsQuarantinedUnimportedAndRecorded(string variant)
    {
        var enrolled = Outbox("enrolled");
        var name = variant == "not-an-attempt" ? "scratch-run" : Guid.NewGuid().ToString("N");
        WriteSpool(Path.Combine(RunRoot, name), Event("one"));

        var result = WorkerSpoolReconciler.ReconcileAtStartup(RunRoot, QuarantineRoot, Resolve, enrolled);

        Assert.Equal(new WorkerSpoolReconciliation(0, 0, 1, 0, 0), result);
        Assert.True(Directory.Exists(Path.Combine(QuarantineRoot, WorkerSpoolReconciler.OrphanPrefix + name)));
        Assert.False(Directory.Exists(Path.Combine(RunRoot, name)));
        var events = Contents(enrolled);
        Assert.Equal(0, Reported(events));
        Assert.Contains(events, e => e.Reason == WorkerSpoolReconciler.OrphanReason);
    }

    /// <summary>A second orphan of the same name gets a name of its own: both stay, and neither is reported again.</summary>
    [Theory]
    [InlineData("directory")]
    [InlineData("file")]
    public void REC_AnOrphanWhoseQuarantineNameIsTakenKeepsBoth(string taken)
    {
        var enrolled = Outbox("enrolled");
        const string name = "scratch-run";
        var first = Path.Combine(QuarantineRoot, WorkerSpoolReconciler.OrphanPrefix + name);
        Directory.CreateDirectory(QuarantineRoot);
        var earlier = taken == "file" ? first : Path.Combine(first, "kept.txt");
        if (taken == "directory") Directory.CreateDirectory(first);
        File.WriteAllText(earlier, "earlier evidence");

        for (var round = 0; round < 2; round++)
        {
            WriteSpool(Path.Combine(RunRoot, name), Event("round " + round));
            Assert.Equal(new WorkerSpoolReconciliation(0, 0, 1, 0, 0),
                WorkerSpoolReconciler.ReconcileAtStartup(RunRoot, QuarantineRoot, Resolve, enrolled));
            Assert.False(Directory.Exists(Path.Combine(RunRoot, name)));
        }

        Assert.Equal("earlier evidence", File.ReadAllText(earlier));
        var moved = Directory.GetDirectories(QuarantineRoot, WorkerSpoolReconciler.OrphanPrefix + name + "-*");
        Assert.Equal(2, moved.Length);
        Assert.All(moved, directory => Assert.True(File.Exists(WorkerAuditSpoolLayout.PathOf(directory))));
        Assert.Equal(new WorkerSpoolReconciliation(0, 0, 0, 0, 0),
            WorkerSpoolReconciler.ReconcileAtStartup(RunRoot, QuarantineRoot, Resolve, enrolled));
        Assert.Equal(2, Contents(enrolled).Count(e => e.Reason == WorkerSpoolReconciler.OrphanReason));
    }

    [Fact]
    public void REC_ARunDirectoryWithoutASpoolIsLeftAlone()
    {
        var enrolled = Outbox("enrolled");
        var directory = Path.Combine(RunRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        Assert.Equal(new WorkerSpoolReconciliation(0, 0, 0, 0, 0),
            WorkerSpoolReconciler.ReconcileAtStartup(RunRoot, QuarantineRoot, Resolve, enrolled));
        Assert.True(Directory.Exists(directory));
    }

    // ── retry ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void REC_AnImportTheParentsOutboxRefusedIsRetriedAndOnlyThenDeleted()
    {
        var full = Outbox("full", maxEvents: 1);
        var (attempt, _) = KnownRun(WorkerAuditReport.Clean, Event("one"), Event("two"));
        Assert.Equal(1, WorkerSpoolReconciler.ReconcileAtStartup(RunRoot, QuarantineRoot, Resolve, full).Quarantined);
        var quarantined = Path.Combine(QuarantineRoot, attempt.ToString("N"));
        Assert.Equal("import_failed", File.ReadAllText(quarantined + WorkerAuditIngestor.GapMarkerSuffix));

        // Still refused: nothing is deleted.
        Assert.Equal(0, WorkerSpoolReconciler.RetryQuarantined(QuarantineRoot, Resolve, full).Retried);
        Assert.True(Directory.Exists(quarantined));

        var enrolled = Outbox("enrolled");
        var result = WorkerSpoolReconciler.RetryQuarantined(QuarantineRoot, Resolve, enrolled);

        Assert.Equal(1, result.Retried);
        Assert.False(Directory.Exists(quarantined));
        Assert.False(File.Exists(quarantined + WorkerAuditIngestor.GapMarkerSuffix));
        Assert.Equal(2, Reported(enrolled));
    }

    [Fact]
    public void REC_ACorruptSpoolIsNotRetried()
    {
        var enrolled = Outbox("enrolled");
        var (attempt, directory) = KnownRun(WorkerAuditReport.Clean);
        File.WriteAllText(WorkerAuditSpoolLayout.PathOf(directory), "not a database");
        WorkerSpoolReconciler.ReconcileAtStartup(RunRoot, QuarantineRoot, Resolve, enrolled);
        var quarantined = Path.Combine(QuarantineRoot, attempt.ToString("N"));
        Assert.Equal("corrupt", File.ReadAllText(quarantined + WorkerAuditIngestor.GapMarkerSuffix));
        // Lease what startup recorded; anything the retry records would be claimable below.
        Assert.NotEmpty(Contents(enrolled));

        var result = WorkerSpoolReconciler.RetryQuarantined(QuarantineRoot, Resolve, enrolled);

        Assert.Equal(new WorkerSpoolReconciliation(0, 0, 0, 0, 0), result);
        Assert.True(Directory.Exists(quarantined));
        Assert.Empty(Contents(enrolled));
    }

    [Fact]
    public void REC_LeftoverPrivateCopiesAreRemoved()
    {
        var enrolled = Outbox("enrolled");
        Directory.CreateDirectory(Path.Combine(QuarantineRoot, WorkerAuditIngestor.ScratchPrefix + "left"));

        Assert.Equal(1, WorkerSpoolReconciler.RetryQuarantined(QuarantineRoot, Resolve, enrolled).ScratchRemoved);
        Assert.Empty(Directory.GetDirectories(QuarantineRoot));
    }

    // ── the gate's measure ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void REC_MeasureCountsUnimportedSpoolsAndQuarantinedRunsButNotLiveRuns()
    {
        var oldest = DateTimeOffset.UtcNow.AddMinutes(-10);
        var (_, waiting) = KnownRun(WorkerAuditReport.Clean, Event("one", oldest), Event("two"), Event("three"));
        var (live, _) = KnownRun(WorkerAuditReport.Clean, Event("live", oldest.AddMinutes(-5)));
        var (_, broken) = KnownRun(WorkerAuditReport.Clean);
        File.WriteAllText(WorkerAuditSpoolLayout.PathOf(broken), "not a database");
        Directory.CreateDirectory(Path.Combine(QuarantineRoot, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(Path.Combine(QuarantineRoot, WorkerSpoolReconciler.OrphanPrefix + "x"));
        Directory.CreateDirectory(Path.Combine(QuarantineRoot, WorkerAuditIngestor.ScratchPrefix + "left"));

        var backlog = WorkerSpoolReconciler.Measure(RunRoot, QuarantineRoot, attempt => attempt == live);

        Assert.Equal(3, backlog.PendingEvents);
        Assert.True(backlog.Bytes > 0);
        Assert.Equal(oldest, backlog.OldestPendingUtc);
        // The unreadable spool, the quarantined run and the orphan; not the leftover copy.
        Assert.Equal(3, backlog.TerminalFailures);
        Assert.True(Directory.Exists(waiting));
        // Measuring leaves no copy behind.
        Assert.Single(Directory.GetDirectories(QuarantineRoot, WorkerAuditIngestor.ScratchPrefix + "*"));
    }
}
