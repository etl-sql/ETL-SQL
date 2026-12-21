using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace ETL_SQL.Tests.Docs
{
    /// <summary>
    /// Lints all user-facing documentation for removed or never-valid ETL-SQL syntax patterns.
    ///
    /// This complements <see cref="CookbookVerificationTests"/> (which parses whole runnable recipes):
    /// the reference/guide/help docs are full of intentional fragments and function signatures that
    /// can't be parsed standalone, so a "must parse" check is the wrong tool there. Instead this scans
    /// for the *presence* of specific known-bad constructs — the exact forms the cookbook audit found
    /// shipped in the docs (e.g. CREATE PAGE ... WITH PARAMETERS, EXEC @sql ON conn). Pattern matching
    /// catches them anywhere, including inside fragments and blockquoted code, with near-zero false
    /// positives.
    ///
    /// To extend: when a syntax is removed or corrected, add a <see cref="Rule"/> here so no doc can
    /// reintroduce it. Strategy/ docs are excluded because they intentionally discuss old syntax in
    /// upgrade/migration context.
    /// </summary>
    public class DocForbiddenSyntaxTests
    {
        private static readonly string RepoRoot =
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        private sealed record Rule(string Name, Regex Pattern, string Why, string Fix);

        private static readonly Rule[] Rules =
        {
            new("encrypt-password-overwrite",
                new Regex(@"PASSWORD\s*\([^)]*\bOVERWRITE\b", RegexOptions.IgnoreCase),
                "ENCRYPT/DECRYPT FILE: OVERWRITE cannot live inside PASSWORD(...).",
                "PASSWORD('secret') WITH(OVERWRITE=ON)"),

            new("exec-var-on-conn",
                new Regex(@"\bEXEC(?:UTE)?\s+@\w+\s+ON\b", RegexOptions.IgnoreCase),
                "Dynamic SQL against a connection has no 'ON' form (ParseExecute only accepts AT).",
                "EXEC (@sql) AT conn"),

            new("create-page-with-parameters",
                new Regex(@"\)\s*WITH\s+PARAMETERS\b", RegexOptions.IgnoreCase),
                "CREATE PAGE no longer takes a trailing WITH PARAMETERS clause.",
                "DECLARE @x <TYPE> INPUT = <default> at the top of the script"),

            new("declare-as-type",
                new Regex(@"\bDECLARE\s+@\w+\s+AS\s+[A-Za-z]", RegexOptions.IgnoreCase),
                "DECLARE does not take 'AS' before the type.",
                "DECLARE @x <TYPE> [INPUT] = <value>"),

            new("retired-row-show",
                new Regex(@"\bSHOW\s+(?:PROFILE|PROFILING|JOBS?|HOST\s+METRICS|PUBLISHED\s+BUNDLES|BUNDLES?|CONNECTIONS?|TABLES|VIEWS?|COLUMNS|SCHEMA|VARIABLES|SCRIPT\s+TAGS|TAGS?|LINEAGE|PROTECTED\s+DATA|DATA\s+QUALITY|VERSION|SAFE\s+ZONES|SESSIONS|LOCKS|USERS?|REPORTS?|RECENT\s+REPORTS|FAVORITES|SHARE\s+LINKS|EMBED\s+TOKENS|SAVED\s+VIEWS|ALERTS|CATALOG\s+SEARCH|EFFECTIVE\s+PERMISSIONS|PORTAL|ACTIVE\s+SESSIONS|DATASETS|SUBSCRIPTIONS)\b"),
                "Row-returning SHOW commands are retired.",
                "SELECT ... FROM [connection.]eng.<table-or-function>"),

            // GitHub #197: ETL-SQL parses COPY only as COPY FILE / COPY DIRECTORY. A database's own
            // COPY INTO, run inside EXECUTE, is still fine to mention; these are the ETL-SQL forms.
            new("etl-copy-into",
                new Regex(@"\bCOPY\s+INTO\b[^`\n]*\bAPPEND\b|\bCOPY\s+INTO\s+[\w.\[\]]+\s+FROM\s+#|`INSERT\s+INTO`\s+(?:and|or)\s+`COPY\s+INTO|`COPY\s+INTO`\s+(?:and|or)\s+`INSERT\s+INTO`", RegexOptions.IgnoreCase),
                "ETL-SQL has no COPY INTO statement (#197).",
                "TRUNCATE TABLE <target>; INSERT INTO <target> SELECT ... (or a native COPY INTO inside EXECUTE)"),

            // GitHub #177: there is no sort spill threshold, and the spill format is an administrator
            // setting (Security:SpillFormat), not a SET option.
            new("nonexistent-spill-setting",
                new Regex(@"\bSORT_SPILL_THRESHOLD\b|\bSortSpillThreshold\b|\bSET\s+SPILL_FORMAT\b", RegexOptions.IgnoreCase),
                "SORT_SPILL_THRESHOLD and SET SPILL_FORMAT do not exist (#177).",
                "SET EXTERNAL_SORT_CHUNK_SIZE = n; spill format via Security:SpillFormat (Arrow|Json) in appsettings.json"),
        };

        [Fact]
        public void Documentation_DoesNotUseRemovedOrInvalidSyntax()
        {
            var findings = new List<string>();

            foreach (var path in DocFiles())
            {
                string text;
                try { text = File.ReadAllText(path).Replace("\r\n", "\n"); } catch { continue; }
                var rel = Path.GetRelativePath(RepoRoot, path).Replace('\\', '/');

                foreach (var rule in Rules)
                {
                    foreach (Match m in rule.Pattern.Matches(text))
                    {
                        var line = text.Take(m.Index).Count(c => c == '\n') + 1;
                        var snippet = m.Value.Replace('\n', ' ').Trim();
                        findings.Add($"  {rel}:{line} [{rule.Name}] \"{snippet}\"  =>  use: {rule.Fix}");
                    }
                }
            }

            Assert.True(findings.Count == 0,
                $"Documentation uses removed/invalid ETL-SQL syntax ({findings.Count} occurrence(s)):\n" +
                string.Join("\n", findings) +
                "\n\nRule reasons:\n" +
                string.Join("\n", Rules.Select(r => $"  [{r.Name}] {r.Why}")));
        }

        private static IEnumerable<string> DocFiles()
        {
            var docs = Path.Combine(RepoRoot, "docs");
            var roadmaps = Path.Combine(docs, "architecture", "roadmaps") + Path.DirectorySeparatorChar;
            var decisions = Path.Combine(docs, "architecture", "decisions") + Path.DirectorySeparatorChar;
            var releases = Path.Combine(docs, "releases") + Path.DirectorySeparatorChar;

            var files = new List<string>();
            if (Directory.Exists(docs))
                files.AddRange(Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories)
                    .Where(f => !f.StartsWith(roadmaps, StringComparison.OrdinalIgnoreCase))
                    .Where(f => !f.StartsWith(decisions, StringComparison.OrdinalIgnoreCase))
                    .Where(f => !f.StartsWith(releases, StringComparison.OrdinalIgnoreCase))
                    .Where(f => !Path.GetFileName(f).Equals("migration-guide.md", StringComparison.OrdinalIgnoreCase)));

            var samples = Path.Combine(RepoRoot, "samples");
            if (Directory.Exists(samples))
                files.AddRange(Directory.GetFiles(samples, "*.*", SearchOption.AllDirectories)
                    .Where(f => f.EndsWith(".etlsql", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".rptsql", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".md", StringComparison.OrdinalIgnoreCase)));
            return files.Distinct().OrderBy(f => f, StringComparer.Ordinal);
        }
    }
}
