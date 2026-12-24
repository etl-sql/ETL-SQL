using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// The columns of a temp table that INSERT, MERGE or BULK INSERT gives no value for. They get their DEFAULT, or the next
/// IDENTITY number (#356, #357, #380).
/// </summary>
internal sealed class OmittedColumns
{
    private readonly InMemoryDataSource _table;
    private readonly List<ColumnDefinition> _columns;

    private OmittedColumns(InMemoryDataSource table, List<ColumnDefinition> columns) => (_table, _columns) = (table, columns);

    /// <summary>Returns null when the statement leaves out no column that gets a value.</summary>
    public static OmittedColumns? Of(IDataSource destination, IReadOnlyCollection<string> given)
    {
        // A table stored by column has no DEFAULT and no IDENTITY.
        if (destination is not InMemoryDataSource table) return null;
        var columns = table.Schema.Values
            .Where(column => (column.IsIdentity || column.DefaultExpression != null)
                && !given.Contains(column.ColumnName, StringComparer.OrdinalIgnoreCase))
            .ToList();
        return columns.Count == 0 ? null : new OmittedColumns(table, columns);
    }

    public async Task FillAsync(Row row, IExecutionContext context)
    {
        foreach (var column in _columns)
            row[column.ColumnName] = column.IsIdentity
                ? _table.NextIdentity()
                : await context.EvaluateOperand(column.DefaultExpression!, new Row());
    }

    /// <summary>The columns that values without a column list go into. IDENTITY can be left out, as in SQL Server.</summary>
    public static IReadOnlyList<string> Receiving(IDataSource destination, IReadOnlyList<string> columns, int values) =>
        destination is InMemoryDataSource { IdentityColumn.ColumnName: var identity } && values == columns.Count - 1
            ? columns.Where(column => !column.Equals(identity, StringComparison.OrdinalIgnoreCase)).ToList()
            : columns;

    // COMPAT_BREAK: 0.24.0 — a surplus value was dropped, and a missing one was stored as NULL (#380).
    public static void RequireSameCount(int values, int columns, string receiver, bool listed, AstNode at)
    {
        if (values != columns)
            throw new ExecutionException(
                $"{receiver}: a row has {values} value(s), but {columns} are needed."
                + (listed ? "" : " To fill only some columns, list them."),
                null, at.Line, at.Column);
    }
}
