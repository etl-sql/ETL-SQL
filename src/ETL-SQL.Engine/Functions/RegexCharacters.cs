using System.Text;

namespace ETL_SQL.Engine.Functions;

/// <summary>
/// Rewrites a pattern for text with emoji. A .NET pattern reads units, so <c>.</c> matches half an emoji and
/// <c>[😀-😎]</c> is no range. Text without such characters uses the pattern as it is (#388).
/// </summary>
internal static class RegexCharacters
{
    private const string Pair = @"[\uD800-\uDBFF][\uDC00-\uDFFF]";
    // Not the second half of a character.
    private const string Whole = @"(?!(?<=[\uD800-\uDBFF])[\uDC00-\uDFFF])";

    public static string For(string pattern, string text)
    {
        if (text.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF') < 0) return pattern;
        var result = new StringBuilder(pattern.Length + 64);
        for (var i = 0; i < pattern.Length;)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                var escaped = pattern.Substring(i, 2);
                result.Append(pattern[i + 1] is 'D' or 'W' or 'S' ? AnyOther(escaped) : escaped);
                i += 2;
            }
            else if (c == '.')
            {
                result.Append(AnyOther("."));
                i++;
            }
            else if (c == '[' && EndOfClass(pattern, i) is > 0 and var end)
            {
                result.Append(Class(pattern[i..end]));
                i = end;
            }
            else if (char.IsHighSurrogate(c) && i + 1 < pattern.Length && char.IsLowSurrogate(pattern[i + 1]))
            {
                // A group, so that 😀+ repeats the character and not its second half.
                result.Append("(?:").Append(pattern, i, 2).Append(')');
                i += 2;
            }
            else
            {
                result.Append(c);
                i++;
            }
        }
        return result.ToString();
    }

    private static string AnyOther(string unit) => $"(?>{Pair}|{Whole}{unit})";

    /// <summary>The index after the closing bracket, or 0.</summary>
    private static int EndOfClass(string pattern, int start)
    {
        var i = start + 1;
        if (i < pattern.Length && pattern[i] == '^') i++;
        // A bracket in first place is an item.
        if (i < pattern.Length && pattern[i] == ']') i++;
        for (; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\') i++;
            else if (pattern[i] == '[' && pattern[i - 1] == '-' && EndOfClass(pattern, i) is > 0 and var inner) i = inner - 1;
            else if (pattern[i] == ']') return i + 1;
        }
        return 0;
    }

    private static string Class(string set)
    {
        var isNegated = set.StartsWith("[^", System.StringComparison.Ordinal);
        var units = new StringBuilder();
        var pairs = new StringBuilder();
        for (var i = isNegated ? 2 : 1; i < set.Length - 1; i++)
        {
            if (set[i] == '\\')
            {
                // \D, \W and \S in a set also stand for every emoji.
                if (set[i + 1] is 'D' or 'W' or 'S') Add(pairs, Pair);
                units.Append(set, i++, 2);
            }
            else if (IsPair(set, i))
            {
                var isRange = i + 4 < set.Length - 1 && set[i + 2] == '-' && IsPair(set, i + 3);
                Add(pairs, Range(set.Substring(i, 2), set.Substring(isRange ? i + 3 : i, 2)));
                i += isRange ? 4 : 1;
            }
            else units.Append(set[i]);
        }
        var known = pairs.Length == 0 ? null : $"(?:{pairs})";
        if (isNegated)
        {
            var other = units.Length == 0 ? @"[\s\S]" : $"[^{units}]";
            return $"(?>{(known == null ? "" : $"(?!{known})")}{Pair}|(?!{Pair}){Whole}{other})";
        }
        if (known == null) return $"(?:{set})";
        return units.Length == 0 ? known : $"(?>{known}|[{units}])";
    }

    private static bool IsPair(string text, int i) => i + 1 < text.Length && char.IsHighSurrogate(text[i]) && char.IsLowSurrogate(text[i + 1]);

    private static void Add(StringBuilder pairs, string pair) => pairs.Append(pairs.Length == 0 ? "" : "|").Append(pair);

    private static string Range(string from, string to)
    {
        if (from == to) return from;
        if (from[0] == to[0]) return $"{from[0]}[{from[1]}-{to[1]}]";
        var range = $"{from[0]}[{from[1]}-\\uDFFF]|{to[0]}[\\uDC00-{to[1]}]";
        return to[0] - from[0] < 2 ? range : range + $"|[{(char)(from[0] + 1)}-{(char)(to[0] - 1)}][\\uDC00-\\uDFFF]";
    }
}
