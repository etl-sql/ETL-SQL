using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Tests.Orchestration.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>Reads that take an optional filter work without it. PostgreSQL does not accept an untyped null there.</summary>
public abstract class OptionalStoreFilterTests
{
    private protected abstract Task<DispatchTestEnvironment> NewEnvironmentAsync();

    [Fact]
    public async Task AReadWithoutItsOptionalFilter_ReturnsWhatIsThere()
    {
        await using var env = await NewEnvironmentAsync();
        var store = env.Legacy;
        await store.SaveLineageAsync(
            [new LineageEntry { TargetTable = "t", TargetColumn = "c", SourceTables = ["s"], Operation = "INSERT", SourceFile = "f.etlsql", Metadata = { ["k"] = "v" } }],
            "job", "main.etlsql", DateTime.UtcNow);
        var job = JobId.From(await env.CreateJobAsync("filters"));
        var started = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var running = new JobHistoryEntry(0, "filters", started, null, "RUNNING", null);

        var failures = new List<string>();
        async Task Check(string read, Func<Task<bool>> found)
        {
            try { if (!await found()) failures.Add(read + ": nothing"); }
            catch (Exception ex) { failures.Add(read + ": " + ex.Message.Split('\n')[0]); }
        }
        await Check("all lineage", async () => (await store.GetRecentLineageAsync()).Any());
        await Check("table", async () => (await store.GetHistoryForTableAsync("T")).Any());
        await Check("tables", async () => (await store.GetHistoryForTablesAsync(["T"])).Any());
        await Check("tag", async () => (await store.GetHistoryForTagAsync("k")).Any());
        await Check("job", async () => (await store.GetHistoryForJobAsync("JOB")).Any());
        await Check("source", async () => (await store.GetHistoryForSourceAsync("s")).Any());
        await Check("source file", async () => (await store.GetHistoryForSourceFileAsync("F.etlsql")).Any());
        await Check("missing metadata", async () => await store.GetMissingMetadataAsync(["owner"]) is not null);
        await Check("usage", async () => await store.GetTenantUsageAsync("tenant-one") is not null);
        await Check("column metrics", async () => await store.GetRecentColumnMetricsAsync(job, null, "c") is not null);
        // Importing the same unfinished run twice finds the first one.
        await Check("import", async () => await store.ImportJobHistoryAsync(running) == await store.ImportJobHistoryAsync(running));

        Assert.Empty(failures);
    }
}

public sealed class SqliteOptionalStoreFilterTests : OptionalStoreFilterTests
{
    private protected override Task<DispatchTestEnvironment> NewEnvironmentAsync() => DispatchTestBackend.NewEnvironmentAsync();
}

[Trait("Category", "Integration")]
[Collection(PostgresHostedRuns.Name)]
public sealed class PostgresOptionalStoreFilterTests(PostgresDispatchFixture postgres) : OptionalStoreFilterTests
{
    private protected override Task<DispatchTestEnvironment> NewEnvironmentAsync() => postgres.NewEnvironmentAsync();
}
