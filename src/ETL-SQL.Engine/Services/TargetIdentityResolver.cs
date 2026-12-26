using System;
using System.IO;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Pure, side-effect-free target identity resolver (issue #166 / DESIGN-166a §4.1).
/// Mirrors the branch order of <see cref="DataSourceManager"/> without creating, opening,
/// or mutating any data source.
/// </summary>
public static class TargetIdentityResolver
{
    /// <summary>
    /// True for acknowledgment-only streaming sinks deferred from initial <c>ROWS_WRITTEN</c> (PO D-7).
    /// </summary>
    public static bool IsStreamingSink(IDataSource destination)
    {
        if (destination is IEngineLocalDataSource) return false;
        var kind = MutationGuard.WriteKind(destination);
        return kind is EffectKind.Http or EffectKind.MessagePublish or EffectKind.EmailSubmit or EffectKind.Unclassified;
    }

    /// <summary>
    /// Resolves <paramref name="table"/> to a canonical <see cref="TargetIdentity"/> without side effects.
    /// Excluded targets (subqueries, VALUES, table functions, <c>eng.*</c> virtual tables, views) throw
    /// <see cref="ExecutionException"/>. Unknown non-excluded references return a synthetic identity so
    /// <c>ASSERT JOB</c> reports <c>unevaluated: unobserved</c> (including typos with <c>= 0</c>).
    /// </summary>
    public static TargetIdentity Resolve(
        TableReference table,
        IExecutionContext context,
        out bool isUnqualifiedPredicate)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(context);

        if (table.Subquery != null)
            throw new ExecutionException($"Subquery is not a valid write-metric target (line {table.Line}).", null, table.Line, table.Column);
        if (table.ValuesRows != null)
            throw new ExecutionException($"VALUES constructor is not a valid write-metric target (line {table.Line}).", null, table.Line, table.Column);
        if (table.FunctionCall != null)
            throw new ExecutionException($"Table function '{table.FunctionCall.FunctionName}' is not a valid write-metric target (line {table.Line}).", null, table.Line, table.Column);

        if (IsEngineVirtualTableReference(table))
            throw new ExecutionException($"Engine virtual table '{table.FullyQualifiedName}' is not a valid write-metric target (line {table.Line}).", null, table.Line, table.Column);

        string name = table.ConnectionName ?? table.TableName;
        isUnqualifiedPredicate = table.ConnectionName == null && table.DatabaseName == null && table.SchemaName == null;

        if (table.ConnectionName == null && context.VarContext.TryGetView(name, out _))
            throw new ExecutionException($"View '{name}' is read-only and is not a valid write-metric target (line {table.Line}).", null, table.Line, table.Column);

        // 1. Temp table (#t / &t): never creates an entry in context.Connections (V-37).
        if (table.ConnectionName == null && (table.TableName.StartsWith('#') || table.TableName.StartsWith('&')))
        {
            return new TargetIdentity(
                TargetKind.Temp,
                ConnectionIdentity: null,
                ObjectName: table.TableName,
                DisplayName: TargetIdentity.SanitizeDisplayName(table.TableName));
        }

        // 2. Local CTE / session-local source.
        if (table.ConnectionName == null && context.LocalSources.ContainsKey(name))
        {
            isUnqualifiedPredicate = false;
            return new TargetIdentity(
                TargetKind.Local,
                ConnectionIdentity: null,
                ObjectName: table.TableName,
                DisplayName: TargetIdentity.SanitizeDisplayName(table.TableName));
        }

        // 3. Connection-backed or existing session-registered source.
        IDataSource? connSource = null;
        if (!context.Connections.TryGetValue(name, out connSource)
            && context is Evaluator { IsWhatIf: true } ev)
        {
            ev.PreviewConnections.TryGetValue(name, out connSource);
        }

        if (connSource != null)
        {
            isUnqualifiedPredicate = false;
            return ResolveFromDataSource(table, name, connSource, context);
        }

        // 4. Unresolved non-excluded reference (e.g. typo dw.sales.fact_ordrs or bare unknown table).
        if (table.ConnectionName != null)
        {
            var connAlias = table.ConnectionName;
            var objName = BuildDatabaseObjectName(table, connSource: null);
            var connIdentity = context.CatalogBackedConnections.TryGetValue(connAlias, out var catType)
                ? $"catalog:{connAlias.ToLowerInvariant()}:{catType.ToLowerInvariant()}"
                : $"script:{connAlias.ToLowerInvariant()}";
            return new TargetIdentity(
                TargetKind.Database,
                connIdentity,
                objName,
                TargetIdentity.SanitizeDisplayName(table.FullyQualifiedName));
        }

        var syntheticKind = table.SchemaName != null || table.DatabaseName != null
            ? TargetKind.Database
            : TargetKind.Local;
        var syntheticObj = syntheticKind == TargetKind.Database
            ? BuildDatabaseObjectName(table, connSource: null)
            : table.TableName;
        return new TargetIdentity(
            syntheticKind,
            ConnectionIdentity: null,
            syntheticObj,
            TargetIdentity.SanitizeDisplayName(table.FullyQualifiedName));
    }

    /// <summary>Resolves identity when the caller already holds the resolved <see cref="IDataSource"/> destination.</summary>
    public static TargetIdentity ResolveWithDestination(
        TableReference table,
        IDataSource destination,
        IExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(context);

        if (table.ConnectionName == null && (table.TableName.StartsWith('#') || table.TableName.StartsWith('&')))
        {
            return new TargetIdentity(
                TargetKind.Temp,
                ConnectionIdentity: null,
                ObjectName: table.TableName,
                DisplayName: TargetIdentity.SanitizeDisplayName(table.TableName));
        }

        var name = table.ConnectionName ?? table.TableName;
        return ResolveFromDataSource(table, name, destination, context);
    }

    private static TargetIdentity ResolveFromDataSource(
        TableReference table,
        string aliasOrName,
        IDataSource source,
        IExecutionContext context)
    {
        if (source is IEngineLocalDataSource)
        {
            if (table.ConnectionName == null && (table.TableName.StartsWith('#') || table.TableName.StartsWith('&')))
            {
                return new TargetIdentity(
                    TargetKind.Temp,
                    ConnectionIdentity: null,
                    ObjectName: table.TableName,
                    DisplayName: TargetIdentity.SanitizeDisplayName(table.TableName));
            }
            return new TargetIdentity(
                TargetKind.Local,
                ConnectionIdentity: null,
                ObjectName: table.TableName,
                DisplayName: TargetIdentity.SanitizeDisplayName(table.FullyQualifiedName));
        }

        var connIdentity = context.CatalogBackedConnections.TryGetValue(aliasOrName, out var catType)
            ? $"catalog:{aliasOrName.ToLowerInvariant()}:{catType.ToLowerInvariant()}"
            : $"script:{aliasOrName.ToLowerInvariant()}:{source.ConnectorType.ToLowerInvariant()}";

        // File checked BEFORE Database, matching MutationGuard.WriteKind.
        if (source is IFileBackedDataSource || (source is not IDatabaseSource && !IsStreamingSink(source) && !string.IsNullOrWhiteSpace(source.Path)))
        {
            var rawPath = source.Path ?? table.TableName;
            string canonicalPath;
            try
            {
                canonicalPath = Path.GetFullPath(context.ResolvePath(rawPath));
            }
            catch
            {
                canonicalPath = rawPath;
            }
            var display = table.ConnectionName != null
                ? table.FullyQualifiedName
                : aliasOrName;
            return new TargetIdentity(
                TargetKind.File,
                connIdentity,
                canonicalPath,
                TargetIdentity.SanitizeDisplayName(display));
        }

        if (IsStreamingSink(source))
        {
            var rawStream = !string.IsNullOrWhiteSpace(source.Path)
                ? source.Path
                : table.TableName;
            var objName = TargetIdentity.SanitizeStreamObject(rawStream);
            var display = TargetIdentity.SanitizeDisplayName(table.FullyQualifiedName);
            return new TargetIdentity(TargetKind.Stream, connIdentity, objName, display);
        }

        var dbObject = BuildDatabaseObjectName(table, source);
        return new TargetIdentity(
            TargetKind.Database,
            connIdentity,
            dbObject,
            TargetIdentity.SanitizeDisplayName(table.FullyQualifiedName));
    }

    private static string BuildDatabaseObjectName(TableReference table, IDataSource? connSource)
    {
        if (table.ConnectionName == null)
        {
            if (table.DatabaseName != null || table.SchemaName != null)
            {
                return (table.DatabaseName != null ? table.DatabaseName + "." : "")
                    + (table.SchemaName != null ? table.SchemaName + "." : "")
                    + table.TableName;
            }
            if (!string.IsNullOrWhiteSpace(connSource?.Path))
                return connSource.Path;
            return table.TableName;
        }

        return (table.DatabaseName != null ? table.DatabaseName + "." : "")
            + (table.SchemaName != null ? table.SchemaName + "." : "")
            + table.TableName;
    }

    internal static bool IsEngineVirtualTableReference(TableReference table) =>
        table.ConnectionName != null
        && table.ConnectionName.Equals("eng", StringComparison.OrdinalIgnoreCase);
}
