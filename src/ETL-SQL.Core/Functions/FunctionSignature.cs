using System;

namespace ETL_SQL.Core.Functions;

/// <summary>
/// How many arguments a function takes, read from the start of its help text: <c>LOG(n[, base]): ...</c> takes one or two.
/// The help text is the only place that says it, so what a user reads is what the engine checks.
/// </summary>
/// <param name="Text">The call as the help text writes it.</param>
/// <param name="Least">Arguments that must be given.</param>
/// <param name="Most">Arguments that may be given. Null when there is no limit.</param>
public sealed record FunctionSignature(string Text, int Least, int? Most)
{
    /// <summary>The signature, or null when the help text does not start with one.</summary>
    public static FunctionSignature? Parse(string name, string help)
    {
        if (!help.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return null;
        var start = name.Length;
        while (start < help.Length && help[start] == ' ') start++;
        // CURRENT_DATE: a function without parentheses.
        if (start == help.Length || help[start] == ':') return new FunctionSignature(name, 0, 0);
        if (help[start] != '(') return null;

        var (parentheses, brackets, least, all) = (0, 0, 0, 0);
        var (inArgument, open, repeated) = (false, false, 0);
        for (var i = start; i < help.Length; i++)
        {
            switch (help[i])
            {
                case '(' when i > start:
                    parentheses++;
                    break;
                case '(' or ' ':
                    break;
                case ')' when parentheses > 0:
                    parentheses--;
                    break;
                case ')':
                    // In GREATEST(v1, v2, ...) the second value only shows that there can be more. In
                    // JSON_OBJECT(k1, v1, k2, v2, ...) it is the second pair (#407).
                    return new FunctionSignature(help[..(i + 1)], open && least > 1 ? least - Math.Max(1, repeated) : least, open ? null : all);
                case '[':
                    brackets++;
                    break;
                case ']':
                    brackets--;
                    break;
                case ',' when parentheses == 0:
                    inArgument = false;
                    break;
                case '.' when help.AsSpan(i).StartsWith("..."):
                    open = true;
                    i += 2;
                    break;
                default:
                    // CAST(expr AS type) has two arguments.
                    var isAs = inArgument && help[i - 1] == ' ' && help.AsSpan(i).StartsWith("AS ", StringComparison.Ordinal);
                    if (isAs) i += 2;
                    if (inArgument && !isAs) break;
                    inArgument = !isAs;
                    if (isAs) break;
                    all++;
                    if (brackets == 0)
                    {
                        least++;
                        var end = i;
                        while (end + 1 < help.Length && (char.IsLetterOrDigit(help[end + 1]) || help[end + 1] == '_')) end++;
                        if (help[end] is >= '2' and <= '9') repeated++;
                    }
                    break;
            }
        }
        return null;
    }

    /// <summary>What is wrong with a call that has <paramref name="count"/> arguments, or null when the number is right.</summary>
    public string? Check(int count)
    {
        if (count >= Least && (Most is not { } most || count <= most)) return null;
        var takes = Most == null ? $"at least {Least}" : Most == Least ? $"{Least}" : $"{Least} to {Most}";
        return $"{Text} takes {takes} argument{(takes == "1" || takes == "at least 1" ? "" : "s")}, and the call has {count}.";
    }
}
