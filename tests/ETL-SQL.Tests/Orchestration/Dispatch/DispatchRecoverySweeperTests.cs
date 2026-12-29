using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Record 42 §2.B recovery owner: the sweeper runs T8 for every expired lease, scheduled job or jobless occurrence,
/// with or without a schedule or client, re-evaluates RET for terminal attempts, and runs only under the
/// maintenance cluster lock.
/// </summary>
public abstract class DispatchRecoverySweeperTests
{
    private protected abstract Task<DispatchTestEnvironment> NewEnvironmentAsync();

    private static DispatchRecoverySweeper Sweeper(DispatchTestEnvironment env) =>
        new(env.Store, env.Legacy, "node-a", NullLogger.Instance);

    private static Task<string?> PhaseAsync(DispatchTestEnvironment env, string attemptId) =>
        env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attemptId));

    private static Task ExpireJobLeaseAsync(DispatchTestEnvironment env, string jobId) =>
        env.ExecAsync("UPDATE jobs SET dd_lease_expires_us = 1 WHERE id = @j;", ("@j", jobId));

    private static async Task<AdmitResult> JoblessAsync(DispatchTestEnvironment env)
    {
        var admitted = await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "svc:portal", "adhoc",
            DispatchTestEnvironment.Script, TenantKey: "tenant-a", AdhocKind: "portal-report", OccurrenceLeaseOwner: "owner-a",
            OccurrenceLeaseUs: DispatchTestEnvironment.LeaseUs), env.Node);
        Assert.True(admitted.Kind == DispatchOutcomeKind.Acknowledged, admitted + " " + admitted.Error);
        return admitted.Value!;
    }

    // An authorized attempt whose lease expired becomes AMBIGUOUS with a hold; an unauthorized one closes undelivered.
    [Fact]
    public async Task AnExpiredJobLeaseIsRecoveredByPhase()
    {
        await using var env = await NewEnvironmentAsync();
        var authorizedJob = await env.CreateJobAsync("sweep-authorized");
        var authorized = await env.AdmitAsync(authorizedJob, await env.LeaseAsync(authorizedJob));
        await env.AuthorizeAsync(authorized.AttemptId);
        var createdJob = await env.CreateJobAsync("sweep-created");
        var created = await env.AdmitAsync(createdJob, await env.LeaseAsync(createdJob));
        await ExpireJobLeaseAsync(env, authorizedJob);
        await ExpireJobLeaseAsync(env, createdJob);

        var report = await Sweeper(env).SweepOnceAsync();

        Assert.True(report.Swept);
        Assert.Equal((2, 2, 0), (report.JobsRecovered, report.AttemptsRecovered, report.Faults));
        Assert.Equal("Ambiguous", await PhaseAsync(env, authorized.AttemptId));
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds WHERE attempt_id = @a;", ("@a", authorized.AttemptId)));
        Assert.Equal("ClosedUndelivered", await PhaseAsync(env, created.AttemptId));
    }

    // A live lease is left alone: the sweeper never takes over a running attempt.
    [Fact]
    public async Task ALiveLeaseIsNotSwept()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("sweep-live");
        var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
        await env.AuthorizeAsync(admit.AttemptId);

        var report = await Sweeper(env).SweepOnceAsync();

        Assert.Equal(0, report.JobsRecovered);
        Assert.Equal("DeliveryPossible", await PhaseAsync(env, admit.AttemptId));
    }

    // A job with no schedule and no client left is still found, from its attempt.
    [Fact]
    public async Task AJobWithNoScheduleOrClientIsStillRecovered()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("sweep-unscheduled");
        var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
        await env.AuthorizeAsync(admit.AttemptId);
        // The schedule is gone and the lease was released: no schedule and no client would ever revisit it.
        await env.ExecAsync("DELETE FROM job_schedules WHERE job_id = @j;", ("@j", job));
        await env.ExecAsync("UPDATE jobs SET lease_owner = NULL, dd_lease_expires_us = NULL WHERE id = @j;", ("@j", job));

        await Sweeper(env).SweepOnceAsync();

        Assert.Equal("Ambiguous", await PhaseAsync(env, admit.AttemptId));
    }

    // Record 42: "Jobless occurrence abandoned with no client: the sweeper holds it." Negative control: a sweeper
    // limited to scheduled jobs.
    [Fact]
    public async Task AnAbandonedJoblessOccurrenceIsHeld()
    {
        await using var env = await NewEnvironmentAsync();
        var admit = await JoblessAsync(env);
        await env.AuthorizeAsync(admit.AttemptId);
        await env.ExecAsync("UPDATE occurrences SET lease_expires_us = 1 WHERE occurrence_id = @o;", ("@o", admit.OccurrenceId));

        var report = await Sweeper(env).SweepOnceAsync();

        Assert.Equal(1, report.OccurrencesRecovered);
        Assert.Equal("Ambiguous", await PhaseAsync(env, admit.AttemptId));
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }

    // RET: a held attempt's producer set closes once its producer is retired and accounted, and not before.
    [Fact]
    public async Task AnOpenProducerSetClosesOnlyOnceEveryProducerIsRetired()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("sweep-ret");
        var (admit, grant, _) = await env.HeldAttemptAsync(job, await env.LeaseAsync(job));

        var before = await Sweeper(env).SweepOnceAsync();
        Assert.Equal(0, before.ProducerSetsClosed);
        Assert.Equal("0", await env.TextAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));

        Assert.Equal(DispatchOutcomeKind.Acknowledged, (await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "reaped")).Kind);
        await env.CompleteAccountingAsync(grant.ProducerId);
        var after = await Sweeper(env).SweepOnceAsync();

        Assert.Equal(1, after.ProducerSetsClosed);
        Assert.Equal("1", await env.TextAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
    }

    // The sweeper records no retirement of its own: R-b is not yet provable per executor.
    [Fact]
    public async Task TheSweeperNeverRetiresAProducer()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("sweep-no-retire");
        var (_, grant, _) = await env.HeldAttemptAsync(job, await env.LeaseAsync(job));

        await Sweeper(env).SweepOnceAsync();

        Assert.Equal("Active", await env.TextAsync("SELECT local_state FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
    }

    // A delivery claim left open past the abandonment age becomes Uncertain; it is never re-sent.
    [Fact]
    public async Task AnAbandonedNotificationClaimIsMarkedUncertain()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("sweep-notify");
        var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
        Assert.Equal(DispatchOutcomeKind.Acknowledged,
            (await env.Store.CloseUndeliveredAsync(admit.AttemptId, "LAUNCH_FAILED", retryable: false)).Kind);
        Assert.Equal(DispatchOutcomeKind.Acknowledged,
            (await env.Store.ClaimNotificationDeliveryAsync(admit.AttemptId, "n1", "ops@example.test", env.Node)).Kind);
        var ageUs = (long)DispatchRecoverySweeper.NotificationClaimAbandonedAfter.TotalMicroseconds;
        await env.ExecAsync("UPDATE notification_deliveries SET claimed_at_us = @t;", ("@t", await env.NowUsAsync() - ageUs / 2));

        Assert.Equal(0, (await Sweeper(env).SweepOnceAsync()).NotificationClaimsAbandoned);

        await env.ExecAsync("UPDATE notification_deliveries SET claimed_at_us = @t;", ("@t", await env.NowUsAsync() - ageUs - 1));
        Assert.Equal(1, (await Sweeper(env).SweepOnceAsync()).NotificationClaimsAbandoned);
        Assert.Equal("Uncertain", await env.TextAsync("SELECT state FROM notification_deliveries;"));
    }

    // Only one node sweeps: while another holds the maintenance lock, nothing is touched.
    [Fact]
    public async Task NothingIsSweptWhileAnotherNodeHoldsTheMaintenanceLock()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("sweep-locked");
        var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
        await env.AuthorizeAsync(admit.AttemptId);
        await ExpireJobLeaseAsync(env, job);
        Assert.True(await env.Legacy.TryAcquireLockAsync(DispatchRecoverySweeper.LockName, "node-b", TimeSpan.FromMinutes(5)));

        var report = await Sweeper(env).SweepOnceAsync();

        Assert.False(report.Swept);
        Assert.Equal("DeliveryPossible", await PhaseAsync(env, admit.AttemptId));
        Assert.Equal("node-b", await env.Legacy.GetLockHolderAsync(DispatchRecoverySweeper.LockName));
    }

    // The sweeper's owner is its own: it can never release the maintenance lock the scheduler holds on this node.
    [Fact]
    public async Task TheSweeperNeverReleasesTheSchedulersMaintenanceLock()
    {
        await using var env = await NewEnvironmentAsync();
        Assert.True(await env.Legacy.TryAcquireLockAsync(DispatchRecoverySweeper.LockName, "node-a", TimeSpan.FromMinutes(5)));

        var report = await Sweeper(env).SweepOnceAsync();

        Assert.False(report.Swept);
        Assert.Equal("node-a", await env.Legacy.GetLockHolderAsync(DispatchRecoverySweeper.LockName));
    }

    // After a sweep the lock is free for the next node.
    [Fact]
    public async Task ASweepReleasesTheMaintenanceLock()
    {
        await using var env = await NewEnvironmentAsync();

        Assert.True((await Sweeper(env).SweepOnceAsync()).Swept);

        Assert.Null(await env.Legacy.GetLockHolderAsync(DispatchRecoverySweeper.LockName));
    }
}

/// <summary>The sweeper on a real SQLite file (default lane; no Docker).</summary>
public sealed class SqliteDispatchRecoverySweeperTests : DispatchRecoverySweeperTests
{
    private protected override async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
            DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path));
    }
}

/// <summary>The sweeper on a real PostgreSQL server (Integration lane; Docker).</summary>
[Trait("Category", "Integration")]
public sealed class PostgresDispatchRecoverySweeperTests(PostgresDispatchFixture fixture)
    : DispatchRecoverySweeperTests, IClassFixture<PostgresDispatchFixture>
{
    private protected override async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new NpgsqlOrchestratorDialect(connectionString),
            DispatchStoreProvider.Postgres(connectionString), () =>
            {
                using var pooled = new Npgsql.NpgsqlConnection(connectionString);
                Npgsql.NpgsqlConnection.ClearPool(pooled);
                return Task.CompletedTask;
            });
    }
}
