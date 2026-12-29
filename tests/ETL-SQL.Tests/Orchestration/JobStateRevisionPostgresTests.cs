using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Storage;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// durable dispatch C4 and C1 on PostgreSQL (Testcontainers, Docker-backed): both state writers advance the job's revision, and a
/// dispatch snapshot is the committed state at its revision, in ordinal order whatever the database's collation.
/// </summary>
[Trait("Category", "Integration")]
public sealed class JobStateRevisionPostgresTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:16-alpine").Build();

    public Task InitializeAsync() => _pg.StartAsync();

    public Task DisposeAsync() => _pg.DisposeAsync().AsTask();

    private RelationalJobHistoryStore NewStore() => new(new NpgsqlOrchestratorDialect(_pg.GetConnectionString()));

    private static JobDefinition Job(string name) => new(name, "RUN SCRIPT 'x.etlsql';", 1, "DAY", "06:00", null, null, true);

    private async Task<long> RevisionAsync(JobId job)
    {
        await using var connection = new NpgsqlConnection(_pg.GetConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT state_revision FROM jobs WHERE id = @id";
        command.Parameters.AddWithValue("id", job.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task C4_BothWritersAdvanceTheRevisionOnPostgres()
    {
        var store = NewStore();
        await store.InitializeAsync();
        await store.SaveJobAsync(Job("same-name") with { TenantId = "tenant-a" });
        await store.SaveJobAsync(Job("same-name") with { TenantId = "tenant-b" });
        var alpha = (await store.GetJobAsync("tenant-a", "same-name"))!.Id;
        var beta = (await store.GetJobAsync("tenant-b", "same-name"))!.Id;

        await store.SetJobStateAsync(alpha, "watermark", "1");
        await store.SetJobStateAsync(alpha, "watermark", null);
        var evidence = (ITenantJobEvidenceStore)store;
        await evidence.SetJobStateAsync(TenantContext.FromVerifiedCredential("tenant-a"), "same-name", "dq", "x");
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            evidence.SetJobStateAsync(TenantContext.FromVerifiedCredential("tenant-a"), "absent", "dq", "x"));

        Assert.Equal(3, await RevisionAsync(alpha));
        Assert.Equal(0, await RevisionAsync(beta));
    }

    [Fact]
    public async Task C1_TheSnapshotIsTheCommittedStateAtItsRevisionInOrdinalOrderOnPostgres()
    {
        var store = NewStore();
        await store.InitializeAsync();
        await store.SaveJobAsync(Job("snap"));
        await store.SaveJobAsync(Job("other"));
        var job = (await store.GetJobAsync("snap"))!.Id;
        var other = (await store.GetJobAsync("other"))!.Id;
        await store.SetJobStateAsync(job, "a", "lower");
        await store.SetJobStateAsync(job, "B", "upper");
        await store.SetJobStateAsync(job, "\U0001F600", "emoji");
        await store.SetJobStateAsync(job, "\uFF21", "fullwidth");
        await store.SetJobStateAsync(job, "cleared", null);
        await store.SetJobStateAsync(other, "a", "not mine");

        var snapshot = await store.ReadJobStateSnapshotAsync(job);

        Assert.Equal(5, snapshot!.BaseRevision);
        Assert.Equal(["B", "a", "cleared", "\U0001F600", "\uFF21"], snapshot.Entries.Select(e => e.Key));
        Assert.Equal("lower", snapshot.Entries.Single(e => e.Key == "a").Value);
        Assert.Null(snapshot.Entries.Single(e => e.Key == "cleared").Value);
        Assert.Null(await store.ReadJobStateSnapshotAsync(JobId.From("absent")));
    }

    [Fact]
    public async Task C1_ASnapshotTakenDuringWritesIsConsistentWithItsRevisionOnPostgres()
    {
        var store = NewStore();
        await store.InitializeAsync();
        await store.SaveJobAsync(Job("busy"));
        var job = (await store.GetJobAsync("busy"))!.Id;
        var writer = Task.Run(async () =>
        {
            for (var i = 1; i <= 100; i++)
                await store.SetJobStateAsync(job, "n", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });

        var observed = 0;
        while (!writer.IsCompleted || observed == 0)
        {
            var snapshot = (await store.ReadJobStateSnapshotAsync(job))!;
            var n = snapshot.Entries.SingleOrDefault(e => e.Key == "n")?.Value;
            Assert.Equal(snapshot.BaseRevision == 0 ? null : snapshot.BaseRevision.ToString(System.Globalization.CultureInfo.InvariantCulture), n);
            observed++;
        }
        await writer;
        Assert.Equal(100, (await store.ReadJobStateSnapshotAsync(job))!.BaseRevision);
    }

    [Fact]
    public async Task C1_StateBeyondAnAssignmentsBoundsRefusesTheWholeSnapshotOnPostgres()
    {
        var store = NewStore();
        await store.InitializeAsync();
        await store.SaveJobAsync(Job("big"));
        var job = (await store.GetJobAsync("big"))!.Id;
        var half = new string('v', (int)(WorkerJobState.MaximumBytes / 2));
        await store.SetJobStateAsync(job, "a", half);
        await store.SetJobStateAsync(job, "b", half);

        await Assert.ThrowsAsync<JobStateSnapshotTooLargeException>(() => store.ReadJobStateSnapshotAsync(job));
    }
}
