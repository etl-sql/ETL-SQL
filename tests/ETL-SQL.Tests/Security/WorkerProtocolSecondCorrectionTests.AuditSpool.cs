using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// PA P6 c2, worker side: the per-run audit spool. Its capacity comes from the assignment and is bound
/// by the inputs digest; the worker opens a fresh spool at <c>&lt;run dir&gt;/audit/spool.db</c> before the services are
/// built, records every security event there, and its <c>result</c> frame reports whether any event was lost
///.
/// </summary>
public sealed partial class WorkerProtocolSecondCorrectionTests
{
    private const string OverrideScript = "SET ALLOW_LARGE_STRING_RESULTS ON;\nSELECT 1 AS Val;\n";

    private WorkerAssignment SpoolAssignment(string runDirectory, string script = OverrideScript, WorkerAuditCapacity? capacity = null)
    {
        Directory.CreateDirectory(runDirectory);
        var path = Path.Combine(runDirectory, "job.etlsql");
        var bytes = Encoding.UTF8.GetBytes(script);
        File.WriteAllBytes(path, bytes);
        return WorkerAssignmentFactory.Create(Route(path, bytes),
            Context() with { AuditCapacity = capacity ?? WorkerAuditCapacity.Default }, DateTimeOffset.UtcNow);
    }

    private static WorkerAuditReport ResultAudit(Drive drive)
    {
        Assert.Equal(["hello", "accepted", "result"], drive.Frames);
        return WorkerReportFrame.Parse(drive.Bodies![2]).Audit!;
    }

    private static int SpoolEvents(string runDirectory)
    {
        var path = WorkerAuditSpoolLayout.PathOf(runDirectory);
        Assert.True(File.Exists(path), "the run's audit spool exists");
        return new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = path }).GetHealth().PendingCount;
    }

    // ── the assignment ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AS_TheAssignmentCarriesTheParentsCapacityAndTheReaderKeepsIt()
    {
        var assignment = SpoolAssignment(Path.Combine(_dir, "as-carry", "run"), capacity: new WorkerAuditCapacity(4096, 7));
        Assert.Equal(new WorkerAuditCapacity(4096, 7), assignment.Audit);
        Assert.Equal(new WorkerAuditCapacity(4096, 7), WorkerAssignmentReader.Read(Body(assignment), DateTimeOffset.UtcNow).Audit);

        var standard = SpoolAssignment(Path.Combine(_dir, "as-default", "run"));
        Assert.Equal(WorkerAuditCapacity.Default, standard.Audit);
        // The capacity is an execution input: another capacity is another digest.
        Assert.NotEqual(WorkerExecutionInputs.Digest(standard), WorkerExecutionInputs.Digest(standard with { Audit = new(4096, 7) }));
    }

    [Theory]
    [InlineData(0L, 10)]
    [InlineData(-1L, 10)]
    [InlineData(WorkerAuditCapacity.MaximumBytes + 1, 10)]
    [InlineData(1024L, 0)]
    [InlineData(1024L, WorkerAuditCapacity.MaximumEvents + 1)]
    public void AS_TheFactoryRefusesACapacityOutsideItsBounds(long maxBytes, int maxEvents)
    {
        var refused = Assert.Throws<WorkerAssignmentRefusedException>(() =>
            SpoolAssignment(Path.Combine(_dir, "as-factory-bounds", "run"), capacity: new WorkerAuditCapacity(maxBytes, maxEvents)));
        Assert.Equal(WorkerAssignmentRefusals.AuditCapacityInvalid, refused.Reason);
    }

    [Theory]
    [InlineData("zero-bytes", WorkerRejectionCode.Limits)]
    [InlineData("too-many-bytes", WorkerRejectionCode.Limits)]
    [InlineData("zero-events", WorkerRejectionCode.Limits)]
    [InlineData("too-many-events", WorkerRejectionCode.Limits)]
    [InlineData("events-beyond-int", WorkerRejectionCode.Limits)]
    [InlineData("missing", WorkerRejectionCode.Syntax)]
    [InlineData("extra-member", WorkerRejectionCode.Syntax)]
    [InlineData("path-member", WorkerRejectionCode.Syntax)]
    public void AS_TheReaderRefusesAMalformedCapacity(string variant, WorkerRejectionCode expected)
    {
        var assignment = SpoolAssignment(Path.Combine(_dir, "as-reader", "run"));
        var body = Body(assignment, b =>
        {
            var audit = b["audit"]!.AsObject();
            switch (variant)
            {
                case "zero-bytes": audit["maxBytes"] = 0; break;
                case "too-many-bytes": audit["maxBytes"] = WorkerAuditCapacity.MaximumBytes + 1; break;
                case "zero-events": audit["maxEvents"] = 0; break;
                case "too-many-events": audit["maxEvents"] = WorkerAuditCapacity.MaximumEvents + 1; break;
                case "events-beyond-int": audit["maxEvents"] = (long)int.MaxValue + 1; break;
                case "missing": b.Remove("audit"); break;
                case "extra-member": audit["spare"] = 1; break;
                // The spool's location is fixed; a frame never names it.
                case "path-member": audit["path"] = Path.Combine(_dir, "elsewhere.db"); break;
            }
        });
        var refused = Assert.Throws<WorkerProtocolException>(() => WorkerAssignmentReader.Read(body, DateTimeOffset.UtcNow));
        Assert.Equal(expected, refused.Code);
    }

    // ── the result frame ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AS_TheResultFrameCarriesTheAuditReport()
    {
        var (attempt, assignment) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var report in new[] { WorkerAuditReport.Clean, new WorkerAuditReport(true, 0), new WorkerAuditReport(true, 3) })
            Assert.Equal(report, WorkerReportFrame.Parse(WorkerReportFrame.Result(attempt, assignment, 0, null, report).Serialize()).Audit);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("dropped-without-fault")]
    [InlineData("negative-dropped")]
    [InlineData("extra-member")]
    [InlineData("fault-not-boolean")]
    public void AS_TheParentRefusesAMalformedAuditReport(string variant)
    {
        var node = JsonNode.Parse(WorkerReportFrame.Result(Guid.NewGuid(), Guid.NewGuid(), 0, null, WorkerAuditReport.Clean).Serialize())!.AsObject();
        var audit = node["audit"]!.AsObject();
        switch (variant)
        {
            case "missing": node.Remove("audit"); break;
            case "dropped-without-fault": audit["dropped"] = 1; break;
            case "negative-dropped": audit["fault"] = true; audit["dropped"] = -1; break;
            case "extra-member": audit["complete"] = true; break;
            case "fault-not-boolean": audit["fault"] = "false"; break;
        }
        Assert.Throws<WorkerProtocolException>(() => WorkerReportFrame.Parse(Encoding.UTF8.GetBytes(node.ToJsonString())));
    }

    // ── the real worker ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AS_ARunRecordsItsEventsInItsOwnSpoolAndReportsNoFault()
    {
        var run = Path.Combine(_dir, "as-healthy", "run");
        var assignment = SpoolAssignment(run);
        var drive = await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment));

        Assert.Equal(WorkerAuditReport.Clean, ResultAudit(drive));
        Assert.Equal(0, drive.ExitCode);
        Assert.True(SpoolEvents(run) >= 1, "the override event is in the run's spool");
    }

    [Fact]
    public async Task AS_AFullSpoolStopsTheRunAndTheResultReportsTheFault()
    {
        var run = Path.Combine(_dir, "as-full", "run");
        // Too small for any event: the first append fails, and the run stops at the next statement.
        var assignment = SpoolAssignment(run, capacity: new WorkerAuditCapacity(64, 100));
        var drive = await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment));

        Assert.Equal(new WorkerAuditReport(true, 1), ResultAudit(drive));
        Assert.NotEqual(0, drive.ExitCode);
        Assert.Contains(AuditUnavailableException.Code, drive.Stderr, StringComparison.Ordinal);
        Assert.Equal(0, SpoolEvents(run));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("file")]
    public async Task AS_AnExistingSpoolRefusesBeforeAccepted(string variant)
    {
        var run = Path.Combine(_dir, "as-existing-" + variant, "run");
        var assignment = SpoolAssignment(run);
        var audit = WorkerAuditSpoolLayout.DirectoryOf(run);
        if (variant == "directory")
        {
            // A valid spool holding an event this run never wrote: appending to it would pass that event off as the run's.
            new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = WorkerAuditSpoolLayout.PathOf(run) })
                .Emit(SecurityEventContract.Create(SecurityEventSeverity.Warning, SecurityEventType.OverrideAttempt, "planted",
                    "planted", "planted", SecurityEventDecision.Allowed, "planted"));
        }
        else
        {
            File.WriteAllText(audit, "planted");
        }

        AssertFixedRejection(await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment)), "W214");
    }

    // End to end (P6 c2b): the parent imports the real worker's spool, tagged and keyed to the attempt.
    [Fact]
    public async Task AS_TheParentImportsTheRealWorkersSpool()
    {
        var run = Path.Combine(_dir, "as-import", "run");
        var assignment = SpoolAssignment(run);
        var drive = await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment));
        var enrolled = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = Path.Combine(_dir, "as-import", "enrolled.db") });

        var outcome = WorkerAuditIngestor.Ingest(new WorkerAuditIngestRequest(assignment.AttemptId, run, assignment.TenantId,
            assignment.Audit, AcceptedObserved: true, ResultAudit(drive), Path.Combine(_dir, "as-import", "quarantine")), enrolled);

        Assert.Equal(WorkerAuditGap.None, outcome.Gap);
        Assert.True(outcome.MayDeleteRunDirectory);
        Assert.Equal(SpoolEvents(run), outcome.Imported);
        var imported = enrolled.ClaimBatch(100, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
            .Select(item => item.Event).Where(e => e.Source == SecurityEventSources.WorkerReported).ToList();
        Assert.Equal(outcome.Imported, imported.Count);
        Assert.Contains(imported, e => e.EventId == WorkerAuditIngestor.ImportedEventId(assignment.AttemptId, 1));
    }

    [Fact]
    public async Task AS_ACapacityThatDiffersFromTheBoundOneRefuses()
    {
        var assignment = SpoolAssignment(Path.Combine(_dir, "as-unbound", "run"));
        var body = Body(assignment, b => b["audit"]!["maxBytes"] = 4096);
        AssertFixedRejection(await DriveWorkerAsync(body, Bound, Marker(assignment)), "W218");
    }
}
