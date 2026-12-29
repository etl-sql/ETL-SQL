using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Common;

/// <summary>
/// The native SQL dialect whose lexical rules decide where a parameter marker can appear.
/// </summary>
public enum SqlParameterDialect
{
    /// <summary>Standard quoting and comments only.</summary>
    Generic,
    /// <summary>SQL Server: <c>[identifiers]</c> and nested comments.</summary>
    SqlServer,
    /// <summary>PostgreSQL: dollar quoting, <c>E''</c> escapes, nested comments and <c>?</c> operators.</summary>
    Postgres,
    /// <summary>MySQL and MariaDB: backslash escapes, backtick identifiers and <c>#</c> comments.</summary>
    MySql,
    /// <summary>Oracle: <c>q'[...]'</c> and <c>nq'[...]'</c> quoting.</summary>
    Oracle,
    /// <summary>SQLite: <c>[identifiers]</c> and backtick identifiers.</summary>
    Sqlite,
    /// <summary>Snowflake: <c>$$</c> bodies, backslash escapes and <c>//</c> comments.</summary>
    Snowflake,
    /// <summary>BigQuery: backtick identifiers, <c>#</c> comments, triple-quoted and escaped strings.</summary>
    BigQuery,
    /// <summary>Neo4j: <c>//</c> comments, backslash escapes and backtick names. <c>--</c> is a relationship.</summary>
    Cypher,
}

/// <summary>
/// Translates the ETL-SQL parameter markers in native SQL — sequential <c>?</c>, one-based indexed
/// <c>?1</c>, <c>?2</c>, and the zero-based <c>@p0</c> the query compiler emits — into the numbered
/// provider parameters <c>{prefix}p0</c>, <c>{prefix}p1</c>, which connectors bind natively.
/// </summary>
/// <remarks>
/// Markers are recognized only in SQL code: text inside string literals, quoted identifiers,
/// comments and (PostgreSQL) dollar-quoted bodies is copied unchanged, and so are PostgreSQL
/// operators that contain <c>?</c> (<c>?|</c>, <c>?&amp;</c>, <c>?-</c>, <c>?#</c>, <c>@?</c>).
/// A bare <c>?</c> is always a marker: PostgreSQL's <c>jsonb ? key</c> operator cannot be told
/// apart from it, so a block that passes WITH values uses <c>jsonb_exists(doc, key)</c> instead.
/// Bare markers are numbered on their own, independent of indexed markers.
/// </remarks>
public static class ParameterUtility
{
    /// <summary>
    /// Processes the SQL text, replacing '?', '?n' (1-indexed), and '@pn' (0-indexed) with numbered
    /// parameter tokens (e.g., '@p0').
    /// </summary>
    /// <param name="sqlText">The raw SQL text to process.</param>
    /// <param name="parameterPrefix">The prefix to use for generated parameters (default is '@').</param>
    /// <param name="dialect">The native dialect whose quoting and comments are skipped.</param>
    /// <param name="parameterCount">
    /// The number of values supplied. When given, a marker past the last value is an error that
    /// names the marker, instead of a provider error about an unbound parameter.
    /// </param>
    /// <returns>The processed SQL with normalized parameter tokens.</returns>
    public static string ProcessParameters(
        string sqlText,
        string parameterPrefix = "@",
        SqlParameterDialect dialect = SqlParameterDialect.Generic,
        int? parameterCount = null,
        bool allowBareQuestionMark = true)
        => ProcessParameters(sqlText, index => $"{parameterPrefix}p{index}", dialect, parameterCount, allowBareQuestionMark);

    /// <summary>
    /// Processes the SQL text like <see cref="ProcessParameters(string, string, SqlParameterDialect, int?, bool)"/>,
    /// writing each marker with <paramref name="formatMarker"/>, which receives the zero-based value
    /// index. For a connector whose native markers are not <c>{prefix}pN</c>, such as Snowflake's <c>:1</c>.
    /// </summary>
    public static string ProcessParameters(
        string sqlText,
        Func<int, string> formatMarker,
        SqlParameterDialect dialect = SqlParameterDialect.Generic,
        int? parameterCount = null,
        bool allowBareQuestionMark = true)
    {
        ArgumentNullException.ThrowIfNull(formatMarker);
        if (string.IsNullOrWhiteSpace(sqlText)) return sqlText;

        var output = new StringBuilder(sqlText.Length + 16);
        int sequentialIndex = 0;
        int i = 0;
        while (i < sqlText.Length)
        {
            char c = sqlText[i];
            int skipped = SkipNonCode(sqlText, i, dialect);
            if (skipped > i)
            {
                output.Append(sqlText, i, skipped - i);
                i = skipped;
                continue;
            }

            if (c == '?')
            {
                if (IsQuestionMarkOperator(sqlText, i, dialect))
                {
                    output.Append(c);
                    i++;
                    continue;
                }

                int digitsEnd = i + 1;
                while (digitsEnd < sqlText.Length && char.IsAsciiDigit(sqlText[digitsEnd])) digitsEnd++;
                int index;
                string marker;
                if (digitsEnd > i + 1)
                {
                    marker = sqlText.Substring(i, digitsEnd - i);
                    if (!int.TryParse(marker.AsSpan(1), out var oneBased))
                        throw new ExecutionException(
                            $"Parameter marker {marker} is not valid: the index is too large.");
                    if (oneBased < 1)
                        throw new ExecutionException(
                            $"Parameter marker {marker} is not valid: indexed markers start at ?1.");
                    index = oneBased - 1;
                }
                else
                {
                    if (!allowBareQuestionMark)
                    {
                        output.Append(c);
                        i++;
                        continue;
                    }
                    marker = "?";
                    index = sequentialIndex++;
                }

                EnsureSupplied(marker, index, parameterCount);
                output.Append(formatMarker(index));
                i = digitsEnd;
                continue;
            }

            if (c == '@' && i + 2 < sqlText.Length && sqlText[i + 1] == 'p' && char.IsAsciiDigit(sqlText[i + 2])
                && (i == 0 || !IsIdentifierChar(sqlText[i - 1])))
            {
                int digitsEnd = i + 2;
                while (digitsEnd < sqlText.Length && char.IsAsciiDigit(sqlText[digitsEnd])) digitsEnd++;
                if (digitsEnd >= sqlText.Length || !IsIdentifierChar(sqlText[digitsEnd]))
                {
                    string marker = sqlText.Substring(i, digitsEnd - i);
                    if (!int.TryParse(marker.AsSpan(2), out var zeroBased))
                        throw new ExecutionException(
                            $"Parameter marker {marker} is not valid: the index is too large.");
                    EnsureSupplied(marker, zeroBased, parameterCount);
                    output.Append(formatMarker(zeroBased));
                    i = digitsEnd;
                    continue;
                }
            }

            output.Append(c);
            i++;
        }

        return output.ToString();
    }

    /// <summary>
    /// Rewrites named parameter markers (<c>?name</c>) in native SQL to one-based indexed markers
    /// (<c>?1</c>, <c>?2</c>, ...) matching the order of <paramref name="parameterNames"/>.
    /// </summary>
    /// <remarks>
    /// Markers are recognized only in SQL code: strings, quoted identifiers, comments and
    /// dialect-specific quoted bodies are copied unchanged. Names match case-insensitively.
    /// Unknown markers, unused WITH entries, and positional markers (<c>?n</c>, <c>@pN</c>) are
    /// errors. A bare <c>?</c> passes through on <see cref="SqlParameterDialect.Postgres"/> as the
    /// jsonb/hstore operator and is an error on every other dialect.
    /// </remarks>
    public static string ResolveNamedParameters(
        string sqlText,
        IReadOnlyList<string> parameterNames,
        SqlParameterDialect dialect = SqlParameterDialect.Generic)
    {
        ArgumentNullException.ThrowIfNull(parameterNames);
        if (parameterNames.Count == 0) return sqlText;

        var nameToIndex = new Dictionary<string, int>(parameterNames.Count, StringComparer.OrdinalIgnoreCase);
        for (int idx = 0; idx < parameterNames.Count; idx++)
        {
            if (!nameToIndex.TryAdd(parameterNames[idx], idx + 1))
                throw new ExecutionException($"Duplicate named parameter '{parameterNames[idx]}' in WITH clause.");
        }

        var used = new bool[parameterNames.Count];
        var output = new StringBuilder(sqlText.Length + 16);
        int i = 0;
        while (i < sqlText.Length)
        {
            char c = sqlText[i];
            int skipped = SkipNonCode(sqlText, i, dialect);
            if (skipped > i)
            {
                output.Append(sqlText, i, skipped - i);
                i = skipped;
                continue;
            }

            if (c == '?')
            {
                if (IsQuestionMarkOperator(sqlText, i, dialect))
                {
                    output.Append(c);
                    i++;
                    continue;
                }

                int next = i + 1;
                if (next < sqlText.Length && (char.IsLetter(sqlText[next]) || sqlText[next] == '_'))
                {
                    int end = next + 1;
                    while (end < sqlText.Length && (char.IsLetterOrDigit(sqlText[end]) || sqlText[end] == '_')) end++;
                    string name = sqlText.Substring(next, end - next);
                    if (!nameToIndex.TryGetValue(name, out int oneBasedIndex))
                        throw new ExecutionException(
                            $"Unknown named parameter '?{name}': it is not declared in WITH.");
                    used[oneBasedIndex - 1] = true;
                    output.Append('?').Append(oneBasedIndex);
                    i = end;
                    continue;
                }

                if (next < sqlText.Length && char.IsAsciiDigit(sqlText[next]))
                {
                    int end = next + 1;
                    while (end < sqlText.Length && char.IsAsciiDigit(sqlText[end])) end++;
                    string marker = sqlText.Substring(i, end - i);
                    throw new ExecutionException(
                        $"Positional parameter marker '{marker}' cannot be used with named WITH parameters. Use ?name instead.");
                }

                if (dialect == SqlParameterDialect.Postgres)
                {
                    output.Append(c);
                    i++;
                    continue;
                }

                throw new ExecutionException(
                    "Positional parameter marker '?' cannot be used with named WITH parameters. Use ?name instead.");
            }

            if (c == '@' && i + 2 < sqlText.Length && sqlText[i + 1] == 'p' && char.IsAsciiDigit(sqlText[i + 2])
                && (i == 0 || !IsIdentifierChar(sqlText[i - 1])))
            {
                int digitsEnd = i + 2;
                while (digitsEnd < sqlText.Length && char.IsAsciiDigit(sqlText[digitsEnd])) digitsEnd++;
                if (digitsEnd >= sqlText.Length || !IsIdentifierChar(sqlText[digitsEnd]))
                {
                    string marker = sqlText.Substring(i, digitsEnd - i);
                    throw new ExecutionException(
                        $"Positional parameter marker '{marker}' cannot be used with named WITH parameters. Use ?name instead.");
                }
            }

            output.Append(c);
            i++;
        }

        var unused = new List<string>();
        for (int idx = 0; idx < parameterNames.Count; idx++)
        {
            if (!used[idx]) unused.Add(parameterNames[idx]);
        }
        if (unused.Count > 0)
        {
            string list = string.Join(", ", unused.Select(n => $"'{n}'"));
            throw new ExecutionException(
                $"Named WITH parameter{(unused.Count == 1 ? "" : "s")} {list} {(unused.Count == 1 ? "is" : "are")} not used in the SQL block.");
        }

        return output.ToString();
    }

    /// <summary>
    /// Scans SQL code in <paramref name="sqlText"/> for named parameter markers (<c>?name</c>)
    /// using <paramref name="dialect"/>'s lexical rules, returning each distinct marker name found.
    /// </summary>
    public static IReadOnlyList<string> FindNamedParameterMarkers(
        string sqlText,
        SqlParameterDialect dialect = SqlParameterDialect.Generic)
    {
        if (string.IsNullOrEmpty(sqlText)) return Array.Empty<string>();
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        while (i < sqlText.Length)
        {
            int skipped = SkipNonCode(sqlText, i, dialect);
            if (skipped > i) { i = skipped; continue; }

            if (sqlText[i] == '?' && !IsQuestionMarkOperator(sqlText, i, dialect))
            {
                int next = i + 1;
                if (next < sqlText.Length && (char.IsLetter(sqlText[next]) || sqlText[next] == '_'))
                {
                    int end = next + 1;
                    while (end < sqlText.Length && (char.IsLetterOrDigit(sqlText[end]) || sqlText[end] == '_')) end++;
                    string name = sqlText.Substring(next, end - next);
                    if (seen.Add(name)) found.Add(name);
                    i = end;
                    continue;
                }
            }
            i++;
        }
        return found;
    }

    /// <summary>
    /// The scanner dialect for a connector's <c>Dialect</c> name (<c>MSSQL</c>, <c>POSTGRES</c>, ...).
    /// A connector without its own lexical rules here scans as <see cref="SqlParameterDialect.Generic"/>.
    /// </summary>
    public static SqlParameterDialect DialectOf(string? connectorDialect) => connectorDialect?.ToUpperInvariant() switch
    {
        "MSSQL" or "SQLSERVER" => SqlParameterDialect.SqlServer,
        "POSTGRES" or "POSTGRESQL" => SqlParameterDialect.Postgres,
        "MYSQL" or "MARIADB" => SqlParameterDialect.MySql,
        "ORACLE" => SqlParameterDialect.Oracle,
        "SQLITE" => SqlParameterDialect.Sqlite,
        "SNOWFLAKE" => SqlParameterDialect.Snowflake,
        "BIGQUERY" => SqlParameterDialect.BigQuery,
        "NEO4J" => SqlParameterDialect.Cypher,
        _ => SqlParameterDialect.Generic,
    };

    /// <summary>
    /// Removes the qualifier <paramref name="qualifier"/><c>.</c> (an ETL-SQL connection name, matched
    /// case-insensitively) where it starts a name in SQL code, so <c>FROM ehr.dbo.T</c> becomes
    /// <c>FROM dbo.T</c>. Text in strings, quoted identifiers and comments is unchanged, and so is a
    /// name that only ends with the qualifier (<c>schema.ehr.t</c>, <c>myehr.t</c>).
    /// </summary>
    public static string StripQualifier(string sqlText, string qualifier, SqlParameterDialect dialect = SqlParameterDialect.Generic)
    {
        if (string.IsNullOrEmpty(sqlText) || string.IsNullOrEmpty(qualifier)) return sqlText;

        var output = new StringBuilder(sqlText.Length);
        int i = 0;
        while (i < sqlText.Length)
        {
            int skipped = SkipNonCode(sqlText, i, dialect);
            if (skipped > i)
            {
                output.Append(sqlText, i, skipped - i);
                i = skipped;
                continue;
            }

            int dot = i + qualifier.Length;
            if (dot < sqlText.Length && sqlText[dot] == '.'
                && (i == 0 || (sqlText[i - 1] != '.' && !IsIdentifierChar(sqlText[i - 1])))
                && string.Compare(sqlText, i, qualifier, 0, qualifier.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                i = dot + 1;
                continue;
            }

            output.Append(sqlText[i]);
            i++;
        }

        return output.ToString();
    }

    private static void EnsureSupplied(string marker, int index, int? parameterCount)
    {
        if (parameterCount is not { } count || index < count) return;
        string which = marker == "?" ? $"bare marker number {index + 1}" : $"marker {marker}";
        throw new ExecutionException(
            $"Parameter {which} has no value: WITH supplies {count} value{(count == 1 ? "" : "s")}.");
    }

    /// <summary>
    /// When <paramref name="start"/> begins a string literal, quoted identifier, comment or
    /// dollar-quoted body, returns the index just past it; otherwise returns <paramref name="start"/>.
    /// An unterminated construct runs to the end of the text, which the database then rejects.
    /// </summary>
    public static int SkipNonCode(string s, int start, SqlParameterDialect dialect)
    {
        char c = s[start];
        char next = start + 1 < s.Length ? s[start + 1] : '\0';

        if (c == '-' && next == '-' && dialect != SqlParameterDialect.Cypher) return SkipLine(s, start + 2);
        if (c == '#' && dialect is SqlParameterDialect.MySql or SqlParameterDialect.BigQuery) return SkipLine(s, start + 1);
        if (c == '/' && next == '/' && dialect is SqlParameterDialect.Snowflake or SqlParameterDialect.Cypher) return SkipLine(s, start + 2);
        if (c == '/' && next == '*')
            return SkipBlockComment(s, start + 2, nested: dialect is SqlParameterDialect.Postgres or SqlParameterDialect.SqlServer);

        // BigQuery strings may be triple-quoted. Its r'' and b'' prefixes change nothing here: a
        // backslash keeps the next quote inside the string in a raw string too.
        if (dialect == SqlParameterDialect.BigQuery && (c is '\'' or '"')
            && next == c && start + 2 < s.Length && s[start + 2] == c)
            return SkipTripleQuoted(s, start + 3, c);

        if (c == '\'')
        {
            bool backslash = dialect is SqlParameterDialect.MySql or SqlParameterDialect.Snowflake or SqlParameterDialect.BigQuery or SqlParameterDialect.Cypher
                || (dialect == SqlParameterDialect.Postgres && start > 0 && (s[start - 1] == 'E' || s[start - 1] == 'e')
                    && (start == 1 || !IsIdentifierChar(s[start - 2])));
            return SkipQuoted(s, start + 1, '\'', backslash);
        }
        if (c == '"')
            return SkipQuoted(s, start + 1, '"', backslash: dialect is SqlParameterDialect.MySql or SqlParameterDialect.BigQuery or SqlParameterDialect.Cypher);
        if (c == '`' && dialect is SqlParameterDialect.MySql or SqlParameterDialect.Sqlite or SqlParameterDialect.BigQuery or SqlParameterDialect.Cypher)
            return SkipQuoted(s, start + 1, '`', backslash: dialect == SqlParameterDialect.BigQuery);
        if (c == '[' && dialect is SqlParameterDialect.SqlServer or SqlParameterDialect.Sqlite)
        {
            // ']]' inside brackets is an escaped ']'.
            int close = s.IndexOf(']', start + 1);
            while (close >= 0 && close + 1 < s.Length && s[close + 1] == ']')
                close = s.IndexOf(']', close + 2);
            return close < 0 ? s.Length : close + 1;
        }

        if (dialect == SqlParameterDialect.Oracle && (start == 0 || !IsIdentifierChar(s[start - 1])))
        {
            // q'[...]', or nq'[...]' for national characters.
            int q = c is 'n' or 'N' ? start + 1 : start;
            if (q + 2 < s.Length && s[q] is 'q' or 'Q' && s[q + 1] == '\'') return SkipOracleQuote(s, q + 2);
        }

        if (dialect == SqlParameterDialect.Postgres && c == '$')
            return SkipDollarQuote(s, start);

        // Snowflake's $$...$$ body has no tag; $1 is a column reference.
        if (dialect == SqlParameterDialect.Snowflake && c == '$' && next == '$')
        {
            int end = s.IndexOf("$$", start + 2, StringComparison.Ordinal);
            return end < 0 ? s.Length : end + 2;
        }

        return start;
    }

    private static int SkipTripleQuoted(string s, int from, char quote)
    {
        int i = from;
        while (i < s.Length)
        {
            if (s[i] == '\\') { i += 2; continue; }
            if (s[i] == quote && i + 2 < s.Length && s[i + 1] == quote && s[i + 2] == quote) return i + 3;
            i++;
        }
        return s.Length;
    }

    private static int SkipLine(string s, int from)
    {
        int end = s.IndexOf('\n', from);
        return end < 0 ? s.Length : end + 1;
    }

    private static int SkipBlockComment(string s, int from, bool nested)
    {
        int depth = 1;
        int i = from;
        while (i < s.Length)
        {
            if (s[i] == '*' && i + 1 < s.Length && s[i + 1] == '/')
            {
                i += 2;
                if (--depth == 0) return i;
                continue;
            }
            if (nested && s[i] == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                depth++;
                i += 2;
                continue;
            }
            i++;
        }
        return s.Length;
    }

    private static int SkipQuoted(string s, int from, char quote, bool backslash)
    {
        int i = from;
        while (i < s.Length)
        {
            char c = s[i];
            if (backslash && c == '\\') { i += 2; continue; }
            if (c == quote)
            {
                if (i + 1 < s.Length && s[i + 1] == quote) { i += 2; continue; }
                return i + 1;
            }
            i++;
        }
        return s.Length;
    }

    private static int SkipOracleQuote(string s, int delimiterIndex)
    {
        int end = OracleQuoteEnd(s, delimiterIndex);
        return end < 0 ? s.Length : end + 2;
    }

    /// <summary>The index of the closing delimiter, or -1 when the string does not end.</summary>
    private static int OracleQuoteEnd(string s, int delimiterIndex)
    {
        char open = s[delimiterIndex];
        char close = open switch { '[' => ']', '(' => ')', '{' => '}', '<' => '>', _ => open };
        return s.IndexOf(close + "'", delimiterIndex + 1, StringComparison.Ordinal);
    }

    /// <summary>
    /// Writes Oracle's <c>q'[it's]'</c> as <c>'it''s'</c> and <c>nq'[it's]'</c> as <c>N'it''s'</c>, which mean the
    /// same. A string that does not end stays as it is, so the database rejects it.
    /// </summary>
    public static string OrdinaryOracleQuotes(string sql)
    {
        var output = new StringBuilder(sql.Length);
        for (int i = 0; i < sql.Length;)
        {
            int next = Math.Max(i + 1, SkipNonCode(sql, i, SqlParameterDialect.Oracle));
            // Only an alternative quote starts with a letter.
            if (next > i + 1 && char.IsAsciiLetter(sql[i]))
            {
                bool national = sql[i] is 'n' or 'N';
                int delimiter = i + (national ? 3 : 2);
                int end = OracleQuoteEnd(sql, delimiter);
                if (end >= 0)
                {
                    output.Append(national ? "N'" : "'").Append(sql[(delimiter + 1)..end].Replace("'", "''")).Append('\'');
                    i = next;
                    continue;
                }
            }
            output.Append(sql, i, next - i);
            i = next;
        }
        return output.ToString();
    }

    private static int SkipDollarQuote(string s, int start)
    {
        // $tag$ ... $tag$, where the tag is empty or an identifier that does not start with a digit
        // ($1 is PostgreSQL's own positional parameter, not a quote).
        int i = start + 1;
        if (i < s.Length && char.IsAsciiDigit(s[i])) return start;
        while (i < s.Length && IsIdentifierChar(s[i]) && s[i] != '$') i++;
        if (i >= s.Length || s[i] != '$') return start;
        if (start > 0 && IsIdentifierChar(s[start - 1])) return start;
        string tag = s.Substring(start, i - start + 1);
        int end = s.IndexOf(tag, i + 1, StringComparison.Ordinal);
        return end < 0 ? s.Length : end + tag.Length;
    }

    private static bool IsQuestionMarkOperator(string s, int index, SqlParameterDialect dialect)
    {
        if (dialect != SqlParameterDialect.Postgres) return false;
        char previous = index > 0 ? s[index - 1] : '\0';
        char next = index + 1 < s.Length ? s[index + 1] : '\0';
        // @? (jsonpath exists), ?| ?& (jsonb any/all keys), ?- ?-| ?# ?|| (geometric).
        return previous == '@' || next is '|' or '&' or '-' or '#';
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';
}
