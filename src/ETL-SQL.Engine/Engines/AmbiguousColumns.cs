using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Engine.Engines;

/// <summary>
/// Refuses a column name without a table that two joined tables have (#475). The name meant the left table when the join ran
/// in memory and the right table when it spilled. A table whose columns are not known yet is left out: a table function names
/// its columns when it has run, so <see cref="JoinEngine"/> asks again then.
/// </summary>
internal static class AmbiguousColumns
{
    private sealed record Source(TableReference Table, HashSet<string> Columns, bool AddsColumns)
    {
        public string Name { get; } = Table.Alias ?? OuterJoinShape.OperatorAliases(Table).FirstOrDefault() ?? Table.TableName;
    }

    /// <summary>The names that one clause uses, and its subqueries.</summary>
    private sealed class Names
    {
        public List<IdentifierExpression> WithoutTable { get; } = [];
        public List<Statement> Subqueries { get; } = [];
        public bool IsEmpty => WithoutTable.Count == 0 && Subqueries.Count == 0;
    }

    // COMPAT_BREAK: 0.24 — such a name used to find one of the tables.
    public static async Task RefuseAsync(SelectStatement statement, IExecutionContext context)
    {
        if (statement.Joins is not { Count: > 0 } joins) return;

        // A condition can use the tables up to its own join.
        var conditions = joins.Select(join => Collect([join.Condition, join.IsApply ? ApplyInput(join.Table) : null], new Names())).ToList();
        var clauses = OfClauses(statement);
        if (clauses.IsEmpty && conditions.All(names => names.IsEmpty)) return;

        var sources = new List<Source>();
        await AddAsync(statement.FromTable, true);
        for (int i = 0; i < joins.Count; i++)
        {
            await AddAsync(joins[i].Table, OuterJoinShape.AddsColumns(joins[i]));
            var table = joins[i].Table;
            await CheckAsync(conditions[i], sources.Where(source => source.AddsColumns || ReferenceEquals(source.Table, table)).ToList(), context);
        }
        await CheckAsync(clauses, sources.Where(source => source.AddsColumns).ToList(), context);

        async Task AddAsync(TableReference table, bool addsColumns)
        {
            if (await ColumnsOfAsync(table, context) is { } columns)
                sources.Add(new Source(table, columns, addsColumns));
        }
    }

    private static async Task CheckAsync(Names names, List<Source> sources, IExecutionContext context)
    {
        if (names.IsEmpty || sources.Count < 2) return;
        var used = names.WithoutTable.ToList();
        foreach (var subquery in names.Subqueries) used.AddRange(await OuterNamesAsync(subquery, context));
        foreach (var id in used)
        {
            var owners = sources.Where(source => source.Columns.Contains(id.Name)).ToList();
            if (owners.Count < 2 || sources.Any(source => source.Name.Equals(id.Name, StringComparison.OrdinalIgnoreCase))) continue;
            throw new ExecutionException(
                $"Ambiguous column name '{id.Name}': {string.Join(" and ", owners.Select(owner => owner.Name))} have it. Name the table, as in {owners[0].Name}.{id.Name}.",
                null, id.Line, id.Column);
        }
    }

    /// <summary>The names in a subquery that its own tables do not have, so they are columns of the outer query.</summary>
    private static async Task<List<IdentifierExpression>> OuterNamesAsync(Statement query, IExecutionContext context)
    {
        if (query is SetOperationStatement set)
            return [.. await OuterNamesAsync(set.Left, context), .. await OuterNamesAsync(set.Right, context)];
        if (query is not SelectStatement select) return [];

        var joins = select.Joins ?? [];
        var names = Collect(joins.Select(join => join.Condition), OfClauses(select));
        if (names.IsEmpty) return [];

        // A select item can use the alias of an item before it.
        var own = select.Columns.Select(column => column.Alias).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var table in joins.Select(join => join.Table).Prepend(select.FromTable))
        {
            if (table == null || IsDual(table)) continue;
            // An unknown table could have the name.
            if (await ColumnsOfAsync(table, context) is not { } columns) return [];
            own.UnionWith(columns);
        }
        var found = names.WithoutTable.ToList();
        foreach (var subquery in names.Subqueries) found.AddRange(await OuterNamesAsync(subquery, context));
        return found.Where(id => !own.Contains(id.Name)).ToList();
    }

    private static bool IsDual(TableReference table) =>
        table is { Subquery: null, FunctionCall: null, ConnectionName: null } && table.TableName.Equals("DUAL", StringComparison.OrdinalIgnoreCase);

    private static async Task<HashSet<string>?> ColumnsOfAsync(TableReference table, IExecutionContext context)
    {
        IEnumerable<string>? columns;
        if (table.ColumnAliases is not { Count: > 0 } && StarSource.IsDirectory(table, context))
        {
            columns = DirectoryListing.CreateSchema().GetNamesWithAliases();
        }
        else
        {
            // The query of a view names the columns without running it.
            if (table is { ConnectionName: null, SchemaName: null, Subquery: null, FunctionCall: null, TableOperators.Count: 0, ColumnAliases: null }
                && context.VarContext.TryGetView(table.TableName, out var view) && view != null)
                table = new TableReference(table.TableName, alias: table.Alias, subquery: view.Query);
            try
            {
                columns = await OuterJoinShape.ColumnsOfAsync(table, context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The query reads this table next and reports the problem itself.
                context.Logger.Debug("The columns of {Table} are not known before the join: {Message}", table.TableName, ex.Message);
                return null;
            }
        }
        return columns == null ? null : new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>What the right side of an APPLY reads from the tables on its left.</summary>
    private static object? ApplyInput(TableReference table) =>
        table.Subquery != null ? new SubqueryExpression(table.Subquery) : table.FunctionCall?.Arguments;

    private static Names OfClauses(SelectStatement statement)
    {
        var names = Collect([
            statement.Columns.Select(column => column.Expression), statement.WhereClause, statement.GroupBy,
            statement.GroupingSet?.GroupSets, statement.WindowDefinitions], new Names());

        // After grouping, a row has the output columns. Without it a row still has the columns of the tables: only a whole
        // ORDER BY item and the result of a window function are output columns there.
        var outputs = Outputs(statement.Columns);
        var grouped = statement.GroupBy != null || statement.GroupingSet != null || statement.GroupByAll || statement.HavingClause != null
            || statement.Columns.Any(column => HasAggregate(column.Expression));
        Walk(statement.HavingClause, names, outputs);
        Walk(statement.QualifyClause, names, grouped ? outputs
            : Outputs(statement.Columns.Where(column => WindowEngine.ContainsWindowFunction(column.Expression))));
        foreach (var item in statement.OrderBy ?? [])
            Walk(item.Expression, names, grouped || item.Expression is IdentifierExpression ? outputs : null);
        return names;
    }

    private static bool HasAggregate(Expression expression) => expression switch
    {
        FunctionCallExpression call => AggregateEngine.IsAggregateFunction(call) || call.Arguments.Any(HasAggregate),
        BinaryExpression binary => HasAggregate(binary.Left) || HasAggregate(binary.Right),
        _ => false,
    };

    /// <summary>The names that mean one output column. A star gives every name.</summary>
    private static HashSet<string> Outputs(IEnumerable<SelectColumn> columns)
    {
        var names = columns.Select(column => StarSources.IsStar(column.Expression, out _) ? "*"
            : column.Alias ?? (column.Expression as IdentifierExpression)?.Name.Split('.')[^1]).OfType<string>();
        return names.GroupBy(name => name, StringComparer.OrdinalIgnoreCase).Where(group => group.Key == "*" || group.Count() == 1)
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static Names Collect(IEnumerable<object?> nodes, Names names)
    {
        foreach (var node in nodes) Walk(node, names, outputs: null);
        return names;
    }

    private static void Walk(object? node, Names names, HashSet<string>? outputs)
    {
        switch (node)
        {
            case null or string or TableReference:
                return;
            case IdentifierExpression id:
                if (id.Name.Length > 0 && id.Name != "*" && id.Name[0] != '@' && !id.Name.Contains('.')
                    && outputs?.Contains(id.Name) != true && outputs?.Contains("*") != true) names.WithoutTable.Add(id);
                return;
            case SubqueryExpression subquery:
                names.Subqueries.Add(subquery.Query);
                return;
            case Statement statement:
                names.Subqueries.Add(statement);
                return;
            case FunctionCallExpression call:
                // An aggregate and a window function read the rows of the tables, not the output.
                if (call.Window != null || AggregateEngine.IsAggregateFunction(call)) outputs = null;
                foreach (var argument in call.Arguments)
                    if (!IsKeyword(call, argument)) Walk(argument, names, outputs);
                Walk(call.Window, names, outputs);
                Walk(call.WithinGroupOrderBy, names, outputs);
                Walk(call.Filter, names, outputs);
                return;
            case StarExpression star:
                // The modifiers name columns of the star.
                foreach (var (_, value) in star.Replace) Walk(value, names, outputs);
                return;
            case CaseExpression choice:
                Walk(choice.InputExpression, names, outputs);
                foreach (var (condition, result) in choice.WhenClauses)
                {
                    Walk(condition, names, outputs);
                    Walk(result, names, outputs);
                }
                Walk(choice.ElseResult, names, outputs);
                return;
            case AstNode ast:
                foreach (var property in ast.GetType().GetProperties())
                    if (property.GetIndexParameters().Length == 0 && property.PropertyType.IsClass && property.PropertyType != typeof(string))
                        Walk(property.GetValue(ast), names, outputs);
                return;
            case IEnumerable items:
                foreach (var item in items) Walk(item, names, outputs);
                return;
        }
    }

    /// <summary>Whether the argument is a date part, as in <c>DATEPART(year, d)</c>, or a type, as in <c>CONVERT(date, d)</c>.</summary>
    private static bool IsKeyword(FunctionCallExpression call, Expression argument) =>
        argument is IdentifierExpression { Name: var name } && call.Arguments.Count > 1 && Handlers.SelectColumnBinder.IsFunctionKeyword(name)
        && new[] { "DATE", "CAST", "CONVERT", "TRUNC", "EXTRACT", "PARSE" }.Any(part => call.FunctionName.Contains(part, StringComparison.OrdinalIgnoreCase));
}
