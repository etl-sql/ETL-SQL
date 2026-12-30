using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.Core
{
    /// <summary>
    /// No clause may disappear when a statement is serialized back to SQL.
    ///
    /// <para>The round-trip tests that existed were written per feature, by whoever added the
    /// feature — so a clause added later had none. That is how <c>ON FAILURE</c> came to be dropped
    /// entirely by <c>ToSql()</c>: the statement still parsed, and the resulting script routed its
    /// quarantined rows nowhere. Silent behaviour loss, found by reading the code
    /// rather than by any test.</para>
    ///
    /// <para>Rather than compare ASTs — which differ in source positions and would need a bespoke
    /// comparer per node — this asserts the weaker but broadly applicable property that every
    /// keyword in the input survives serialization. A dropped clause always loses its keyword.</para>
    /// </summary>
    public class AstRoundTripPropertyTests
    {
        /// <summary>
        /// Keywords the serializer may legitimately not reproduce, because it normalizes the form
        /// rather than dropping meaning. Each entry is a decision, so keep this list short and say
        /// why — an entry added to silence a failure would hide exactly what the test is for.
        /// </summary>
        private static readonly HashSet<string> NormalizedAway = new(StringComparer.OrdinalIgnoreCase)
        {
            "AS",     // optional before an alias; the alias itself still has to survive
            "INNER",  // INNER JOIN normalizes to JOIN
            "OUTER",  // LEFT OUTER JOIN normalizes to LEFT JOIN
            "ROWS",   // OFFSET n ROWS / FETCH ... ROWS ONLY spelling
        };

        public static TheoryData<string, string> Statements() => new()
        {
            { "select-full", "SELECT DISTINCT TOP (5) a, b FROM t WHERE a > 1 GROUP BY a HAVING COUNT(*) > 2 ORDER BY a DESC LIMIT 10 OFFSET 2 ROWS;" },
            { "select-into", "SELECT a, b INTO dest FROM src;" },
            { "select-join", "SELECT t.a, u.b FROM t INNER JOIN u ON t.id = u.id LEFT JOIN v ON v.id = t.id;" },
            { "select-window", "SELECT a, ROW_NUMBER() OVER (PARTITION BY a ORDER BY b) AS rn FROM t;" },
            { "select-qualify", "SELECT a, ROW_NUMBER() OVER (PARTITION BY a ORDER BY b) AS rn FROM t QUALIFY rn <= 1;" },
            { "select-cte", "WITH c AS (SELECT a FROM t) SELECT a FROM c;" },
            { "select-sample", "SELECT a FROM t USING SAMPLE 10 PERCENT REPEATABLE (7);" },
            { "select-on-failure", "load: SELECT a INTO dest FROM src ON FAILURE QUARANTINE TO q WITH (RETENTION = '30 DAYS', HANDLING = SCRIPT) ON FAILURE WARN TO w ON FAILURE THROW;" },
            { "insert-values", "INSERT INTO t (a, b) VALUES (1, 2), (3, 4);" },
            { "insert-select", "INSERT INTO t (a) SELECT a FROM src WHERE a > 0;" },
            { "update", "UPDATE t SET a = 1 FROM src WHERE t.id = src.id;" },
            { "delete", "DELETE FROM t WHERE a = 1;" },
            { "truncate", "TRUNCATE TABLE t;" },
            { "drop-if-exists", "DROP TABLE IF EXISTS t;" },
            { "create-index", "CREATE INDEX ix_a ON t (a);" },
            { "replay-quarantine", "REPLAY QUARANTINE q;" },
            // File statements: FO02 made their WITH keys strict, which exposed a serializer that
            // wrote PASSWORD/KEYFILE/PGP_KEY inside WITH and dropped AT and IF EXISTS.
            { "copy-file", "COPY FILE 'a' TO DIRECTORY 'b' WITH (OVERWRITE = OFF, DATE_SUFFIX = 'yyyyMMdd', SUFFIX_SEPARATOR = '-') AT ftp;" },
            { "encrypt-password", "ENCRYPT FILE 'a' TO 'b' PASSWORD 'p' WITH (OVERWRITE = OFF);" },
            { "encrypt-pgp", "ENCRYPT FILE 'a' TO 'b' PGP_KEY 'k.asc';" },
            { "encrypt-delete-source", "ENCRYPT FILE 'a' TO 'b' PASSWORD 'p' WITH (OVERWRITE = OFF, DELETE_SOURCE = ON);" },
            { "compress-delete-source", "COMPRESS FILE 'a' TO 'b.zip' WITH (DELETE_SOURCE = ON);" },
            { "encrypt-pgp-options", "ENCRYPT FILE 'a' TO 'b' PGP_KEY 'pub.asc' SIGNING_KEY 'me.asc' WITH (PGP_CIPHER = 'AES128', PGP_HASH = 'SHA384', PGP_COMPRESSION = 'ZIP', PGP_ARMOR = OFF, PGP_ALLOW_LEGACY = OFF);" },
            { "decrypt-pgp-integrity", "DECRYPT FILE 'a' TO 'b' PGP_KEY 'priv.asc' PASSWORD 'p' WITH (PGP_REQUIRE_INTEGRITY = ON);" },
            { "sign-pgp-options", "SIGN FILE 'a' PGP_KEY 'priv.asc' WITH (PGP_HASH = 'SHA256', PGP_ARMOR = OFF);" },
            { "decrypt-keyfile", "DECRYPT FILE 'a' TO 'b' KEYFILE 'id_rsa' PASSWORD 'p';" },
            { "encrypt-sign", "ENCRYPT FILE 'a' TO 'b' PGP_KEY 'them.asc' SIGNING_KEY 'us.asc' SIGNING_PASSWORD 'p';" },
            { "decrypt-verify", "DECRYPT FILE 'a' TO 'b' PGP_KEY 'us.asc' PASSWORD 'p' VERIFY_KEY 'them.asc' AT sftp;" },
            { "delete-file-if-exists", "DELETE FILE IF EXISTS 'a' AT ftp;" },
            { "encrypt-directory", "ENCRYPT DIRECTORY 'a' TO 'b' PASSWORD 'p' WITH (OVERWRITE = ON);" },
            { "delete-directory-contents", "DELETE DIRECTORY_CONTENTS 'a' WITH (RECURSIVE = ON);" },
            { "delete-directory-if-exists", "DELETE DIRECTORY IF EXISTS 'a' AT ftp;" },
            { "convert-encoding", "CONVERT FILE ENCODING 'a' TO 'b' WITH (FROM_ENCODING = 'UTF8', TO_ENCODING = 'ANSI', OVERWRITE = ON);" },
            { "send-file", "SEND FILE 'a' TO 'b' AT ftp WITH (OVERWRITE = OFF);" },
            { "split-file", "SPLIT FILE 'a' TO 'b' WITH (LIMIT_TYPE = 'ROWS', LIMIT_VALUE = 2, PREFIX = 'p_', OVERWRITE = ON);" },
            { "merge-files", "MERGE FILES 'a*' TO 'b' WITH (HEADER = ON, OVERWRITE = ON);" },
            { "sync-directory", "SYNC DIRECTORY 'a' TO 'b' WITH (DELETE_EXTRA = ON, OVERWRITE = ON, RECURSIVE = OFF);" },
        };

        [Theory]
        [InlineData("COPY FILE 'a.csv' TO 'b.csv'", "OVERWRITE")]
        [InlineData("COPY DIRECTORY 'a' TO 'b'", "OVERWRITE")]
        [InlineData("DELETE DIRECTORY IF EXISTS 'a'", "RECURSIVE")]
        [InlineData("CREATE DIRECTORY 'a'", "OVERWRITE")]
        public void FileClausesPreserveExplicitFalseAndConnection(string operation, string option)
        {
            var canonical = $"{operation} WITH({option}=OFF) AT remoteStore;";
            var input = operation.StartsWith("DELETE") ? "SET WHAT_IF ON; " : "";
            var expected = SerializeScript(input + canonical);
            Assert.Empty(Parse(input + canonical).Diagnostics);
            Assert.Empty(Parse(expected).Diagnostics);
            Assert.Contains(operation, expected);
            Assert.Contains("AT remoteStore", expected);
            Assert.Matches(option + @"\s*=\s*(OFF|FALSE)", expected);
            if (!operation.StartsWith("CREATE"))
            {
                var alternate = $"{input}{operation} AT remoteStore WITH({option}=OFF);";
                Assert.Empty(Parse(alternate).Diagnostics);
                Assert.Equal(expected, SerializeScript(alternate));
            }
        }

        [Theory]
        [MemberData(nameof(Statements))]
        public void SerializingAStatement_KeepsEveryKeyword(string name, string sql)
        {
            // The whole script, not one statement: a section label ("load:") parses as its own
            // statement ahead of the one under test, and a quarantining statement needs one.
            var serialized = SerializeScript(sql);

            var missing = KeywordCounts(sql)
                .Where(entry => !NormalizedAway.Contains(entry.Key))
                .Where(entry => KeywordCounts(serialized).GetValueOrDefault(entry.Key) < entry.Value)
                .Select(entry => entry.Key)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();

            Assert.True(missing.Count == 0,
                $"{name}: ToSql() dropped {string.Join(", ", missing)}.\n"
                + $"  in:  {sql}\n  out: {serialized}\n"
                + "A clause the serializer drops is silent behaviour loss: the script still parses "
                + "and does something different.");
        }

        [Theory]
        [MemberData(nameof(Statements))]
        public void SerializedSqlReparses(string name, string sql)
        {
            var serialized = SerializeScript(sql);

            // Parse reports syntax errors as diagnostics rather than throwing, so check both.
            Assert.True(Parse(sql).Diagnostics.Count == 0, $"{name}: the test input itself does not parse: {sql}");
            Script? reparsed = null;
            var exception = Record.Exception(() => reparsed = Parse(serialized));
            var errors = reparsed?.Diagnostics.Select(d => d.Message).ToList() ?? new List<string>();

            Assert.True(exception == null && errors.Count == 0,
                $"{name}: ToSql() output did not reparse.\n  out: {serialized}\n{exception}{string.Join("\n", errors)}");
        }

        /// <summary>
        /// Keyword occurrences, by uppercase text. Identifiers and literals are excluded — the
        /// lexer classifies keywords with their own token types, so anything left with an
        /// alphabetic value is one.
        /// </summary>
        private static Dictionary<string, int> KeywordCounts(string sql)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in new Lexer(sql).Tokenize())
            {
                if (token.Type is TokenType.IDENTIFIER or TokenType.STRING_LITERAL
                    or TokenType.NUMBER or TokenType.EOF) continue;
                if (string.IsNullOrEmpty(token.Value) || !char.IsLetter(token.Value[0])) continue;
                counts[token.Value] = counts.GetValueOrDefault(token.Value) + 1;
            }
            return counts;
        }

        /// <summary>
        /// Every statement serialized and rejoined, which is what a tool rewriting a script would
        /// produce. Statements whose ToSql is deliberately a summary rather than source -- blocks
        /// and TRY/CATCH render as "BEGIN ... END" -- are therefore not covered here; that is a
        /// real limit of ToSql worth knowing before using it to rewrite anything.
        /// </summary>
        private static string SerializeScript(string sql) =>
            string.Join(" ", Parse(sql).Statements.Select(statement => statement.ToSql()));

        private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();
    }
}
