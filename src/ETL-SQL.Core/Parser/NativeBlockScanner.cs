using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ETL_SQL.Core.Parser;

/// <summary>
/// Reads native SQL the way databases quote text, which the ETL-SQL lexer does not: PostgreSQL
/// <c>E'it\'s'</c> and <c>$tag$ ... $tag$</c>, Oracle <c>q'[it's]'</c>, MySQL <c>'it\'s'</c>, and
/// backtick, bracket and double-quoted identifiers. It finds where a native
/// <c>EXECUTE conn BEGIN ... END</c> block ends, with the parser's nesting rule (<c>BEGIN</c> and
/// <c>CASE</c> open a level, <c>END</c> closes one, <c>END CASE</c> closes one, and a <c>BEGIN</c>
/// that starts a transaction opens none), except that it also knows <c>END IF;</c> and the like, and whether native SQL ends a transaction itself.
/// </summary>
public static class NativeBlockScanner
{
    private static readonly HashSet<string> TransactionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        // BEGIN TRAN / TRANSACTION / DISTRIBUTED TRANSACTION (SQL Server), BEGIN WORK and
        // BEGIN ISOLATION LEVEL (PostgreSQL, MySQL), BEGIN DEFERRED / IMMEDIATE / EXCLUSIVE (SQLite).
        "TRAN", "TRANSACTION", "WORK", "DISTRIBUTED", "ISOLATION", "DEFERRED", "IMMEDIATE", "EXCLUSIVE"
    };

    // The rest of END IF; or END LOOP label; after its END, which closes no BEGIN. An ETL-SQL IF or WHILE after the block
    // has a condition, so it doesn't match (#515). FOR takes no label, because of CASE ... END FOR UPDATE;.
    private static readonly Regex ProceduralEnd = new(
        """\G\s+(?:FOR|(?:IF|LOOP|WHILE|REPEAT)(?:\s+(?:[\w$#]+|`[^`]*`|"[^"]*"))?)\s*;""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// True when the word after <c>BEGIN</c> makes it a transaction start rather than a block. A
    /// <c>BEGIN;</c> on its own (PostgreSQL, SQLite) is passed as <c>";"</c>.
    /// </summary>
    internal static bool StartsTransaction(string? next) =>
        next is not null && (next == ";" || TransactionWords.Contains(next));

    /// <summary>
    /// The offset of the <c>END</c> that closes a body starting at <paramref name="bodyStart"/>,
    /// or -1 when quoting is unterminated or no such <c>END</c> exists. With
    /// <paramref name="backslashEscapes"/>, a backslash escapes the next character in every
    /// <c>'...'</c> string and <c>#</c> starts a comment, as in MySQL.
    /// </summary>
    internal static int FindClosingEnd(string s, int bodyStart, bool backslashEscapes) =>
        FindClosingEnd(s, bodyStart, backslashEscapes, out _);

    /// <summary>
    /// As above. <paramref name="looksBackslashEscaped"/> reports a standard-quoted string that
    /// reads better with backslash escapes: one closed by <c>\'</c> with a letter or digit right
    /// after it (<c>'it\'s'</c>), or holding <c>\''</c> (<c>'END\''</c>). Standard SQL rarely
    /// writes either; MySQL often does.
    /// </summary>
    internal static int FindClosingEnd(string s, int bodyStart, bool backslashEscapes, out bool looksBackslashEscaped)
    {
        int depth = 1;
        int found = -1;
        string? previous = null;
        var complete = Walk(s, bodyStart, backslashEscapes, out looksBackslashEscaped, (start, end, previousWasWord) =>
        {
            var word = s.AsSpan(start, end - start);
            bool afterEnd = previousWasWord && previous is not null && previous.Equals("END", StringComparison.OrdinalIgnoreCase);
            previous = word.ToString();
            if (word.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                if (ProceduralEnd.IsMatch(s, end)) return false;
                if (--depth == 0) { found = start; return true; }
            }
            else if (word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) && !StartsTransaction(NextWord(s, end)))
                depth++;
            else if (word.Equals("CASE", StringComparison.OrdinalIgnoreCase) && !afterEnd)
                depth++;
            return false;
        });
        return complete ? found : -1;
    }

    /// <summary>
    /// The first statement in <paramref name="sql"/> that ends a transaction, <c>COMMIT</c> or
    /// <c>ROLLBACK</c>, outside strings and comments; null when there is none. A partial
    /// <c>ROLLBACK TO</c> a savepoint does not count. Text that quotes the standard way and the
    /// MySQL way both count, so a word hidden only by one reading is still found.
    /// </summary>
    public static string? FindTransactionControl(string sql)
    {
        string? found = null;
        foreach (var backslash in new[] { false, true })
        {
            Walk(sql, 0, backslash, out _, (start, end, _) =>
            {
                // Not a qualified name such as t.commit.
                if (start > 0 && sql[start - 1] == '.') return false;
                var word = sql.AsSpan(start, end - start);
                bool commit = word.Equals("COMMIT", StringComparison.OrdinalIgnoreCase);
                bool rollback = word.Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(NextWord(sql, end), "TO", StringComparison.OrdinalIgnoreCase);
                if (!commit && !rollback) return false;
                found = commit ? "COMMIT" : "ROLLBACK";
                return true;
            });
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>
    /// Calls <paramref name="onWord"/> for each word outside quotes and comments, with whether a
    /// word came straight before it, until it returns true. False when quoting is unterminated.
    /// Words straight after <c>@</c>, <c>#</c>, <c>&amp;</c> or <c>$</c> are names, not keywords.
    /// </summary>
    private static bool Walk(string s, int from, bool backslashEscapes, out bool looksBackslashEscaped,
        Func<int, int, bool, bool> onWord)
    {
        looksBackslashEscaped = false;
        bool previousWasWord = false;
        int i = from;
        while (i < s.Length)
        {
            char c = s[i];
            char next = i + 1 < s.Length ? s[i + 1] : '\0';

            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && next == '-' || backslashEscapes && c == '#')
            {
                int newline = s.IndexOf('\n', i);
                i = newline < 0 ? s.Length : newline + 1;
                continue;
            }
            if (c == '/' && next == '*')
            {
                int close = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0) return false;
                i = close + 2;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int wordEnd = i;
                while (wordEnd < s.Length && (char.IsLetterOrDigit(s[wordEnd]) || s[wordEnd] == '_' || s[wordEnd] == '$')) wordEnd++;
                var word = s.AsSpan(i, wordEnd - i);

                if (wordEnd < s.Length && s[wordEnd] == '\'')
                {
                    // A prefixed string: E'...' takes backslash escapes, q'[...]' and nq'[...]' end
                    // at their closing delimiter. N'', X'', B'' and U&'' are ordinary strings.
                    if (word.Equals("E", StringComparison.OrdinalIgnoreCase))
                    {
                        i = SkipQuoted(s, wordEnd, backslash: true);
                        if (i < 0) return false;
                        previousWasWord = false;
                        continue;
                    }
                    if (word.Equals("Q", StringComparison.OrdinalIgnoreCase) || word.Equals("NQ", StringComparison.OrdinalIgnoreCase))
                    {
                        i = SkipAlternativeQuote(s, wordEnd);
                        if (i < 0) return false;
                        previousWasWord = false;
                        continue;
                    }
                }

                bool keywordPosition = i == 0 || s[i - 1] is not ('@' or '#' or '&' or '$');
                if (keywordPosition && onWord(i, wordEnd, previousWasWord)) return true;
                i = wordEnd;
                previousWasWord = keywordPosition;
                continue;
            }

            previousWasWord = false;
            switch (c)
            {
                case '\'':
                    {
                        int open = i;
                        i = SkipQuoted(s, i, backslashEscapes);
                        if (i < 0) return false;
                        if (!backslashEscapes && ReadsAsBackslashEscaped(s, open, i)) looksBackslashEscaped = true;
                        continue;
                    }
                case '"' or '`':
                    i = SkipQuoted(s, i, backslash: false);
                    if (i < 0) return false;
                    continue;
                case '[':
                    {
                        // A bracketed identifier; PostgreSQL's a[1] closes the same way. An unmatched
                        // bracket is an ordinary character.
                        int close = s.IndexOf(']', i + 1);
                        i = close < 0 ? i + 1 : close + 1;
                        continue;
                    }
                case '$':
                    {
                        int tagEnd = DollarTagEnd(s, i);
                        if (tagEnd < 0) { i++; continue; }
                        var tag = s.Substring(i, tagEnd - i);
                        int close = s.IndexOf(tag, tagEnd, StringComparison.Ordinal);
                        if (close < 0) return false;
                        i = close + tag.Length;
                        continue;
                    }
                default:
                    if (char.IsDigit(c))
                    {
                        while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_' || s[i] == '.')) i++;
                        continue;
                    }
                    i++;
                    continue;
            }
        }
        return true;
    }

    /// <summary>Past a string or identifier opened by s[open]; a doubled delimiter is an escape.</summary>
    private static int SkipQuoted(string s, int open, bool backslash)
    {
        char quote = s[open];
        int i = open + 1;
        while (i < s.Length)
        {
            if (backslash && s[i] == '\\') { i += 2; continue; }
            if (s[i] == quote)
            {
                if (i + 1 < s.Length && s[i + 1] == quote) { i += 2; continue; }
                return i + 1;
            }
            i++;
        }
        return -1;
    }

    private static bool ReadsAsBackslashEscaped(string s, int open, int after)
    {
        int close = after - 1;
        if (close - 1 > open && s[close - 1] == '\\' && after < s.Length && (char.IsLetterOrDigit(s[after]) || s[after] == '_'))
            return true;
        return s.AsSpan(open + 1, close - open - 1).IndexOf("\\''", StringComparison.Ordinal) >= 0;
    }

    /// <summary>Past Oracle's q'Xtext X' quoting, where the pair ( [ { &lt; closes with its mate.</summary>
    private static int SkipAlternativeQuote(string s, int quote)
    {
        if (quote + 1 >= s.Length) return -1;
        char open = s[quote + 1];
        char close = open switch { '(' => ')', '[' => ']', '{' => '}', '<' => '>', _ => open };
        for (int i = quote + 2; i + 1 < s.Length; i++)
        {
            if (s[i] == close && s[i + 1] == '\'') return i + 2;
        }
        return -1;
    }

    /// <summary>The end of a <c>$$</c> or <c>$tag$</c> opener at <paramref name="i"/>, or -1. <c>$1</c> is not one.</summary>
    private static int DollarTagEnd(string s, int i)
    {
        int j = i + 1;
        if (j < s.Length && (char.IsLetter(s[j]) || s[j] == '_'))
        {
            while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++;
        }
        return j < s.Length && s[j] == '$' ? j + 1 : -1;
    }

    private static string? NextWord(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        if (i >= s.Length) return null;
        if (s[i] == ';') return ";";
        int start = i;
        while (i < s.Length && (char.IsLetter(s[i]) || s[i] == '_')) i++;
        return i > start ? s.Substring(start, i - start) : null;
    }
}
