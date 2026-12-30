using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Dialects;
using ETL_SQL.Engine.Engines;

namespace ETL_SQL.Engine.Services;
/// <summary>
/// Encapsulates the logic for compiling ETL-SQL AST nodes (expressions, queries) 
/// back into provider-specific SQL strings.
/// </summary>
public class QueryCompiler(Evaluator evaluator)
{
    private readonly Evaluator _evaluator = evaluator;
    private int _paramCounter = 0;
    private Dictionary<string, object?> _currentParams = new();

    /// <summary>
    /// Compiles a scalar expression back into a provider-specific SQL string.
    /// </summary>
    public CompiledSql CompileExpression(Expression e, string d = "MSSQL")
    {
        _paramCounter = 0;
        _currentParams = new Dictionary<string, object?>();
        var dialect = SqlDialectRegistry.GetDialect(d);
        var sql = CompileExpressionInternal(e, dialect);
        return new CompiledSql(sql, _currentParams);
    }

    // A pushed-down query binds a variable as a parameter. An undeclared one bound NULL, so the
    // database filtered on NULL and the script succeeded.
    private object? DeclaredVariable(string name)
    {
        if (!SystemVariableProvider.IsSystemVariable(name) && !_evaluator.ContainsVariable(name))
            throw EvaluationUtils.UnknownVariable(name);
        return ProtectionBoundary.ForNative(_evaluator.GetVariable(name));
    }

    private string CompileExpressionInternal(Expression e, ISqlDialect dialect)
    {
        if (e is IdentifierExpression id)
        {
            if (id.Name.StartsWith("@"))
            {
                var val = DeclaredVariable(id.Name);
                var pName = "@p" + _paramCounter++;
                _currentParams[pName] = val;
                return pName;
            }
            return dialect.RewriteIdentifier(id.Name);
        }
        if (e is LiteralExpression lit)
        {
            var pName = "@p" + _paramCounter++;
            _currentParams[pName] = lit.Value;
            return pName;
        }
        if (e is BinaryExpression bin)
        {
            if (bin.Operator == TokenType.CONCAT)
            {
                var left = CompileExpressionInternal(bin.Left, dialect);
                var right = CompileExpressionInternal(bin.Right, dialect);
                return $"({dialect.FormatStringConcat(left, right)})";
            }

            var op = bin.Operator switch
            {
                TokenType.EQUALS => "=",
                TokenType.NOT_EQUALS => "!=",
                TokenType.LESS_THAN => "<",
                TokenType.GREATER_THAN => ">",
                TokenType.LESS_EQUALS => "<=",
                TokenType.GREATER_EQUALS => ">=",
                TokenType.PLUS => "+",
                TokenType.MINUS => "-",
                TokenType.STAR => "*",
                TokenType.SLASH => "/",
                TokenType.MODULO when dialect is PostgresDialect => "%",
                TokenType.LSHIFT => "<<",
                TokenType.RSHIFT => ">>",
                _ => bin.Operator.ToString()
            };
            return $"({CompileExpressionInternal(bin.Left, dialect)} {op} {CompileExpressionInternal(bin.Right, dialect)})";
        }
        // COMPAT_BREAK: 0.25 — bind nested values instead of sending ETL-SQL variable names to PostgreSQL.
        if (dialect is PostgresDialect)
        {
            string Sql(Expression part) => CompileExpressionInternal(part, dialect);
            if (e is BetweenExpression range)
                return $"({Sql(range.Left)} {(range.IsNot ? "NOT " : "")}BETWEEN {Sql(range.Start)} AND {Sql(range.End)})";
            if (e is LikeExpression like)
            {
                var escape = like.EscapeChar == null ? "" : $" ESCAPE {Sql(like.EscapeChar)}";
                return $"({Sql(like.Left)} {(like.IsNot ? "NOT " : "")}{(like.IsCaseInsensitive ? "ILIKE" : "LIKE")} {Sql(like.Pattern)}{escape})";
            }
            if (e is CaseExpression choice)
            {
                var input = choice.InputExpression == null ? "" : " " + Sql(choice.InputExpression);
                var branches = string.Concat(choice.WhenClauses.Select(c => $" WHEN {Sql(c.Condition)} THEN {Sql(c.Result)}"));
                var fallback = choice.ElseResult == null ? "" : " ELSE " + Sql(choice.ElseResult);
                return $"CASE{input}{branches}{fallback} END";
            }
        }
        if (e is FunctionCallExpression f) return CompileFunction(f, dialect);
        if (e is VariableExpression v)
        {
            var val = DeclaredVariable(v.Name);
            var pName = "@p" + _paramCounter++;
            _currentParams[pName] = val;
            return pName;
        }
        if (e is InExpression inExp)
        {
            var not = inExp.IsNot ? "NOT " : "";
            if (inExp.Subquery != null)
            {
                return $"{CompileExpressionInternal(inExp.Left, dialect)} {not}IN ({CompileQueryInternal(inExp.Subquery, dialect)})";
            }
            return $"{CompileExpressionInternal(inExp.Left, dialect)} {not}IN {CompileExpressionInternal(inExp.Right, dialect)}";
        }
        if (e is ListExpression list)
        {
            return "(" + string.Join(", ", list.Items.Select(item => CompileExpressionInternal(item, dialect))) + ")";
        }
        return e?.ToSql() ?? "";
    }

    // COMPAT_BREAK: 0.24 — DISTINCT, FILTER, WITHIN GROUP and OVER were left out, so the database returned other values (#533).
    private string CompileFunction(FunctionCallExpression f, ISqlDialect dialect)
    {
        if (f.Window != null) throw CannotSend("OVER");
        if (f.WithinGroupOrderBy is { Count: > 0 }) throw CannotSend("WITHIN GROUP");
        if (f.Filter != null && !dialect.SupportsFilter) throw CannotSend("FILTER");

        // Every database has DISTINCT for these. The engine runs its other aggregates. An unknown one is the database's own.
        if (f.IsDistinct && AggregateEngine.IsAggregateFunction(f) && f.FunctionName.ToUpperInvariant() is not ("COUNT" or "SUM" or "AVG" or "MIN" or "MAX"))
            throw CannotSend($"{f.FunctionName.ToUpperInvariant()} with DISTINCT");

        if (dialect is PostgresDialect && !f.IsDistinct && f.Filter == null)
        {
            string Sql(Expression part) => CompileExpressionInternal(part, dialect);
            if (f is PositionExpression position)
                return $"POSITION({Sql(position.Substring)} IN {Sql(position.String)})";
            if (f is TrimExpression trim)
            {
                var characters = trim.Characters == null ? "" : " " + Sql(trim.Characters);
                return $"TRIM({trim.Type}{characters} FROM {Sql(trim.String)})";
            }
            if (f is ExtractExpression extract && extract.Field.Equals("YEAR", StringComparison.OrdinalIgnoreCase))
            {
                return $"EXTRACT(YEAR FROM {Sql(extract.Source)})";
            }
            if (f.Arguments.Count == 0 && f.FunctionName.Equals("CURRENT_DATE", StringComparison.OrdinalIgnoreCase))
                return "CURRENT_DATE";
        }

        var sql = dialect.RewriteFunctionCall(f.FunctionName, f.Arguments, argument =>
            (f.IsDistinct && ReferenceEquals(argument, f.Arguments[0]) ? "DISTINCT " : "") + CompileExpressionInternal(argument, dialect));
        return f.Filter == null ? sql : $"{sql} FILTER (WHERE {CompileExpressionInternal(f.Filter, dialect)})";
    }

    /// <summary>
    /// Compiles a full SELECT or MERGE statement back into a provider-specific SQL string.
    /// </summary>
    public CompiledSql CompileQuery(Statement s, string d = "MSSQL")
    {
        _paramCounter = 0;
        _currentParams = new Dictionary<string, object?>();
        var dialect = SqlDialectRegistry.GetDialect(d);
        var sql = CompileQueryInternal(s, dialect);
        return new CompiledSql(sql, _currentParams);
    }

    private static NotSupportedException CannotSend(string clause) =>
        new($"{clause} cannot be sent to the database. The engine has to run it.");

    /// <summary>
    /// Refuses a query with a clause that this compiler does not write. Leaving the clause out would return other rows
    /// without notice (#359). The pushdown check reads the refusal as "run it in the engine".
    /// </summary>
    private static void RequireSendable(SelectStatement sel)
    {
        if (sel.Columns.Any(ETL_SQL.Core.Quality.ColumnExpectProjection.HasRules)) throw CannotSend("EXPECT");
        if (sel.QualifyClause != null) throw CannotSend("QUALIFY");
        if (sel.WindowDefinitions is { Count: > 0 }) throw CannotSend("WINDOW");
        if (sel.GroupingSet != null) throw CannotSend("GROUPING SETS, ROLLUP or CUBE");
        if (sel.GroupByAll || sel.OrderByAll) throw CannotSend("GROUP BY ALL or ORDER BY ALL");
        if (sel.Sample != null) throw CannotSend("SAMPLE");
        if (sel.Joins?.Any(join => join.HasSharedColumns) == true) throw CannotSend("JOIN with USING or NATURAL");
    }

    /// <summary>TOP and LIMIT in the form that the dialect has: SQL Server takes TOP, the others LIMIT.</summary>
    private static (Expression? Top, Expression? Limit) RowLimit(SelectStatement sel, ISqlDialect dialect)
    {
        var (top, limit) = (sel.TopCount, sel.LimitCount);
        if (sel.WithTies && top == null && (sel.Offset != null || !dialect.SupportsTop)) throw CannotSend("FETCH ... WITH TIES");
        if (dialect.SupportsTop)
        {
            if (sel.Offset == null && top == null) return (limit, null);
            if (sel.Offset != null && (top != null || sel.OrderBy is not { Count: > 0 }) || top != null && limit != null)
                throw CannotSend("This combination of TOP, LIMIT, OFFSET and ORDER BY");
            return (top, limit);
        }
        if (top != null && (sel.IsTopPercent || sel.WithTies || limit != null)) throw CannotSend("TOP with PERCENT, WITH TIES or LIMIT");
        limit ??= top;
        if ((limit != null || sel.Offset != null) && !dialect.SupportsLimit) throw CannotSend("LIMIT or OFFSET");
        return (null, limit);
    }

    private string CompileQueryInternal(Statement s, ISqlDialect dialect)
    {
        if (s is SelectStatement sel)
        {
            RequireSendable(sel);
            var (top, limitCount) = RowLimit(sel, dialect);
            var selectParts = new List<string>();
            if (sel.IsDistinct) selectParts.Add("DISTINCT");
            if (top != null) selectParts.Add(dialect.FormatTop(CompileExpressionInternal(top, dialect), sel.IsTopPercent, sel.WithTies));

            var cols = (sel.Columns.Count == 1 && sel.Columns[0].Expression is IdentifierExpression id && id.Name == "*")
                ? "*"
                : string.Join(", ", sel.Columns.Select(c => CompileExpressionInternal(c.Expression, dialect) + (c.Alias != null ? $" AS {c.Alias}" : "")));
            selectParts.Add(cols);

            var sql = "SELECT " + string.Join(" ", selectParts);

            if (sel.FromTable != null)
            {
                sql += $" FROM {CompileTableReferenceInternal(sel.FromTable, dialect)}";
            }

            if (sel.Joins != null)
            {
                foreach (var join in sel.Joins)
                {
                    var jt = join.JoinType;
                    if (!jt.Contains("JOIN") && !jt.Contains("APPLY")) jt += " JOIN";
                    sql += $" {jt} {CompileTableReferenceInternal(join.Table, dialect)}";
                    if (!join.IsApply) sql += $" ON {CompileExpressionInternal(join.Condition, dialect)}";
                }
            }

            if (sel.WhereClause != null) sql += " WHERE " + CompileExpressionInternal(sel.WhereClause, dialect);

            if (sel.GroupBy != null && sel.GroupBy.Count > 0)
            {
                sql += " GROUP BY " + string.Join(", ", sel.GroupBy.Select(g => CompileExpressionInternal(g, dialect)));
            }

            if (sel.HavingClause != null) sql += " HAVING " + CompileExpressionInternal(sel.HavingClause, dialect);

            if (sel.OrderBy != null && sel.OrderBy.Count > 0)
            {
                // A source that cannot place NULL is not sent the query: the engine sorts instead.
                if (sel.OrderBy.Any(o => o.NullsFirst != null) && !dialect.SupportsNullsOrdering)
                    throw new NotSupportedException($"{dialect.Name} does not support NULLS FIRST or NULLS LAST in ORDER BY.");
                sql += " ORDER BY " + string.Join(", ", sel.OrderBy.Select(o =>
                    CompileExpressionInternal(o.Expression, dialect) + (o.Descending ? " DESC" : " ASC")
                    + (o.NullsFirst switch { true => " NULLS FIRST", false => " NULLS LAST", null => "" })));
            }

            string? offset = sel.Offset != null ? CompileExpressionInternal(sel.Offset, dialect) : null;
            string? limit = limitCount != null ? CompileExpressionInternal(limitCount, dialect) : null;
            sql += dialect.FormatOffsetLimit(offset, limit);

            return sql;
        }
        if (s is SetOperationStatement setOp)
        {
            if (setOp.ByName) throw CannotSend("UNION BY NAME");
            if (setOp.Operation is SetOpType.EXCEPT_ALL or SetOpType.INTERSECT_ALL) throw CannotSend("EXCEPT ALL or INTERSECT ALL");
            // Without parentheses, which not every database allows here, these clauses and nested parts would apply to
            // other rows than in the engine.
            if (setOp.Tail != null || HasRowLimitOrOrder(setOp.Left) || HasRowLimitOrOrder(setOp.Right))
                throw CannotSend("ORDER BY, LIMIT, OFFSET or TOP with a set operation");
            if (setOp.Right is SetOperationStatement
                || setOp.Left is SetOperationStatement inner && (setOp.Operation == SetOpType.INTERSECT) != (inner.Operation == SetOpType.INTERSECT))
                throw CannotSend("This combination of set operations");
            string op = setOp.Operation switch
            {
                SetOpType.UNION => "UNION",
                SetOpType.UNION_ALL => "UNION ALL",
                SetOpType.EXCEPT => "EXCEPT",
                SetOpType.INTERSECT => "INTERSECT",
                _ => "UNION"
            };
            return $"{CompileQueryInternal(setOp.Left, dialect)} {op} {CompileQueryInternal(setOp.Right, dialect)}";
        }
        if (s is MergeStatement m)
        {
            return CompileMergeInternal(m, dialect);
        }
        return s.ToSql();
    }

    private static bool HasRowLimitOrOrder(Statement query) =>
        query is SelectStatement { OrderBy.Count: > 0 } or SelectStatement { TopCount: not null }
            or SelectStatement { LimitCount: not null } or SelectStatement { Offset: not null };

    private string CompileTableReferenceInternal(TableReference t, ISqlDialect dialect)
    {
        if (t == null) return "";
        if (t.TableOperators.Count > 0) throw CannotSend("PIVOT, UNPIVOT or MATCH_RECOGNIZE");
        string sql;
        if (t.Subquery != null)
        {
            sql = $"({CompileQueryInternal(t.Subquery, dialect)})";
        }
        else if (t.FunctionCall != null)
        {
            var args = string.Join(", ", t.FunctionCall.Arguments.Select(a => CompileExpressionInternal(a, dialect)));
            sql = $"{t.FunctionCall.FunctionName}({args})";
        }
        else
        {
            sql = _evaluator.GetSqlTableName(t, dialect.Name);
        }

        if (t.Alias != null)
        {
            sql += dialect.FormatTableAlias(t.Alias);
        }
        return sql;
    }

    private string CompileMergeInternal(MergeStatement m, ISqlDialect dialect)
    {
        var targetTable = _evaluator.GetSqlTableName(m.TargetTable, dialect.Name);
        // The conditions name the tables as the script does, by the alias or else by the table name.
        string NameOf(TableReference table) =>
            dialect.FormatTableAlias(_evaluator.GetSqlTableName(new TableReference(table.TableName.Split('.')[^1]), dialect.Name));
        var sql = $"MERGE INTO {targetTable}{(m.TargetTable.Alias is { } alias ? dialect.FormatTableAlias(alias) : NameOf(m.TargetTable))}";

        sql += $" USING {CompileTableReferenceInternal(m.SourceTable, dialect)}";

        if (m.SourceTable.Alias == null)
        {
            sql += string.IsNullOrEmpty(m.SourceTable.TableName) ? dialect.FormatTableAlias("S") : NameOf(m.SourceTable);
        }

        sql += $" ON {CompileExpressionInternal(m.OnCondition, dialect)}";

        foreach (var clause in m.MatchedClauses)
        {
            sql += "\n WHEN MATCHED";
            if (clause.Condition != null) sql += " AND " + CompileExpressionInternal(clause.Condition, dialect);
            sql += " THEN " + CompileMergeActionInternal(clause, dialect);
        }

        foreach (var clause in m.NotMatchedClauses.Where(c => c.Option == MergeSourceOrTarget.Target))
        {
            sql += "\n WHEN NOT MATCHED";
            if (clause.Condition != null) sql += " AND " + CompileExpressionInternal(clause.Condition, dialect);
            sql += " THEN " + CompileMergeActionInternal(clause, dialect);
        }

        foreach (var clause in m.NotMatchedClauses.Where(c => c.Option == MergeSourceOrTarget.Source))
        {
            sql += "\n WHEN NOT MATCHED BY SOURCE";
            if (clause.Condition != null) sql += " AND " + CompileExpressionInternal(clause.Condition, dialect);
            sql += " THEN " + CompileMergeActionInternal(clause, dialect);
        }

        return sql + ";";
    }

    private string CompileMergeActionInternal(MergeActionClause clause, ISqlDialect dialect)
    {
        switch (clause.ActionType)
        {
            case MergeActionType.UPDATE:
                return "UPDATE SET " + string.Join(", ", clause.UpdateAssignments!.Select(a => $"{a.ColumnName} = {CompileExpressionInternal(a.Value, dialect)}"));
            case MergeActionType.INSERT:
                var cols = clause.InsertColumns != null ? "(" + string.Join(", ", clause.InsertColumns) + ")" : "";
                return $"INSERT {cols} VALUES (" + string.Join(", ", clause.InsertValues!.Select(v => CompileExpressionInternal(v, dialect))) + ")";
            case MergeActionType.DELETE:
                return "DELETE";
            default:
                return "";
        }
    }
}
