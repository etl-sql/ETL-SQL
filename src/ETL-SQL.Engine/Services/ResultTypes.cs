using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Works out the declared type of each column that a query returns (#634): a column keeps the type of its table, and
/// CAST gives one. It comes from the statement and never from the values, so it is the same on every path that can run
/// the query. A column has no type when nothing declares it, as for <c>a + b</c>.
/// </summary>
internal static class ResultTypes
{
    /// <summary>Gives the batches of a query that ran in the engine their types. The batches must be new ones of that query.</summary>
    public static async IAsyncEnumerable<DataTable> StampAsync(SelectStatement statement, IAsyncEnumerable<DataTable> batches, IExecutionContext context)
    {
        // A type kept from an earlier read, as in a loop, must not stand in for this one.
        foreach (var table in TablesOf(statement)) context.ForgetReturnedSchema(table);

        IReadOnlyList<DeclaredType?>? types = null;
        await foreach (var batch in batches)
        {
            if (batch.Schema.ColumnCount > 0)
            {
                types ??= For(batch.Schema.ColumnNames, OfSelect(statement, context, hasRun: true));
                batch.Schema.SetTypes(types);
            }
            yield return batch;
        }
    }

    /// <summary>
    /// The columns of a query that has not run yet. Null if they can't be known without running it, or if a database
    /// could run it: that database then says which types it returns.
    /// </summary>
    public static TableSchema? BeforeRun(Statement? query, IExecutionContext context)
    {
        if (query is null or { Ctes.Count: > 0 }) return null;
        if (query is SelectStatement select) return ToSchema(OfSelect(select, context, hasRun: false));
        if (query is not SetOperationStatement { ByName: false } set) return null;
        if (BeforeRun(set.Left, context) is not { } left) return null;
        left.SetTypes(OfSetOperation(set.Operation, left, BeforeRun(set.Right, context)));
        return left;
    }

    /// <summary>The rows of EXCEPT and INTERSECT all come from the left side. A UNION has rows of both.</summary>
    public static IReadOnlyList<DeclaredType?> OfSetOperation(SetOpType operation, TableSchema? left, TableSchema? right) =>
        Enumerable.Range(0, (left ?? right)?.ColumnCount ?? 0).Select(i => operation is SetOpType.UNION or SetOpType.UNION_ALL
            ? DeclaredType.Common(left?.TypeAt(i), right?.TypeAt(i))
            : left?.TypeAt(i)).ToList();

    private static List<(string? Name, DeclaredType? Type)>? OfSelect(SelectStatement statement, IExecutionContext context, bool hasRun)
    {
        var tables = new List<Source>();
        foreach (var table in TablesOf(statement))
        {
            var schema = SchemaOf(table, context, hasRun);
            if (schema == null && !hasRun) return null;
            tables.Add(new Source(StarSource.Of(table, [], joined: false), schema));
        }

        var result = new List<(string?, DeclaredType?)>();
        foreach (var column in statement.Columns)
        {
            if (!StarSources.IsStar(column.Expression, out var qualifier))
            {
                result.Add((column.Alias ?? LastPart(column.Expression), Of(column.Expression, tables, context)));
                continue;
            }
            foreach (var table in StarTables(statement, tables).Where(table => qualifier == null || table.Names.Answers(qualifier)))
            {
                if (table.Schema == null) return null;
                var own = new[] { table };
                var columns = table.Schema.ColumnNames.Select(name => (name, (Expression)new IdentifierExpression(name)));
                if (column.Expression is StarExpression star)
                    result.AddRange(QueryMetadataHelper.ApplyModifiers(star, columns, table.Schema)
                        .Select(item => (item.Alias, Of(item.Expression, star.Replace.Any(replaced => ReferenceEquals(replaced.Value, item.Expression)) ? tables : own, context))));
                else
                    for (var i = 0; i < table.Schema.ColumnCount; i++) result.Add((table.Schema.GetName(i), table.Schema.TypeAt(i)));
            }
        }
        return result;
    }

    private static DeclaredType? Of(Expression expression, IReadOnlyList<Source> tables, IExecutionContext context)
    {
        switch (expression)
        {
            case IdentifierExpression column:
                return OfColumn(column.Name, tables);
            case CaseExpression choice:
                return OfAll(choice.WhenClauses.Select(when => when.Result).Append(choice.ElseResult));
            case FunctionCallExpression { Window: null, WindowName: null } call when !context.TryGetFunction(call.FunctionName, out _):
                return (call.FunctionName.ToUpperInvariant(), call.Arguments) switch
                {
                    ("CAST" or "TRY_CAST", [_, LiteralExpression { Value: string type }]) => DeclaredType.Of(type),
                    ("MIN" or "MAX" or "NULLIF", [var value, ..]) => Of(value, tables, context),
                    ("COALESCE" or "ISNULL" or "IFNULL" or "NVL", var values) => OfAll(values),
                    ("IIF", [_, var yes, var no]) => OfAll([yes, no]),
                    _ => null
                };
            default:
                return null;
        }

        // NULL fits every type, so it takes none away.
        DeclaredType? OfAll(IEnumerable<Expression?> values)
        {
            DeclaredType? common = null;
            foreach (var value in values)
            {
                if (value is null or LiteralExpression { Value: null }) continue;
                if (Of(value, tables, context) is not { } type || common != null && common != type) return null;
                common = type;
            }
            return common;
        }
    }

    private static DeclaredType? OfColumn(string name, IReadOnlyList<Source> tables)
    {
        var dot = name.LastIndexOf('.');
        if (dot > 0)
        {
            var named = tables.Where(table => table.Names.Answers(name[..dot])).ToList();
            return named is [{ Schema: { } schema }] ? schema.TypeOf(name[(dot + 1)..]) : null;
        }
        // A table whose columns are not known could have the name too.
        if (tables.Any(table => table.Schema == null)) return null;
        var types = tables.Where(table => table.Schema!.Contains(name)).Select(table => table.Schema!.TypeOf(name)).Distinct().ToList();
        return types is [var only] ? only : null;
    }

    private static TableSchema? SchemaOf(TableReference table, IExecutionContext context, bool hasRun)
    {
        var schema = hasRun ? context.ReturnedSchema(table) : null;
        if (schema == null)
        {
            if (table.FunctionCall != null || table.ValuesRows != null || table.TableOperators.Count > 0) return null;
            if (table.Subquery != null)
                schema = BeforeRun(table.Subquery, context);
            else if (table is { ConnectionName: null, DatabaseName: null, SchemaName: null }
                && (context.LocalSources.TryGetValue(table.TableName, out var source) || context.Connections.TryGetValue(table.TableName, out source)))
                schema = source.DeclaredSchema;
        }
        if (schema == null || table.ColumnAliases is not { Count: > 0 } names) return schema;
        if (names.Count != schema.ColumnCount) return null;
        var renamed = new TableSchema(names);
        renamed.SetTypes(Enumerable.Range(0, names.Count).Select(schema.TypeAt).ToList());
        return renamed;
    }

    /// <summary>The types by position. None at all if the result has other columns than the statement says.</summary>
    private static IReadOnlyList<DeclaredType?> For(IReadOnlyList<string> names, List<(string? Name, DeclaredType? Type)>? columns)
    {
        if (columns == null || columns.Count != names.Count) return new DeclaredType?[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            // A repeated name gets a number: v, v_1.
            var name = columns[i].Name;
            if (name != null && !names[i].Equals(name, StringComparison.OrdinalIgnoreCase)
                && !names[i].StartsWith(name + "_", StringComparison.OrdinalIgnoreCase)) return new DeclaredType?[names.Count];
        }
        return columns.Select(column => column.Type).ToList();
    }

    private static TableSchema? ToSchema(List<(string? Name, DeclaredType? Type)>? columns)
    {
        if (columns == null) return null;
        var schema = new TableSchema(TableSchema.MakeUnique(columns.Select((column, i) => column.Name ?? ETL_SQL.Data.GeneratedColumns.Name(i + 1)).ToList()));
        schema.SetTypes(columns.Select(column => column.Type).ToList());
        return schema;
    }

    private static IEnumerable<TableReference> TablesOf(SelectStatement statement)
    {
        if (statement.FromTable != null) yield return statement.FromTable;
        foreach (var join in statement.Joins ?? []) yield return join.Table;
    }

    private static IEnumerable<Source> StarTables(SelectStatement statement, List<Source> tables)
    {
        var first = statement.FromTable == null ? 0 : 1;
        return tables.Where((_, i) => i < first || OuterJoinShape.AddsColumns(statement.Joins[i - first]));
    }

    private static string? LastPart(Expression expression) => (expression as IdentifierExpression)?.Name.Split('.').Last();

    private sealed record Source(StarSource Names, TableSchema? Schema);
}
