using ETL_SQL.Core.Dialects;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Writes CREATE TABLE for a database, with every rule of the statement. Only names, types and DEFAULT were sent before, so
/// the database accepted rows that the script did not allow (#381).
/// </summary>
internal static class DatabaseTableDefinition
{
    /// <param name="translate">Translates the value of a DEFAULT, or the condition of a CHECK if the second argument is true.</param>
    // COMPAT_BREAK: 0.24.0 — keys, NOT NULL, UNIQUE, CHECK, REFERENCES, IDENTITY and IF NOT EXISTS are sent, not dropped.
    public static string Compile(CreateTableStatement statement, SqlDialect dialect, Func<Expression, bool, string> translate, Func<TableReference, string> nameOf)
    {
        var name = nameOf(statement.TargetTable);
        var items = statement.Columns.Select(column => Column(column, dialect, translate)).ToList();
        // A foreign key as a table rule: MySQL reads one in a column definition, and ignores it.
        items.AddRange(statement.Columns.Where(column => column.ForeignKey != null)
            .Select(column => ForeignKey([column.ColumnName], column.ForeignKey!, dialect, nameOf)));
        items.AddRange(statement.TableConstraints.Select(constraint =>
            (constraint.ConstraintName is { } given ? $"CONSTRAINT {Names([given], dialect)} " : "") + Constraint(constraint, dialect, translate, nameOf)));
        var body = $"(\n  {string.Join(",\n  ", items)}\n)";

        return statement.IfNotExists
            ? dialect.WriteCreateTableIfNotExists(name, body)
            : $"CREATE TABLE {name} {body};";
    }

    internal static string Column(ColumnDefinition column, SqlDialect dialect, Func<Expression, bool, string> translate)
    {
        var sql = $"{Names([column.ColumnName], dialect)} {column.DataType}";
        if (column.IsIdentity) sql += " " + dialect.WriteIdentity(column);
        if (column.DefaultExpression != null) sql += $" DEFAULT {translate(column.DefaultExpression, false)}";
        if (!column.IsNullable) sql += " NOT NULL";
        if (column.IsPrimaryKey) sql += " PRIMARY KEY";
        if (column.IsUnique) sql += " UNIQUE";
        if (column.CheckConstraint != null) sql += $" CHECK ({translate(column.CheckConstraint, true)})";
        return sql;
    }

    private static string Constraint(TableConstraint constraint, SqlDialect dialect, Func<Expression, bool, string> translate, Func<TableReference, string> nameOf) => constraint switch
    {
        TablePrimaryKeyConstraint key => $"PRIMARY KEY ({Names(key.Columns, dialect)})",
        TableUniqueConstraint key => $"UNIQUE ({Names(key.Columns, dialect)})",
        TableCheckConstraint check => $"CHECK ({translate(check.Expression, true)})",
        TableForeignKeyConstraint key => ForeignKey(key.Columns, key.Reference, dialect, nameOf),
        _ => throw new NotSupportedException($"CREATE TABLE cannot send {constraint.GetType().Name}."),
    };

    private static string ForeignKey(List<string> columns, ForeignKeyReference reference, SqlDialect dialect, Func<TableReference, string> nameOf) =>
        $"FOREIGN KEY ({Names(columns, dialect)}) REFERENCES {nameOf(reference.Table)} ({Names(reference.Columns, dialect)})";

    private static string Names(IEnumerable<string> columns, SqlDialect dialect) =>
        string.Join(", ", columns.Select(dialect.WriteName));
}
