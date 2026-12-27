using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles ALTER CONNECTION statements.
/// Patches an existing connection: preserves all previous options and only overwrites
/// the keys (and optionally the type / connection-string) supplied in the statement.
/// </summary>
public class AlterConnectionStatementHandler(
    IConnectorRegistry connectorRegistry,
    ILogger logger,
    ISecretProvider? secretProvider = null,
    IConnectionCatalogProvider? connectionCatalog = null,
    IConfiguration? config = null) : IStatementHandler
{
    private readonly IConnectorRegistry _connectorRegistry = connectorRegistry;
    private readonly ILogger _logger = logger;
    private readonly IConnectionCatalogProvider? _connectionCatalog = connectionCatalog;
    private readonly ConnectionSecretResolver _secretResolver = new(secretProvider);

    public Type SupportedStatementType => typeof(AlterConnectionStatement);

    private static readonly HashSet<string> FileConnectorTypes = new(StringComparer.OrdinalIgnoreCase)
        { "FLATFILE", "CSV", "JSON", "XML", "EXCEL", "PARQUET", "AVRO", "DIRECTORY", "SQLITE" };

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (AlterConnectionStatement)statement;

        if (!context.Connections.TryGetValue(stmt.ConnectionName, out var existingDs) || existingDs == null)
            throw new ExecutionException(
                $"Cannot ALTER CONNECTION '{stmt.ConnectionName}': connection does not exist.",
                null, stmt.Line, stmt.Column);

        if (context.CatalogBackedConnections.ContainsKey(stmt.ConnectionName))
            throw new ExecutionException(
                $"Connection '{stmt.ConnectionName}' is backed by a SHARED: catalog entry and cannot be modified with ALTER CONNECTION.",
                null, stmt.Line, stmt.Column);

        // Start from the existing state — type, path, and options are all inherited
        var connectionType = stmt.ConnectionType ?? existingDs.ConnectorType;
        // The target as declared, not Path, which a database connector fills with its label.
        var target = ConnectionDeclarations.TargetOf(existingDs);
        var options = new Dictionary<string, string>(
            existingDs.Options ?? new Dictionary<string, string>(),
            StringComparer.OrdinalIgnoreCase);

        var opened = ConnectionDeclarations.OpenedIn(existingDs);

        // Resolve and decrypt options
        if (stmt.Options != null)
        {
            foreach (var kvp in stmt.Options)
            {
                var val = StringifyOption(await context.EvaluateConnectionOption(kvp.Key, kvp.Value, new Row(), opened));
                options[kvp.Key] = Interpolate(val, context);
            }
        }

        var lineageName = ConnectionDeclarations.TakeLineageName(options);

        // Replace target if a new one was provided
        if (stmt.TargetExpression != null)
            target = (await context.EvaluateConnectionTarget(stmt.TargetExpression, new Row(), opened))?.ToString() ?? "";

        string declaredTarget = target ?? "";

        // Decrypt target if necessary
        if (target != null && target.StartsWith("ENC:"))
        {
            target = context.DecryptValue(target);
            opened.Add(ProtectionBoundary.TargetSetting);
        }
        target = Interpolate(target ?? "", context);
        var (unresolvedTarget, unresolvedOptions) = (target, options);
        target = await _secretResolver.ResolveTargetAsync(
            target, context.CancellationToken, connectionType,
            allowCatalogAuthorizedSecrets: false, identity: context.ExecutionIdentity, connectionCatalog: _connectionCatalog);
        options = await _secretResolver.ResolveOptionsAsync(
            options, context.CancellationToken, connectionType,
            allowCatalogAuthorizedSecrets: false, identity: context.ExecutionIdentity, connectionCatalog: _connectionCatalog);

        ConnectionDeclarations.NoteResolved(opened, unresolvedTarget, target, unresolvedOptions, options);

        // Resolve path for file-based connectors
        if (FileConnectorTypes.Contains(connectionType ?? string.Empty))
        {
            target = context.ResolvePath(target);
            // Empty targets are built from options below; ${placeholder} targets defer
            // resolution to use time — both are authorized on the fully resolved path later.
            if (!string.IsNullOrWhiteSpace(target) && !target.Contains("${"))
            {
                target = new FileSystemPolicyAuthorizer(context.SecurityService)
                    .Authorize(context, target, FileSystemAccessKind.Enumerate, validateFileType: false)
                    .CanonicalPath;
            }
        }

        var connector = _connectorRegistry.GetConnector(connectionType ?? string.Empty)
            ?? throw new ExecutionException($"Connection type '{connectionType}' is not registered.");

        // #181 (D-6): a file connection rejects an option it does not honor, whichever statement supplies it.
        FileConnectorOptionValidator.Validate(connector, options.Keys);
        PgpCryptoPolicy.ApplyToConnection(connector, options, context, config, _logger, "ALTER CONNECTION");

        if (string.IsNullOrEmpty(target) && options.Count > 0)
        {
            try { target = connector.BuildConnectionString(options); }
            catch (Exception ex) { throw new ExecutionException($"Failed to build connection string: {ex.Message}"); }
        }

        // Security Hardening: authorize connector type + destination host before creating the
        // data source (before any DNS resolution / connection attempt).
        new ConnectorPolicyAuthorizer(context.SecurityService).Authorize(
            context, connectionType ?? string.Empty, connector.GetHost(target, options), target);

        var newDs = connector.CreateDataSource(context, target, options);
        if (ConnectionDeclarations.LineageNameWarning(stmt.ConnectionName, lineageName, existingDs, opened, isShared: false, connectionType, declaredTarget.Length == 0 ? null : target, options) is { } warning)
            _logger.Warning("{Warning}", warning);

        if (context.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would alter connection '{stmt.ConnectionName}'", ConsoleColor.Yellow);
            return;
        }

        await existingDs.DisposeAsync();
        ConnectionDeclarations.Record(newDs, declaredTarget, opened, stmt, existingDs, lineageName);
        context.Connections[stmt.ConnectionName] = newDs;
        _logger.WriteLine($"Connection '{stmt.ConnectionName}' altered.", ConsoleColor.Green);

        context.LastResult = new DataTable();
    }

    /// <summary>
    /// Replaces <c>${NAME}</c> with the host environment variable. COMPAT_BREAK: 0.22.0 — a name
    /// must be in Security:AllowedEnvVars, the same list ENV() uses; a hosted script could otherwise
    /// read the service's own secrets (Portal__Jwt__Secret) into a connection it controls.
    /// </summary>
    private string Interpolate(string value, IExecutionContext context)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return Regex.Replace(value, @"\${(\w+)}", m =>
        {
            var varName = m.Groups[1].Value;
            context.SecurityService.ValidateEnvVar(varName);
            var envValue = Environment.GetEnvironmentVariable(varName);
            if (envValue == null)
                _logger.Warning("ALTER CONNECTION: environment variable '{VarName}' is not set; placeholder left as-is.", varName);
            return envValue ?? m.Value;
        });
    }

    private string StringifyOption(object? val)
    {
        if (val is bool b) return b ? "ON" : "OFF";
        return val?.ToString() ?? "";
    }
}
