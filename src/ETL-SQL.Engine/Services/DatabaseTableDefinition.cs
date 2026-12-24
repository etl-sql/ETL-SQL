using ETL_SQL.Core.Dialects;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Writes CREATE TABLE for a database, with every rule of the statement. Only names, types and DEFAULT were sent before, so
/// the database accepted rows that the script did not allow (#381).
/// </summary>
internal static class DatabaseTableDefinition
{
    // COMPAT_BREAK: 0.24.0 — keys, NOT NULL, UNIQUE, CHECK, REFERENCES, IDENTITY and IF NOT EXISTS are sent, not dropped.
    public static string Compile(CreateTableStatement statement, string dialect, IExecutionContext context)
    {
        var name = context.GetSqlTableName(statement.TargetTable, dialect);
        var items = statement.Columns.Select(column => Column(column, dialect, context)).ToList();
        // A foreign key as a table rule: MySQL reads one in a column definition, and ignores it.
        items.AddRange(statement.Columns.Where(column => column.ForeignKey != null)
            .Select(column => ForeignKey([column.ColumnName], column.ForeignKey!, dialect, context)));
        items.AddRange(statement.TableConstraints.Select(constraint =>
            (constraint.ConstraintName is { } given ? $"CONSTRAINT {given} " : "") + Constraint(constraint, dialect, context)));
        var body = $"(\n  {string.Join(",\n  ", items)}\n)";

        return statement.IfNotExists
            ? SqlDialectRegistry.GetDialect(dialect).FormatCreateTableIfNotExists(name, body)
            : $"CREATE TABLE {name} {body};";
    }

    private static string Column(ColumnDefinition column, string dialect, IExecutionContext context)
    {
        var sql = $"{column.ColumnName} {column.DataType}";
        if (column.IsIdentity) sql += " " + SqlDialectRegistry.GetDialect(dialect).FormatIdentity(column);
        if (column.DefaultExpression != null) sql += $" DEFAULT {Expression(column.DefaultExpression, dialect, context)}";
        if (!column.IsNullable) sql += " NOT NULL";
        if (column.IsPrimaryKey) sql += " PRIMARY KEY";
        if (column.IsUnique) sql += " UNIQUE";
        if (column.CheckConstraint != null) sql += $" CHECK ({Expression(column.CheckConstraint, dialect, context)})";
        return sql;
    }

    private static string Constraint(TableConstraint constraint, string dialect, IExecutionContext context) => constraint switch
    {
        TablePrimaryKeyConstraint key => $"PRIMARY KEY ({string.Join(", ", key.Columns)})",
        TableUniqueConstraint key => $"UNIQUE ({string.Join(", ", key.Columns)})",
        TableCheckConstraint check => $"CHECK ({Expression(check.Expression, dialect, context)})",
        TableForeignKeyConstraint key => ForeignKey(key.Columns, key.Reference, dialect, context),
        _ => throw new NotSupportedException($"CREATE TABLE cannot send {constraint.GetType().Name}."),
    };

    private static string ForeignKey(List<string> columns, ForeignKeyReference reference, string dialect, IExecutionContext context) =>
        $"FOREIGN KEY ({string.Join(", ", columns)}) REFERENCES {context.GetSqlTableName(reference.Table, dialect)} ({string.Join(", ", reference.Columns)})";

    private static string Expression(Expression expression, string dialect, IExecutionContext context) =>
        context.CompileExpression(expression, dialect).ToEscapedSql(dialect);
}
