using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.App.Portability;

/// <summary>
/// Replays a Portal configuration payload through the real parser and evaluator while binding the
/// exported <c>portal</c> alias to an authenticated service-account connection kept only in memory.
/// </summary>
/// <remarks>
/// User passwords are bound to <c>SECRET:name</c> references and resolved here, through
/// <paramref name="secrets"/> (or the host's <see cref="ISecretProvider"/>), before the script runs.
/// The Portal stores a user password exactly as sent, so a reference passed through unresolved would
/// become the account's literal, guessable password.
/// </remarks>
public sealed partial class EnginePortalConfigurationTarget(
    IServiceProvider services, Func<IPortalAdminConnection> connectionFactory, ISecretProvider? secrets = null)
    : IPortalConfigurationTarget
{
    public async Task<IReadOnlyList<PortalPlanEntry>> PlanAsync(
        string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct)
    {
        var (evaluator, parsed, connection) = await PrepareAsync(script, bindings, ct).ConfigureAwait(false);
        await using (evaluator.ConfigureAwait(false))
        {
            var plan = new List<PortalPlanEntry>();
            foreach (var statement in EnumerateAdminStatements(parsed))
            {
                ct.ThrowIfCancellationRequested();
                var description = await connection
                    .PlanAdminStatementAsync(statement, evaluator, ct).ConfigureAwait(false)
                    ?? $"No read-only plan is available for {statement.GetType().Name}.";
                plan.Add(new PortalPlanEntry(
                    statement.GetType().Name,
                    description,
                    Classify(description)));
            }

            if (plan.Count == 0)
                throw new TenantBundleCompositionException(
                    "The Portal configuration payload contains no EXECUTE portal statements.");
            return plan;
        }
    }

    public async Task ApplyAsync(
        string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct)
    {
        var (evaluator, parsed, _) = await PrepareAsync(script, bindings, ct).ConfigureAwait(false);
        await using (evaluator.ConfigureAwait(false))
            await evaluator.Evaluate(parsed, ct).ConfigureAwait(false);
    }

    private async Task<(Evaluator Evaluator, Script Script, IPortalAdminConnection Connection)> PrepareAsync(
        string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct)
    {
        // Validates every binding first: a raw value or an unbound placeholder refuses before any
        // secret is read.
        _ = BindSecretPlaceholders(script, bindings);
        var resolved = await ResolveQuotedSecretsAsync(script, bindings,
            secrets ?? services.GetService<ISecretProvider>(), ct).ConfigureAwait(false);
        var bound = BindSecretPlaceholders(resolved, bindings);
        var parsed = new Parser(new Lexer(bound).Tokenize(), bound).Parse();
        ValidatePortalOnlyScript(parsed);
        var evaluator = services.GetRequiredService<Evaluator>();
        var connection = connectionFactory();
        evaluator.Connections["portal"] = connection;
        return (evaluator, parsed, connection);
    }

    internal static IEnumerable<Statement> EnumerateAdminStatements(Script parsed)
    {
        foreach (var outer in parsed.Statements)
        {
            switch (outer)
            {
                case ExecuteRemoteBlockStatement remote:
                    foreach (var inner in remote.Body.Statements) yield return inner;
                    break;
                case ExecutePushdownStatement pushdown:
                    var innerScript = new Parser(
                        new Lexer(pushdown.SqlText).Tokenize(), pushdown.SqlText).Parse();
                    // The text can hold a resolved password, so the message does not quote it (#418).
                    if (innerScript.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error)
                        throw new TenantBundleCompositionException(
                            $"The EXECUTE portal block has a syntax error in line {error.Line} of the block.");
                    foreach (var inner in innerScript.Statements) yield return inner;
                    break;
            }
        }
    }

    private static void ValidatePortalOnlyScript(Script parsed)
    {
        if (parsed.Statements.Count == 0)
            throw new TenantBundleCompositionException("The Portal configuration payload is empty.");

        foreach (var statement in parsed.Statements)
        {
            var connection = statement switch
            {
                ExecuteRemoteBlockStatement remote => remote.ConnectionName.ToSql(),
                ExecutePushdownStatement pushdown => pushdown.ConnectionName.ToSql(),
                _ => throw new TenantBundleCompositionException(
                    $"Portal configuration payloads may contain only EXECUTE portal blocks, not {statement.GetType().Name}.")
            };
            if (!string.Equals(connection.Trim('\'', '"', '[', ']'), "portal", StringComparison.OrdinalIgnoreCase))
                throw new TenantBundleCompositionException(
                    $"Portal configuration payloads may target only the 'portal' connection, not '{connection}'.");
        }
    }

    /// <summary>
    /// Replaces each quoted placeholder (<c>'${NAME}'</c>, a password value) with the resolved value of
    /// its <c>SECRET:</c> binding. Placeholders outside quotes, such as the export header's list, are
    /// left for <see cref="BindSecretPlaceholders"/> to show as the reference, never the value.
    /// </summary>
    internal static async Task<string> ResolveQuotedSecretsAsync(
        string script, IReadOnlyDictionary<string, string> bindings, ISecretProvider? provider, CancellationToken ct)
    {
        var result = script;
        foreach (var (source, target) in bindings)
        {
            var placeholder = source.StartsWith("SECRET:", StringComparison.OrdinalIgnoreCase)
                ? source["SECRET:".Length..]
                : source;
            var quoted = "'${" + placeholder + "}'";
            if (!result.Contains(quoted, StringComparison.Ordinal) || !IsSecretReference(target)) continue;
            if (provider is null)
                throw new TenantBundleCompositionException(
                    $"Binding '{source}' needs '{target}' resolved, but no secret provider is configured.");
            var value = (await provider.ResolveAsync(target["SECRET:".Length..], ct).ConfigureAwait(false)).Value;
            ETL_SQL.Core.Common.SecretRedactor.RegisterRuntimeSecret(value);
            result = result.Replace(quoted, "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'",
                StringComparison.Ordinal);
        }
        return result;
    }

    internal static string BindSecretPlaceholders(
        string script, IReadOnlyDictionary<string, string> bindings)
    {
        var result = script;
        foreach (var (source, target) in bindings)
        {
            var placeholder = source.StartsWith("SECRET:", StringComparison.OrdinalIgnoreCase)
                ? source["SECRET:".Length..]
                : source;
            if (!result.Contains("${" + placeholder + "}", StringComparison.Ordinal)) continue;
            if (!IsSecretReference(target))
                throw new TenantBundleCompositionException(
                    $"Binding '{source}' replaces a password placeholder and must target a SECRET:name reference.");
            result = result.Replace("${" + placeholder + "}", target, StringComparison.Ordinal);
        }

        // Match placeholder names, not the characters "${": the export's own header explains the
        // placeholders in prose ("every credential below is a ${...} placeholder"), and a bare "${"
        // check refused every real export that carried a user password.
        if (UnresolvedPlaceholder().IsMatch(result))
            throw new TenantBundleCompositionException(
                "The Portal configuration payload still contains an unresolved ${...} secret placeholder.");
        return result;
    }

    /// <summary>The export writes placeholder names from letters, digits and underscores.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\$\{[\p{L}\p{Nd}_]+\}", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex UnresolvedPlaceholder();

    private static bool IsSecretReference(string value)
    {
        if (!value.StartsWith("SECRET:", StringComparison.OrdinalIgnoreCase)) return false;
        var name = value["SECRET:".Length..];
        return name.Length > 0 && name.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or ':' or '/' or '@');
    }

    private static string Classify(string description)
    {
        if (description.StartsWith("No read-only plan", StringComparison.Ordinal)) return "Collision";
        if (description.Contains("would skip", StringComparison.OrdinalIgnoreCase)) return "Match";
        if (description.Contains("already", StringComparison.OrdinalIgnoreCase)
            || description.Contains("exists", StringComparison.OrdinalIgnoreCase)
            || description.Contains("would update", StringComparison.OrdinalIgnoreCase)
            || description.Contains("would delete", StringComparison.OrdinalIgnoreCase)
            || description.Contains("would remove", StringComparison.OrdinalIgnoreCase)
            || description.Contains("would enable", StringComparison.OrdinalIgnoreCase)
            || description.Contains("would disable", StringComparison.OrdinalIgnoreCase))
            return "Collision";
        return "Create";
    }
}

/// <summary>
/// Production adapter over the local target deployment's provider-neutral stores. Every row lands
/// in <paramref name="target"/>, the tenant the target host chose; the package's own tenant IDs are
/// provenance only (SA06 §4, SA32).
/// </summary>
public sealed class OrchestratorPackageTarget(
    IJobHistoryStore history, IJobCatalogStore catalog, ILineageCatalogStore lineage,
    OrchestratorPromotionPackageService.ImportTarget target)
    : IOrchestratorPackageTarget
{
    public async Task<int> ImportAsync(
        OrchestratorPromotionPackageService.Package package, bool leaveDisabled, CancellationToken ct)
    {
        if (!leaveDisabled)
            throw new InvalidOperationException("Tenant imports must leave Orchestrator workloads disabled.");
        var result = await OrchestratorPromotionPackageService
            .ImportAsync(package, history, catalog, lineage, bindings: null, ct: ct, target: target)
            .ConfigureAwait(false);
        return result.Jobs + result.Schedules + result.Notifications
               + result.JobSchedules + result.JobNotifications + result.QualityRuns
               + result.QualityFailures + result.LineageEntries;
    }

    /// <summary>
    /// Runs the import's own validation against the target tenant before anything mutates, so a
    /// package spanning tenants or colliding inside the target tenant is refused before the Portal
    /// half is applied, and on a dry run.
    /// </summary>
    public async Task<string?> CheckTargetAsync(
        OrchestratorPromotionPackageService.Package package, CancellationToken ct)
    {
        var validation = await OrchestratorPromotionPackageService
            .ValidateAsync(package, history, catalog, bindings: null, ct: ct, target: target)
            .ConfigureAwait(false);
        return validation.IsValid
            ? null
            : "The Orchestrator package cannot be imported into the target tenant: " + string.Join("; ",
                validation.Findings.Where(f => f.Severity == "Error").Select(f => $"{f.Code} {f.Resource}: {f.Message}"));
    }
}
