using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Formatting;

namespace ETL_SQL.Core.Data;

/// <summary>
/// The DEFAULT, CHECK and key rules of a temp table as text, for a saved session and for a new column name. The text is a
/// CREATE TABLE statement. Its types mean nothing.
/// </summary>
public static class TableRules
{
    /// <summary>The rules as text, or an error if the text would not give the same rules again.</summary>
    public static string Write(string table, IReadOnlyCollection<ColumnDefinition> columns, IReadOnlyCollection<TableConstraint> constraints)
    {
        var text = AstSerializer.FormatTableRules(table, columns, constraints, rename: null);
        if (Read(text) is { } read && read.Columns.Count == columns.Count && read.TableConstraints.Count == constraints.Count
            && AstSerializer.FormatTableRules(table, read.Columns, read.TableConstraints, rename: null) == text) return text;
        throw new ExecutionException($"A DEFAULT, CHECK or key of {table} can't be stored.");
    }

    /// <summary>The statement that <see cref="Write"/> gave, or null if the text is not one.</summary>
    public static CreateTableStatement? Read(string text)
    {
        var script = new Parser.Parser(new Parser.Lexer(text).Tokenize(), text).Parse();
        return script.Diagnostics.Count == 0 && script.Statements is [CreateTableStatement create] ? create : null;
    }

    /// <summary>The same rules after a column gets a new name.</summary>
    public static CreateTableStatement Rename(IReadOnlyCollection<ColumnDefinition> columns, IReadOnlyCollection<TableConstraint> constraints,
        string from, string to) =>
        Read(AstSerializer.FormatTableRules("#t", columns, constraints, (from, to)))
        ?? throw new ExecutionException($"Column {from} can't be renamed: a rule of the table uses it.");

    /// <summary>Whether a CHECK reads a column.</summary>
    public static bool Uses(Expression check, string column)
    {
        TableConstraint[] rule = [new TableCheckConstraint(check)];
        return AstSerializer.FormatTableRules("#t", [], rule, rename: null) != AstSerializer.FormatTableRules("#t", [], rule, (column, column + "_"));
    }
}
