using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// Rejects a column name a SELECT cannot resolve, before the statement runs. The row evaluator
/// reads an unknown name as NULL, so without this a misspelt column returned NULLs and the script
/// succeeded.
/// <para>
/// The check is deliberately narrow: it only runs when every source of the statement is a temp
/// table that already exists with known columns, or a file whose connector names its columns
/// without reading rows (#181), read by its connection name or qualified (`conn.FILE`), because
/// only then is the full set of names known before
/// execution. Anything else (other files, connections, subqueries, CTEs, APPLY, PIVOT) is left
/// to the row evaluator, which fails on an unknown name when it reads a row.
/// </para>
/// </summary>
internal static class SelectColumnBinder
{
    // Bare words some functions take as their first argument: date parts and type names.
    private static readonly HashSet<string> FunctionKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "year", "yy", "yyyy", "quarter", "qq", "q", "month", "mm", "m", "dayofyear", "dy", "y",
        "day", "dd", "d", "week", "wk", "ww", "weekday", "dw", "w", "hour", "hh", "minute", "mi", "n",
        "second", "ss", "s", "millisecond", "ms", "microsecond", "mcs", "nanosecond", "ns",
        "iso_week", "isowk", "isoww", "tzoffset", "tz", "epoch", "dow", "doy", "isoyear", "decade",
        "century", "millennium",
        "int", "integer", "bigint", "smallint", "tinyint", "bit", "decimal", "numeric", "money",
        "float", "real", "double", "varchar", "nvarchar", "char", "nchar", "text", "ntext", "string",
        "date", "datetime", "datetime2", "smalldatetime", "time", "datetimeoffset", "boolean", "bool",
        "uniqueidentifier", "varbinary", "binary", "json", "xml",
    };

    internal static bool IsFunctionKeyword(string name) => FunctionKeywords.Contains(name);

    public static async Task ValidateAsync(SelectStatement stmt, IExecutionContext context)
    {
        // COMPAT_BREAK: 0.25
        if (stmt.IntoTable != null && stmt.Columns.Any(column => column.Alias != null && string.IsNullOrWhiteSpace(column.Alias)))
            throw new ExecutionException("SELECT INTO requires a nonempty output column name.", null, stmt.Line, stmt.Column);
        if (stmt.Ctes is { Count: > 0 } || stmt.FromTable == null) return;

        var sources = new List<(TableReference Table, HashSet<string> Columns)>();
        foreach (var table in new[] { stmt.FromTable }.Concat(stmt.Joins?.Select(j => j.Table) ?? Enumerable.Empty<TableReference>()))
        {
            var columns = await KnownColumnsAsync(table, context);
            if (columns == null) return;
            sources.Add((table, columns));
        }
        if (stmt.Joins?.Any(j => j.IsApply || j.IsFuzzy || j.IsAsof) == true) return;

        // #181 C1-F2: a select-list expression sees only the aliases to its left (lateral aliases), never its own,
        // so `ghost AS ghost` cannot hide an unknown input column. The other clauses see every output alias.
        var lateral = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in stmt.Columns)
        {
            Walk(column.Expression, functionArgument: false, sources, lateral, context);
            if (!string.IsNullOrEmpty(column.Alias)) lateral.Add(column.Alias);
        }
        var aliases = lateral;

        var roots = new List<AstNode?>();
        roots.Add(stmt.WhereClause);
        if (stmt.GroupBy != null) roots.AddRange(stmt.GroupBy);
        roots.Add(stmt.HavingClause);
        if (stmt.OrderBy != null) roots.AddRange(stmt.OrderBy);
        roots.Add(stmt.QualifyClause);
        if (stmt.Joins != null) roots.AddRange(stmt.Joins.Select(j => (AstNode?)j.Condition));

        foreach (var root in roots)
            Walk(root, functionArgument: false, sources, aliases, context);
    }

    private static async Task<HashSet<string>?> KnownColumnsAsync(TableReference table, IExecutionContext context)
    {
        // COMPAT_BREAK: 0.24 — an unknown name on a file with no rows used to become an empty column.
        // #181: a file whose columns the connector can name without reading rows binds like a temp
        // table, so an unknown name fails whether or not the file has rows. An empty set is a file
        // with no columns at all, where every name is unknown.
        // C1-F1: a qualified read (`conn.FILE`) resolves through the connection's WithTable, as the read does; it
        // binds the same way when that is still the file (an EXCEL sheet name, for example, is not).
        if (table.Subquery == null && table.FunctionCall == null && table.ValuesRows == null
            && table.DatabaseName == null && table.SchemaName == null
            && table.TableOperators.Count == 0
            && !context.LocalSources.ContainsKey(table.ConnectionName ?? table.TableName)
            && context.Connections.TryGetValue(table.ConnectionName ?? table.TableName, out var connection)
            && connection is IFileBackedDataSource
            && (table.ConnectionName == null ? connection : connection.WithTable(table.TableName)) is IFileBackedDataSource file)
        {
            var schema = await file.GetReadSchemaAsync(context.CancellationToken);
            return schema == null ? null : new HashSet<string>(schema, StringComparer.OrdinalIgnoreCase);
        }

        if (table.Subquery != null || table.FunctionCall != null || table.ValuesRows != null
            || table.ConnectionName != null || table.DatabaseName != null || table.SchemaName != null
            || table.TableOperators.Count > 0
            || !(table.TableName.StartsWith('#') || table.TableName.StartsWith('&'))
            || context.LocalSources.ContainsKey(table.TableName)
            || !context.Connections.TryGetValue(table.TableName, out var source)
            || source is not InMemoryDataSource memory)
            return null;

        var columns = new HashSet<string>(await ((IDataSource)memory).GetColumnsAsync(context.CancellationToken), StringComparer.OrdinalIgnoreCase);
        if (memory.SourceAliases is { } aliases)
            foreach (var name in aliases.ColumnNames)
                if (columns.Contains(name)) columns.UnionWith(aliases.EnumerateAliasesOf(name));
        return columns.Count == 0 ? null : columns;
    }

    private static void Walk(object? node, bool functionArgument, List<(TableReference Table, HashSet<string> Columns)> sources,
        HashSet<string> aliases, IExecutionContext context)
    {
        switch (node)
        {
            case null:
            case Statement:
            case TableReference:
            case SubqueryExpression:
                // A subquery binds its own names and may refer to this statement's columns.
                return;
            case IdentifierExpression id:
                Check(id, functionArgument, sources, aliases, context);
                return;
            case FunctionCallExpression call:
                foreach (var argument in call.Arguments)
                    Walk(argument, functionArgument: true, sources, aliases, context);
                Walk(call.Window, false, sources, aliases, context);
                Walk(call.Filter, false, sources, aliases, context);
                if (call.WithinGroupOrderBy != null)
                    foreach (var order in call.WithinGroupOrderBy) Walk(order, false, sources, aliases, context);
                return;
            case AstNode ast:
                foreach (var property in ast.GetType().GetProperties())
                {
                    if (property.GetIndexParameters().Length > 0 || property.PropertyType == typeof(string)) continue;
                    var value = property.GetValue(ast);
                    if (value is AstNode child) Walk(child, false, sources, aliases, context);
                    else if (value is IEnumerable items and not string)
                        foreach (var item in items)
                            if (item is AstNode element) Walk(element, false, sources, aliases, context);
                }
                return;
        }
    }

    private static void Check(IdentifierExpression id, bool functionArgument, List<(TableReference Table, HashSet<string> Columns)> sources,
        HashSet<string> aliases, IExecutionContext context)
    {
        var name = id.Name;
        // `t.*` reaches here as an identifier; star expansion reports its own unknown qualifier.
        if (string.IsNullOrEmpty(name) || name == "*" || name.EndsWith(".*", StringComparison.Ordinal) || name.StartsWith('@')) return;

        var dot = name.IndexOf('.');
        if (dot < 0)
        {
            if (sources.Any(s => s.Columns.Contains(name)) || aliases.Contains(name)) return;
            if (functionArgument && FunctionKeywords.Contains(name)) return;
            if (IsNonColumnName(name, context)) return;
            throw Unknown(id, sources);
        }

        var qualifier = name[..dot];
        var rest = name[(dot + 1)..];
        var column = rest.Split('.')[0];
        // `conn.FILE.col` names the connection, the table and the column; the evaluator reads it as `FILE.col`.
        var parts = rest.Split('.');
        if (parts.Length == 2 && sources.Any(s => string.Equals(s.Table.ConnectionName, qualifier, StringComparison.OrdinalIgnoreCase)
            && string.Equals(s.Table.TableName, parts[0], StringComparison.OrdinalIgnoreCase) && s.Columns.Contains(parts[1]))) return;

        var owners = sources.Where(s => Names(s.Table, qualifier)).ToList();
        if (owners.Count > 0)
        {
            if (owners.Any(s => s.Columns.Contains(column) || s.Columns.Contains(name))) return;
            throw Unknown(id, owners);
        }

        // `col.field` reads a member of a column value.
        if (sources.Any(s => s.Columns.Contains(qualifier) || s.Columns.Contains(name))) return;
        if (IsNonColumnName(name, context)) return;
        throw Unknown(id, sources);
    }

    private static bool Names(TableReference table, string qualifier) =>
        string.Equals(table.Alias, qualifier, StringComparison.OrdinalIgnoreCase)
        || string.Equals(table.TableName, qualifier, StringComparison.OrdinalIgnoreCase);

    // Names the evaluator resolves without a row: connections, no-argument functions such as
    // CURRENT_TIMESTAMP, and Docker connection strings.
    private static bool IsNonColumnName(string name, IExecutionContext context) =>
        context.Connections.ContainsKey(name)
        || context.FunctionRegistry.IsRegistered(name)
        || name.Contains(".CONNECTION_STRING", StringComparison.OrdinalIgnoreCase);

    private static ExecutionException Unknown(IdentifierExpression id, IEnumerable<(TableReference Table, HashSet<string> Columns)> sources)
    {
        var known = string.Join("; ", sources.Select(s =>
            $"{s.Table.Alias ?? (s.Table.ConnectionName != null ? s.Table.ConnectionName + "." + s.Table.TableName : s.Table.TableName)}: {(s.Columns.Count == 0 ? "(no columns)" : string.Join(", ", s.Columns))}"));
        return new ExecutionException($"Unknown column '{id.Name}' in SELECT. Known columns: {known}.", null, id.Line, id.Column);
    }
}
