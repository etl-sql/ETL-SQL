using System.Security.Cryptography;
using System.Text.Json;
using ETL_SQL.Analysis.Lineage;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Storage;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Models;
using ETL_SQL.Reporting;
using Microsoft.Extensions.Logging;
using CoreParser = ETL_SQL.Core.Parser.Parser;

namespace ETL_SQL.Portal.Services;

public class ReportScriptInspectionService(
    PortalConfig portalConfig,
    ILogger<ReportScriptInspectionService> logger,
    IArtifactStorage artifacts,
    SnapshotPackageService snapshotPackages,
    DatasetTenantScope? datasetScope = null,
    IBundleStore? bundles = null,
    ITenantBundleStore? tenantBundles = null)
{
    private readonly DatasetTenantScope _datasetScope = datasetScope ?? new DatasetTenantScope(portalConfig);
    public async Task<Dictionary<string, string>> ReadScriptMetadataAsync(string scriptPath)
    {
        // Resolve within the configured script root like the sibling methods, so a caller passing
        // a request-derived path cannot read arbitrary files (path traversal / arbitrary read).
        if (!PortalPathGuard.TryResolveScript(
                portalConfig, _datasetScope.TenantId, scriptPath, out var resolvedScriptPath))
        {
            logger.LogWarning("Rejected script metadata read outside the configured script root: {ScriptPath}", scriptPath);
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var scriptText = await System.IO.File.ReadAllTextAsync(resolvedScriptPath);
        var tokens = new Lexer(scriptText).Tokenize();
        var script = new CoreParser(tokens, scriptText).Parse();
        return new Dictionary<string, string>(script.Metadata, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parse <paramref name="scriptText"/> and project its input <c>DECLARE</c> statements into the
    /// report parameter DTOs surfaced by the parameters endpoint. Callers resolve and read the script
    /// artifact; this is the pure parse/AST-to-DTO step.
    /// </summary>
    public List<ReportParameterDto> ExtractInputParameters(string scriptText)
    {
        var tokens = new Lexer(scriptText).Tokenize();
        var script = new CoreParser(tokens, scriptText).Parse();

        return script.Statements
            .OfType<DeclareStatement>()
            .Where(d => d.IsInput)
            .Select(d => new ReportParameterDto(
                d.VariableName,
                d.DataType,
                d.InitialValue is LiteralExpression lit ? lit.Value?.ToString() : null,
                d.InitialValue is null,
                d.Description))
            .ToList();
    }

    /// <param name="pipeline">
    /// Validates a pipeline document: it must be an <c>.etlsql</c> file, where a report must be
    /// <c>.rptsql</c>. Each kind refuses the other's file, so neither can be published as the other.
    /// </param>
    public async Task<ReportScriptValidationDto> ValidateResolvedScriptAsync(string resolvedScriptPath, bool pipeline = false)
    {
        if (!System.IO.File.Exists(resolvedScriptPath))
        {
            return new ReportScriptValidationDto(
                false,
                resolvedScriptPath,
                null,
                null,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<ReportParameterDto>(),
                ["Script file not found."]);
        }

        if (!resolvedScriptPath.EndsWith(pipeline ? ".etlsql" : ".rptsql", StringComparison.OrdinalIgnoreCase))
        {
            return new ReportScriptValidationDto(
                false,
                resolvedScriptPath,
                null,
                System.IO.File.GetLastWriteTimeUtc(resolvedScriptPath),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<ReportParameterDto>(),
                [pipeline
                    ? "Only .etlsql files may be published as pipelines."
                    : "Only .rptsql files may be published as reports."]);
        }

        var scriptText = await System.IO.File.ReadAllTextAsync(resolvedScriptPath);
        try
        {
            var tokens = new Lexer(scriptText).Tokenize();
            var script = new CoreParser(tokens, scriptText).Parse();
            var parameters = script.Statements
                .OfType<DeclareStatement>()
                .Where(d => d.IsInput)
                .Select(d => new ReportParameterDto(
                    d.VariableName,
                    d.DataType,
                    d.InitialValue is LiteralExpression lit ? lit.Value?.ToString() : null,
                    d.InitialValue is null,
                    d.Description))
                .ToList();
            var hash = "sha256:" + Convert.ToHexString(
                SHA256.HashData(await System.IO.File.ReadAllBytesAsync(resolvedScriptPath))).ToLowerInvariant();

            return new ReportScriptValidationDto(
                true,
                resolvedScriptPath,
                hash,
                System.IO.File.GetLastWriteTimeUtc(resolvedScriptPath),
                new Dictionary<string, string>(script.Metadata, StringComparer.OrdinalIgnoreCase),
                parameters,
                Array.Empty<string>());
        }
        catch (Exception ex)
        {
            // Log the full detail server-side; return a generic message to the client so internal
            // paths/offsets in the parser exception are not surfaced to the API consumer.
            logger.LogWarning(ex, "Script validation failed for {ScriptPath}", ETL_SQL.Core.Common.LogSanitizer.Clean(resolvedScriptPath));
            return new ReportScriptValidationDto(
                false,
                resolvedScriptPath,
                null,
                System.IO.File.GetLastWriteTimeUtc(resolvedScriptPath),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<ReportParameterDto>(),
                ["The script could not be parsed. See server logs for details."]);
        }
    }

    public async Task<IReadOnlyList<ReportDependencyManifestDatasetDto>> ReadManifestDatasetsAsync(ReportSnapshot? snapshot)
    {
        if (snapshot is null) return Array.Empty<ReportDependencyManifestDatasetDto>();
        var manifestKey = PortalPathGuard.ToSnapshotKey(portalConfig, snapshot.ManifestPath);
        if (manifestKey is null)
            return Array.Empty<ReportDependencyManifestDatasetDto>();
        if (!await artifacts.ExistsAsync(ArtifactArea.Snapshots, manifestKey))
            return Array.Empty<ReportDependencyManifestDatasetDto>();

        try
        {
            var manifest = await snapshotPackages.LoadAsync(
                manifestKey, keyScope: _datasetScope.TenantId);
            if (manifest is null) return Array.Empty<ReportDependencyManifestDatasetDto>();

            return manifest.Datasets
                .Select(d => new ReportDependencyManifestDatasetDto(
                    d.TempTableName,
                    d.RefreshInterval,
                    d.Ttl,
                    d.LastRefresh,
                    d.RowCount))
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Failed to parse report manifest at {ManifestPath}", snapshot.ManifestPath);
            return Array.Empty<ReportDependencyManifestDatasetDto>();
        }
    }

    public async Task<IReadOnlyList<string>> ReadScriptSourceTablesAsync(string scriptPath)
    {
        if (!PortalPathGuard.TryResolveScript(
                portalConfig, _datasetScope.TenantId, scriptPath, out var resolvedScriptPath))
            return Array.Empty<string>();
        if (!System.IO.File.Exists(resolvedScriptPath))
            return Array.Empty<string>();

        return ParseSourceTables(await System.IO.File.ReadAllTextAsync(resolvedScriptPath));
    }

    public async Task<IReadOnlyList<ReportDependencyLineageDto>> ReadJobLineageAsync(string script)
    {
        try
        {
            var path = script.Trim();
            if (path.StartsWith("RUN ", StringComparison.OrdinalIgnoreCase))
            {
                var parsed = new CoreParser(new Lexer(path).Tokenize(), path).Parse();
                if (parsed.Diagnostics.Count != 0 || parsed.Statements is not
                    [RunScriptStatement { PathExpression: LiteralExpression { Value: string target } }])
                    return [];
                path = target;
            }

            if (!BundleUri.TryParse(path, out var uri))
                return await ReadScriptLineageAsync(path);
            if (uri?.Version is not int version) return [];

            // An Orchestrator paired with this Portal saves bundles under the host's tenant; one
            // published without a Portal has none. Shared hosting never looks outside the tenant.
            if (tenantBundles is null && (bundles is null || portalConfig.SharedTenancy.Enabled))
                throw new InvalidOperationException("No bundle store is registered.");
            var file = tenantBundles is null
                ? null
                : await tenantBundles.GetFileAsync(_datasetScope.Context, uri.BundleName, version, uri.Path);
            if (file is null && bundles is not null && !portalConfig.SharedTenancy.Enabled)
                file = await bundles.GetFileAsync(uri.BundleName, version, uri.Path);
            return file is null ? [] : AnalyzeLineage(file.Content);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Job lineage inspection failed ({ErrorType}).", ex.GetType().Name);
            return [];
        }
    }

    private static IReadOnlyList<ReportDependencyLineageDto> AnalyzeLineage(string scriptText)
    {
        var tokens = new Lexer(scriptText).Tokenize();
        var script = new CoreParser(tokens, scriptText).Parse();
        var tracker = new LineageTracker(ETL_SQL.Common.NullLogger.Instance);
        new LineageAnalyzer(tracker).Analyze(script);

        return tracker.GetFullLineage()
            .Select(e => new ReportDependencyLineageDto(
                e.TargetTable,
                e.TargetColumn,
                e.Operation,
                e.SourceTables.ToList(),
                e.SourceColumns.ToList(),
                SecretRedactor.RedactValues(e.Metadata),
                e.Line,
                e.TransformationKind == TransformationKind.Unknown ? null : e.TransformationKind.ToString(),
                SecretRedactor.Redact(e.TransformationExpression),
                e.FunctionsApplied,
                SecretRedactor.Redact(e.DerivedFromDescriptions)))
            .ToList();
    }

    public async Task<IReadOnlyList<ReportDependencyLineageDto>> ReadScriptLineageAsync(string scriptPath)
    {
        if (!PortalPathGuard.TryResolveScript(
                portalConfig, _datasetScope.TenantId, scriptPath, out var resolvedScriptPath))
            return Array.Empty<ReportDependencyLineageDto>();
        if (!System.IO.File.Exists(resolvedScriptPath))
            return Array.Empty<ReportDependencyLineageDto>();

        try
        {
            var scriptText = await System.IO.File.ReadAllTextAsync(resolvedScriptPath);
            return AnalyzeLineage(scriptText);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Lineage extraction failed for {ScriptPath}; returning no lineage", resolvedScriptPath);
            return Array.Empty<ReportDependencyLineageDto>();
        }
    }

    public async Task<string?> ReadCurrentScriptHashAsync(string scriptPath)
    {
        if (!PortalPathGuard.TryResolveScript(
                portalConfig, _datasetScope.TenantId, scriptPath, out var resolvedScriptPath))
            return null;
        if (!System.IO.File.Exists(resolvedScriptPath))
            return null;

        var bytes = await System.IO.File.ReadAllBytesAsync(resolvedScriptPath);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public IReadOnlyList<string> ParseSourceTables(string? scriptText)
    {
        if (string.IsNullOrWhiteSpace(scriptText)) return Array.Empty<string>();
        try
        {
            var tokens = new Lexer(scriptText).Tokenize();
            var script = new CoreParser(tokens, scriptText).Parse();
            return script.Statements
                .SelectMany(s => s.GetSourceTables())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to parse source tables from script text; returning none");
            return Array.Empty<string>();
        }
    }

    public IReadOnlyList<ReportDependencySourceDto> BuildSourceDtos(IEnumerable<string> sources, string kind) =>
        sources
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(s =>
            {
                var parts = s.Split('.', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var connection = parts.Length == 2 && !parts[0].StartsWith("#", StringComparison.Ordinal) ? parts[0] : null;
                var objectName = parts.Length == 2 ? parts[1] : s;
                return new ReportDependencySourceDto(s, connection, objectName, kind);
            })
            .ToList();
}
