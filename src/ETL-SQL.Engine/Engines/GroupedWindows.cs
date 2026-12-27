using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;

namespace ETL_SQL.Engine.Engines;

/// <summary>
/// Prepares a grouped query for its window functions, which run on the rows of the groups. Such a row has the select items
/// and the aggregates, but not a key that the query does not select, or selects under another name. Each key that a window,
/// QUALIFY or the other parts of a select item with a window uses gets a hidden column here.
/// </summary>
internal sealed class GroupedWindows
{
    // Hidden columns after the results must have this prefix: see SelectExecutionEngine.HasComputedLayout.
    private const string KeyPrefix = "__qualify_key_";
    private readonly List<(string Text, Expression Key)> _forms = [];
    private readonly ExpressionRewriter _rewriter;

    /// <summary>The keys in use, with the names of their columns.</summary>
    public List<SelectColumn> HiddenKeys { get; } = [];

    public GroupedWindows(SelectStatement statement, List<SelectColumn> columns, IReadOnlyCollection<string>? sourceColumns)
    {
        foreach (var key in (statement.GroupBy ?? []).Concat(statement.GroupingSet?.GroupSets.SelectMany(set => set) ?? []))
        {
            var value = AggregateEngine.ResolveAlias(key, columns);
            // A column wins over an alias with the same name (#396).
            if (key is IdentifierExpression id && sourceColumns?.Any(name => SameName(name, id.Name)) == true) value = key;
            _forms.Add((AggregateEngine.NormalizedToSql(value), value));
        }
        _rewriter = new ExpressionRewriter(Replace);
    }

    public SelectColumn Rewrite(SelectColumn column) =>
        WindowEngine.ContainsWindowFunction(column.Expression) ? _rewriter.Rewrite(column) : column;

    public Expression Rewrite(Expression expression) => _rewriter.Rewrite(expression);

    private Expression? Replace(Expression expression)
    {
        if (expression is LiteralExpression) return null;
        // The row of the group has the result of an aggregate. Its argument is a column of the source.
        if (expression is FunctionCallExpression call)
        {
            if (AggregateEngine.IsAggregateFunction(call)) return call;
            if (call.Window == null && call.FunctionName.Equals("GROUPING", StringComparison.OrdinalIgnoreCase)) return Hidden(call);
        }

        var text = AggregateEngine.NormalizedToSql(expression);
        foreach (var form in _forms)
            if (form.Text == text || expression is IdentifierExpression && form.Key is IdentifierExpression && SameName(form.Text, text))
                return Hidden(form.Key);
        return null;
    }

    private IdentifierExpression Hidden(Expression key)
    {
        var text = AggregateEngine.NormalizedToSql(key);
        var column = HiddenKeys.Find(hidden => AggregateEngine.NormalizedToSql(hidden.Expression) == text);
        if (column == null) HiddenKeys.Add(column = new SelectColumn(key, KeyPrefix + HiddenKeys.Count));
        return new IdentifierExpression(column.Alias!);
    }

    // One of the names can have the table before it.
    private static bool SameName(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase)
        || left.EndsWith("." + right, StringComparison.OrdinalIgnoreCase) || right.EndsWith("." + left, StringComparison.OrdinalIgnoreCase);
}
