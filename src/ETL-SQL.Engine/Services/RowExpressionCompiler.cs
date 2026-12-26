using System;
using System.Collections.Generic;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

internal static class RowExpressionCompiler
{
    public delegate object? RowValue(Row row);
    public delegate bool RowPredicate(Row row);

    public static bool TryCompileValue(IExecutionContext context, Expression? expression, out RowValue compiled)
    {
        if (context.OuterRowStack.Count > 0)
        {
            compiled = static _ => null;
            return false;
        }

        if (expression == null)
        {
            compiled = static _ => null;
            return true;
        }

        return TryCompile(context, expression, out compiled);
    }

    public static bool TryCompilePredicate(IExecutionContext context, Expression? expression, out RowPredicate compiled)
    {
        if (context.OuterRowStack.Count > 0)
        {
            compiled = static _ => false;
            return false;
        }

        if (expression == null)
        {
            compiled = static _ => true;
            return true;
        }

        if (TryCompileBoolPredicate(context, expression, out compiled))
            return true;

        if (!TryCompile(context, expression, out var value))
        {
            compiled = static _ => false;
            return false;
        }

        compiled = row => ToPredicate(value(row));
        return true;
    }

    private static bool TryCompileBoolPredicate(IExecutionContext context, Expression expression, out RowPredicate compiled)
    {
        switch (expression)
        {
            case BinaryExpression binary:
                switch (binary.Operator)
                {
                    case TokenType.AND:
                        if (TryCompileBoolPredicate(context, binary.Left, out var leftAnd)
                            && TryCompileBoolPredicate(context, binary.Right, out var rightAnd))
                        {
                            compiled = row => leftAnd(row) && rightAnd(row);
                            return true;
                        }
                        break;
                    case TokenType.OR:
                        if (TryCompileBoolPredicate(context, binary.Left, out var leftOr)
                            && TryCompileBoolPredicate(context, binary.Right, out var rightOr))
                        {
                            compiled = row => leftOr(row) || rightOr(row);
                            return true;
                        }
                        break;
                    case TokenType.EQUALS:
                        if (TryCompile(context, binary.Left, out var eqLeft)
                            && TryCompile(context, binary.Right, out var eqRight))
                        {
                            compiled = row =>
                            {
                                var l = eqLeft(row);
                                var r = eqRight(row);
                                return !IsNull(l) && !IsNull(r) && AreEqual(context, l, r) == true;
                            };
                            return true;
                        }
                        break;
                    case TokenType.NOT_EQUALS:
                        if (TryCompile(context, binary.Left, out var neqLeft)
                            && TryCompile(context, binary.Right, out var neqRight))
                        {
                            compiled = row =>
                            {
                                var l = neqLeft(row);
                                var r = neqRight(row);
                                return !IsNull(l) && !IsNull(r) && AreEqual(context, l, r) == false;
                            };
                            return true;
                        }
                        break;
                    case TokenType.GREATER_THAN:
                        if (TryCompile(context, binary.Left, out var gtLeft)
                            && TryCompile(context, binary.Right, out var gtRight))
                        {
                            compiled = row => CompareBool(context, gtLeft(row), gtRight(row)) > 0;
                            return true;
                        }
                        break;
                    case TokenType.LESS_THAN:
                        if (TryCompile(context, binary.Left, out var ltLeft)
                            && TryCompile(context, binary.Right, out var ltRight))
                        {
                            compiled = row => CompareBool(context, ltLeft(row), ltRight(row)) < 0;
                            return true;
                        }
                        break;
                    case TokenType.GREATER_EQUALS:
                        if (TryCompile(context, binary.Left, out var geLeft)
                            && TryCompile(context, binary.Right, out var geRight))
                        {
                            compiled = row =>
                            {
                                var l = geLeft(row);
                                var r = geRight(row);
                                return !IsNull(l) && !IsNull(r) && context.CompareConstants(l, r) >= 0;
                            };
                            return true;
                        }
                        break;
                    case TokenType.LESS_EQUALS:
                        if (TryCompile(context, binary.Left, out var leLeft)
                            && TryCompile(context, binary.Right, out var leRight))
                        {
                            compiled = row =>
                            {
                                var l = leLeft(row);
                                var r = leRight(row);
                                return !IsNull(l) && !IsNull(r) && context.CompareConstants(l, r) <= 0;
                            };
                            return true;
                        }
                        break;
                }
                break;

            case IsNullExpression isNull:
                if (TryCompile(context, isNull.Expression, out var inner))
                {
                    compiled = row =>
                    {
                        var value = inner(row);
                        var result = value == null
                            || value == DBNull.Value
                            || (value is string s
                                && string.IsNullOrEmpty(s)
                                && context.VarContext.GetVariable("NULL_AS_EMPTY")?.ToString() == "TRUE");
                        return isNull.Not ? !result : result;
                    };
                    return true;
                }
                break;
        }

        compiled = static _ => false;
        return false;

        static int CompareBool(IExecutionContext ctx, object? l, object? r)
            => IsNull(l) || IsNull(r) ? 0 : ctx.CompareConstants(l, r);
    }

    // A NULL item in a list can leave the answer unknown.
    private static bool? AreEqual(IExecutionContext context, object? left, object? right) =>
        ListValue.Of(left) is { } a && ListValue.Of(right) is { } b ? ListValue.AreEqual(a, b, context.IsSoftEqual) : context.IsSoftEqual(left, right);

    private static bool TryCompile(IExecutionContext context, Expression expression, out RowValue compiled)
    {
        switch (expression)
        {
            case LiteralExpression lit:
                if (lit.Value is string s && s.StartsWith("__HEX_BLOB__", StringComparison.Ordinal))
                {
                    compiled = static _ => null;
                    return false;
                }

                var constant = lit.Value;
                compiled = _ => constant;
                return true;

            case IdentifierExpression id:
                if (id.Name.StartsWith("@", StringComparison.Ordinal))
                {
                    compiled = static _ => null;
                    return false;
                }
                if (id.Name.Equals("*", StringComparison.OrdinalIgnoreCase)
                    || id.Name.EndsWith(".CONNECTION_STRING", StringComparison.OrdinalIgnoreCase)
                    || context.Connections.ContainsKey(id.Name)
                    || context.FunctionRegistry.IsRegistered(id.Name))
                {
                    compiled = static _ => null;
                    return false;
                }

                compiled = row => ResolveIdentifier(id, row);
                return true;

            case UnaryExpression unary:
                return TryCompileUnary(context, unary, out compiled);

            case BinaryExpression binary:
                return TryCompileBinary(context, binary, out compiled);

            case IsNullExpression isNull:
                if (!TryCompile(context, isNull.Expression, out var inner))
                {
                    compiled = static _ => null;
                    return false;
                }

                Func<object?, object?> test = value =>
                {
                    var result = value == null
                        || value == DBNull.Value
                        || (value is string s
                            && string.IsNullOrEmpty(s)
                            && context.VarContext.GetVariable("NULL_AS_EMPTY")?.ToString() == "TRUE");
                    return isNull.Not ? !result : result;
                };
                compiled = row => ProtectedValue.Lift(inner(row), test);
                return true;

            default:
                compiled = static _ => null;
                return false;
        }
    }

    private static bool TryCompileUnary(IExecutionContext context, UnaryExpression unary, out RowValue compiled)
    {
        if (!TryCompile(context, unary.Expression, out var operand))
        {
            compiled = static _ => null;
            return false;
        }

        Func<object?, object?> compute = unary.Operator switch
        {
            TokenType.NOT => value =>
            {
                if (value == null || value == DBNull.Value) return null;
                try { return !Convert.ToBoolean(value); } catch { return null; }
            }
            ,
            TokenType.MINUS => value =>
            {
                if (value == null || value == DBNull.Value) return null;
                if (ValueComparison.IsBeyondDecimal(value)) return -NumberText.ToDouble(value);
                try { return -NumberText.ToDecimal(value); } catch { return null; }
            }
            ,
            TokenType.PLUS => value =>
            {
                if (value == null || value == DBNull.Value) return null;
                if (ValueComparison.IsBeyondDecimal(value)) return value;
                try { return NumberText.ToDecimal(value); } catch { return value; }
            }
            ,
            _ => static _ => null
        };
        compiled = row => ProtectedValue.Lift(operand(row), compute);

        return unary.Operator is TokenType.NOT or TokenType.MINUS or TokenType.PLUS;
    }

    private static bool TryCompileBinary(IExecutionContext context, BinaryExpression binary, out RowValue compiled)
    {
        if (!TryCompile(context, binary.Left, out var left) || !TryCompile(context, binary.Right, out var right))
        {
            compiled = static _ => null;
            return false;
        }

        // One delegate per expression, not one per row.
        Func<object?, object?, object?> arithmetic = (l, r) => BinaryOperatorFactory.Execute(binary.Operator, l, r);
        Func<object?, object?, object?> equal = (l, r) => IsNull(l) || IsNull(r) ? null : AreEqual(context, l, r);
        Func<object?, object?, object?> notEqual = (l, r) => IsNull(l) || IsNull(r) ? null : !AreEqual(context, l, r);

        compiled = binary.Operator switch
        {
            TokenType.AND => row =>
            {
                var isProtected = false;
                var leftValue = Open(left(row), ref isProtected);
                if (!IsNull(leftValue) && !Convert.ToBoolean(leftValue)) return Close(false, isProtected);

                var rightValue = Open(right(row), ref isProtected);
                if (!IsNull(rightValue) && !Convert.ToBoolean(rightValue)) return Close(false, isProtected);
                if (IsNull(leftValue) || IsNull(rightValue)) return Close(null, isProtected);
                return Close(true, isProtected);
            }
            ,
            TokenType.OR => row =>
            {
                var isProtected = false;
                var leftValue = Open(left(row), ref isProtected);
                if (!IsNull(leftValue) && Convert.ToBoolean(leftValue)) return Close(true, isProtected);

                var rightValue = Open(right(row), ref isProtected);
                if (!IsNull(rightValue) && Convert.ToBoolean(rightValue)) return Close(true, isProtected);
                if (IsNull(leftValue) || IsNull(rightValue)) return Close(null, isProtected);
                return Close(false, isProtected);
            }
            ,
            TokenType.PLUS or TokenType.MINUS or TokenType.STAR or TokenType.SLASH
                or TokenType.MODULO or TokenType.LSHIFT or TokenType.RSHIFT => row => ProtectedValue.Lift(left(row), right(row), arithmetic)
            ,
            TokenType.EQUALS => row => ProtectedValue.Lift(left(row), right(row), equal)
            ,
            TokenType.NOT_EQUALS => row => ProtectedValue.Lift(left(row), right(row), notEqual)
            ,
            TokenType.GREATER_THAN => row => Compare(context, left(row), right(row), static c => c > 0),
            TokenType.LESS_THAN => row => Compare(context, left(row), right(row), static c => c < 0),
            TokenType.GREATER_EQUALS => row => Compare(context, left(row), right(row), static c => c >= 0),
            TokenType.LESS_EQUALS => row => Compare(context, left(row), right(row), static c => c <= 0),
            _ => static _ => null
        };

        return binary.Operator is TokenType.AND or TokenType.OR
            or TokenType.PLUS or TokenType.MINUS or TokenType.STAR or TokenType.SLASH or TokenType.MODULO or TokenType.LSHIFT or TokenType.RSHIFT
            or TokenType.EQUALS or TokenType.NOT_EQUALS or TokenType.GREATER_THAN or TokenType.LESS_THAN or TokenType.GREATER_EQUALS or TokenType.LESS_EQUALS;
    }

    private static object? Compare(IExecutionContext context, object? left, object? right, Func<int, bool> predicate)
    {
        // CompareConstants reads the real values; only the answer needs protecting.
        object? result = IsNull(left) || IsNull(right) ? null : predicate(context.CompareConstants(left, right));
        return Close(result, left is ProtectedValue || right is ProtectedValue);
    }

    private static object? Open(object? value, ref bool isProtected)
    {
        if (value is not ProtectedValue) return value;
        isProtected = true;
        return ProtectedValue.Reveal(value, RevealCapability.Computation);
    }

    private static object? Close(object? result, bool isProtected) => isProtected ? ProtectedValue.Protect(result) : result;

    private static bool ToPredicate(object? value)
    {
        value = ProtectedValue.Reveal(value, RevealCapability.Computation);
        if (value == null || value == DBNull.Value) return false;
        if (value is bool b) return b;
        try { return Convert.ToBoolean(value); } catch { return false; }
    }

    private static bool IsNull(object? value) => value == null || value == DBNull.Value;

    private static object? ResolveIdentifier(IdentifierExpression id, Row row)
    {
        var name = id.Name;
        if (row.TryGetValue(name, out var value)) return value;

        var schema = row.Schema;
        IReadOnlyList<string> nameList;
        if (schema != null)
        {
            nameList = !row.HasDynamicColumns
                ? schema.GetNamesWithAliases()
                : schema.GetNamesWithAliases().Concat(row.GetColumnNames().Skip(schema.ColumnCount)).ToList();
        }
        else
        {
            var names = row.GetColumnNames();
            nameList = names as IReadOnlyList<string> ?? new List<string>(names);
        }
        var match = FindMatch(name, nameList);
        if (match.IsAmbiguous)
            throw new ExecutionException($"Ambiguous identifier '{name}'. Matches: {string.Join(", ", match.Candidates)}");
        if (match.ResolvedKey != null) return row[match.ResolvedKey];

        // Same rule as ExpressionEvaluator.EvaluateIdentifier: a row that may lack columns (an
        // outer-join row with no match, a spilled row) reads NULL, any other row fails.
        if (row.MayLackColumns) return null;
        throw EvaluationUtils.UnknownName(name, row, id.Line, id.Column);
    }

    internal readonly struct MatchResult
    {
        public string? ResolvedKey { get; init; }
        public bool IsAmbiguous { get; init; }
        public IReadOnlyList<string> Candidates { get; init; }

        public static MatchResult NoMatch => new() { Candidates = Array.Empty<string>() };
        public static MatchResult Ambiguous(IReadOnlyList<string> candidates)
            => new() { IsAmbiguous = true, Candidates = candidates };
        public static MatchResult Resolved(string key)
            => new() { ResolvedKey = key, Candidates = Array.Empty<string>() };
    }

    internal static MatchResult FindMatch(string name, IReadOnlyList<string> allNames)
    {
        if (string.IsNullOrEmpty(name)) return MatchResult.NoMatch;

        var baseName = name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;
        var qualifier = name.Contains('.') ? name[..name.LastIndexOf('.')] : null;
        var suffix = "." + baseName;
        var strongMatches = new List<string>();
        var weakMatches = new List<string>();

        Dictionary<string, List<string>>? qualifiedByBase = null;
        if (qualifier != null)
        {
            qualifiedByBase = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in allNames)
            {
                if (!key.Contains('.')) continue;
                var keyBase = key[(key.LastIndexOf('.') + 1)..];
                if (!qualifiedByBase.TryGetValue(keyBase, out var list))
                    qualifiedByBase[keyBase] = list = new List<string>();
                list.Add(key);
            }
        }

        foreach (var key in allNames)
        {
            if (!key.Equals(baseName, StringComparison.OrdinalIgnoreCase)
                && !key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                continue;

            if (qualifier != null)
            {
                if (key.StartsWith(qualifier + ".", StringComparison.OrdinalIgnoreCase))
                {
                    strongMatches.Add(key);
                }
                else if (key.Contains('.') && qualifier.Contains('.'))
                {
                    var keyQualifier = key[..key.LastIndexOf('.')];
                    if (qualifier.EndsWith("." + keyQualifier, StringComparison.OrdinalIgnoreCase))
                        strongMatches.Add(key);
                }
                else if (!key.Contains('.'))
                {
                    var belongsToAnother = false;
                    if (qualifiedByBase!.TryGetValue(key, out var qualifiedKeys))
                    {
                        foreach (var qualifiedKey in qualifiedKeys)
                        {
                            if (!qualifiedKey.StartsWith(qualifier + ".", StringComparison.OrdinalIgnoreCase))
                            {
                                belongsToAnother = true;
                                break;
                            }
                        }
                    }
                    if (!belongsToAnother)
                        weakMatches.Add(key);
                }
            }
            else
            {
                if (!key.Contains('.')) strongMatches.Add(key);
                else weakMatches.Add(key);
            }
        }

        var finalMatches = strongMatches.Count > 0 ? strongMatches : weakMatches;
        return finalMatches.Count switch
        {
            > 1 => MatchResult.Ambiguous(finalMatches),
            1 => MatchResult.Resolved(finalMatches[0]),
            _ => MatchResult.NoMatch
        };
    }
}
