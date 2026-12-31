using ETL_SQL.Core.Data;
using ETL_SQL.Core.Quality;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Portal.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ETL_SQL.Portal.Tests;

public class BundleQualityCoverageTests
{
    [Fact]
    public async Task SharedCoverageUsesOnlyTenantBundleStore()
    {
        var config = new PortalConfig { SharedTenancy = new SharedTenancyConfig { Enabled = true } };
        var tenant = ETL_SQL.Core.Multitenancy.TenantContext.FromVerifiedCredential("tenant-alpha");
        var scoped = new Mock<ITenantBundleStore>(MockBehavior.Strict);
        var global = new Mock<IBundleStore>(MockBehavior.Strict);
        scoped.Setup(s => s.GetFileAsync(tenant, "clinic", 3, "main.etlsql")).ReturnsAsync((BundleFileInfo?)null);
        var inspection = new ReportScriptInspectionService(config,
            NullLogger<ReportScriptInspectionService>.Instance, null!, null!, new DatasetTenantScope(config, tenant),
            global.Object, scoped.Object);
        Assert.Empty(await inspection.ReadJobLineageAsync("RUN SCRIPT 'orch://clinic@3/main.etlsql';"));
        scoped.VerifyAll();
        global.VerifyNoOtherCalls();
    }

    /// <summary>
    /// A paired Orchestrator saves a bundle under the host's tenant; one published without a Portal
    /// has none. Coverage finds both, and the tenant's own bundle wins over an untenanted namesake.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task HostCoverageReadsTheBundleTheJobRuns(bool withTenant, bool withoutTenant)
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql-bundle-coverage-{Guid.NewGuid():N}.db");
        try
        {
            var store = new SQLiteJobHistoryStore(path);
            var config = new PortalConfig();
            var scope = new DatasetTenantScope(config);
            if (withTenant) await store.PublishBundleAsync(scope.Context, Publish("Id"), BundlePublishAuthority.Unchecked);
            if (withoutTenant) await store.PublishBundleAsync(Publish("Other"), BundlePublishAuthority.Unchecked);

            var inspection = new ReportScriptInspectionService(config,
                NullLogger<ReportScriptInspectionService>.Instance, null!, null!, scope, store, store);
            var lineage = await inspection.ReadJobLineageAsync("RUN SCRIPT 'orch://clinic@1/main.etlsql';");

            var ruled = Assert.Single(lineage, row => ColumnRuleParser.HasRuleTags(row.Tags));
            Assert.Equal(withTenant ? "Id" : "Other", ruled.TargetColumn);
        }
        finally
        {
            using (var connection = new SqliteConnection($"Data Source={path}")) SqliteConnection.ClearPool(connection);
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }

        static BundlePublishRequest Publish(string column)
        {
            var sql = $"SELECT {column} EXPECT NOT NULL ON FAILURE WARN INTO #clean FROM #visits;";
            return new BundlePublishRequest("clinic", "main.etlsql",
                [new BundlePublishFile("main.etlsql", sql, "hash", sql.Length, "text/plain")], [], "hash",
                "NONE", null, "tester", null);
        }
    }

    [Theory]
    [InlineData("RUN SCRIPT 'orch://clinic@3/main.etlsql';")]
    [InlineData("orch://clinic@3/main.etlsql")]
    public async Task ReadsRulesFromPinnedFile(string script)
    {
        var store = new Mock<IBundleStore>(MockBehavior.Strict);
        const string sql = "SELECT Id EXPECT NOT NULL ON FAILURE WARN INTO #clean FROM #visits;";
        store.Setup(s => s.GetFileAsync("clinic", 3, "main.etlsql"))
            .ReturnsAsync(new BundleFileInfo("clinic", 3, "main.etlsql", sql, "hash", sql.Length, "text/plain"));
        var inspection = new ReportScriptInspectionService(new PortalConfig(),
            NullLogger<ReportScriptInspectionService>.Instance, null!, null!, bundles: store.Object);
        var lineage = await inspection.ReadJobLineageAsync(script);
        Assert.Contains(lineage, row => ColumnRuleParser.HasRuleTags(row.Tags));
        store.VerifyAll();
    }
}
