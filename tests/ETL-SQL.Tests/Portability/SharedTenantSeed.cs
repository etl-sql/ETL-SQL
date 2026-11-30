using System.Security.Cryptography;
using System.Text;
using ETL_SQL.App.Portability;
using ETL_SQL.Core.Data;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;

namespace ETL_SQL.Tests.Portability;

/// <summary>
/// The two-tenant Shared source the SA06 transition fixtures share (SA09, SA11): one Portal and one
/// Orchestrator store, each tenant seeded with rows carrying its own marker string.
/// </summary>
internal static class SharedTenantSeed
{
    public static async Task SeedPortalTenantAsync(PortalDbContext db, string tenant, int userId, int groupId,
        int folderId, string marker)
    {
        db.AddRange(
            new PortalUser
            {
                Id = userId,
                TenantId = tenant,
                UserName = $"{marker}-user",
                NormalizedUserName = $"{marker}-user".ToUpperInvariant(),
                Email = $"{marker}@example.test"
            },
            new Group { Id = groupId, TenantId = tenant, Name = $"{marker}-group" },
            new Folder { Id = folderId, TenantId = tenant, Name = $"{marker}-folder", Path = $"/{marker}-folder", OwnerId = userId },
            new UserGroup { TenantId = tenant, UserId = userId, GroupId = groupId },
            new FolderAcl { FolderId = folderId, GroupId = groupId, Permission = FolderPermission.Manage },
            new Report
            {
                TenantId = tenant,
                FolderId = folderId,
                Name = $"{marker}-report",
                ScriptPath = $"{marker}/report.rptsql",
                ScriptLastModified = DateTime.UtcNow,
                CreatedBy = userId
            },
            new PortalSharedConnection
            {
                TenantId = tenant,
                Alias = marker.Replace('-', '_') + "_connection",
                ConnectorType = "MSSQL",
                OptionsJson = "{}"
            });
        await db.SaveChangesAsync();
    }

    public static async Task SeedOrchestratorTenantAsync(SQLiteJobHistoryStore store, string tenant, string marker)
    {
        await store.SaveJobAsync(new JobDefinition(
            $"{marker}-load", $"RUN SCRIPT 'pipelines/{marker}.etlsql';", 1, "HOUR", null, null, null,
            CreatedBy: $"{marker}@example.test", TenantId: tenant));
        await store.SaveScheduleAsync(new ScheduleDefinition(
            $"{marker}-nightly", "0 2 * * *", "UTC", CreatedBy: $"{marker}@example.test", TenantId: tenant));
        await store.SaveNotificationAsync(new NotificationDefinition(
            $"{marker}-alert", "SHARED:mail", "ops@example.test",
            Options: $"{{\"password\":\"SECRET:{marker}-smtp\"}}", CreatedBy: $"{marker}@example.test", TenantId: tenant));
    }

    public static async Task<(string TenantPub, string TenantPriv, string OperatorPub, string OperatorPriv)> KeysAsync(
        string root)
    {
        var keys = Path.Combine(root, "keys");
        Directory.CreateDirectory(keys);
        var tenantPub = Path.Combine(keys, "tenant-public.asc");
        var tenantPriv = Path.Combine(keys, "tenant-private.asc");
        var operatorPub = Path.Combine(keys, "operator-public.asc");
        var operatorPriv = Path.Combine(keys, "operator-private.asc");
        using var pgp = new PgpCore.PGP();
        await pgp.GenerateKeyAsync(new FileInfo(tenantPub), new FileInfo(tenantPriv), "tenant@example.test", string.Empty, 1024);
        await pgp.GenerateKeyAsync(new FileInfo(operatorPub), new FileInfo(operatorPriv), "operator@example.test", string.Empty, 1024);
        return (tenantPub, tenantPriv, operatorPub, operatorPriv);
    }

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>Hands the composer the Portal's real tenant-scoped export.</summary>
    public sealed class ExportedPortal(ConfigurationExportService.ExportResult export, string tenant)
        : IPortalConfigurationSource
    {
        public Task<PortalConfigurationPlan> GetPlanAsync(CancellationToken ct) =>
            Task.FromResult(new PortalConfigurationPlan(
                "plan-" + Hash(Encoding.UTF8.GetBytes(export.Script)),
                export.RequiredSecrets,
                export.Skipped,
                [.. export.ContentManifest.Select(i => new PortalContentManifestItem(i.Kind, i.Logical, i.Source, i.Action))],
                tenant));

        public Task<string> GetScriptAsync(string acknowledgedPlanHash, CancellationToken ct) =>
            Task.FromResult(export.Script);
    }
}
