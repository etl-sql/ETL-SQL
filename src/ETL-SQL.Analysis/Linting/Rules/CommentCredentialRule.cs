using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Analysis.Linting.Rules;

/// <summary>
/// Warns when a SQL comment (<c>--</c> or <c>/* */</c>) contains credential-shaped text.
/// Comments are never sealed or scrubbed on save or first run (PV05), so a credential pasted
/// into a comment stays plaintext on disk unless the author removes it.
/// </summary>
public sealed partial class CommentCredentialRule : ILintRule
{
    public const string DiagnosticCode = "SEC-COMMENT-CREDENTIAL";

    public string Name => "CommentCredential";
    public string Description => "Warns when SQL comments contain credential-shaped plaintext values.";

    [GeneratedRegex(@"\bUSE\s+PASSWORD\s*(?:=\s*)?(['""])(?<val>.*?)\1", RegexOptions.IgnoreCase | RegexOptions.Singleline, 1000)]
    private static partial Regex UsePasswordLiteralRegex();

    [GeneratedRegex(@"\bDECLARE\s+@\w+(?<words>(?:\s+\w+(?:\s*\([^)]*\))?)*?)\s*=\s*(?<lit>'(?:[^']|'')*'|""(?:[^""]|"""")*"")", RegexOptions.IgnoreCase | RegexOptions.Multiline, 1000)]
    private static partial Regex ProtectedDeclareRegex();

    [GeneratedRegex(@"[a-z][a-z0-9+.\-]*://[^/@\s'""]+:(?<val>[^/@\s'""]+)@", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex UrlPasswordRegex();

    [GeneratedRegex(@"\b(?<key>[A-Z_][A-Z0-9_]*)\s*=\s*(?:(?<q>['""])(?<qval>.*?)\k<q>|(?<uval>[^;\s,'""\)\*]+))", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CredentialAssignmentRegex();

    private static readonly string[] ProtectedDeclareWords = ["ENCRYPTED", "SECRET", "SENSITIVE", "PASSWORD"];

    private static readonly HashSet<string> SafePlaceholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "...",
        "placeholder",
        "redacted",
        "none",
        "null",
        "prompt",
        "change_me",
        "changeme",
        "your_password",
        "your-password",
        "your_api_key",
        "your-api-key",
        "your_secret",
        "your-secret",
        "your_token",
        "your-token",
        "your_passphrase",
        "your-passphrase",
        "xxxx",
        "xxxxx",
        "xxxxxx"
    };

    public Task<IEnumerable<LintResult>> AnalyzeAsync(Script script, ILintContext context)
    {
        var source = script.SourceText;
        if (string.IsNullOrEmpty(source))
            return Task.FromResult<IEnumerable<LintResult>>(Array.Empty<LintResult>());

        var results = new List<LintResult>();
        foreach (var comment in ExtractComments(source))
        {
            InspectComment(comment, results);
        }

        return Task.FromResult<IEnumerable<LintResult>>(results);
    }

    private readonly record struct CommentSpan(string Text, int StartLine, int StartColumn);

    private static List<CommentSpan> ExtractComments(string source)
    {
        var comments = new List<CommentSpan>();
        int i = 0;
        int line = 1;
        int col = 1;

        while (i < source.Length)
        {
            char c = source[i];

            if (c == '\'' || c == '"')
            {
                char quote = c;
                Advance(source, ref i, ref line, ref col);
                while (i < source.Length)
                {
                    if (source[i] == quote)
                    {
                        Advance(source, ref i, ref line, ref col);
                        if (i < source.Length && source[i] == quote)
                        {
                            Advance(source, ref i, ref line, ref col);
                            continue;
                        }
                        break;
                    }
                    Advance(source, ref i, ref line, ref col);
                }
                continue;
            }

            if (c == '-' && i + 1 < source.Length && source[i + 1] == '-')
            {
                int startIdx = i;
                int startLine = line;
                int startCol = col;
                while (i < source.Length && source[i] != '\n')
                    Advance(source, ref i, ref line, ref col);
                comments.Add(new CommentSpan(source[startIdx..i], startLine, startCol));
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                int startIdx = i;
                int startLine = line;
                int startCol = col;
                Advance(source, ref i, ref line, ref col);
                Advance(source, ref i, ref line, ref col);
                while (i < source.Length && !(source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/'))
                    Advance(source, ref i, ref line, ref col);
                if (i + 1 < source.Length)
                {
                    Advance(source, ref i, ref line, ref col);
                    Advance(source, ref i, ref line, ref col);
                }
                comments.Add(new CommentSpan(source[startIdx..i], startLine, startCol));
                continue;
            }

            Advance(source, ref i, ref line, ref col);
        }

        return comments;
    }

    private static void Advance(string source, ref int i, ref int line, ref int col)
    {
        if (source[i] == '\n')
        {
            line++;
            col = 1;
        }
        else
        {
            col++;
        }
        i++;
    }

    private void InspectComment(CommentSpan comment, List<LintResult> results)
    {
        var text = comment.Text;
        var claimed = new List<(int Start, int End)>();

        void Report(int matchIndex, int matchLength, string label)
        {
            if (claimed.Any(r => matchIndex < r.End && matchIndex + matchLength > r.Start))
                return;
            claimed.Add((matchIndex, matchIndex + matchLength));

            var (line, col) = OffsetToLineColumn(text, comment.StartLine, comment.StartColumn, matchIndex);
            results.Add(new LintResult
            {
                RuleName = Name,
                Code = DiagnosticCode,
                Severity = LintSeverity.Warning,
                LineNumber = line,
                ColumnNumber = col,
                Message = $"Comment contains credential-shaped plaintext ({label}). Comments are not sealed or scrubbed on save; remove secrets from comments."
            });
        }

        foreach (Match m in UsePasswordLiteralRegex().Matches(text))
        {
            var val = m.Groups["val"].Value;
            if (!IsSafeOrPlaceholder(val))
                Report(m.Index, m.Length, "USE PASSWORD literal");
        }

        foreach (Match m in ProtectedDeclareRegex().Matches(text))
        {
            if (!IsProtectedDeclare(m.Groups["words"].Value))
                continue;
            var lit = m.Groups["lit"].Value;
            var q = lit[0].ToString();
            var val = lit[1..^1].Replace(q + q, q, StringComparison.Ordinal);
            if (!IsSafeOrPlaceholder(val))
                Report(m.Index, m.Length, "protected DECLARE literal");
        }

        foreach (Match m in UrlPasswordRegex().Matches(text))
        {
            var val = m.Groups["val"].Value;
            if (!IsSafeOrPlaceholder(val))
                Report(m.Index, m.Length, "URL password");
        }

        foreach (Match m in CredentialAssignmentRegex().Matches(text))
        {
            var key = m.Groups["key"].Value;
            if (!SecretResolvableFields.IsCredential(key))
                continue;
            var val = m.Groups["qval"].Success ? m.Groups["qval"].Value : m.Groups["uval"].Value;
            if (!IsSafeOrPlaceholder(val))
                Report(m.Index, m.Length, key.ToUpperInvariant());
        }
    }

    private static bool IsProtectedDeclare(string words)
    {
        foreach (var raw in words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var paren = raw.IndexOf('(');
            var word = paren >= 0 ? raw[..paren] : raw;
            if (ProtectedDeclareWords.Contains(word, StringComparer.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsSafeOrPlaceholder(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return true;
        if (CryptoUtils.IsEncrypted(trimmed)) return true;
        if (trimmed.StartsWith("SECRET:", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.StartsWith("SHARED:", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.Contains("${", StringComparison.Ordinal)) return true;
        if (trimmed.StartsWith('<') && trimmed.EndsWith('>') && trimmed.Length >= 3) return true;
        if (SafePlaceholders.Contains(trimmed)) return true;
        if (trimmed.All(c => c == '*' || c == '.' || c == '•')) return true;
        return false;
    }

    private static (int Line, int Column) OffsetToLineColumn(string text, int startLine, int startCol, int offset)
    {
        int line = startLine;
        int col = startCol;
        for (int i = 0; i < offset && i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                col = 1;
            }
            else
            {
                col++;
            }
        }
        return (line, col);
    }
}
