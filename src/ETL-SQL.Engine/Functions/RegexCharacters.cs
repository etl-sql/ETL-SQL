using System;
using System.Text;
using System.Text.RegularExpressions;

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

    private const int MaxNestedClasses = 50;

    public static string For(string pattern, string text)
    {
        if (text.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF') < 0) return pattern;
        var result = new StringBuilder(pattern.Length + 64);
        for (var i = 0; i < pattern.Length;)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length && !IsPair(pattern, i + 1))
            {
                var length = EscapeLength(pattern, i);
                var escaped = pattern.Substring(i, length);
                result.Append(escaped[1] is 'D' or 'W' or 'S' or 'P' ? AnyOther(escaped) : escaped);
                i += length;
            }
            else if (c == '.')
            {
                result.Append(AnyOther("."));
                i++;
            }
            else if (c == '[')
            {
                // .NET says what is wrong with a set that has no end or no order.
                if (Class(pattern, ref i, 0) is not { } set) return pattern;
                result.Append(set);
            }
            else if (IsPair(pattern, i))
            {
                // A group, so that 😀+ repeats the character and not its second half.
                result.Append("(?:").Append(pattern, i, 2).Append(')');
                i += 2;
            }
            else
            {
                // The backslash before an emoji has no meaning.
                if (c != '\\' || i + 1 == pattern.Length) result.Append(c);
                i++;
            }
        }
        return result.ToString();
    }

    private static string AnyOther(string unit) => $"(?>{Pair}|{Whole}{unit})";

    /// <summary>
    /// Reads a set in one pass, as .NET does, and writes every character by its code. So no character of the set gets
    /// another meaning when an emoji next to it is taken out. Null is a set that .NET refuses.
    /// </summary>
    private static string? Class(string pattern, ref int i, int depth)
    {
        if (depth > MaxNestedClasses) return null;
        i++;
        var isNegated = i < pattern.Length && pattern[i] == '^';
        if (isNegated) i++;
        var units = new StringBuilder();
        var pairs = new StringBuilder();
        string? except = null;
        for (var isFirst = true; i < pattern.Length; isFirst = false)
        {
            if (pattern[i] == ']' && !isFirst)
            {
                i++;
                return Write(isNegated, units, pairs, except);
            }
            // [a-z-[b]] must end after the set that it leaves out.
            if (except != null) return null;
            if (!isFirst && pattern[i] == '-' && i + 1 < pattern.Length && pattern[i + 1] == '[')
            {
                i++;
                if ((except = Class(pattern, ref i, depth + 1)) == null) return null;
                continue;
            }
            var isHyphen = pattern[i] == '\\' && i + 1 < pattern.Length && pattern[i + 1] == '-';
            if (Item(pattern, ref i, units, pairs) is not { } from) return null;
            if (from == KindOfCharacter) continue;
            var to = from;
            if (!isHyphen && i + 1 < pattern.Length && pattern[i] == '-' && pattern[i + 1] is not (']' or '['))
            {
                i++;
                if (Item(pattern, ref i, units, pairs) is not { } last || last < from) return null;
                to = last;
            }
            if (from <= char.MaxValue) units.Append($"\\u{from:X4}-\\u{Math.Min(to, char.MaxValue):X4}");
            if (to > char.MaxValue) Add(pairs, Range(char.ConvertFromUtf32(Math.Max(from, char.MaxValue + 1)), char.ConvertFromUtf32(to)));
        }
        return null;
    }

    private const int KindOfCharacter = -1;

    /// <summary>Reads one item of a set and returns its code. A kind of character, such as \d, is added at once.</summary>
    private static int? Item(string pattern, ref int i, StringBuilder units, StringBuilder pairs)
    {
        if (IsPair(pattern, i))
        {
            i += 2;
            return char.ConvertToUtf32(pattern[i - 2], pattern[i - 1]);
        }
        if (pattern[i] != '\\') return pattern[i++];
        if (i + 1 == pattern.Length) return null;
        if (IsPair(pattern, i + 1))
        {
            i += 3;
            return char.ConvertToUtf32(pattern[i - 2], pattern[i - 1]);
        }
        var escaped = pattern.Substring(i, EscapeLength(pattern, i));
        i += escaped.Length;
        if (escaped[1] is 'd' or 'D' or 'w' or 'W' or 's' or 'S' or 'p' or 'P')
        {
            // \D, \W, \S and \P in a set also stand for every emoji.
            if (char.IsUpper(escaped[1])) Add(pairs, Pair);
            units.Append(escaped);
            return KindOfCharacter;
        }
        try
        {
            return Regex.Unescape(escaped) is [var character] ? character : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static int EscapeLength(string pattern, int i)
    {
        var length = pattern[i + 1] switch
        {
            'x' => 4,
            'u' => 6,
            'c' => 3,
            'p' or 'P' when i + 2 < pattern.Length && pattern[i + 2] == '{' && pattern.IndexOf('}', i) is > 0 and var end => end - i + 1,
            >= '0' and <= '7' => 2 + pattern.AsSpan(i + 2, Math.Min(2, pattern.Length - i - 2)) switch
            {
                [>= '0' and <= '7', >= '0' and <= '7'] => 2,
                [>= '0' and <= '7', ..] => 1,
                _ => 0
            },
            _ => 2
        };
        return Math.Min(length, pattern.Length - i);
    }

    private static string Write(bool isNegated, StringBuilder units, StringBuilder pairs, string? except)
    {
        var known = pairs.Length == 0 ? null : $"(?:{pairs})";
        string set;
        if (isNegated)
        {
            var other = units.Length == 0 ? @"[\s\S]" : $"[^{units}]";
            set = $"(?>{(known == null ? "" : $"(?!{known})")}{Pair}|(?!{Pair}){Whole}{other})";
        }
        else
        {
            var one = units.Length == 0 ? null : $"(?!{Pair}){Whole}[{units}]";
            set = known == null ? $"(?:{one})" : one == null ? known : $"(?>{known}|{one})";
        }
        return except == null ? set : $"(?:(?!{except}){set})";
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
