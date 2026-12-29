using System.Net.Http.Json;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Portability;
using ETL_SQL.Orchestrator.Storage;

namespace ETL_SQL.App.Portability;

/// <summary>The <c>SHARED:</c> connection aliases one tenant owns on the target Portal.</summary>
public interface ITenantConnectionAliasSource
{
    Task<IReadOnlySet<string>> ListAsync(CancellationToken ct);
}

/// <summary>
/// Lists the signed-in tenant's connection aliases from the Portal's connection catalog. The Portal
/// scopes the list to the token's tenant, so another tenant's aliases are never visible here.
/// </summary>
public sealed class PortalTenantConnectionAliases(HttpClient http, string accessToken) : ITenantConnectionAliasSource
{
    public async Task<IReadOnlySet<string>> ListAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/admin/connections");
        request.Headers.Authorization = new("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new TenantBundleCompositionException(
                $"The target Portal did not list the tenant's connections ({(int)response.StatusCode}); nothing was imported.");
        var rows = await response.Content.ReadFromJsonAsync<List<AliasRow>>(ct).ConfigureAwait(false) ?? [];
        return rows.Select(row => row.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record AliasRow(string Alias);
}

public sealed record SharedPromotionImportRequest(
    OrchestratorPromotionPackageService.Package Package,
    string? PortalBootstrap,
    IReadOnlyDictionary<string, string> Bindings,
    string TenantId,
    bool DryRun = false);

public sealed record SharedPromotionImportResult(
    bool Applied,
    string? Refusal,
    IReadOnlyList<PortalPlanEntry> PortalPlan,
    OrchestratorPromotionPackageService.ImportResult? Orchestrator);

/// <summary>
/// Imports an Enterprise promotion (an Orchestrator promotion package and, optionally, its Portal
/// bootstrap) into one tenant of a Shared deployment (SA08). Every check runs before anything is
/// written, including on a dry run: Orchestrator validation inside the target tenant, the Portal
/// plan, and ownership of every <c>SHARED:</c> connection the import would bind. A refusal leaves
/// both halves untouched. Imported jobs are always disabled; enabling them is the tenant's own
/// later decision through the Orchestrator API, which scopes it to the caller's tenant.
/// </summary>
public static class SharedPromotionImporter
{
    private const string SharedPrefix = "SHARED:";

    public static async Task<SharedPromotionImportResult> ImportAsync(
        SharedPromotionImportRequest request,
        IPortalConfigurationTarget? portal,
        ITenantConnectionAliasSource aliases,
        IJobHistoryStore history,
        IJobCatalogStore catalog,
        ILineageCatalogStore lineage,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(aliases);
        if (string.IsNullOrWhiteSpace(request.TenantId))
            throw new ArgumentException("A Shared promotion import names its target tenant.", nameof(request));
        if (request.PortalBootstrap is not null && portal is null)
            throw new ArgumentException("A Portal bootstrap needs a Portal target.", nameof(portal));

        var target = OrchestratorPromotionPackageService.ImportTarget.For(
            TenantContext.FromVerifiedCredential(request.TenantId.Trim()));

        var validation = await OrchestratorPromotionPackageService.ValidateAsync(
            request.Package, history, catalog, request.Bindings, ct, target).ConfigureAwait(false);
        if (!validation.IsValid)
            return Refused("The Orchestrator package does not fit the target tenant: " + string.Join("; ",
                validation.Findings.Where(f => f.Severity == "Error").Select(f => $"{f.Code} {f.Resource}: {f.Message}")));

        IReadOnlyList<PortalPlanEntry> plan = [];
        if (request.PortalBootstrap is not null)
        {
            plan = await portal!.PlanAsync(request.PortalBootstrap, request.Bindings, ct).ConfigureAwait(false);
            var collisions = plan.Where(p => p.Action == "Collision").ToArray();
            if (collisions.Length > 0)
                return Refused($"The target tenant already holds {collisions.Length} Portal object(s) the bootstrap " +
                               "would change: " + string.Join("; ", collisions.Select(c => c.Name)), plan);
        }

        var owned = new HashSet<string>(await aliases.ListAsync(ct).ConfigureAwait(false), StringComparer.OrdinalIgnoreCase);
        if (request.PortalBootstrap is not null) owned.UnionWith(DeclaredConnectionAliases(request.PortalBootstrap));
        var foreign = ReferencedConnectionAliases(request.Package, request.Bindings)
            .Where(alias => !owned.Contains(alias))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (foreign.Length > 0)
            // Says only that the tenant does not own the alias. Whether another tenant does is not
            // this tenant's to learn.
            return Refused($"The import binds connection(s) tenant '{target.TenantId}' does not own: " +
                           string.Join(", ", foreign.Select(a => SharedPrefix + a)) +
                           ". Bind each to one of the tenant's connections, or create it in the bootstrap.", plan);

        if (request.DryRun)
            return new(Applied: false, Refusal: null, plan, null);

        if (request.PortalBootstrap is not null)
            await portal!.ApplyAsync(request.PortalBootstrap, request.Bindings, ct).ConfigureAwait(false);
        var imported = await OrchestratorPromotionPackageService.ImportAsync(
            request.Package, history, catalog, lineage, request.Bindings, ct, target).ConfigureAwait(false);
        return new(Applied: true, null, plan, imported);
    }

    /// <summary>
    /// The aliases an import would bind: every binding that targets a <c>SHARED:</c> connection,
    /// each notification's delivery connection, and each job target that is a connection, all after
    /// binding. Aliases named inside job script text resolve in the job's own tenant at run time.
    /// </summary>
    internal static IReadOnlySet<string> ReferencedConnectionAliases(
        OrchestratorPromotionPackageService.Package package, IReadOnlyDictionary<string, string> bindings)
    {
        string Bind(string value) => bindings.TryGetValue(value, out var replacement) ? replacement : value;
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in bindings.Values)
            if (AliasOf(target) is { } alias) result.Add(alias);
        foreach (var notification in package.Notifications)
        {
            var bound = Bind(notification.ConnectionName);
            result.Add(AliasOf(bound) ?? bound.Trim());
        }
        foreach (var job in package.Jobs)
            if (job.TargetPath is not null && AliasOf(Bind(job.TargetPath)) is { } alias) result.Add(alias);
        result.RemoveWhere(string.IsNullOrWhiteSpace);
        return result;
    }

    /// <summary>The connections a Portal bootstrap creates: its <c>CREATE CONNECTION</c> statements.</summary>
    internal static IReadOnlySet<string> DeclaredConnectionAliases(string bootstrap)
    {
        var parsed = new Parser(new Lexer(bootstrap).Tokenize(), bootstrap).Parse();
        return EnginePortalConfigurationTarget.EnumerateAdminStatements(parsed)
            .OfType<CreateConnectionStatement>()
            .Select(create => create.name.Trim('\'', '"', '[', ']'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string? AliasOf(string value) =>
        value.StartsWith(SharedPrefix, StringComparison.OrdinalIgnoreCase)
            ? value[SharedPrefix.Length..].Trim()
            : null;

    private static SharedPromotionImportResult Refused(string reason, IReadOnlyList<PortalPlanEntry>? plan = null) =>
        new(Applied: false, reason, plan ?? [], null);
}
