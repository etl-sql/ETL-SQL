using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Core;

/// <summary>
/// Worker audit mode: a job worker records every security event in its per-run spool, and a lost
/// event stops the run instead of only being counted.
/// </summary>
public sealed class WorkerAuditSinkTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"worker_audit_{Guid.NewGuid():N}");
    private readonly ISecurityEventSink _previousSink;

    public WorkerAuditSinkTests()
    {
        Directory.CreateDirectory(_root);
        _previousSink = SecurityEventRuntime.Sink;
        SecurityEventRuntime.ResetWorkerAuditModeForTests();
    }

    public void Dispose()
    {
        SecurityEventRuntime.ResetWorkerAuditModeForTests();
        SecurityEventRuntime.Sink = _previousSink;
        // Pooled SQLite connections keep the spool files open on Windows until the pools are cleared.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AnEventIsCommittedToTheSpoolBeforeEmitReturns()
    {
        var spool = Spool();
        SecurityEventRuntime.EnterWorkerAuditMode(spool, maxBytes: 1 << 20, maxEvents: 100);

        SecurityEventRuntime.Emit(Event());

        Assert.Equal(1, spool.GetHealth().PendingCount);
        Assert.Null(SecurityEventRuntime.WorkerAuditFault);
    }

    [Fact]
    public void ALostEventIsRecordedAsAFaultThatStopsTheRun()
    {
        SecurityEventRuntime.EnterWorkerAuditMode(new FailingSpool(ExistingFile()), 1 << 20, 100);

        SecurityEventRuntime.Emit(Event());

        Assert.NotNull(SecurityEventRuntime.WorkerAuditFault);
        var stopped = Assert.Throws<AuditUnavailableException>(SecurityEventRuntime.ThrowIfWorkerAuditFault);
        Assert.StartsWith(AuditUnavailableException.Code, stopped.Message, StringComparison.Ordinal);
        Assert.IsType<IOException>(stopped.Cause);
    }

    [Fact]
    public void OutsideWorkerModeALostEventIsOnlyCounted()
    {
        SecurityEventRuntime.Sink = new FailingSpool(ExistingFile());
        var droppedBefore = SecurityEventRuntime.GetDiagnostics().DroppedCount;

        SecurityEventRuntime.Emit(Event());

        Assert.True(SecurityEventRuntime.GetDiagnostics().DroppedCount > droppedBefore);
        Assert.Null(SecurityEventRuntime.WorkerAuditFault);
        SecurityEventRuntime.ThrowIfWorkerAuditFault();
    }

    [Fact]
    public void TheSpoolCannotBeReplacedOnceInstalled()
    {
        var spool = Spool();
        SecurityEventRuntime.EnterWorkerAuditMode(spool, 1 << 20, 100);

        Assert.Throws<InvalidOperationException>(() => SecurityEventRuntime.Sink = new FailingSpool(ExistingFile()));
        Assert.Throws<InvalidOperationException>(() =>
            SecurityEventRuntime.ConfigureLocalOutbox(Path.Combine(_root, "other.db")));
        Assert.Throws<InvalidOperationException>(() =>
            SecurityEventRuntime.EnterWorkerAuditMode(Spool("second.db"), 1 << 20, 100));
        Assert.Same(spool, SecurityEventRuntime.Sink);
    }

    [Fact]
    public void TheGateChecksTheSpoolNotTheEnrolledThresholds()
    {
        var spool = Spool();
        SecurityEventRuntime.EnterWorkerAuditMode(spool, 1 << 20, 100);
        SecurityEventRuntime.Emit(Event());

        // An enrolled threshold of one pending event would deny if the spool were read as the outbox.
        SecurityEventHealthGate.EnsureExecutionAllowed(EnrolledSnapshot(new Dictionary<string, string?>
        {
            ["SecurityEvents:FailClosedMaxPendingEvents"] = "1",
        }));

        Assert.Null(SecurityEventRuntime.WorkerAuditFault);
    }

    [Fact]
    public void AMissingSpoolStopsTheRunAtTheGate()
    {
        var spool = Spool();
        SecurityEventRuntime.EnterWorkerAuditMode(new FailingSpool(Path.Combine(_root, "absent.db")), 1 << 20, 100);
        GC.KeepAlive(spool);

        Assert.Throws<AuditUnavailableException>(() =>
            SecurityEventHealthGate.EnsureExecutionAllowed(EnrolledSnapshot(new Dictionary<string, string?>())));
        Assert.IsType<FileNotFoundException>(SecurityEventRuntime.WorkerAuditFault);
    }

    [Fact]
    public void AFullSpoolStopsTheRunAtTheGateAndStaysStopped()
    {
        var spool = Spool();
        SecurityEventRuntime.EnterWorkerAuditMode(spool, 1 << 20, maxEvents: 1);
        SecurityEventRuntime.Emit(Event());

        Assert.Throws<AuditUnavailableException>(() =>
            SecurityEventHealthGate.EnsureExecutionAllowed(EnrolledSnapshot(new Dictionary<string, string?>())));
        Assert.IsType<SecurityEventOutboxFullException>(SecurityEventRuntime.WorkerAuditFault);
        Assert.Throws<AuditUnavailableException>(SecurityEventRuntime.ThrowIfWorkerAuditFault);
    }

    [Fact]
    public void AGovernedOperationIsDeniedAfterALostEvent()
    {
        var evaluator = NewEvaluator();
        SecurityEventRuntime.EnterWorkerAuditMode(new FailingSpool(ExistingFile()), 1 << 20, 100);
        SecurityEventRuntime.Emit(Event());

        Assert.Throws<AuditUnavailableException>(() => OperationPolicyBoundary.Refresh(evaluator, "file read"));
    }

    [Fact]
    public async Task TheStatementAfterALostEventDoesNotRun()
    {
        var evaluator = NewEvaluator();
        SecurityEventRuntime.EnterWorkerAuditMode(new FailingSpool(ExistingFile()), 1 << 20, 100);

        await Assert.ThrowsAsync<AuditUnavailableException>(() => Run(evaluator,
            "SET ALLOW_LARGE_STRING_RESULTS ON; SET ALLOW_FILE_TYPE_ACCESS ON;"));

        Assert.True(evaluator.AllowLargeStringResults);
        Assert.False(evaluator.AllowUnknownFileTypes);
    }

    [Fact]
    public async Task ACatchBlockCannotAbsorbALostEvent()
    {
        var evaluator = NewEvaluator();
        SecurityEventRuntime.EnterWorkerAuditMode(new FailingSpool(ExistingFile()), 1 << 20, 100);

        await Assert.ThrowsAsync<AuditUnavailableException>(() => Run(evaluator, """
            BEGIN TRY
                SET ALLOW_LARGE_STRING_RESULTS ON;
                PRINT 'next';
            END TRY
            BEGIN CATCH
                SET ALLOW_FILE_TYPE_ACCESS ON;
            END CATCH;
            """));

        Assert.False(evaluator.AllowUnknownFileTypes);
        // The handler records the caught error before its CATCH body runs; it never caught this one.
        Assert.False(evaluator.ContainsVariable("@ERROR_MESSAGE"));
    }

    [Fact]
    public async Task ALostEventInTheLastStatementFailsTheRun()
    {
        var evaluator = NewEvaluator();
        SecurityEventRuntime.EnterWorkerAuditMode(new FailingSpool(ExistingFile()), 1 << 20, 100);

        await Assert.ThrowsAsync<AuditUnavailableException>(() => Run(evaluator,
            "SET ALLOW_LARGE_STRING_RESULTS ON;"));
    }

    [Fact]
    public async Task AHealthySpoolLetsTheRunComplete()
    {
        var evaluator = NewEvaluator();
        var spool = Spool();
        SecurityEventRuntime.EnterWorkerAuditMode(spool, 1 << 20, 100);

        await Run(evaluator, "SET ALLOW_LARGE_STRING_RESULTS ON; SET ALLOW_FILE_TYPE_ACCESS ON;");

        Assert.True(evaluator.AllowUnknownFileTypes);
        Assert.Equal(2, spool.GetHealth().PendingCount);
    }

    private static Evaluator NewEvaluator() =>
        DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

    private static Task Run(Evaluator evaluator, string sql) =>
        evaluator.Evaluate(new Lexer(sql).TokenizeToScript());

    private SecurityEventOutbox Spool(string name = "spool.db") => new(
        new SecurityEventOutboxOptions { DatabasePath = Path.Combine(_root, name) }, jitter: () => 0.5);

    private string ExistingFile()
    {
        var path = Path.Combine(_root, "present.db");
        File.WriteAllBytes(path, []);
        return path;
    }

    private static ExecutionPolicySnapshot EnrolledSnapshot(IReadOnlyDictionary<string, string?> values) => new()
    {
        IsEnrolled = true,
        IsPolicyAvailable = true,
        PolicyStatus = "Live",
        Actor = "operator",
        ExecutionMode = ScriptExecutionMode.Batch,
        ScriptHash = "hash",
        CorrelationId = "correlation",
        CapturedAtUtc = DateTimeOffset.UtcNow,
        GovernedValues = values,
    };

    private static SecurityEvent Event() => SecurityEventContract.Create(
        SecurityEventSeverity.Error, SecurityEventType.OperationDenied,
        "operator", "operator", "<target>", SecurityEventDecision.Denied, "Denied.");

    /// <summary>A spool whose file exists and reads as empty, but whose every append fails.</summary>
    private sealed class FailingSpool(string path) : ISecurityEventOutbox
    {
        public string DatabasePath { get; } = path;
        public void Emit(SecurityEvent securityEvent) => throw new IOException("disk full");
        public IReadOnlyList<SecurityEventOutboxItem> ClaimBatch(int batchSize, DateTimeOffset nowUtc, TimeSpan leaseDuration) => [];
        public void MarkDelivered(IEnumerable<Guid> eventIds, DateTimeOffset deliveredAtUtc) { }
        public void MarkDeliveryFailed(IEnumerable<Guid> eventIds, string error, DateTimeOffset failedAtUtc) { }
        public int PruneDelivered(DateTimeOffset deliveredBeforeUtc) => 0;
        public int ApplyForwardingFilter(SecurityEventSeverity minimumSeverity, DateTimeOffset filteredAtUtc) => 0;
        public SecurityEventOutboxHealth GetHealth() => new(0, 0, 0, 0, null, null);
    }
}
