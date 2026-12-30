using ETL_SQL.Core.Dialects;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Writes CREATE TABLE for a database, with every rule of the statement. Only names, types and DEFAULT were sent before, so
/// the database accepted rows that the script did not allow (#381).
/// </summary>
internal static class DatabaseTableDefinition
{
    // COMPAT_BREAK: 0.24.0 — keys, NOT NULL, UNIQUE, CHECK, REFERENCES, IDENTITY and IF NOT EXISTS are sent, not dropped.
    public static string Compile(CreateTableStatement statement, string dialect, IExecutionContext context, Func<TableReference, string> nameOf)
    {
        var name = nameOf(statement.TargetTable);
        var items = statement.Columns.Select(column => Column(column, dialect, context)).ToList();
        // A foreign key as a table rule: MySQL reads one in a column definition, and ignores it.
        items.AddRange(statement.Columns.Where(column => column.ForeignKey != null)
            .Select(column => ForeignKey([column.ColumnName], column.ForeignKey!, dialect, nameOf)));
        items.AddRange(statement.TableConstraints.Select(constraint =>
            (constraint.ConstraintName is { } given ? $"CONSTRAINT {Names([given], dialect)} " : "") + Constraint(constraint, dialect, context, nameOf)));
        var body = $"(\n  {string.Join(",\n  ", items)}\n)";

        return statement.IfNotExists
            ? SqlDialectRegistry.GetDialect(dialect).WriteCreateTableIfNotExists(name, body)
            : $"CREATE TABLE {name} {body};";
    }

    internal static string Column(ColumnDefinition column, string dialect, IExecutionContext context)
    {
        var sql = $"{Names([column.ColumnName], dialect)} {column.DataType}";
        if (column.IsIdentity) sql += " " + SqlDialectRegistry.GetDialect(dialect).WriteIdentity(column);
        if (column.DefaultExpression != null) sql += $" DEFAULT {Expression(column.DefaultExpression, dialect, context)}";
        if (!column.IsNullable) sql += " NOT NULL";
        if (column.IsPrimaryKey) sql += " PRIMARY KEY";
        if (column.IsUnique) sql += " UNIQUE";
        if (column.CheckConstraint != null) sql += $" CHECK ({Expression(column.CheckConstraint, dialect, context, isCondition: true)})";
        return sql;
    }

    private static string Constraint(TableConstraint constraint, string dialect, IExecutionContext context, Func<TableReference, string> nameOf) => constraint switch
    {
        TablePrimaryKeyConstraint key => $"PRIMARY KEY ({Names(key.Columns, dialect)})",
        TableUniqueConstraint key => $"UNIQUE ({Names(key.Columns, dialect)})",
        TableCheckConstraint check => $"CHECK ({Expression(check.Expression, dialect, context, isCondition: true)})",
        TableForeignKeyConstraint key => ForeignKey(key.Columns, key.Reference, dialect, nameOf),
        _ => throw new NotSupportedException($"CREATE TABLE cannot send {constraint.GetType().Name}."),
    };

    private static string ForeignKey(List<string> columns, ForeignKeyReference reference, string dialect, Func<TableReference, string> nameOf) =>
        $"FOREIGN KEY ({Names(columns, dialect)}) REFERENCES {nameOf(reference.Table)} ({Names(reference.Columns, dialect)})";

    private static string Names(IEnumerable<string> columns, string dialect) =>
        string.Join(", ", columns.Select(SqlDialectRegistry.GetDialect(dialect).WriteName));

    private static string Expression(Expression expression, string dialect, IExecutionContext context, bool isCondition = false) =>
        context.CompileExpression(expression, dialect, isCondition).ToEscapedSql(dialect);
}
