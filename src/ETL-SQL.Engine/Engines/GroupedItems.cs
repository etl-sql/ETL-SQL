using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Engines;

/// <summary>
/// Binds the select items of a grouped query to the group keys, so that <c>UPPER(s)</c> works with <c>GROUP BY s</c>. A
/// column that is not a group key has no single value in a group, so it is an error. Both read as NULL before (#360).
/// </summary>
internal sealed class GroupedItems
{
    private const string KeyPrefix = "__group_";
    private readonly IReadOnlyList<Expression> _keys;
    private readonly List<(string Text, int Index)> _forms = [];
    private readonly HashSet<string> _sourceColumns;
    private readonly Func<Expression, string> _text;
    private readonly Func<FunctionCallExpression, bool> _isAggregate;

    /// <param name="keys">The keys of this pass.</param>
    /// <param name="allKeys">With ROLLUP, CUBE or GROUPING SETS, the keys of every pass. A key of another pass is NULL.</param>
    /// <param name="sourceColumns">The columns of the rows that were grouped.</param>
    public GroupedItems(
        IReadOnlyList<Expression>? keys, IReadOnlyList<Expression>? allKeys, IReadOnlyList<SelectColumn> columns,
        IEnumerable<string> sourceColumns, Func<Expression, string> text, Func<FunctionCallExpression, bool> isAggregate)
    {
        _keys = keys ?? [];
        _text = text;
        _isAggregate = isAggregate;
        _sourceColumns = new HashSet<string>(sourceColumns, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _keys.Count; i++) AddForms(_keys[i], i);
        foreach (var key in allKeys ?? [])
            if (Find(key) == null) AddForms(key, -1);

        void AddForms(Expression key, int index)
        {
            _forms.Add((text(key), index));
            // GROUP BY can name the alias of a select item.
            if (key is IdentifierExpression { IsSourceColumn: false } id
                && columns.FirstOrDefault(column => string.Equals(column.Alias, id.Name, StringComparison.OrdinalIgnoreCase)) is { } named)
                _forms.Add((text(named.Expression), index));
        }
    }

    /// <summary>The values that a select item can use: the keys, and the select items before it.</summary>
    public Row ContextOf(Func<int, object?> keyValue, Row result, IReadOnlyList<string> computed)
    {
        var context = new Row();
        foreach (var name in result.GetColumnNames())
            if (name.StartsWith("AGG_", StringComparison.Ordinal) || computed.Contains(name) && !_sourceColumns.Contains(name))
                context[name] = result[name];
        for (int i = 0; i < _keys.Count; i++)
        {
            context[KeyPrefix + i] = keyValue(i);
            if (_keys[i] is not IdentifierExpression id) continue;
            context[id.Name] = keyValue(i);
            context[id.Name.Split('.').Last()] = keyValue(i);
        }
        return context;
    }

    /// <summary>
    /// Replaces the expressions of GROUP BY in HAVING, such as <c>a % 2</c> (#520). A name stays a name, because it can also be
    /// the alias of a select item.
    /// </summary>
    public Expression BindHaving(Expression having) => new ExpressionRewriter(expression => expression switch
    {
        IdentifierExpression => null,
        FunctionCallExpression { Window: null } call when _isAggregate(call) || IsGrouping(call) => call,
        _ => Find(expression) is { } index ? Key(index) : null,
    }).Rewrite(having);

    /// <summary>Adds the values that <see cref="BindHaving"/> reads.</summary>
    public void AddKeys(Row context, Func<int, object?> keyValue)
    {
        for (int i = 0; i < _keys.Count; i++) context[KeyPrefix + i] = keyValue(i);
    }

    private static Expression Key(int index) =>
        index < 0 ? new LiteralExpression(null, TokenType.NULL) : new IdentifierExpression(KeyPrefix + index);

    private static bool IsGrouping(FunctionCallExpression call) => call.FunctionName.Equals("GROUPING", StringComparison.OrdinalIgnoreCase);

    public Expression Bind(Expression expression)
    {
        if (Find(expression) is { } index) return Key(index);

        return expression switch
        {
            IdentifierExpression id => _sourceColumns.Contains(id.Name) || _sourceColumns.Contains(id.Name.Split('.').Last()) && !id.Name.StartsWith('@')
                ? throw Ungrouped(id.Name, id)
                : id,
            FunctionCallExpression { Window: null } call when _isAggregate(call) => call,
            FunctionCallExpression { Window: null, Arguments.Count: 1 } call when IsGrouping(call) =>
                Find(call.Arguments[0]) is { } key
                    ? new LiteralExpression(key < 0 ? 1m : 0m, TokenType.NUMBER)
                    : throw new ExecutionException("GROUPING needs a column or expression of GROUP BY.", null, call.Line, call.Column),
            // A subclass has parts of its own. It reads the keys by name.
            FunctionCallExpression { Window: null, JsonTable: null } call when call.GetType() == typeof(FunctionCallExpression) =>
                new FunctionCallExpression(call.FunctionName, call.Arguments.Select(Bind).ToList()) { IsDistinct = call.IsDistinct, Line = call.Line, Column = call.Column },
            BinaryExpression b => new BinaryExpression(Bind(b.Left), b.Operator, Bind(b.Right)) { Line = b.Line, Column = b.Column },
            UnaryExpression u => new UnaryExpression(u.Operator, Bind(u.Expression)) { Line = u.Line, Column = u.Column },
            CaseExpression c => new CaseExpression(
                c.WhenClauses.Select(when => (Bind(when.Condition), Bind(when.Result))).ToList(),
                c.ElseResult == null ? null : Bind(c.ElseResult),
                c.InputExpression == null ? null : Bind(c.InputExpression))
            { Line = c.Line, Column = c.Column },
            IsNullExpression n => new IsNullExpression(Bind(n.Expression), n.Not) { Line = n.Line, Column = n.Column },
            BetweenExpression b => new BetweenExpression(Bind(b.Left), Bind(b.Start), Bind(b.End), b.IsNot) { Line = b.Line, Column = b.Column },
            ListExpression l => new ListExpression(l.Items.Select(Bind).ToList()) { Line = l.Line, Column = l.Column },
            _ => expression,
        };
    }

    public static ExecutionException Ungrouped(string column, AstNode at) => new(
        $"Column '{column}' is not in GROUP BY and not inside an aggregate function, so it has no single value for a group.",
        null, at.Line, at.Column);

    private int? Find(Expression expression)
    {
        if (expression is LiteralExpression) return null;
        var text = _text(expression);
        foreach (var form in _forms)
            if (form.Text.Equals(text, StringComparison.OrdinalIgnoreCase)
                || expression is IdentifierExpression
                    && (form.Text.EndsWith("." + text, StringComparison.OrdinalIgnoreCase) || text.EndsWith("." + form.Text, StringComparison.OrdinalIgnoreCase)))
                return form.Index;
        return null;
    }
}
