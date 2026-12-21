using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// durable dispatch C4: every direct writer of a job's state advances the job's state revision in the same
/// transaction, a refused write advances nothing, and host-scoped state is not a job's state.
/// </summary>
public sealed class JobStateRevisionWriterTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"state_writers_{Guid.NewGuid():N}.db");
    private readonly SQLiteJobHistoryStore _store;

    public JobStateRevisionWriterTests() => _store = new SQLiteJobHistoryStore(_dbPath);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private async Task<JobId> JobAsync(string id, string tenant, string name)
    {
        await _store.InitializeAsync();
        await ScalarAsync($"INSERT INTO jobs (id, name, script, interval, unit, tenant_id) VALUES ('{id}', '{name}', 'SELECT 1;', 1, 'Hours', '{tenant}');");
        return JobId.From(id);
    }

    private async Task<long> RevisionAsync(string id) =>
        Convert.ToInt64(await ScalarAsync($"SELECT state_revision FROM jobs WHERE id = '{id}';"));

    [Fact]
    public async Task C4_AJobStateWriteAdvancesTheRevisionOncePerWrite()
    {
        var job = await JobAsync("j1", "tenant-one", "job");

        await _store.SetJobStateAsync(job, "watermark", "1");
        await _store.SetJobStateAsync(job, "watermark", "2");
        await _store.SetJobStateAsync(job, "other", null);

        Assert.Equal(3, await RevisionAsync("j1"));
        Assert.Equal("2", await _store.GetJobStateAsync(job, "watermark"));
    }

    [Fact]
    public async Task C4_ATenantBoundWriteAdvancesOnlyItsOwnJob()
    {
        await JobAsync("a1", "tenant-a", "shared-name");
        await JobAsync("b1", "tenant-b", "shared-name");

        await _store.SetJobStateAsync(TenantContext.FromVerifiedCredential("tenant-a"), "SHARED-NAME", "k", "v");

        Assert.Equal(1, await RevisionAsync("a1"));
        Assert.Equal(0, await RevisionAsync("b1"));
    }

    [Fact]
    public async Task C4_ARefusedTenantWriteAdvancesNothing()
    {
        await JobAsync("a1", "tenant-a", "job");

        await Assert.ThrowsAsync<System.Collections.Generic.KeyNotFoundException>(() =>
            _store.SetJobStateAsync(TenantContext.FromVerifiedCredential("tenant-b"), "job", "k", "v"));

        Assert.Equal(0, await RevisionAsync("a1"));
        Assert.Equal(0L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM job_state;")));
    }

    [Fact]
    public async Task C4_HostStateIsNotAJobsState()
    {
        await JobAsync("j1", "tenant-one", "job");

        await _store.SetHostStateAsync("scheduler", "k", "v");

        Assert.Equal(0, await RevisionAsync("j1"));
        Assert.Equal("v", await _store.GetHostStateAsync("scheduler", "k"));
    }

    // Overlapping writers: every write is counted, none lost.
    [Fact]
    public async Task C4_ConcurrentWritersAreEachCounted()
    {
        var job = await JobAsync("j1", "tenant-one", "job");

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => i % 2 == 0
            ? _store.SetJobStateAsync(job, $"k{i}", "v")
            : _store.SetJobStateAsync(TenantContext.FromVerifiedCredential("tenant-one"), "job", $"k{i}", "v")));

        Assert.Equal(20, await RevisionAsync("j1"));
    }
}
