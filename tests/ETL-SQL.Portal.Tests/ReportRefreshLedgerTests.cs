using ETL_SQL.Portal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Testcontainers.PostgreSql;

namespace ETL_SQL.Portal.Tests;

[Trait("Category", "Portal")]
public sealed class ReportRefreshLedgerSqliteTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"refresh_ledger_{Guid.NewGuid():N}.db");

    private DbContextOptions<PortalDbContext> Options() =>
        new DbContextOptionsBuilder<PortalDbContext>().UseSqlite($"Data Source={_path};Pooling=False;Default Timeout=30").Options;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_path)) File.Delete(_path);
    }

    [Fact]
    public Task UpgradeAddsTheLedgerWithoutTouchingEarlierTables() => ReportRefreshLedgerContract.UpgradeAsync(Options);

    [Fact]
    public Task OneRefreshPerCompletionAndReport() => ReportRefreshLedgerContract.OneRefreshPerCompletionAndReportAsync(Options);

    [Fact]
    public Task RedeliveryLongAfterTheFirstRefreshStartsNoSecond() => ReportRefreshLedgerContract.RedeliveryStartsNoSecondRefreshAsync(Options);

    [Fact]
    public Task EnqueuedIsRecordedOnceAndOnlyForAClaim() => ReportRefreshLedgerContract.EnqueuedIsRecordedOnceAsync(Options);

    [Fact]
    public Task RacingConsumersCreateOneClaim() => ReportRefreshLedgerContract.RacingConsumersCreateOneClaimAsync(Options);
}

[Trait("Category", "Integration")]
public sealed class ReportRefreshLedgerPostgresTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();

    public Task InitializeAsync() => _postgres.StartAsync();

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    private DbContextOptions<PortalDbContext> Options() =>
        new DbContextOptionsBuilder<PortalDbContext>()
            .UseNpgsql(_postgres.GetConnectionString(), provider => provider.MigrationsAssembly(PortalDatabase.PostgresMigrationsAssembly))
            .Options;

    [Fact]
    public Task UpgradeAddsTheLedgerWithoutTouchingEarlierTables() => ReportRefreshLedgerContract.UpgradeAsync(Options);

    [Fact]
    public Task OneRefreshPerCompletionAndReport() => ReportRefreshLedgerContract.OneRefreshPerCompletionAndReportAsync(Options);

    [Fact]
    public Task RedeliveryLongAfterTheFirstRefreshStartsNoSecond() => ReportRefreshLedgerContract.RedeliveryStartsNoSecondRefreshAsync(Options);

    [Fact]
    public Task EnqueuedIsRecordedOnceAndOnlyForAClaim() => ReportRefreshLedgerContract.EnqueuedIsRecordedOnceAsync(Options);

    [Fact]
    public Task RacingConsumersCreateOneClaim() => ReportRefreshLedgerContract.RacingConsumersCreateOneClaimAsync(Options);
}

internal static class ReportRefreshLedgerContract
{
    private const string Tenant = "tenant-a";
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    internal static async Task UpgradeAsync(Func<DbContextOptions<PortalDbContext>> options)
    {
        await using var db = new PortalDbContext(options());
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, m => m.EndsWith("_AddReportRefreshTriggers", StringComparison.Ordinal));
        Assert.True(index > 0, "The ledger migration is missing.");
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(migrations[index - 1]);
        db.StudioRunIdempotencies.Add(new StudioRunIdempotency
        {
            IdempotencyKey = Guid.NewGuid().ToString("D"),
            JobName = "kept",
            OwnerInstanceId = "node",
            ExpiresAt = T0,
        });
        await db.SaveChangesAsync();

        await migrator.MigrateAsync();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal("kept", (await db.StudioRunIdempotencies.AsNoTracking().SingleAsync()).JobName);
        Assert.Equal(0, await db.ReportRefreshTriggers.CountAsync());
    }

    internal static async Task OneRefreshPerCompletionAndReportAsync(Func<DbContextOptions<PortalDbContext>> options)
    {
        await MigrateAsync(options);
        await using var db = new PortalDbContext(options());

        var first = await ReportRefreshLedger.ClaimAsync(db, Tenant, "completion-1", 7, T0);
        var again = await ReportRefreshLedger.ClaimAsync(db, Tenant, "completion-1", 7, T0.AddMinutes(1));
        var otherReport = await ReportRefreshLedger.ClaimAsync(db, Tenant, "completion-1", 8, T0);
        var otherCompletion = await ReportRefreshLedger.ClaimAsync(db, Tenant, "completion-2", 7, T0);

        Assert.True(first.Created);
        Assert.Equal(ReportRefreshTriggerStates.Claimed, first.Trigger.State);
        Assert.False(again.Created);
        Assert.Equal(first.Trigger.Id, again.Trigger.Id);
        Assert.Equal(T0, again.Trigger.ClaimedAt);
        Assert.True(otherReport.Created);
        Assert.True(otherCompletion.Created);
        Assert.Equal(3, await db.ReportRefreshTriggers.CountAsync());
    }

    internal static async Task RedeliveryStartsNoSecondRefreshAsync(Func<DbContextOptions<PortalDbContext>> options)
    {
        await MigrateAsync(options);
        await using var db = new PortalDbContext(options());
        var claim = await ReportRefreshLedger.ClaimAsync(db, Tenant, "completion-lost-ack", 3, T0);
        Assert.True(claim.Created);
        Assert.True(await ReportRefreshLedger.MarkEnqueuedAsync(db, "completion-lost-ack", 3, "attempt-1", T0));

        // The acknowledgement to the dispatch store was lost, and the completion is delivered again a
        // month later, long after any idempotency key for the refresh would have expired.
        var redelivered = await ReportRefreshLedger.ClaimAsync(db, Tenant, "completion-lost-ack", 3, T0.AddDays(30));

        Assert.False(redelivered.Created);
        Assert.Equal(ReportRefreshTriggerStates.Enqueued, redelivered.Trigger.State);
        Assert.Equal("attempt-1", redelivered.Trigger.AttemptId);
        Assert.Equal(1, await db.ReportRefreshTriggers.CountAsync());
    }

    internal static async Task EnqueuedIsRecordedOnceAsync(Func<DbContextOptions<PortalDbContext>> options)
    {
        await MigrateAsync(options);
        await using var db = new PortalDbContext(options());
        Assert.False(await ReportRefreshLedger.MarkEnqueuedAsync(db, "never-claimed", 1, "attempt-x", T0));

        await ReportRefreshLedger.ClaimAsync(db, Tenant, "completion-e", 1, T0);
        Assert.True(await ReportRefreshLedger.MarkEnqueuedAsync(db, "completion-e", 1, "attempt-1", T0.AddSeconds(1)));
        Assert.False(await ReportRefreshLedger.MarkEnqueuedAsync(db, "completion-e", 1, "attempt-2", T0.AddSeconds(2)));

        var row = await db.ReportRefreshTriggers.AsNoTracking().SingleAsync();
        Assert.Equal("attempt-1", row.AttemptId);
        Assert.Equal(T0.AddSeconds(1), row.EnqueuedAt);
        Assert.Equal(0, await db.ReportRefreshTriggers.CountAsync(t => t.CompletionId == "never-claimed"));
    }

    internal static async Task RacingConsumersCreateOneClaimAsync(Func<DbContextOptions<PortalDbContext>> options)
    {
        await MigrateAsync(options);
        const int consumers = 8;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claims = Enumerable.Range(0, consumers).Select(i => Task.Run(async () =>
        {
            await start.Task;
            await using var db = new PortalDbContext(options());
            return await ReportRefreshLedger.ClaimAsync(db, Tenant, "completion-race", 5, T0.AddMilliseconds(i));
        })).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(claims);

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Trigger.Id).Distinct());
        await using var check = new PortalDbContext(options());
        Assert.Equal(1, await check.ReportRefreshTriggers.CountAsync());
    }

    private static async Task MigrateAsync(Func<DbContextOptions<PortalDbContext>> options)
    {
        await using var db = new PortalDbContext(options());
        await db.Database.MigrateAsync();
    }
}
