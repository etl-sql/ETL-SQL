using ETL_SQL.Core.Data;
using ETL_SQL.Core.Quality;
using ETL_SQL.Portal.Services;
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
