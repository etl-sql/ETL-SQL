using System;
using System.Collections.Generic;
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
/// The details of a run live in their own tables and go with the run: when its job, its history or its tenant is deleted.
/// The tables are read from the database, so a new one takes part without a change here (#166).
/// </summary>
public sealed class RunDetailCleanupTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"etlsql_run_detail_{Guid.NewGuid():N}.db");

    [Theory]
    [InlineData("job")]
    [InlineData("job version")]
    [InlineData("history")]
    [InlineData("tenant")]
    public async Task EveryDetailTable_LosesTheRowsOfTheDeletedRun_AndKeepsTheOthers(string deleted)
    {
        var store = NewStore();
        var alpha = TenantContext.FromVerifiedCredential("tenant-alpha");
        await store.ApplySharedTenantLifecycleAsync(alpha, Command("provision", SharedTenantLifecycleKind.Provision));
        await store.SaveJobAsync(Job("alpha-job", "tenant-alpha"));
        await store.SaveJobAsync(Job("beta-job", "tenant-beta"));
        var job = (await store.GetJobAsync("tenant-alpha", "alpha-job"))!;
        var gone = await store.LogJobStartAsync(job.Id);
        var kept = await store.LogJobStartAsync((await store.GetJobAsync("tenant-beta", "beta-job"))!.Id);
        await store.LogJobEndAsync(gone, "SUCCESS");
        await store.LogJobEndAsync(kept, "SUCCESS");
        var tables = await DetailTablesAsync();
        foreach (var table in tables)
        {
            await InsertAsync(table, gone, "tenant-alpha");
            await InsertAsync(table, kept, "tenant-beta");
        }

        switch (deleted)
        {
            case "job":
                await store.DeleteJobAsync(job.Id);
                break;
            case "job version":
                Assert.True(await store.TryDeleteJobAsync(job.Id, job.Version));
                break;
            case "tenant":
                await store.ApplySharedTenantLifecycleAsync(alpha, Command("delete", SharedTenantLifecycleKind.Delete));
                break;
            default:
                await QueryAsync($"UPDATE job_history SET start_time = '2001-01-01T00:00:00.0000000' WHERE id = {gone};");
                Assert.Equal(1, await store.PruneHistoryAsync(TimeSpan.FromDays(30)));
                break;
        }

        var left = new List<string>();
        foreach (var table in tables)
        {
            if (await CountAsync(table, gone) != 0) left.Add(table);
            Assert.Equal(1, await CountAsync(table, kept));
        }
        Assert.Empty(left);
    }

    /// <summary>The list that every deletion uses, including the retention of dispatched runs.</summary>
    [Fact]
    public async Task TheListOfDetailTables_IsComplete()
    {
        await NewStore().InitializeAsync();
        Assert.Equal((await DetailTablesAsync()).Order(), RunDetailTables.All.Order());
    }

    private RelationalJobHistoryStore NewStore() => new(new SqliteOrchestratorDialect($"Data Source={_path}"));

    /// <summary>Every table with the id of a run, except what the tenant used, which outlives the history of the run.</summary>
    private Task<List<string>> DetailTablesAsync() => QueryAsync(
        "SELECT m.name FROM sqlite_master m JOIN pragma_table_info(m.name) c " +
        "WHERE m.type = 'table' AND c.name = 'job_history_id' AND m.name <> 'tenant_usage_records'");

    /// <summary>One row with a value in every column that needs one.</summary>
    private async Task InsertAsync(string table, long run, string tenant)
    {
        var columns = await QueryAsync($"SELECT name FROM pragma_table_info('{table}') WHERE \"notnull\" = 1");
        var values = columns.Select(column => column switch
        {
            "job_history_id" => $"{run}",
            "tenant_id" => $"'{tenant}'",
            _ => "1"
        });
        await QueryAsync($"INSERT INTO {table} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", values)});");
    }

    private async Task<int> CountAsync(string table, long run) =>
        int.Parse((await QueryAsync($"SELECT COUNT(*) FROM {table} WHERE job_history_id = {run}"))[0]);

    private async Task<List<string>> QueryAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync()) values.Add($"{reader.GetValue(0)}");
        return values;
    }

    private static SharedTenantLifecycleCommand Command(string operation, SharedTenantLifecycleKind kind) => new(
        operation, kind, "platform-operator", "change-1", "release-2", 3, 2048, 4, DateTimeOffset.UtcNow);

    private static JobDefinition Job(string name, string tenant) => new(
        name, "RUN SCRIPT 'job.etlsql';", 1, "DAY", null, null, null, IsEnabled: true, TenantId: tenant);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_path)) File.Delete(_path);
    }
}
