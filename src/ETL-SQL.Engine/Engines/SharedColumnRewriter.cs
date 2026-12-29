using System;
using System.Collections.Generic;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Engine.Engines;

/// <summary>
/// Replaces the bare name of a column that <c>USING</c> or <c>NATURAL JOIN</c> shares by the expression that has its value,
/// such as <c>r.k</c> after a <c>RIGHT JOIN</c> or <c>COALESCE(l.k, r.k)</c> after a <c>FULL JOIN</c> (#410). A query inside
/// the expression has names of its own, so it goes to <paramref name="subquery"/>.
/// </summary>
internal sealed class SharedColumnRewriter(IReadOnlyDictionary<string, Expression> shared, Action<Statement> subquery)
    : ExpressionRewriter(expression => expression is IdentifierExpression id ? shared.GetValueOrDefault(id.Name) : null)
{
    // SELECT k keeps the name k when the value is an expression.
    protected override string? NameOf(Expression expression) =>
        expression is IdentifierExpression { Name: var name } && shared.ContainsKey(name) ? name : null;

    protected override void Subquery(Statement query) => subquery(query);

    protected override Expression Unknown(Expression expression) => throw new ExecutionException(
        $"JOIN with USING or NATURAL does not support {expression.GetType().Name} here. Use ON.", null, expression.Line, expression.Column);
}
