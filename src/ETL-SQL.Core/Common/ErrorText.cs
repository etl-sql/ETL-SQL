using System.Text.RegularExpressions;

namespace ETL_SQL.Core.Common;

/// <summary>
/// #619: the one rule for the detail in an error message. It says what was wrong and where: the statement, column, row and type.
/// It never shows a value from the data, because messages end up in logs, the run history and alerts.
/// </summary>
public static partial class ErrorText
{
    public const string NotShown = "(value not shown)";

    /// <summary>
    /// The message of a server or a library without the values that it quotes. A quoted text stays only if the word before it
    /// says that it is a name, so a message that nobody thought of loses a name rather than showing a value.
    /// </summary>
    public static string WithoutValues(string message)
    {
        try
        {
            message = Detail().Replace(message, "");
            var start = BeforeValue().Match(message).Length;
            if (start == message.Length) return message;
            // A value can contain quotes, so it ends at the last one, and what follows stays only if it is a known text.
            var rest = message[start..];
            return message[..start] + NotShown + (rest[0] is '\'' or '"' ? AfterValue().Match(rest).Groups["tail"].Value : "");
        }
        catch (RegexMatchTimeoutException)
        {
            return NotShown;
        }
    }

    /// <summary>PostgreSQL's detail is the row or the key. Without it, its client explains how to turn it on.</summary>
    [GeneratedRegex(@"\s*\bDETAIL: .*", RegexOptions.CultureInvariant | RegexOptions.Singleline, 1000)]
    private static partial Regex Detail();

    private const string Names =
        "alias|bucket|catalog|clause|collation|collection|column|constraint|container|database|dataset|driver|field|file|folder|function|host|"
        + "identifier|index|key|keyword|label|login|name|object|operator|option|owner|parameter|path|procedure|project|property|relation|role|"
        + "schema|sequence|server|syntax to use near|syntax near|at or near|table|trigger|type|user|variable|view|warehouse";

    // Names, and text without quotes. It stops at a quote, and at the forms that show a value without one:
    // "value is (x)", "values (A:x)", "string value: x", "dup key: { a: x }", "Key (a)=(x)", "row contains (x)" and ": 0xff".
    [GeneratedRegex(
        @"\A(?>(?:"
        + @"SQLite\ Error\ \d+:\ '(?=[^'""]*(?:""[^""]*""[^'""]*)*'\.?\s*\z)(?:\b(?:near|" + Names + @")\ ""[^""]*""|[^""'])*'"
        + @"|\b(?:" + Names + @")s?\ (?:'[^']*'|""[^""]*""(?:\.""[^""]*"")*)"
        + @"|\ in\ '(?:field\ list|where\ clause|on\ clause|order\ clause|group\ statement|having\ clause)'"
        + @"|`[^`]*`"
        + @"|(?:=\ |\bvalue\ )?\(value\ not\ shown\)" // a message can pass here twice
        + @"|(?!\bvalues?\ (?:is\ )?\(|(?<=\bvalue:\ )|(?<=\bdup\ key:\ )|=\s*\(|\bcontains\ \(|(?<=:\ )0x)[^'""`\u00AB\u00BB\u201C\u201D\u201E]"
        + @")*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BeforeValue();

    [GeneratedRegex(
        @"\A.*['""](?<tail>\ for\ (?:column|key)\ '[^']*'(?:\ at\ row\ \d+)?"
        + @"|\ to\ data\ type\ \w+\.?|\ overflowed\ an?\ \w+\ column\.?|\ is\ out\ of\ range\ for\ type\ [\w ]+|\ is\ not\ recognized)\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, 1000)]
    private static partial Regex AfterValue();
}
