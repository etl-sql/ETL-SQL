using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Dialects;

/// <summary>
/// How one database writes SQL (#535). The translator in the engine walks the query and asks this class for each part. A
/// part that the database does not have, or reads in another way, is not sent: the engine then runs the query.
/// </summary>
public abstract class SqlDialect
{
    public abstract string Name { get; }

    /// <summary>The functions, operators and types that this database has, and how it writes them.</summary>
    public abstract SqlForms Forms { get; }

    /// <summary>
    /// Forms that every database reads in the same way: standard SQL, or built from standard SQL.
    /// </summary>
    protected static SqlForms Standard { get; } = new()
    {
        "UPPER", "LOWER", "ABS", "FLOOR", "NULLIF", "COALESCE", "COUNT", "SUM", "MIN", "MAX",
        { "ISNULL/2 IFNULL/2 NVL/2", "COALESCE({0}, {1})" },
        { "NVL2/3", "CASE WHEN {0} IS NOT NULL THEN {1} ELSE {2} END" },
        { "DECODE", Decode },
    };

    // DECODE also finds NULL, which CASE does not. So only for values that the script writes.
    private static string? Decode(SqlCall call)
    {
        if (call.Count < 3) return null;
        var text = "CASE " + call[0];
        var i = 1;
        for (; i + 1 < call.Count; i += 2)
        {
            if (call.Text(i) == null && call.Whole(i) == null) return null;
            text += $" WHEN {call[i]} THEN {call[i + 1]}";
        }
        return text + (i < call.Count ? $" ELSE {call[i]}" : "") + " END";
    }

    /// <summary>What .NET, and so the engine, takes as white space. A database removes only the plain space.</summary>
    protected const string WhiteSpace =
        " \t\n\v\f\r\u0085\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000";

    // Names

    /// <summary>The name of a column, an alias or a part of a table name. It gets quotes only if the database needs them.</summary>
    public virtual string WriteName(string name) => NeedsQuotes(name) ? Quote(name) : name;

    /// <summary>One part of the name of a table.</summary>
    public virtual string WriteTableName(string name) => WriteName(name);

    /// <summary>A text in quotes. Queries have parameters instead; this is for DEFAULT in CREATE TABLE, and for WHAT IF.</summary>
    public virtual string WriteText(string text) => $"'{text.Replace("'", "''")}'";

    protected virtual string Quote(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    /// <summary>Words that the database refuses as a name without quotes.</summary>
    protected virtual IReadOnlySet<string> ReservedWords => s_reserved;

    protected bool NeedsQuotes(string name) =>
        name.Length > 0 && !(name[0] is '"' or '[' or '`')
        && (char.IsAsciiDigit(name[0]) || name.Any(c => !char.IsLetterOrDigit(c) && c != '_') || ReservedWords.Contains(name));

    // Reserved in all of these databases. Without quotes such a name is an error, so quotes can't change what it means.
    private static readonly HashSet<string> s_reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "ALL", "AND", "ANY", "AS", "ASC", "BETWEEN", "CASE", "CHECK", "CREATE", "DEFAULT", "DESC", "DISTINCT", "DROP", "ELSE", "EXISTS",
        "FOR", "FROM", "GRANT", "GROUP", "HAVING", "IN", "INTERSECT", "INTO", "IS", "LIKE", "NOT", "NULL", "ON", "OR", "ORDER", "SELECT",
        "TABLE", "THEN", "TO", "UNION", "UNIQUE", "VALUES", "WHEN", "WHERE", "WITH",
    };

    // Values

    /// <summary>
    /// TRUE and FALSE as a value. <paramref name="isResult"/>: it is in the result, where its type is seen. Null if the
    /// database has no such value.
    /// </summary>
    public virtual string? WriteBoolean(bool value, bool isResult) => value ? "TRUE" : "FALSE";

    /// <summary>A condition as a value, such as <c>SELECT a &gt; b</c>. Null if the database can't give the same value.</summary>
    public virtual string? WriteConditionAsValue(string condition, bool isResult) => condition;

    /// <summary>A value as a condition, such as <c>WHERE active</c>. Null if the database may not take one.</summary>
    public virtual string? WriteValueAsCondition(string value) => value;

    /// <summary>
    /// <c>text * 2</c> and <c>date * 2</c> give a wrong number there, without an error. Other databases read the number in
    /// the text, as the engine does, or stop with an error (#752).
    /// </summary>
    public virtual bool ReadsTextAsNumber => false;

    /// <summary>The database reads a text such as '2024-02-29' as a date when a date is compared with it.</summary>
    public virtual bool ReadsTextAsDate => true;

    /// <summary>
    /// Whether the result of this function is a whole number exactly when its argument is one. A division depends on it.
    /// </summary>
    public virtual bool KeepsWhole(string function) => function is "ABS" or "MIN" or "MAX" or "COALESCE" or "NULLIF" or "ISNULL" or "IFNULL" or "NVL";

    // Clauses

    /// <summary>Whether NULL comes first in an ascending sort, as in ETL-SQL. Null if it isn't known.</summary>
    public virtual bool? SortsNullFirst => null;
    /// <summary>The database reads <c>NULLS FIRST</c> and <c>NULLS LAST</c>.</summary>
    public virtual bool HasNullsOrder => false;
    /// <summary>An aggregate can have <c>FILTER (WHERE ...)</c>.</summary>
    public virtual bool HasFilter => false;
    public virtual bool HasFullJoin => true;
    public virtual bool HasApply => false;
    public virtual bool HasTop => false;
    /// <summary>What a SELECT without a table has at the place of FROM.</summary>
    public virtual string NoTable => "";
    /// <summary>The database takes a row limit and an offset. See <see cref="WriteLimit"/>.</summary>
    public virtual bool HasLimit => true;
    /// <summary>GROUP BY can use the name or the number of an item in the select list.</summary>
    public virtual bool GroupsBySelectItem => false;
    /// <summary>A calculation in ORDER BY can use the name of an item in the select list.</summary>
    public virtual bool SortsByCalculatedSelectItem => false;

    public virtual string WriteTop(string count, bool percent, bool withTies) =>
        throw new NotSupportedException($"{Name} has no TOP.");

    public virtual string WriteLimit(string? limit, string? offset) =>
        (limit == null ? "" : $" LIMIT {limit}") + (offset == null ? "" : $" OFFSET {offset}");

    /// <summary>The words between two queries. Null if the database does not have the operation.</summary>
    public virtual string? WriteSetOperation(SetOpType operation) => operation switch
    {
        SetOpType.UNION => "UNION",
        SetOpType.UNION_ALL => "UNION ALL",
        SetOpType.EXCEPT => "EXCEPT",
        SetOpType.INTERSECT => "INTERSECT",
        _ => null
    };

    public virtual string WriteTableAlias(string alias) => $" AS {WriteName(alias)}";

    // CREATE TABLE

    /// <summary>The words after the type that make the database number the rows. Refuses numbers that it cannot give.</summary>
    public virtual string WriteIdentity(ColumnDefinition column) =>
        throw new ExecutionException("This database does not support IDENTITY in CREATE TABLE.", null, column.Line, column.Column);

    public virtual string WriteRenameColumn(string table, string from, string to) =>
        $"ALTER TABLE {table} RENAME COLUMN {WriteName(from)} TO {WriteName(to)}";

    /// <summary>CREATE TABLE that keeps a table that exists. <paramref name="definition"/> is all that follows the name.</summary>
    public virtual string WriteCreateTableIfNotExists(string name, string definition) => $"CREATE TABLE IF NOT EXISTS {name} {definition};";
}
