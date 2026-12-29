using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Engines;

/// <summary>
/// Turns <c>JOIN ... USING (k)</c> and <c>NATURAL JOIN</c> into joins with <c>ON</c> (#410). Both need the column names of
/// every table, which the parser does not have. <c>*</c> becomes a list of columns, because it has the shared column once,
/// and a bare <c>k</c> becomes the side that has the value: see <see cref="SharedColumnRewriter"/>.
/// </summary>
internal static class UsingJoins
{
    private sealed record VisibleColumn(string Name, Expression Reference);

    public static bool HasAny(SelectStatement statement) => statement.Joins?.Any(join => join.HasSharedColumns) == true;

    public static async Task<SelectStatement> ResolveAsync(SelectStatement statement, IExecutionContext context)
    {
        var visible = await ColumnsAsync(statement.FromTable, context);
        var joins = new List<JoinClause>(statement.Joins.Count);
        var values = new Dictionary<string, Expression>(StringComparer.OrdinalIgnoreCase);
        var subqueries = new List<Statement>();
        var rewriter = new SharedColumnRewriter(values, subqueries.Add);
        foreach (var join in statement.Joins)
        {
            var right = await ColumnsAsync(join.Table, context);
            var resolved = join with { Condition = rewriter.Rewrite(join.Condition) };
            var shared = new List<VisibleColumn>();
            if (join.HasSharedColumns)
            {
                var names = join.IsNatural ? SharedNames(visible, right, join) : join.Using!;
                Expression? condition = null;
                foreach (var name in names)
                {
                    var left = Single(visible, name, "before the join", join);
                    var other = Single(right, name, $"in '{NameOf(join.Table)}'", join);
                    var equal = new BinaryExpression(left, TokenType.EQUALS, other) { Line = join.Line, Column = join.Column };
                    condition = condition == null ? equal : new BinaryExpression(condition, TokenType.AND, equal) { Line = join.Line, Column = join.Column };
                    shared.Add(new VisibleColumn(name, join.JoinType switch
                    {
                        "RIGHT" => other,
                        "FULL" => new FunctionCallExpression("COALESCE", [left, other]),
                        _ => left,
                    }));
                }
                foreach (var column in shared) values[column.Name] = column.Reference;
                resolved = join with { Condition = condition!, Using = null, IsNatural = false };
            }
            joins.Add(resolved);

            var added = OuterJoinShape.AddsColumns(join) ? right : [];
            visible = [.. shared, .. Without(visible, shared), .. Without(added, shared)];
        }

        // ORDER BY k means a select item that has the name k, if there is one.
        var aliases = statement.Columns.Select(column => column.Alias).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var resolvedStatement = statement with
        {
            Joins = joins,
            Columns = statement.Columns.SelectMany(column => Expand(column, visible)).Select(rewriter.Rewrite).ToList(),
            WhereClause = rewriter.RewriteOptional(statement.WhereClause),
            GroupBy = rewriter.Rewrite(statement.GroupBy),
            GroupingSet = statement.GroupingSet is not { } sets ? null
                : new GroupingSetClause(sets.Type, sets.GroupSets.Select(set => rewriter.Rewrite(set)!).ToList()) { Line = sets.Line, Column = sets.Column },
            HavingClause = rewriter.RewriteOptional(statement.HavingClause),
            QualifyClause = rewriter.RewriteOptional(statement.QualifyClause),
            OrderBy = statement.OrderBy?.Select(item => item.Expression is IdentifierExpression { Name: var name } && aliases.Contains(name)
                ? item : item.On(rewriter.Rewrite(item.Expression))).ToList(),
        };
        foreach (var subquery in subqueries) await RequireClearNamesAsync(subquery, values, context);
        return resolvedStatement;
    }

    /// <summary>
    /// A subquery can read the shared column by its bare name. That finds the left table, which is wrong after a RIGHT or
    /// FULL join, so the query has to name the table there.
    /// </summary>
    private static async Task RequireClearNamesAsync(Statement subquery, Dictionary<string, Expression> values, IExecutionContext context)
    {
        var risky = values.Keys.ToList();
        var tokens = new Lexer(subquery.ToSql()).Tokenize();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (!risky.Contains(tokens[i].Value, StringComparer.OrdinalIgnoreCase) || tokens[i].Type == TokenType.STRING_LITERAL) continue;
            if (i > 0 && tokens[i - 1].Type is TokenType.DOT or TokenType.AS || i + 1 < tokens.Count && tokens[i + 1].Type == TokenType.DOT) continue;
            var name = tokens[i].Value;
            if (await HasColumnAsync(subquery, name, context)) continue;
            throw new ExecutionException(
                $"The subquery uses '{name}', which JOIN with USING or NATURAL shares. Name the table, or use COALESCE of both columns.",
                null, subquery.Line, subquery.Column);
        }
    }

    private static async Task<bool> HasColumnAsync(Statement query, string name, IExecutionContext context)
    {
        if (query is SetOperationStatement set)
            return await HasColumnAsync(set.Left, name, context) && await HasColumnAsync(set.Right, name, context);
        if (query is not SelectStatement { FromTable: { } from } select) return false;
        foreach (var table in select.Joins.Select(join => join.Table).Prepend(from))
            if (await OuterJoinShape.ColumnsOfAsync(table, context) is { } columns && columns.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
        return false;
    }

    // t.* still has every column of t, so only a star for all tables changes.
    private static IEnumerable<SelectColumn> Expand(SelectColumn column, List<VisibleColumn> visible)
    {
        if (!StarSources.IsStar(column.Expression, out var qualifier) || qualifier != null) return [column];
        var columns = visible.Select(item => (item.Name, item.Reference)).ToList();
        return column.Expression is StarExpression star
            ? QueryMetadataHelper.ApplyModifiers(star, columns)
            : columns.Select(item => new SelectColumn(item.Reference, item.Name));
    }

    private static IEnumerable<VisibleColumn> Without(List<VisibleColumn> columns, List<VisibleColumn> shared) =>
        columns.Where(column => !shared.Any(item => IsSame(item.Name, column.Name)));

    private static List<string> SharedNames(List<VisibleColumn> left, List<VisibleColumn> right, JoinClause join)
    {
        var names = left.Select(column => column.Name).Where(name => right.Any(column => IsSame(column.Name, name)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count > 0 ? names : throw Error(join,
            $"NATURAL JOIN: '{NameOf(join.Table)}' has no column with the same name as a column before the join. Use ON, or CROSS JOIN.");
    }

    private static Expression Single(List<VisibleColumn> columns, string name, string where, JoinClause join)
    {
        var found = columns.Where(column => IsSame(column.Name, name)).ToList();
        return found.Count switch
        {
            1 => found[0].Reference,
            0 => throw Error(join, $"USING ({name}): there is no column '{name}' {where}."),
            _ => throw Error(join, $"USING ({name}): there is more than one column '{name}' {where}. Use ON and name the table."),
        };
    }

    private static async Task<List<VisibleColumn>> ColumnsAsync(TableReference table, IExecutionContext context)
    {
        var columns = await OuterJoinShape.ColumnsOfAsync(table, context)
            ?? throw new ExecutionException(
                $"JOIN with USING or NATURAL cannot find the columns of '{NameOf(table)}' without reading it. Use ON.", null, table.Line, table.Column);
        var qualifier = StarSource.Of(table, columns, joined: true).Qualifier;
        return columns.Select(column => new VisibleColumn(
            column, new IdentifierExpression(qualifier == null || column.Contains('.') ? column : $"{qualifier}.{column}"))).ToList();
    }

    private static bool IsSame(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static string NameOf(TableReference table) =>
        table.Alias ?? OuterJoinShape.OperatorAliases(table).FirstOrDefault() ?? table.TableName;

    private static ExecutionException Error(JoinClause join, string message) => new(message, null, join.Line, join.Column);
}
