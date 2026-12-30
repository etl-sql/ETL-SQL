using System.Security.Claims;
using System.Security.Cryptography;
using ETL_SQL.Core.Storage;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Models;
using Microsoft.EntityFrameworkCore;

namespace ETL_SQL.Portal.Services;

public enum ReportScriptSaveStatus
{
    Saved,
    NotFound,
    Forbidden,
    MissingVersion,
    Conflict,
    SealPasswordRequired
}

public sealed record ReportScriptSaveResult(
    ReportScriptSaveStatus Status,
    long? Version = null,
    string? SourceRevision = null,
    Report? Current = null,
    string? Error = null,
    string? ScriptText = null);

public sealed class ReportScriptSaveService(
    PortalDbContext db,
    FolderPermissionService folderPermissions,
    IArtifactStorage artifacts,
    PortalConfig portalConfig,
    PortalScriptSourceControlService sourceControl,
    AuditService audit,
    PortalTenantCatalogScope? catalogScope = null,
    ETL_SQL.Services.SecurityService? securityService = null)
{
    // Saving is an authoring path: it serves pipelines as well as reports.
    private IQueryable<Report> Reports => catalogScope?.Documents ?? db.Reports;

    // COMPAT_BREAK: 0.25 — use the same description fallback as report publishing.
    internal static void FillDescription(Report report, string scriptText)
    {
        if (report.Kind != CatalogDocumentKind.Report || !string.IsNullOrWhiteSpace(report.Description)) return;
        try
        {
            var tokens = new ETL_SQL.Core.Parser.Lexer(scriptText).Tokenize();
            var metadata = new ETL_SQL.Core.Parser.Parser(tokens, scriptText).Parse().Metadata;
            foreach (var key in new[] { "description", "d" })
            {
                if (!metadata.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value)) continue;
                report.Description = value.Trim();
                return;
            }
        }
        catch (ETL_SQL.Core.Common.Exceptions.SyntaxException)
        {
            // An unfinished script can still be saved in Studio.
        }
    }
    public async Task<ReportScriptSaveResult> SaveAsync(
        int id,
        string scriptText,
        long? expectedVersion,
        ClaimsPrincipal user,
        int currentUserId,
        string? baseRevision = null,
        CancellationToken ct = default,
        string? sealPassword = null)
    {
        var report = await Reports.Include(r => r.Folder)
            .FirstOrDefaultAsync(r => r.Id == id && !r.IsDeleted, ct);
        if (report is null)
            return new ReportScriptSaveResult(ReportScriptSaveStatus.NotFound);

        var perm = await folderPermissions.GetEffectiveReportPermissionAsync(report, user);
        if (!perm.AtLeast(FolderPermission.Author))
            return new ReportScriptSaveResult(ReportScriptSaveStatus.Forbidden);

        if (expectedVersion is null)
            return new ReportScriptSaveResult(ReportScriptSaveStatus.MissingVersion);

        if (portalConfig.SharedTenancy.Enabled && catalogScope is null)
            throw new InvalidOperationException("Shared Studio saves require a tenant-scoped catalog.");
        // COMPAT_BREAK: 0.20.0 — scoped storage expects a key relative to the verified tenant root.
        var scriptKey = catalogScope is null
            ? PortalPathGuard.ToScriptKey(portalConfig, report.ScriptPath)
            : PortalPathGuard.ToScriptKey(portalConfig, catalogScope.TenantId, report.ScriptPath);
        if (scriptKey is null)
            return new ReportScriptSaveResult(ReportScriptSaveStatus.Forbidden);

        if (securityService is not null)
        {
            var sealOutcome = securityService.TrySealScriptForSave(scriptText, sealPassword);
            if (sealOutcome.RequiresPassword)
                return new ReportScriptSaveResult(ReportScriptSaveStatus.SealPasswordRequired);
            scriptText = sealOutcome.ScriptText;
        }

        if (!OptimisticConcurrency.Prepare(db, report, expectedVersion.Value))
            return new ReportScriptSaveResult(ReportScriptSaveStatus.Conflict, Current: report);

        sourceControl.ValidateScriptTextForCommit(scriptText);
        var currentRevision = await sourceControl.GetCurrentRevisionAsync(ct);

        var hash = "sha256:" + Convert.ToHexString(
            SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scriptText))).ToLowerInvariant();

        var hadOriginal = await artifacts.ExistsAsync(ArtifactArea.Scripts, scriptKey, ct);
        var backup = hadOriginal
            ? await artifacts.ReadAllBytesAsync(ArtifactArea.Scripts, scriptKey, ct)
            : null;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var wroteScript = false;
        try
        {
            await db.SaveChangesAsync(ct);

            await artifacts.WriteAllTextAsync(ArtifactArea.Scripts, scriptKey, scriptText, ct: ct);
            wroteScript = true;

            FillDescription(report, scriptText);
            report.PublishedScriptHash = hash;
            report.ScriptLastModified = DateTime.UtcNow;
            report.UpdatedAt = DateTime.UtcNow;
            var detail = currentRevision is null
                ? report.Name
                : $"{report.Name}; sourceRevision={currentRevision}; sourceControlPending=true";
            audit.Stage(currentUserId, "DESIGNER_SAVE", "Report", id.ToString(), detail);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(ct);
            if (wroteScript) await RestoreScriptAsync(scriptKey, backup, hadOriginal, ct);
            await db.Entry(report).ReloadAsync(ct);
            return new ReportScriptSaveResult(ReportScriptSaveStatus.Conflict, Current: report);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            if (wroteScript) await RestoreScriptAsync(scriptKey, backup, hadOriginal, ct);
            throw;
        }

        return new ReportScriptSaveResult(ReportScriptSaveStatus.Saved, report.Version, currentRevision, ScriptText: scriptText);
    }

    private async Task RestoreScriptAsync(string scriptKey, byte[]? backup, bool hadOriginal, CancellationToken ct)
    {
        if (backup is not null)
            await artifacts.WriteAllBytesAsync(ArtifactArea.Scripts, scriptKey, backup, ct: ct);
        else if (!hadOriginal)
            await artifacts.DeleteAsync(ArtifactArea.Scripts, scriptKey, ct);
    }
}
