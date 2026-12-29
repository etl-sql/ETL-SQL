using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// durable dispatch C1: the parent reads a job's committed state and its revision together, so a dispatch's
/// snapshot is exactly the state at its base revision, in canonical order, and never partial.
/// </summary>
public sealed class JobStateSnapshotTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"state_snapshot_{Guid.NewGuid():N}.db");
    private readonly SQLiteJobHistoryStore _store;

    public JobStateSnapshotTests() => _store = new SQLiteJobHistoryStore(_dbPath);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<JobId> JobAsync(string id)
    {
        await _store.InitializeAsync();
        await ExecuteAsync($"INSERT INTO jobs (id, name, script, interval, unit) VALUES ('{id}', 'job-{id}', 'SELECT 1;', 1, 'Hours');");
        return JobId.From(id);
    }

    [Fact]
    public async Task C1_TheSnapshotIsTheCommittedStateAtItsRevision()
    {
        var job = await JobAsync("j1");
        await _store.SetJobStateAsync(job, "watermark", "1");
        await _store.SetJobStateAsync(job, "watermark", "2");
        await _store.SetJobStateAsync(job, "cleared", null);

        var snapshot = await _store.ReadJobStateSnapshotAsync(job);

        Assert.NotNull(snapshot);
        Assert.Equal(3, snapshot.BaseRevision);
        Assert.Equal([new WorkerJobStateEntry("cleared", null), new WorkerJobStateEntry("watermark", "2")], snapshot.Entries);
    }

    [Fact]
    public async Task C1_AJobWithNoStateHasAnEmptySnapshotAtRevisionZero()
    {
        var snapshot = await _store.ReadJobStateSnapshotAsync(await JobAsync("j1"));

        Assert.NotNull(snapshot);
        Assert.Equal(0, snapshot.BaseRevision);
        Assert.Empty(snapshot.Entries);
    }

    [Fact]
    public async Task C1_AMissingJobHasNoSnapshot()
    {
        await _store.InitializeAsync();
        Assert.Null(await _store.ReadJobStateSnapshotAsync(JobId.From("absent")));
    }

    [Fact]
    public async Task C1_AnotherJobsStateIsNeverIncluded()
    {
        var one = await JobAsync("j1");
        var two = await JobAsync("j2");
        await _store.SetJobStateAsync(one, "k", "one");
        await _store.SetJobStateAsync(two, "k", "two");
        await _store.SetJobStateAsync(two, "only-two", "x");

        var snapshot = await _store.ReadJobStateSnapshotAsync(one);

        Assert.Equal(1, snapshot!.BaseRevision);
        Assert.Equal([new WorkerJobStateEntry("k", "one")], snapshot.Entries);
    }

    [Fact]
    public async Task C1_TheOrderIsOrdinalNotTheStoresCollation()
    {
        // SQLite orders by UTF-8 bytes (U+FF21 before U+1F600); ordinal UTF-16 order puts the surrogate pair first.
        var job = await JobAsync("j1");
        await _store.SetJobStateAsync(job, "\uFF21", "fullwidth");
        await _store.SetJobStateAsync(job, "\U0001F600", "emoji");
        await _store.SetJobStateAsync(job, "a", "lower");
        await _store.SetJobStateAsync(job, "B", "upper");

        var keys = (await _store.ReadJobStateSnapshotAsync(job))!.Entries.Select(e => e.Key).ToList();

        Assert.Equal(["B", "a", "\U0001F600", "\uFF21"], keys);
    }

    [Fact]
    public async Task C1_StateBeyondAnAssignmentsBoundsRefusesTheWholeSnapshot()
    {
        var bytes = await JobAsync("j-bytes");
        var half = new string('v', (int)(WorkerJobState.MaximumBytes / 2));
        await _store.SetJobStateAsync(bytes, "a", half);
        await _store.SetJobStateAsync(bytes, "b", half);
        await Assert.ThrowsAsync<JobStateSnapshotTooLargeException>(() => _store.ReadJobStateSnapshotAsync(bytes));

        var count = await JobAsync("j-count");
        await ExecuteAsync(
            "WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < " + WorkerJobState.MaximumEntries + ") " +
            "INSERT INTO job_state (job_id, state_key, state_value, updated_at) SELECT 'j-count', printf('k%05d', i), 'v', '2026-12-16' FROM n;");
        await Assert.ThrowsAsync<JobStateSnapshotTooLargeException>(() => _store.ReadJobStateSnapshotAsync(count));

        var key = await JobAsync("j-key");
        await _store.SetJobStateAsync(key, new string('k', WorkerJobState.MaximumKeyLength + 1), "v");
        await Assert.ThrowsAsync<JobStateSnapshotTooLargeException>(() => _store.ReadJobStateSnapshotAsync(key));
    }

    [Fact]
    public async Task C1_StateAtTheBoundsIsCarriedWhole()
    {
        var job = await JobAsync("j1");
        await ExecuteAsync(
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < " + WorkerJobState.MaximumEntries + ") " +
            "INSERT INTO job_state (job_id, state_key, state_value, updated_at) SELECT 'j1', printf('k%05d', i), 'v', '2026-12-16' FROM n;");

        var snapshot = await _store.ReadJobStateSnapshotAsync(job);

        Assert.Equal(WorkerJobState.MaximumEntries, snapshot!.Entries.Count);
    }

    [Fact]
    public async Task C1_ASnapshotTakenDuringWritesIsConsistentWithItsRevision()
    {
        // Every write sets "n" to its own sequence number, so at revision r the state must read n = r.
        var job = await JobAsync("j1");
        var writer = Task.Run(async () =>
        {
            for (var i = 1; i <= 200; i++)
                await _store.SetJobStateAsync(job, "n", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });

        var observed = 0;
        while (!writer.IsCompleted || observed == 0)
        {
            var snapshot = await _store.ReadJobStateSnapshotAsync(job);
            var n = snapshot!.Entries.SingleOrDefault(e => e.Key == "n")?.Value;
            Assert.Equal(snapshot.BaseRevision == 0 ? null : snapshot.BaseRevision.ToString(System.Globalization.CultureInfo.InvariantCulture), n);
            observed++;
        }
        await writer;
        Assert.Equal(200, (await _store.ReadJobStateSnapshotAsync(job))!.BaseRevision);
    }
}
