using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>SA04: the SA30 delivery policy for counts-only scheduler metering.</summary>
public sealed class TenantMeteringDeliveryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "etl-sql-tests", "metering-outbox", Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));

    public TenantMeteringDeliveryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        // Pools are cleared first, so nothing holds the files; a failed delete is a real leak.
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task AHealthyLedgerIsWrittenInlineAndTheOutboxIsNeverTouched()
    {
        var ledger = new SwitchableLedger();
        var outbox = Outbox();
        var delivery = Delivery(ledger, outbox);

        await delivery.DeliverAsync("tenant-a", Event("history-1"));
        Assert.Equal(0, await delivery.DrainOnceAsync());

        Assert.Equal(["history-1"], ledger.Written.Select(w => w.Event.SourceEventId));
        Assert.Equal("tenant-a", ledger.Written[0].Tenant.Tenant.Value);
        Assert.False(File.Exists(outbox.FilePath));
    }

    [Fact]
    public async Task AnOutageKeepsTheEventAndRecoveryDeliversItUnderTheSameIdentity()
    {
        var ledger = new SwitchableLedger { Down = true };
        var outbox = Outbox();
        var delivery = Delivery(ledger, outbox);

        await delivery.DeliverAsync("tenant-a", Event("history-7", rows: 42));
        Assert.Equal(1, await outbox.CountAsync());
        Assert.Empty(ledger.Written);

        // Still down: the replay fails, is rescheduled 5 s out, and nothing is lost.
        Assert.Equal(0, await delivery.DrainOnceAsync());
        var entry = Assert.Single(await outbox.DueAsync(_clock.GetUtcNow().AddSeconds(5), 10));
        Assert.Equal(1, entry.Attempts);
        Assert.Empty(await outbox.DueAsync(_clock.GetUtcNow().AddSeconds(4.9), 10));

        ledger.Down = false;
        Assert.Equal(0, await delivery.DrainOnceAsync()); // not yet due
        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await delivery.DrainOnceAsync());

        var written = Assert.Single(ledger.Written);
        Assert.Equal("tenant-a", written.Tenant.Tenant.Value);
        Assert.Equal("history-7", written.Event.SourceEventId);
        Assert.Equal(42, written.Event.Rows);
        Assert.Equal(TenantMeteringStatus.Succeeded, written.Event.Status);
        Assert.Equal(0, await outbox.CountAsync());
    }

    [Fact]
    public async Task OutboxedEventsSurviveARestartAndReplayOldestFirst()
    {
        var ledger = new SwitchableLedger { Down = true };
        var path = Path.Combine(_root, "restart", "metering-outbox.db");
        var first = Delivery(ledger, new SqliteMeteringOutbox(path));
        await first.DeliverAsync("tenant-a", Event("history-1"));
        await first.DeliverAsync("tenant-b", Event("history-2"));
        await first.DeliverAsync("tenant-a", Event("history-3"));

        ledger.Down = false;
        var restarted = Delivery(ledger, new SqliteMeteringOutbox(path));
        Assert.Equal(3, await restarted.DrainOnceAsync());

        Assert.Equal(
            ["tenant-a:history-1", "tenant-b:history-2", "tenant-a:history-3"],
            ledger.Written.Select(w => $"{w.Tenant.Tenant.Value}:{w.Event.SourceEventId}"));
    }

    [Fact]
    public async Task AReplayOfAnEventTheLedgerAlreadyHoldsIsANoOp()
    {
        // A crash after the ledger accepted the replay but before the outbox row was deleted.
        var ledger = new RelationalTenantMeteringLedger(
            new SqliteOrchestratorDialect($"Data Source={Path.Combine(_root, "ledger.db")}"));
        var tenant = TenantContext.FromVerifiedCredential("tenant-a");
        await ledger.AppendAsync(tenant, Event("history-9"));
        var outbox = Outbox();
        await outbox.EnqueueAsync("tenant-a", Event("history-9"), _clock.GetUtcNow(), 100);

        Assert.Equal(1, await Delivery(ledger, outbox).DrainOnceAsync());

        Assert.Single(await ledger.ListAsync(tenant));
        Assert.Equal(0, await outbox.CountAsync());
    }

    [Fact]
    public async Task TheSameAttemptOutboxedTwiceIsOneEvent()
    {
        var delivery = Delivery(new SwitchableLedger { Down = true }, Outbox(), out var outbox);

        await delivery.DeliverAsync("tenant-a", Event("history-4"));
        await delivery.DeliverAsync("tenant-a", Event("history-4"));

        Assert.Equal(1, await outbox.CountAsync());
    }

    [Fact]
    public async Task AStillFailingLedgerStopsTheBatchAtTheFirstRefusal()
    {
        var ledger = new SwitchableLedger { Down = true };
        var delivery = Delivery(ledger, Outbox(), out var outbox);
        for (var i = 1; i <= 3; i++)
            await delivery.DeliverAsync("tenant-a", Event($"history-{i}"));
        var inlineAttempts = ledger.Attempts;

        await delivery.DrainOnceAsync();

        Assert.Equal(inlineAttempts + 1, ledger.Attempts);
        var due = await outbox.DueAsync(_clock.GetUtcNow(), 10);
        Assert.Equal(["history-2", "history-3"], due.Select(e => e.Event.SourceEventId));
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 40)]
    [InlineData(5, 80)]
    [InlineData(6, 160)]
    [InlineData(7, 300)]
    [InlineData(50, 300)]
    public void BackoffDoublesFromFiveSecondsAndCapsAtFiveMinutes(int attempts, double seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), TenantMeteringDelivery.Backoff(attempts, 0));
        Assert.Equal(TimeSpan.FromSeconds(seconds * 0.8), TenantMeteringDelivery.Backoff(attempts, -1));
        Assert.Equal(TimeSpan.FromSeconds(seconds * 1.2), TenantMeteringDelivery.Backoff(attempts, 1));
    }

    [Fact]
    public async Task EventsOlderThanTheRetentionWindowAreDroppedNotReplayed()
    {
        var ledger = new SwitchableLedger { Down = true };
        var delivery = Delivery(ledger, Outbox(), out var outbox);
        await delivery.DeliverAsync("tenant-a", Event("history-old"));
        _clock.Advance(TimeSpan.FromDays(6));
        await delivery.DeliverAsync("tenant-a", Event("history-new"));

        ledger.Down = false;
        _clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        Assert.Equal(1, await delivery.DrainOnceAsync());

        Assert.Equal(["history-new"], ledger.Written.Select(w => w.Event.SourceEventId));
        Assert.Equal(0, await outbox.CountAsync());
    }

    [Fact]
    public async Task AFullOutboxDropsItsOldestEventsSoRecentEvidenceSurvives()
    {
        var ledger = new SwitchableLedger { Down = true };
        var delivery = Delivery(ledger, Outbox(), out var outbox, new MeteringOutboxOptions { MaxPendingEvents = 2 });
        for (var i = 1; i <= 4; i++)
            await delivery.DeliverAsync("tenant-a", Event($"history-{i}"));

        var kept = await outbox.DueAsync(_clock.GetUtcNow(), 10);
        Assert.Equal(["history-3", "history-4"], kept.Select(e => e.Event.SourceEventId));
    }

    [Fact]
    public async Task AFullOutboxEvictsFromTheBusiestTenantSoAQuietTenantKeepsItsEvidence()
    {
        var ledger = new SwitchableLedger { Down = true };
        var delivery = Delivery(ledger, Outbox(), out var outbox, new MeteringOutboxOptions { MaxPendingEvents = 6 });
        // The quiet tenant's two events are the oldest in the outbox, then a busy tenant floods it.
        await delivery.DeliverAsync("tenant-quiet", Event("quiet-1"));
        await delivery.DeliverAsync("tenant-quiet", Event("quiet-2"));
        for (var i = 1; i <= 10; i++)
            await delivery.DeliverAsync("tenant-busy", Event($"busy-{i}"));

        var pending = await outbox.DueAsync(_clock.GetUtcNow(), 100);
        Assert.Equal(6, pending.Count);
        Assert.Equal(["quiet-1", "quiet-2"], pending.Where(e => e.TenantId == "tenant-quiet").Select(e => e.Event.SourceEventId));
        // The busy tenant lost its own oldest events, not its newest.
        Assert.Equal(["busy-7", "busy-8", "busy-9", "busy-10"],
            pending.Where(e => e.TenantId == "tenant-busy").Select(e => e.Event.SourceEventId));

        ledger.Down = false;
        Assert.Equal(6, await delivery.DrainOnceAsync());
        Assert.Equal(["quiet-1", "quiet-2"],
            ledger.Written.Where(w => w.Tenant.Tenant.Value == "tenant-quiet").Select(w => w.Event.SourceEventId));
    }

    [Fact]
    public async Task CapacityEvictionReportsWhoseEventsWereDropped()
    {
        var outbox = Outbox();
        await outbox.EnqueueAsync("tenant-a", Event("a-1"), _clock.GetUtcNow(), 4);
        await outbox.EnqueueAsync("tenant-b", Event("b-1"), _clock.GetUtcNow(), 4);
        await outbox.EnqueueAsync("tenant-b", Event("b-2"), _clock.GetUtcNow(), 4);
        await outbox.EnqueueAsync("tenant-b", Event("b-3"), _clock.GetUtcNow(), 4);

        var evicted = await outbox.EnqueueAsync("tenant-a", Event("a-2"), _clock.GetUtcNow(), 4);
        Assert.Equal([new MeteringOutboxEviction("tenant-b", 1)], evicted);

        // A lowered cap evicts across tenants, largest first, and keeps the new event.
        evicted = await outbox.EnqueueAsync("tenant-c", Event("c-1"), _clock.GetUtcNow(), 2);
        Assert.Equal(3, evicted.Sum(e => e.Count));
        Assert.Equal(2, await outbox.CountAsync());
        Assert.Contains("c-1", (await outbox.DueAsync(_clock.GetUtcNow(), 10)).Select(e => e.Event.SourceEventId));
    }

    [Fact]
    public async Task ADuplicateOfAPendingEventEvictsNothingEvenWhenTheOutboxIsFull()
    {
        var outbox = Outbox();
        await outbox.EnqueueAsync("tenant-quiet", Event("quiet-1"), _clock.GetUtcNow(), 2);
        await outbox.EnqueueAsync("tenant-busy", Event("busy-1"), _clock.GetUtcNow(), 2);

        Assert.Empty(await outbox.EnqueueAsync("tenant-busy", Event("busy-1"), _clock.GetUtcNow(), 2));
        Assert.Equal(["quiet-1", "busy-1"], (await outbox.DueAsync(_clock.GetUtcNow(), 10)).Select(e => e.Event.SourceEventId));
    }

    [Fact]
    public async Task OnATieTheTenantThatEnqueuedMostRecentlyLosesItsOldest()
    {
        var outbox = Outbox();
        await outbox.EnqueueAsync("tenant-early", Event("early-1"), _clock.GetUtcNow(), 3);
        await outbox.EnqueueAsync("tenant-early", Event("early-2"), _clock.GetUtcNow(), 3);
        await outbox.EnqueueAsync("tenant-late", Event("late-1"), _clock.GetUtcNow(), 3);

        // Two each after this insert: the late tenant is still adding, so it gives up its oldest.
        Assert.Equal([new MeteringOutboxEviction("tenant-late", 1)],
            await outbox.EnqueueAsync("tenant-late", Event("late-2"), _clock.GetUtcNow(), 3));
        Assert.Equal(["early-1", "early-2", "late-2"],
            (await outbox.DueAsync(_clock.GetUtcNow(), 10)).Select(e => e.Event.SourceEventId));
    }

    [Fact]
    public async Task AnOutboxThatCannotBeWrittenLosesTheEventWithoutThrowing()
    {
        var blocker = Path.Combine(_root, "not-a-directory");
        await File.WriteAllTextAsync(blocker, "a file where the outbox directory should be");
        var outbox = new SqliteMeteringOutbox(Path.Combine(blocker, "metering-outbox.db"));
        var ledger = new SwitchableLedger { Down = true };

        await Delivery(ledger, outbox).DeliverAsync("tenant-a", Event("history-1"));

        Assert.Empty(ledger.Written);
    }

    [Fact]
    public async Task AnEventForAnotherTenantThanTheHostsIsRefusedAndNeverOutboxed()
    {
        var ledger = new SwitchableLedger();
        var outbox = Outbox();
        var delivery = new TenantMeteringDelivery(
            ledger, "tenant-host", NullLogger.Instance, outbox, new MeteringOutboxOptions(), _clock, () => 0);

        await delivery.DeliverAsync("tenant-other", Event("history-1"));

        Assert.Equal(0, ledger.Attempts);
        Assert.False(File.Exists(outbox.FilePath));
    }

    [Fact]
    public async Task AnOutboxedEventTheHostMayNoLongerWriteIsDroppedOnReplay()
    {
        var outbox = Outbox();
        await outbox.EnqueueAsync("tenant-other", Event("history-1"), _clock.GetUtcNow(), 100);
        var ledger = new SwitchableLedger();
        var delivery = new TenantMeteringDelivery(
            ledger, "tenant-host", NullLogger.Instance, outbox, new MeteringOutboxOptions(), _clock, () => 0);

        Assert.Equal(0, await delivery.DrainOnceAsync());

        Assert.Equal(0, ledger.Attempts);
        Assert.Equal(0, await outbox.CountAsync());
    }

    [Fact]
    public void TheOutboxDefaultsToSitBesideTheLocalDatabase()
    {
        var database = Path.Combine(_root, "state", "orchestrator.db");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orchestrator:DatabasePath"] = database
        }).Build();

        var options = MeteringOutboxOptions.FromConfiguration(configuration);

        Assert.Equal(Path.Combine(_root, "state", "metering-outbox.db"), options.Path);
        Assert.Equal(7, options.RetentionDays);
        Assert.Equal(100_000, options.MaxPendingEvents);
        Assert.Equal(50, options.BatchSize);
    }

    [Fact]
    public void InvalidOutboxLimitsAreRefusedAtStartup()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orchestrator:MeteringOutbox:MaxPendingEvents"] = "0"
        }).Build();

        Assert.Throws<InvalidOperationException>(() => MeteringOutboxOptions.FromConfiguration(configuration));
    }

    [Fact]
    public void AFallbackRunIdIsCanonicalAndUniquePerAttempt()
    {
        var job = new ETL_SQL.Core.Data.JobId(new string('x', 200) + " / weekly load");

        var first = SchedulerService.FallbackAttemptRunId(job, 3);
        var second = SchedulerService.FallbackAttemptRunId(job, 3);

        Assert.NotEqual(first, second);
        Assert.Matches("^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$", first);
        Assert.Contains("-a3-", first, StringComparison.Ordinal);
        // A job with no id (never stored) still gets a canonical id instead of failing the attempt.
        Assert.Matches("^job-a1-[0-9a-f]{32}$", SchedulerService.FallbackAttemptRunId(default, 1));
        new TenantMeteringEvent
        {
            SourceEventId = first,
            Source = TenantMeteringSource.Scheduler,
            WorkloadClass = TenantWorkloadClass.Script,
            ConnectorClass = TenantConnectorClass.None,
            Status = TenantMeteringStatus.Failed,
            RecordedAtUtc = DateTimeOffset.UtcNow
        }.Validate();
    }

    private SqliteMeteringOutbox Outbox() =>
        new(Path.Combine(_root, Guid.NewGuid().ToString("N"), "metering-outbox.db"));

    private TenantMeteringDelivery Delivery(ITenantMeteringLedger ledger, SqliteMeteringOutbox outbox,
        MeteringOutboxOptions? options = null) =>
        new(ledger, hostTenant: null, NullLogger.Instance, outbox, options ?? new MeteringOutboxOptions(), _clock, () => 0);

    private TenantMeteringDelivery Delivery(ITenantMeteringLedger ledger, SqliteMeteringOutbox outbox,
        out SqliteMeteringOutbox kept, MeteringOutboxOptions? options = null)
    {
        kept = outbox;
        return Delivery(ledger, outbox, options);
    }

    private TenantMeteringEvent Event(string sourceEventId, long rows = 1) => new()
    {
        SourceEventId = sourceEventId,
        Source = TenantMeteringSource.Scheduler,
        WorkloadClass = TenantWorkloadClass.Script,
        ConnectorClass = TenantConnectorClass.None,
        Status = TenantMeteringStatus.Succeeded,
        Rows = rows,
        ConcurrencyUnits = 1,
        DurationMilliseconds = 10,
        RecordedAtUtc = _clock.GetUtcNow()
    };

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class SwitchableLedger : ITenantMeteringLedger
    {
        public bool Down { get; set; }
        public int Attempts { get; private set; }
        public List<(TenantContext Tenant, TenantMeteringEvent Event)> Written { get; } = [];

        public Task AppendAsync(TenantContext tenant, TenantMeteringEvent usage, CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (Down) throw new IOException("ledger unavailable");
            Written.Add((tenant, usage));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TenantMeteringRecord>> ListAsync(TenantContext tenant, DateTimeOffset? fromUtc = null,
            int limit = 1000, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
