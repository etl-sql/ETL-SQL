using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;
/// <summary>
/// Validates row-level constraints for engine-owned in-memory data sources.
/// </summary>
internal sealed class DataConstraintValidator(ExpressionEvaluator expressionEvaluator, IDictionary<string, IDataSource> connections) : IDataValidator
{
    private readonly ExpressionEvaluator _expressionEvaluator = expressionEvaluator;
    private readonly IDictionary<string, IDataSource> _connections = connections;

    public async Task<bool> ValidateCheckConstraint(Expression expression, Row row)
    {
        var result = await _expressionEvaluator.Evaluate(expression, row);
        // COMPAT_BREAK: 0.24 — NULL passes, as in standard SQL. It was a violation (#430).
        return result is null or DBNull || Convert.ToBoolean(result);
    }

    public async Task<bool> ValidateForeignKey(ForeignKeyReference reference, List<string> sourceColumns, Row row)
    {
        string connName = reference.Table.ConnectionName ?? reference.Table.TableName;
        var sourceValues = sourceColumns.Select(col => row[col]).ToList();
        // COMPAT_BREAK: 0.24 — one NULL is enough to pass, as in standard SQL. All values had to be NULL (#430).
        if (sourceValues.Exists(v => v is null or DBNull)) return true;

        // COMPAT_BREAK: 0.24 — a foreign key to a table that is not there was not checked (#430).
        if (!_connections.TryGetValue(connName, out var dataSource))
            throw new ExecutionException($"The foreign key refers to {connName}, but there is no such table.");
        if (dataSource is not IEngineLocalDataSource)
            throw new ExecutionException($"The foreign key refers to {connName}. A table of the session can only refer to another table of the session.");
        var known = (await dataSource.GetColumnsAsync()).ToList();
        if (known.Count > 0 && reference.Columns.Find(column => !known.Contains(column, StringComparer.OrdinalIgnoreCase)) is { } unknown)
            throw new ExecutionException($"The foreign key refers to column {unknown}, but {connName} has no such column.");

        return await dataSource.ExistsAsync(reference.Columns, sourceValues);
    }

    public bool IsForeignKeyTo(ForeignKeyReference reference, InMemoryDataSource table) =>
        _connections.TryGetValue(reference.Table.ConnectionName ?? reference.Table.TableName, out var parent)
        && parent is InMemoryDataSource rows && rows.IsSameTable(table);
}
