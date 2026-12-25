using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine.Handlers;

namespace ETL_SQL.Engine.Services;

/// <summary>A SELECT that sets variables: <c>SELECT @a = x</c> (#419), and <c>SELECT x INTO @a</c> for one value (#420).</summary>
internal static class SelectAssignment
{
    /// <summary>
    /// Finds the variables that <paramref name="statement"/> sets, and the query without them. Returns false for any other
    /// SELECT. <c>SELECT @a = x AS same</c> has a name for its column, so it is a comparison.
    /// </summary>
    public static bool TryRead(Statement statement, IExecutionContext context, out Statement query, out List<string> variables)
    {
        query = statement;
        variables = [];
        if (statement is not SelectStatement select) return false;

        if (select.IntoTable is { ConnectionName: null, SchemaName: null } into && IsScalar(into.TableName, context))
        {
            if (select.Columns.Any(IsAssignment)) throw Mixed(select);
            variables.Add(into.TableName);
            query = select with { IntoTable = null };
            return true;
        }

        if (!select.Columns.Any(IsAssignment)) return false;
        if (select.IntoTable != null || !select.Columns.All(IsAssignment)) throw Mixed(select);
        if (select.ForClause != null)
            throw new ExecutionException("A SELECT that sets a variable can't have FOR JSON or FOR XML. Use SELECT ... INTO @variable FROM ... FOR JSON.",
                null, select.Line, select.Column);

        variables.AddRange(select.Columns.Select(c => ((VariableExpression)((BinaryExpression)c.Expression).Left).Name));
        query = select with
        {
            Columns = select.Columns.Select((c, i) => new SelectColumn(((BinaryExpression)c.Expression).Right, $"value{i + 1}", c.Metadata)
            {
                Expectations = c.Expectations,
                Line = c.Line,
                Column = c.Column
            }).ToList()
        };
        return true;
    }

    /// <summary>Sets the variables from the only row. Without a row, <c>SELECT @a = x</c> changes nothing and INTO gives NULL.</summary>
    public static async Task RunAsync(SelectStatement original, IAsyncEnumerable<DataTable> batches, List<string> variables, IExecutionContext context)
    {
        object?[]? values = null;
        await foreach (var batch in batches.WithCancellation(context.CancellationToken))
        {
            if (batch.Rows.Count == 0) continue;
            if (batch.ColumnNames.Count != variables.Count)
                throw new ExecutionException($"SELECT INTO {variables[0]} needs a query with one column.", null, original.Line, original.Column);
            if (values != null || batch.Rows.Count > 1)
                throw new ExecutionException(
                    $"The SELECT that sets {string.Join(", ", variables)} returned more than one row. Use an aggregate such as MAX, or TOP 1 with ORDER BY.",
                    null, original.Line, original.Column);
            values = Enumerable.Range(0, variables.Count).Select(i => batch.Rows[0][i]).ToArray();
        }

        context.Telemetry.RowsProcessed += values == null ? 0 : 1;
        if (values == null && original.IntoTable == null) return;
        for (int i = 0; i < variables.Count; i++) SetVariableStatementHandler.Assign(context, variables[i], values?[i]);
    }

    private static bool IsAssignment(SelectColumn column) =>
        column is { Alias: null, Expression: BinaryExpression { Operator: TokenType.EQUALS, Left: VariableExpression } };

    private static bool IsScalar(string name, IExecutionContext context) =>
        name.StartsWith('@') && context.VarContext.TryGetVariableMetadata(name, out var metadata)
        && metadata.DataType is { Length: > 0 } type && type.ToUpperInvariant() is not ("TABLE" or "LIST" or "MINMAX");

    private static ExecutionException Mixed(SelectStatement at) =>
        new("A SELECT that sets a variable can't also return columns or have INTO.", null, at.Line, at.Column);
}
