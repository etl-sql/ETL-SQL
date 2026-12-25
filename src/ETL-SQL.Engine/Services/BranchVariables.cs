using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Each branch of <c>PARALLEL</c> changes its own copy of the variables, and the copy of the last branch stays. A sum over
/// the branches, such as <c>SET @t = @t + 1</c>, would lose the values of the other branches (#451).
/// </summary>
internal sealed class BranchVariables
{
    private readonly HashSet<string> _own = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The outer variables that the branch sets.</summary>
    private HashSet<string> Set { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The outer variables whose new value starts from the value before the block.</summary>
    private HashSet<string> Continued { get; } = new(StringComparer.OrdinalIgnoreCase);

    // COMPAT_BREAK: 0.24 — the values of the other branches were lost without an error.
    public static void RequireNoSharedSum(IReadOnlyList<Statement> branches, bool repeated, IExecutionContext context, AstNode at)
    {
        var all = branches.Select(Of).ToList();
        var lost = all.SelectMany(branch => branch.Continued).FirstOrDefault(name =>
            (repeated || all.Count(branch => branch.Set.Contains(name)) > 1) && context.VarContext.ContainsVariable(name));
        if (lost != null)
            throw new ExecutionException(
                $"PARALLEL cannot add up {lost}: each branch has its own copy of the variable, so the values of the other branches are lost. "
                + "Insert the values into a #temp table, and add them up after the block.", null, at.Line, at.Column);
    }

    private static BranchVariables Of(Statement branch)
    {
        var variables = new BranchVariables();
        variables.Visit(branch);
        return variables;
    }

    private void Visit(Statement? statement)
    {
        switch (statement)
        {
            case BlockStatement block:
                foreach (var inner in block.Statements) Visit(inner);
                break;
            case DeclareStatement declare:
                _own.Add(declare.VariableName);
                break;
            case SetVariableStatement { Target: VariableExpression target } set:
                Assign(target.Name, set.Value);
                break;
            case SelectStatement select:
                foreach (var column in select.Columns)
                    if (column is { Alias: null, Expression: BinaryExpression { Operator: TokenType.EQUALS, Left: VariableExpression variable } assignment })
                        Assign(variable.Name, assignment.Right);
                break;
            case IfStatement condition:
                Visit(condition.IfBody);
                foreach (var other in condition.ElseIfClauses ?? []) Visit(other.Body);
                Visit(condition.ElseBody);
                break;
            case WhileStatement loop: Visit(loop.Body); break;
            case ForStatement loop: Visit(loop.Body); break;
            case ForeachStatement loop: Visit(loop.Body); break;
            case TryCatchStatement attempt:
                Visit(attempt.TryBody);
                Visit(attempt.CatchBody);
                break;
        }
    }

    private void Assign(string name, Expression value)
    {
        if (_own.Contains(name)) return;
        if (Set.Add(name) && Variables(value.ToSql()).Contains(name, StringComparer.OrdinalIgnoreCase)) Continued.Add(name);
    }

    private static IEnumerable<string> Variables(string sql) =>
        new Lexer(sql).Tokenize().Where(token => token.Type == TokenType.VARIABLE).Select(token => token.Value);
}
