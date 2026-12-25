using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Engine.Engines;

/// <summary>
/// Replaces the bare name of a column that <c>USING</c> or <c>NATURAL JOIN</c> shares by the expression that has its value,
/// such as <c>r.k</c> after a <c>RIGHT JOIN</c> or <c>COALESCE(l.k, r.k)</c> after a <c>FULL JOIN</c> (#410). A query inside
/// the expression has names of its own, so it goes to <paramref name="subquery"/>.
/// </summary>
internal sealed class SharedColumnRewriter(IReadOnlyDictionary<string, Expression> shared, Action<Statement> subquery)
{
    public List<Expression>? Rewrite(List<Expression>? expressions) => expressions?.Select(Rewrite).ToList();

    public List<OrderByClause>? Rewrite(List<OrderByClause>? items) => items?.Select(item => item.On(Rewrite(item.Expression))).ToList();

    public Expression? RewriteOptional(Expression? expression) => expression == null ? null : Rewrite(expression);

    public SelectColumn Rewrite(SelectColumn column) => new(Rewrite(column.Expression), column.Alias ?? SharedName(column.Expression), column.Metadata)
    {
        Expectations = column.Expectations,
        Line = column.Line,
        Column = column.Column,
        EndLine = column.EndLine,
        EndColumn = column.EndColumn,
    };

    public Expression Rewrite(Expression expression) => Parts(expression) with
    {
        Line = expression.Line,
        Column = expression.Column,
        EndLine = expression.EndLine,
        EndColumn = expression.EndColumn,
    };

    // SELECT k keeps the name k when the value is an expression.
    private string? SharedName(Expression expression) =>
        expression is IdentifierExpression { Name: var name } && shared.ContainsKey(name) ? name : null;

    private Expression Parts(Expression expression)
    {
        switch (expression)
        {
            case IdentifierExpression id: return shared.TryGetValue(id.Name, out var value) ? value : id;
            case LiteralExpression or VariableExpression or ParameterExpression: return expression;
            case MemberAccessExpression m: return new MemberAccessExpression(Rewrite(m.Expression), m.MemberName);
            case BinaryExpression b: return new BinaryExpression(Rewrite(b.Left), b.Operator, Rewrite(b.Right));
            case UnaryExpression u: return new UnaryExpression(u.Operator, Rewrite(u.Expression));
            case IsNullExpression n: return new IsNullExpression(Rewrite(n.Expression), n.Not);
            case IsDistinctFromExpression d: return new IsDistinctFromExpression(Rewrite(d.Left), Rewrite(d.Right), d.Not);
            case BetweenExpression b: return new BetweenExpression(Rewrite(b.Left), Rewrite(b.Start), Rewrite(b.End), b.IsNot);
            case LikeExpression l:
                return new LikeExpression(Rewrite(l.Left), Rewrite(l.Pattern), l.IsNot, RewriteOptional(l.EscapeChar), l.IsCaseInsensitive);
            case ListExpression l: return new ListExpression(Rewrite(l.Items)!);
            case AtTimeZoneExpression z: return new AtTimeZoneExpression(Rewrite(z.Left), Rewrite(z.TimeZone));
            case CaseExpression c:
                return new CaseExpression(
                    c.WhenClauses.Select(when => (Rewrite(when.Condition), Rewrite(when.Result))).ToList(),
                    RewriteOptional(c.ElseResult), RewriteOptional(c.InputExpression));
            case StarExpression s:
                return new StarExpression(s.Qualifier, s.Exclude, s.Replace.Select(item => (item.Column, Rewrite(item.Value))).ToList(), s.Rename) { Pattern = s.Pattern };
            case InExpression i:
                if (i.Subquery != null) subquery(i.Subquery);
                return new InExpression(Rewrite(i.Left), Rewrite(i.Right), i.IsNot, i.Subquery);
            case SubqueryExpression q:
                subquery(q.Query);
                return q;
            case ExistsExpression e:
                subquery(e.Subquery);
                return e;
            case FunctionCallExpression call: return Call(call);
            default:
                throw new ExecutionException(
                    $"JOIN with USING or NATURAL does not support {expression.GetType().Name} here. Use ON.", null, expression.Line, expression.Column);
        }
    }

    private FunctionCallExpression Call(FunctionCallExpression call)
    {
        var copy = call switch
        {
            SubstringExpression s => new SubstringExpression(Rewrite(s.String), Rewrite(s.Start), RewriteOptional(s.Length)),
            PositionExpression p => new PositionExpression(Rewrite(p.Substring), Rewrite(p.String)),
            ExtractExpression e => new ExtractExpression(e.Field, Rewrite(e.Source)),
            OverlayExpression o => new OverlayExpression(Rewrite(o.String), Rewrite(o.Overlay), Rewrite(o.Start), RewriteOptional(o.Length)),
            TrimExpression t => new TrimExpression(t.Type, RewriteOptional(t.Characters), Rewrite(t.String)),
            _ => new FunctionCallExpression(call.FunctionName, Rewrite(call.Arguments)!),
        };
        copy.IsDistinct = call.IsDistinct;
        copy.IgnoreNulls = call.IgnoreNulls;
        copy.WindowName = call.WindowName;
        copy.JsonTable = call.JsonTable;
        copy.WithinGroupOrderBy = Rewrite(call.WithinGroupOrderBy);
        copy.Filter = RewriteOptional(call.Filter);
        copy.Window = call.Window is not { } window ? null : new WindowClause(Rewrite(window.PartitionBy)!, Rewrite(window.OrderBy)!, window.Frame)
        {
            BaseName = window.BaseName,
            Line = window.Line,
            Column = window.Column,
        };
        return copy;
    }
}
