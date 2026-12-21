using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// durable dispatch C0: every job carries a job-state revision, existing stores gain it, and a cancel request
/// for a run that has not ended outlives the retention that prunes stale requests.
/// </summary>
public sealed class JobStateRevisionSchemaTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"state_revision_{Guid.NewGuid():N}.db");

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

    private async Task<bool> HasStateRevisionAsync() =>
        Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM pragma_table_info('jobs') WHERE name = 'state_revision';")) == 1;

    [Fact]
    public async Task C0_ANewStoreStartsEveryJobAtRevisionZero()
    {
        var store = new SQLiteJobHistoryStore(_dbPath);
        await store.InitializeAsync();
        Assert.True(await HasStateRevisionAsync());

        await ScalarAsync("INSERT INTO jobs (id, name, script, interval, unit) VALUES ('j1', 'job', 'SELECT 1;', 1, 'Hours');");

        Assert.Equal(0L, Convert.ToInt64(await ScalarAsync("SELECT state_revision FROM jobs WHERE id = 'j1';")));
    }

    [Fact]
    public async Task C0_AnExistingStoreGainsTheRevisionAndKeepsItsJobs()
    {
        var store = new SQLiteJobHistoryStore(_dbPath);
        await store.InitializeAsync();
        await ScalarAsync("INSERT INTO jobs (id, name, script, interval, unit) VALUES ('j1', 'legacy', 'SELECT 1;', 1, 'Hours');");
        await ScalarAsync("ALTER TABLE jobs DROP COLUMN state_revision;");
        Assert.False(await HasStateRevisionAsync());
        SqliteConnection.ClearAllPools();

        var reopened = new SQLiteJobHistoryStore(_dbPath);
        await reopened.InitializeAsync();

        Assert.True(await HasStateRevisionAsync());
        Assert.Equal(0L, Convert.ToInt64(await ScalarAsync("SELECT state_revision FROM jobs WHERE id = 'j1';")));
        Assert.Equal("legacy", await ScalarAsync("SELECT name FROM jobs WHERE id = 'j1';"));
    }

    [Fact]
    public async Task C0_AStaleCancelIsPrunedOnlyOnceItsRunHasEnded()
    {
        var store = new SQLiteJobHistoryStore(_dbPath);
        await store.InitializeAsync();
        var running = await store.LogJobStartAsync("running_job");
        var ended = await store.LogJobStartAsync("ended_job");
        await store.LogJobEndAsync(ended, "SUCCESS");
        var stale = DateTime.UtcNow.AddDays(-2).ToString("O");
        foreach (var id in new[] { running, ended })
            await ScalarAsync($"INSERT INTO job_run_cancel_requests (history_id, requested_by, requested_at) VALUES ({id}, 'op', '{stale}');");

        // Any new request prunes stale ones.
        var trigger = await store.LogJobStartAsync("trigger_job");
        await store.RequestRunCancelAsync(trigger, "op");

        var requested = await store.GetRequestedRunCancelsAsync(new[] { running, ended, trigger });
        Assert.Equal(new[] { running, trigger }.OrderBy(x => x), requested.OrderBy(x => x));
    }
}
