using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ETL_SQL.Core.Parser;

namespace ETL_SQL.Core.Dialects;

/// <summary>What is known about a value from the query alone, without asking the database.</summary>
public enum SqlKind
{
    /// <summary>The result of a function whose type depends on its argument or on the database.</summary>
    Unknown,
    /// <summary>A column, or a calculation with columns. The database knows its type, and the engine would read the same one.</summary>
    Column,
    Null,
    Whole,
    Fraction,
    Text,
    Date,
    DateTime,
    Boolean,
}

/// <summary>
/// What is known about a column of a table, by the names that the translated query has for both. Column for a number, and
/// Unknown if the types of the table were not read, or if the type can't be used in a calculation. Null if the table has no
/// such column.
/// </summary>
public delegate SqlKind? ColumnKinds(string table, string column);

/// <summary>One use of a function, an operator or a CAST, with its arguments already in the text of the database.</summary>
public sealed class SqlCall(string name, IReadOnlyList<Expression> nodes, IReadOnlyList<string> arguments, IReadOnlyList<SqlKind> kinds,
    bool isOnlyCompared, Func<object?, string> bind)
{
    public string Name { get; } = name;
    public IReadOnlyList<string> Arguments { get; } = arguments;
    public int Count => Arguments.Count;
    public string this[int index] => Arguments[index];

    /// <summary>The call is in WHERE, ON or HAVING, so nobody sees the type of its result.</summary>
    public bool IsOnlyCompared { get; } = isOnlyCompared;

    public SqlKind Kind(int index) => kinds[index];

    /// <summary>The text of a string in the script. Null if the argument is anything else.</summary>
    public string? Text(int index) => index < nodes.Count && nodes[index] is LiteralExpression { Value: string text } ? text : null;

    /// <summary>A whole number that the script writes as such. Null if the argument is anything else.</summary>
    public int? Whole(int index) =>
        index < nodes.Count && Constant(nodes[index]) is { } number && number == Math.Truncate(number) && Math.Abs(number) <= int.MaxValue ? (int)number : null;

    /// <summary>Whether the script writes a number other than zero here. Not every database reports a division by zero.</summary>
    public bool IsNotZero(int index) => Constant(nodes[index]) is { } number ? number != 0
        : nodes[index] is FunctionCallExpression { Arguments: [_, var excluded] } call
            && call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase) && Constant(excluded) == 0;

    /// <summary>Sends a value as a parameter.</summary>
    public string Bind(object value) => bind(value);

    // The parser reads -5 as 0 - 5.
    private static decimal? Constant(Expression node) => node switch
    {
        LiteralExpression { Value: decimal number } => number,
        LiteralExpression { Value: int or long } whole => Convert.ToDecimal(whole.Value, CultureInfo.InvariantCulture),
        BinaryExpression { Operator: TokenType.MINUS, Left: LiteralExpression { Value: 0m }, Right: var right } => -Constant(right),
        _ => null
    };
}

/// <summary>
/// How one database writes the functions, operators and types of ETL-SQL (#535). A part without a form is not sent, and
/// the engine runs the query. A key is a name, or several names with a space between them, and each can have the number
/// of arguments: <c>"LOG/1"</c>. In a form, <c>{0}</c> is the first argument and <c>{*}</c> all of them.
/// </summary>
public sealed class SqlForms : IEnumerable<string>
{
    private readonly Dictionary<string, Func<SqlCall, string?>> _forms = new(StringComparer.OrdinalIgnoreCase);

    public SqlForms() { }

    /// <summary>Starts with the forms of <paramref name="shared"/>. A form that is added replaces the shared one.</summary>
    public SqlForms(SqlForms shared) => _forms = new(shared._forms, StringComparer.OrdinalIgnoreCase);

    public void Add(string keys, string form) => Add(keys, call => Fill(form, call));

    /// <summary>Adds a form that depends on the arguments. It gives null if it can't be sent with these.</summary>
    public void Add(string keys, Func<SqlCall, string?> form)
    {
        foreach (var key in keys.Split(' ')) _forms[key] = form;
    }

    /// <summary>The names that the database reads in the same way.</summary>
    public void Add(string keys) => Add(keys, call => $"{call.Name}({string.Join(", ", call.Arguments)})");

    /// <summary>The database's text for this call. Null if it has none.</summary>
    public string? Write(SqlCall call) =>
        _forms.TryGetValue($"{call.Name}/{call.Count}", out var form) || _forms.TryGetValue(call.Name, out form) ? form(call) : null;

    public IEnumerator<string> GetEnumerator() => _forms.Keys.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private static string Fill(string form, SqlCall call)
    {
        // Every place is filled in one pass, so that text of the script which looks like a place stays as it is.
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < form.Length; i++)
        {
            if (form[i] != '{') { text.Append(form[i]); continue; }
            var end = form.IndexOf('}', i);
            var place = form[(i + 1)..end];
            text.Append(place == "*" ? string.Join(", ", call.Arguments) : call[int.Parse(place, CultureInfo.InvariantCulture)]);
            i = end;
        }
        return text.ToString();
    }
}
