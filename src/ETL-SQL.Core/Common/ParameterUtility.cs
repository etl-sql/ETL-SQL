using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ETL_SQL.Core.Common;

/// <summary>
/// Utility for processing SQL parameters, supporting standard '?' and indexed '?n' placeholders.
/// </summary>
public static partial class ParameterUtility
{
    private const string Trivia = """(?<trivia>--[^\r\n]*|/\*(?>[^*/]+|\*(?!/)|/(?!\*)|(?<depth>/\*)|(?<-depth>\*/))*(?(depth)(?!))\*/)""";
    private const string QuotedSql = """(?<quoted>'(?:''|[^'])*'|"(?:""|[^"])*")""";
    private const string Markers = """(?<marker>\?(?<index>[0-9]+)?|(?<![\w@$])@p(?<pindex>[0-9]+)(?![\w$]))""";

    [GeneratedRegex(Trivia + "|" + QuotedSql + """|\[(?:\]\]|[^\]])*\]|`(?:``|[^`])*`|""" + Markers,
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ParameterRegex();

    // PostgreSQL uses brackets for subscripts and can quote SQL text with dollar tags or E strings.
    [GeneratedRegex(Trivia + """|(?<quoted>(?<![\w$])\$(?<tag>[\p{L}_][\p{L}\p{N}_]*|)\$[\s\S]*?\$\k<tag>\$|(?<![\w$])[Ee]'(?:\\[\s\S]|''|[^'\\])*')|""" +
        QuotedSql + """|@\?|\?[|&]|\b(?i:operator)\s*\([^()]+\)|""" + Markers +
        """|(?<word>[\w$]+)|[^\s]""", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PostgresParameterRegex();

    /// <summary>
    /// Processes the SQL text, replacing '?', '?n' (1-indexed), and '@pn' (0-indexed) with numbered parameter tokens (e.g., '@p0').
    /// </summary>
    /// <param name="sqlText">The raw SQL text to process.</param>
    /// <param name="parameterPrefix">The prefix to use for generated parameters (default is '@').</param>
    /// <returns>The processed SQL with normalized parameter tokens.</returns>
    public static string ProcessParameters(string sqlText, string parameterPrefix = "@") =>
        ProcessParameters(sqlText, parameterPrefix, parameterCount: null, postgresSyntax: false);

    /// <summary>Processes markers and validates their indices against the supplied arguments.</summary>
    public static string ProcessParameters(string sqlText, int parameterCount, bool postgresSyntax = false) =>
        ProcessParameters(sqlText, "@", parameterCount, postgresSyntax);

    private static string ProcessParameters(string sqlText, string parameterPrefix, int? parameterCount, bool postgresSyntax)
    {
        if (string.IsNullOrWhiteSpace(sqlText)) return sqlText;

        int sequentialIndex = 0;
        bool afterOperand = false;
        var pattern = postgresSyntax ? PostgresParameterRegex() : ParameterRegex();
        return pattern.Replace(sqlText, match =>
        {
            if (!match.Groups["marker"].Success)
            {
                if (postgresSyntax && !match.Groups["trivia"].Success)
                    afterOperand = EndsPostgresOperand(match);
                return match.Value;
            }

            // The JSON existence operator is a bare '?' following an operand.
            // Placeholders following it begin a new operand, as in "data ? ?".
            if (postgresSyntax && match.Length == 1 && afterOperand && StartsPostgresOperand(match.NextMatch()))
            {
                afterOperand = false;
                return match.Value;
            }

            afterOperand = true;
            var indexed = match.Groups["index"];
            var named = match.Groups["pindex"];
            int index = indexed.Success ? ParseIndex(indexed, oneBased: true)
                : named.Success ? ParseIndex(named, oneBased: false)
                : sequentialIndex++;
            if (index >= parameterCount)
                throw new ArgumentException($"Parameter marker '{match.Value}' has no matching WITH argument.");

            return $"{parameterPrefix}p{index}";
        });
    }

    private static int ParseIndex(Group digits, bool oneBased)
    {
        if (!int.TryParse(digits.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            throw new ArgumentException("Parameter index is outside the supported integer range.");
        if (oneBased && index == 0)
            throw new ArgumentException("Parameter index must be greater than 0.");
        return oneBased ? index - 1 : index;
    }

    private static bool EndsPostgresOperand(Match token)
    {
        if (token.Groups["quoted"].Success || token.Value is ")" or "]")
            return true;
        return token.Groups["word"].Success && token.Value.ToUpperInvariant() is not
            ("SELECT" or "DISTINCT" or "ALL" or "WHERE" or "HAVING" or "ON" or "BY" or "AND" or "OR"
            or "NOT" or "BETWEEN" or "WHEN" or "THEN" or "ELSE" or "AS" or "LIMIT" or "OFFSET"
            or "FIRST" or "NEXT" or "RETURNING" or "USING" or "ILIKE" or "LIKE" or "SIMILAR"
            or "TO" or "FROM" or "AT" or "ZONE" or "ESCAPE" or "IS" or "VALUES" or "FOR"
            or "GROUP" or "ORDER" or "FETCH" or "UNION" or "EXCEPT" or "INTERSECT");
    }

    private static bool StartsPostgresOperand(Match next)
    {
        while (next.Success && next.Groups["trivia"].Success)
            next = next.NextMatch();
        return next.Success && (next.Value == "(" || next.Groups["marker"].Success ||
            (next.Value is not (")" or "]") && EndsPostgresOperand(next)));
    }
}
