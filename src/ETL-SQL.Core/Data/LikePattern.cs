using System;
using System.Threading;

namespace ETL_SQL.Core.Data;

/// <summary>
/// Matches the pattern of LIKE and PATINDEX: <c>%</c> is any text, also with line breaks, and <c>_</c> is one character.
/// It takes no more than text length times pattern length, so it has no time limit. A cancelled script stops it.
/// </summary>
public static class LikePattern
{
    public static bool IsMatch(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern, char? escape, bool ignoreCase, CancellationToken cancellation = default)
    {
        var steps = 0;
        var (i, j, star, mark) = (0, 0, -1, 0);
        while (i < text.Length)
        {
            if ((++steps & 0xFFFF) == 0) cancellation.ThrowIfCancellationRequested();
            if (j < pattern.Length)
            {
                var isEscaped = pattern[j] == escape && j + 1 < pattern.Length;
                var c = isEscaped ? pattern[j + 1] : pattern[j];
                var isLiteral = isEscaped || c == escape;
                if (!isLiteral && c == '%')
                {
                    star = j++;
                    mark = i;
                    continue;
                }
                if (!isLiteral && c == '_')
                {
                    i += Characters.Width(text, i);
                    j++;
                    continue;
                }
                if (c == text[i] || ignoreCase && char.ToUpperInvariant(c) == char.ToUpperInvariant(text[i]))
                {
                    i++;
                    j += isEscaped ? 2 : 1;
                    continue;
                }
            }
            if (star < 0) return false;
            // The last % takes one character more.
            mark += Characters.Width(text, mark);
            i = mark;
            j = star + 1;
        }
        while (j < pattern.Length && pattern[j] == '%' && escape != '%') j++;
        return j == pattern.Length;
    }

    /// <summary>The 1-based position of the first match, without the leading <c>%</c>, or 0.</summary>
    public static int Position(string text, string pattern, bool ignoreCase, CancellationToken cancellation = default)
    {
        var rest = pattern.AsSpan().TrimStart('%');
        if (rest.Length == pattern.Length || rest.Length == 0) return IsMatch(text, pattern, null, ignoreCase, cancellation) ? 1 : 0;
        // With a second %, the part before it finds the place. If the remainder fails there, it also fails in the shorter text
        // of every later place, so it needs only one try.
        var second = rest.IndexOf('%');
        var part = second < 0 ? rest : rest[..(second + 1)];
        var position = 1;
        for (var i = 0; i < text.Length; i += Characters.Width(text, i), position++)
        {
            if ((position & 0xFFF) == 0) cancellation.ThrowIfCancellationRequested();
            if (!IsMatch(text.AsSpan(i), part, null, ignoreCase, cancellation)) continue;
            return second < 0 || IsMatch(text.AsSpan(i), rest, null, ignoreCase, cancellation) ? position : 0;
        }
        return 0;
    }
}
