using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Engine.Jobs;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>Lineage saved and read by a hosted worker, over the real channel to the real parent operations and store.</summary>
public class LineageServiceOperationTests
{
    private const string Mine = "tenant-one";
    private const string Theirs = "tenant-two";
    private static readonly ServedRun Run = new("nightly", "jobs/nightly.etlsql");

    private static ExecutionIdentity Identity(string? tenant) =>
        new() { EffectiveUser = "user:alice", RealUser = "user:alice", TenantId = tenant, IsAdmin = false };

    private static Task<ServiceOperationSessionTests.Rig> StartAsync(ExecutionIdentity? identity, string? tenant = Mine) =>
        ServiceOperationSessionTests.Rig.StartAsync(null, tenant, env => LineageServiceOperations.For(env.Legacy, identity, Run));

    private static WorkerLineageCatalog Catalog(ServiceOperationSessionTests.Rig rig) => new(new WorkerParentChannel { Client = rig.Client });

    private static TenantContext Tenant(string name) => TenantContext.FromVerifiedCredential(name);

    private static LineageEntry Entry(string table, string? expression = null) => new(table, "INSERT")
    {
        TargetColumn = "c",
        SourceTables = ["src.a", "src.b"],
        SourceColumns = ["x"],
        Metadata = { ["owner"] = "team" },
        SourceFile = "jobs/nightly.etlsql",
        Line = 7,
        TransformationKind = TransformationKind.Cast,
        TransformationExpression = expression ?? "CAST(x AS INT)",
        FunctionsApplied = ["CAST"],
        DerivedFromDescriptions = "a \"quoted\" \u20ac text",
    };

    /// <summary>Everything but the id and time, which the two saves cannot share.</summary>
    private static string Text(IEnumerable<LineageHistoryEntry> rows) =>
        JsonSerializer.Serialize(rows.Select(r => r with { Id = 0, RunAt = default, TenantId = "" }));

    [Fact]
    public async Task SavedLineage_IsTheSameAsADirectSave()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await Catalog(rig).SaveLineageAsync([Entry("dbo.t"), new LineageEntry("dbo.u", "SELECT")], "ignored", "ignored", default);
        await rig.Env.Legacy.SaveLineageAsync(Tenant(Theirs), [Entry("dbo.t"), new LineageEntry("dbo.u", "SELECT")],
            Run.JobName, Run.ScriptPath, DateTime.UtcNow);
        var mine = (await rig.Env.Legacy.GetRecentLineageAsync(Tenant(Mine))).ToList();
        Assert.Equal(2, mine.Count);
        Assert.Equal(Text(await rig.Env.Legacy.GetRecentLineageAsync(Tenant(Theirs))), Text(mine));
    }

    /// <summary>A run cannot file lineage under another job, script or time than its own.</summary>
    [Fact]
    public async Task TheParent_DecidesWhatLineageIsFiledUnder()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var before = DateTime.UtcNow;
        await Catalog(rig).SaveLineageAsync([Entry("dbo.t")], "payroll", "jobs/payroll.etlsql", new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var row = Assert.Single(await rig.Env.Legacy.GetRecentLineageAsync(Tenant(Mine)));
        Assert.Equal((Run.JobName, Run.ScriptPath), (row.JobName, row.ScriptPath));
        Assert.InRange(row.RunAt.ToUniversalTime(), before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task MuchLineage_IsSavedInPartsWithOneTime()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var entries = Enumerable.Range(0, 40).Select(i => Entry($"t{i:D2}", new string('x', 20_000))).ToList();
        await Catalog(rig).SaveLineageAsync(entries, null, null, default);
        Assert.True(await rig.RowsAsync() > 1);
        var rows = (await rig.Env.Legacy.GetRecentLineageAsync(Tenant(Mine))).ToList();
        Assert.Equal(entries.Select(e => e.TargetTable), rows.Select(r => r.TargetTable).Order());
        Assert.Single(rows.Select(r => r.RunAt).Distinct());
        // And read back, which also takes more than one answer.
        Assert.Equal(Text(rows), Text(await Catalog(rig).GetRecentLineageAsync()));
    }

    [Fact]
    public async Task ARowTooLargeToSend_IsRefusedByName()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => Catalog(rig).SaveLineageAsync(
            [Entry("dbo.big", new string('x', LineageServiceContract.MaximumSavedRowBytes))], null, null, default));
        Assert.Contains("dbo.big", error.Message);
        Assert.Equal(0, await rig.RowsAsync());
    }

    /// <summary>The largest row a save accepts does fit in a request.</summary>
    [Fact]
    public async Task TheLargestRow_Arrives()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await Catalog(rig).SaveLineageAsync([Entry("dbo.t"), Entry("dbo.big", new string('x', LineageServiceContract.MaximumSavedRowBytes - 1000))],
            null, null, default);
        Assert.Equal(2, (await Catalog(rig).GetRecentLineageAsync()).Count());
    }

    [Fact]
    public async Task EveryRead_IsOfTheRunsOwnTenant()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var store = rig.Env.Legacy;
        foreach (var tenant in new[] { Mine, Theirs })
            await store.SaveLineageAsync(Tenant(tenant), [Entry("dbo.t")], "shared", "s", DateTime.UtcNow);
        await store.SaveLineageAsync([Entry("dbo.t")], "shared", "s", DateTime.UtcNow);
        var catalog = Catalog(rig);
        Assert.Equal(Mine, Assert.Single(await catalog.GetHistoryForTableAsync("dbo.t")).TenantId);
        Assert.Equal(Mine, Assert.Single(await catalog.GetHistoryForTagAsync("owner", "team")).TenantId);
        Assert.Equal(Mine, Assert.Single(await catalog.GetHistoryForTagAsync("owner")).TenantId);
        Assert.Equal(Mine, Assert.Single(await catalog.GetHistoryForJobAsync("shared")).TenantId);
        Assert.Equal(Mine, Assert.Single(await catalog.GetRecentLineageAsync()).TenantId);
        Assert.Single(await catalog.GetMissingMetadataAsync(["steward"]));
        Assert.Empty(await catalog.GetHistoryForTagAsync("owner", "nobody"));
    }

    /// <summary>The store's untenanted reads return every tenant's rows, so a run without a tenant must not use them.</summary>
    [Fact]
    public async Task ARunWithoutATenant_SeesOnlyTheHostsOwnLineage()
    {
        await using var rig = await StartAsync(Identity(null), tenant: null);
        await rig.Env.Legacy.SaveLineageAsync(Tenant(Theirs), [Entry("dbo.t")], "j", "s", DateTime.UtcNow);
        var catalog = Catalog(rig);
        await catalog.SaveLineageAsync([Entry("dbo.t")], null, null, default);
        Assert.Equal("portal-host", Assert.Single(await catalog.GetRecentLineageAsync()).TenantId);
        Assert.Equal("portal-host", Assert.Single(await catalog.GetHistoryForTableAsync("dbo.t")).TenantId);
        Assert.Single(await catalog.GetMissingMetadataAsync(["steward"]));
    }

    /// <summary>Rows saved between two answers of one read do not repeat or hide any.</summary>
    [Fact]
    public async Task ALongRead_IsOfOneMoment()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var large = new string('x', 300_000);
        for (var i = 0; i < 3; i++)
            await rig.Env.Legacy.SaveLineageAsync(Tenant(Mine), [Entry($"t{i}", large)], "j", "s", DateTime.UtcNow.AddMinutes(i));
        var seen = new List<string>();
        while (true)
        {
            var reply = await rig.Client.CallAsync(LineageServiceContract.Recent,
                WorkerServiceJson.Write(new LineageReadRequest(null, null, null, 100, seen.Count)));
            var page = WorkerServiceJson.Read<WorkerServicePage<LineageHistoryEntry>>(reply.Result!.Value)!;
            seen.AddRange(page.Rows.Select(r => r.TargetTable));
            if (!page.More) break;
            await rig.Env.Legacy.SaveLineageAsync(Tenant(Mine), [Entry("new")], "j", "s", DateTime.UtcNow.AddHours(1));
        }
        Assert.Equal(["t2", "t1", "t0"], seen);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(LineageServiceContract.MaximumRows + 1)]
    public async Task ALimitOutsideTheRange_IsRefusedNotCut(int limit)
    {
        await using var rig = await StartAsync(Identity(Mine));
        Assert.Contains("10000", (await Assert.ThrowsAnyAsync<ExecutionException>(() => Catalog(rig).GetHistoryForTableAsync("t", limit))).Message);
        var reply = await rig.CallAsync(LineageServiceContract.ForTable, $$"""{"name":"t","value":null,"requiredTags":null,"limit":{{limit}},"skip":0}""");
        Assert.Equal((WorkerServiceStatus.Failed, LineageServiceContract.RequestInvalid), (reply.Status, reply.Code));
    }

    [Theory]
    [InlineData(LineageServiceContract.Save, """{"rows":[],"jobName":"payroll"}""")]
    [InlineData(LineageServiceContract.Save, """{"rows":[]}""")]
    [InlineData(LineageServiceContract.Save, """{"rows":[null]}""")]
    [InlineData(LineageServiceContract.ForTable, """{"name":null,"value":null,"requiredTags":null,"limit":1,"skip":0}""")]
    [InlineData(LineageServiceContract.ForTable, """{"name":"t","value":"v","requiredTags":null,"limit":1,"skip":0}""")]
    [InlineData(LineageServiceContract.ForTable, """{"name":"t","value":null,"requiredTags":null,"limit":1,"skip":1}""")]
    [InlineData(LineageServiceContract.Recent, """{"name":"t","value":null,"requiredTags":null,"limit":1,"skip":0}""")]
    [InlineData(LineageServiceContract.MissingMetadata, """{"name":null,"value":null,"requiredTags":null,"limit":1,"skip":0}""")]
    [InlineData(LineageServiceContract.MissingMetadata, """{"name":null,"value":null,"requiredTags":[null],"limit":1,"skip":0}""")]
    public async Task ARequestThatIsNotExactlyOne_IsRefused(string operation, string arguments)
    {
        await using var rig = await StartAsync(Identity(Mine));
        var reply = await rig.CallAsync(operation, arguments);
        Assert.Equal((WorkerServiceStatus.Failed, LineageServiceContract.RequestInvalid), (reply.Status, reply.Code));
    }

    [Theory]
    [InlineData(false, "SERVICE_IDENTITY_REQUIRED")]
    [InlineData(true, "SERVICE_IDENTITY_MISMATCH")]
    public async Task ARunWithoutAnIdentityOfItsOwnTenant_GetsNothing(bool hasIdentity, string code)
    {
        await using var rig = await StartAsync(hasIdentity ? Identity(Theirs) : null);
        Assert.Contains(code, (await Assert.ThrowsAnyAsync<ExecutionException>(() => Catalog(rig).GetRecentLineageAsync())).Message);
        Assert.Contains(code, (await Assert.ThrowsAnyAsync<ExecutionException>(() =>
            Catalog(rig).SaveLineageAsync([Entry("t")], null, null, default))).Message);
        Assert.Empty(await rig.Env.Legacy.GetRecentLineageAsync());
    }
}
