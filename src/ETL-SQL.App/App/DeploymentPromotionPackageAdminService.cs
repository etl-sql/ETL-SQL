using ETL_SQL.App.Admin;
using ETL_SQL.App.Portability;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Portability;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.App;

internal static class DeploymentPromotionPackageAdminService
{
    internal static async Task<int> RunAsync(CliContext ctx, ILogger logger, CancellationToken ct = default)
    {
        try
        {
            var history = Program.ServiceProvider.GetRequiredService<IJobHistoryStore>();
            var catalog = Program.ServiceProvider.GetRequiredService<IJobCatalogStore>();
            var lineage = Program.ServiceProvider.GetRequiredService<ILineageCatalogStore>();
            return ctx.Command switch
            {
                "admin-promotion-export" => await ExportAsync(ctx, logger, history, catalog, lineage, ct),
                "admin-promotion-validate" => await ValidateAsync(ctx, logger, history, catalog, ct),
                _ => await ImportAsync(ctx, logger, history, catalog, lineage, ct)
            };
        }
        catch (AdminCliException ex)
        {
            logger.WriteLine($"Promotion {ctx.Command["admin-promotion-".Length..]} failed: {ex.Message} " +
                             $"(exit {(int)ex.Code}: {ex.Code})", ConsoleColor.Red);
            return (int)ex.Code;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or InvalidOperationException or ArgumentException
                                   or TenantBundleCompositionException)
        {
            logger.WriteLine($"Promotion {ctx.Command["admin-promotion-".Length..]} failed: {ex.Message}", ConsoleColor.Red);
            return 1;
        }
    }

    private static async Task<int> ExportAsync(CliContext ctx, ILogger logger, IJobHistoryStore history,
        IJobCatalogStore catalog, ILineageCatalogStore lineage, CancellationToken ct)
    {
        var output = Path.GetFullPath(ctx.PromotionOutput
            ?? Path.Combine(Directory.GetCurrentDirectory(), "orchestrator-promotion.json"));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var package = await OrchestratorPromotionPackageService.ExportAsync(
            history, catalog, lineage, Math.Clamp(ctx.PromotionHistoryLimit, 1, 10_000), ct);
        await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await OrchestratorPromotionPackageService.WriteAsync(package, stream, ct);
        logger.WriteLine($"Orchestrator promotion package: {output}", ConsoleColor.Green);
        logger.WriteLine(
            $"Exported {package.Jobs.Count} job(s), {package.Schedules.Count} schedule(s), " +
            $"{package.QualityHistory.Count} quality run(s), and {package.LineageAndTags.Count} lineage/tag row(s).",
            ConsoleColor.Cyan);
        if (package.RequiredSecretReferences.Count > 0)
            logger.WriteLine($"Provision {package.RequiredSecretReferences.Count} referenced secret name(s) in the target secret provider.", ConsoleColor.Yellow);
        return 0;
    }

    private static async Task<int> ImportAsync(CliContext ctx, ILogger logger, IJobHistoryStore history,
        IJobCatalogStore catalog, ILineageCatalogStore lineage, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ctx.PromotionPackage))
            throw new ArgumentException("--package is required for promotion import.");
        var path = Path.GetFullPath(ctx.PromotionPackage);
        var bindings = ParseBindings(ctx.PromotionBindings);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var package = await OrchestratorPromotionPackageService.ReadAsync(stream, ct);
        if (!string.IsNullOrWhiteSpace(ctx.TenantImportTarget))
            return await ImportIntoSharedTenantAsync(ctx, logger, package, bindings, history, catalog, lineage, ct);
        if (ctx.SaasPortalBootstrap is not null || ctx.TenantDryRun)
            throw new ArgumentException("--portal-bootstrap and --dry-run apply to a Shared import; pass --tenant.");
        var result = await OrchestratorPromotionPackageService.ImportAsync(package, history, catalog, lineage, bindings, ct);
        logger.WriteLine(
            $"Imported {result.Jobs} job(s), {result.Schedules} schedule(s), {result.QualityRuns} quality run(s), " +
            $"and {result.LineageEntries} new lineage/tag row(s). Re-import is idempotent.",
            ConsoleColor.Green);
        return 0;
    }

    /// <summary>
    /// SA08: an Enterprise promotion into one tenant of a Shared deployment. Signs in to the Portal
    /// with the tenant's administrator token and refuses, before anything is written, a collision in
    /// the tenant or a binding to a connection the tenant does not own.
    /// </summary>
    private static async Task<int> ImportIntoSharedTenantAsync(CliContext ctx, ILogger logger,
        OrchestratorPromotionPackageService.Package package, IReadOnlyDictionary<string, string> bindings,
        IJobHistoryStore history, IJobCatalogStore catalog, ILineageCatalogStore lineage, CancellationToken ct)
    {
        var tenant = ctx.TenantImportTarget!.Trim();
        var (connect, aliases) = await TenantPortabilityAdminService.ResolveSharedPromotionPortalAsync(
            ctx.PortalUrl, tenant, logger, ct);
        var bootstrap = ctx.SaasPortalBootstrap is null
            ? null
            : await File.ReadAllTextAsync(Path.GetFullPath(ctx.SaasPortalBootstrap), ct);
        var result = await SharedPromotionImporter.ImportAsync(
            new SharedPromotionImportRequest(package, bootstrap, bindings, tenant, ctx.TenantDryRun),
            bootstrap is null ? null : new EnginePortalConfigurationTarget(Program.ServiceProvider, connect),
            aliases, history, catalog, lineage, ct);

        foreach (var entry in result.PortalPlan)
            logger.WriteLine($"{entry.Action} {entry.Kind}: {entry.Name}",
                entry.Action == "Collision" ? ConsoleColor.Yellow : ConsoleColor.Cyan);
        if (result.Refusal is not null)
        {
            logger.WriteLine($"{result.Refusal} Nothing was applied.", ConsoleColor.Red);
            return 1;
        }
        if (!result.Applied)
        {
            logger.WriteLine("Dry run: every check passed and nothing was applied.", ConsoleColor.Cyan);
            return 0;
        }
        var imported = result.Orchestrator!;
        logger.WriteLine(
            $"Imported into tenant '{tenant}': {imported.Jobs} job(s) (disabled), {imported.Schedules} schedule(s), " +
            $"{imported.Notifications} notification(s).", ConsoleColor.Green);
        return 0;
    }

    private static async Task<int> ValidateAsync(CliContext ctx, ILogger logger, IJobHistoryStore history,
        IJobCatalogStore catalog, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ctx.PromotionPackage))
            throw new ArgumentException("--package is required for promotion validation.");
        var path = Path.GetFullPath(ctx.PromotionPackage);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var package = await OrchestratorPromotionPackageService.ReadAsync(stream, ct);
        var validation = await OrchestratorPromotionPackageService.ValidateAsync(
            package, history, catalog, ParseBindings(ctx.PromotionBindings), ct);
        if (!string.IsNullOrWhiteSpace(ctx.PromotionOutput))
        {
            var output = Path.GetFullPath(ctx.PromotionOutput);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await using var report = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await System.Text.Json.JsonSerializer.SerializeAsync(report, validation,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }, ct);
        }
        foreach (var finding in validation.Findings)
            logger.WriteLine($"{finding.Severity} {finding.Code} {finding.Resource}: {finding.Message}",
                finding.Severity == "Error" ? ConsoleColor.Red : ConsoleColor.Yellow);
        logger.WriteLine(validation.IsValid ? "Promotion validation passed; no target state changed."
            : "Promotion validation failed; no target state changed.", validation.IsValid ? ConsoleColor.Green : ConsoleColor.Red);
        return validation.IsValid ? 0 : 1;
    }

    internal static IReadOnlyDictionary<string, string> ParseBindings(IEnumerable<string>? values)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values ?? [])
        {
            var separator = value.IndexOf('=');
            if (separator <= 0 || separator == value.Length - 1)
                throw new ArgumentException($"Invalid binding '{value}'. Use SOURCE=TARGET.");
            var source = value[..separator].Trim();
            var target = value[(separator + 1)..].Trim();
            if (!result.TryAdd(source, target))
                throw new ArgumentException($"Duplicate binding for '{source}'.");
        }
        return result;
    }
}
