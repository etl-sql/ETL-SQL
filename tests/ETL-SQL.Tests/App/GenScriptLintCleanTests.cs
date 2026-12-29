using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.App
{
    /// <summary>
    /// GitHub #183 (FND-015b): a script generated from a valid spec raises no warnings from the
    /// linter <c>run</c> applies to it, and its templates use documented FLATFILE syntax. The
    /// specs use absolute paths: a relative spec path is the author's choice, and the
    /// AbsolutePath advice on it is not generator-induced.
    /// </summary>
    public sealed class GenScriptLintCleanTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql_genscript_lint_" + Guid.NewGuid().ToString("N"));

        public GenScriptLintCleanTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }

        private static string Spec(string source, string destination) => $$"""
            {
              "pipeline_name": "claims_intake",
              "metadata": { "description": "Synthetic claims", "classification": "internal", "owner": "Demo" },
              "source": {{source}},
              "destination": {{destination}},
              "schema": [
                { "column_name": "ClaimId", "type_family": "INT", "nullable": false, "is_key": true },
                { "column_name": "Member", "type_family": "VARCHAR", "max_length": 40, "nullable": true, "source_name": "member_name" },
                { "column_name": "Amount", "type_family": "DECIMAL", "precision": 10, "scale": 2, "nullable": true }
              ]
            }
            """;

        private const string CsvSource = """{ "connector_type": "FLATFILE", "format": "CSV", "path": "C:/Inbound/claims.csv", "has_header": true, "delimiter": "comma", "encoding": "UTF8" }""";

        public static TheoryData<string, string> RepresentativeSpecs => new()
        {
            { CsvSource, """{ "connector_type": "FLATFILE", "format": "CSV", "path": "C:/Outbound/claims_staged.csv", "has_header": true }""" },
            { CsvSource, """{ "connector_type": "FLATFILE", "format": "CSV", "path": "C:/Outbound", "naming_pattern": "claims_{yyyyMMdd}.csv" }""" },
            { CsvSource, """{ "connector_type": "FLATFILE", "format": "CSV", "path": "C:/Outbound" }""" },
            { """{ "connector_type": "FLATFILE", "format": "TSV", "path": "C:/Inbound/claims.tsv", "delimiter": "tab" }""", """{ "connector_type": "FLATFILE", "format": "TSV", "path": "C:/Outbound/claims.tsv" }""" },
            { """{ "connector_type": "FLATFILE", "format": "PIPE", "path": "C:/Inbound/claims.txt" }""", """{ "connector_type": "FLATFILE", "format": "PIPE", "path": "C:/Outbound/claims.txt", "has_header": false }""" },
            { CsvSource, """{ "connector_type": "FLATFILE", "format": "EXCEL", "path": "C:/Outbound", "sheet_name": "Claims" }""" },
        };

        private async Task<string> Generate(string source, string destination)
        {
            var specPath = Path.Combine(_dir, "spec.json");
            var scriptPath = Path.Combine(_dir, "generated.etlsql");
            await File.WriteAllTextAsync(specPath, Spec(source, destination));
            Assert.Equal(0, await PipelineGenerator.Generate(specPath, scriptPath, NullLogger.Instance));
            return await File.ReadAllTextAsync(scriptPath);
        }

        [Theory]
        [MemberData(nameof(RepresentativeSpecs))]
        public async Task GeneratedScript_RaisesNoLinterWarnings(string source, string destination)
        {
            var generated = await Generate(source, destination);
            var script = new Parser(new Lexer(generated).Tokenize(), generated).Parse();
            Assert.Empty(script.Diagnostics);

            // The linter `run` applies: every rule in the analysis assembly (EngineRunner lint phase).
            var linter = new Linter();
            foreach (var type in typeof(ILintRule).Assembly.GetTypes()
                .Where(t => typeof(ILintRule).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract))
            {
                if (Activator.CreateInstance(type) is ILintRule rule)
                    linter.AddRule(rule);
            }
            var findings = (await linter.AnalyzeAsync(script, new DefaultLintContext { DocumentUri = Path.Combine(_dir, "generated.etlsql") }))
                .Where(f => f.Severity is LintSeverity.Error or LintSeverity.Warning)
                .Select(f => $"line {f.LineNumber} {f.RuleName}: {f.Message}")
                .ToList();
            Assert.True(findings.Count == 0, "Generator-induced findings:\n  " + string.Join("\n  ", findings));
        }

        [Theory]
        [MemberData(nameof(RepresentativeSpecs))]
        public async Task GeneratedScript_UsesDocumentedFlatFileSyntax(string source, string destination)
        {
            var generated = await Generate(source, destination);
            Assert.DoesNotContain("HAS_HEADER", generated);
            Assert.DoesNotContain("SELECT * INTO outbound_dest", generated);
            Assert.Contains("SELECT ClaimId, Member, Amount INTO outbound_dest", generated);
            foreach (var format in new[] { "'CSV'", "'TSV'", "'PIPE'" })
                Assert.DoesNotContain("FORMAT = " + format, generated);
            Assert.DoesNotContain("DELIMITER = '\\t'", generated);
        }

        [Fact]
        public async Task SourceTemplate_HasNoTrailingCommaAndUsesSpecColumnNames()
        {
            var generated = await Generate(CsvSource, """{ "connector_type": "FLATFILE", "format": "CSV", "path": "claims_staged.csv" }""");
            var template = generated[generated.IndexOf("CREATE CONNECTION src_file", StringComparison.Ordinal)..];
            template = template[..template.IndexOf("*/", StringComparison.Ordinal)];

            var connection = template[..(template.IndexOf(");", StringComparison.Ordinal) + 2)];
            var lastOption = connection.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("--", StringComparison.Ordinal)).SkipLast(1).Last();
            Assert.False(lastOption.EndsWith(','), $"Trailing comma before ');': {lastOption}");
            Assert.Contains("FORMAT = 'DELIMITED'", connection);
            Assert.Contains("HEADER = ON", connection);

            Assert.DoesNotContain("raw_", template);
            Assert.Matches(@"ClaimId\s+AS ClaimId", template);
            Assert.Matches(@"member_name\s+AS Member", template);

            // Uncommented, the template parses on its own.
            var parsed = new Parser(new Lexer(template).Tokenize(), template).Parse();
            Assert.Empty(parsed.Diagnostics);
        }

        [Fact]
        public async Task TabSeparatedDestination_WritesTabs()
        {
            var generated = await Generate("""{ "connector_type": "FLATFILE", "format": "TSV", "path": "in.tsv" }""",
                """{ "connector_type": "FLATFILE", "format": "TSV", "path": "claims.tsv" }""");
            var completed = generated.Replace("BEGIN TRY", """
                CREATE TABLE #staging (ClaimId INT, Member VARCHAR(40), Amount DECIMAL(10,2));
                INSERT INTO #staging VALUES (1, 'Ann', 10.50);
                BEGIN TRY
                """);
            var script = new Parser(new Lexer(completed).Tokenize(), completed).Parse();
            Assert.Empty(script.Diagnostics);
            await using var provider = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            var evaluator = provider.GetRequiredService<Evaluator>();
            evaluator.CurrentScriptPath = Path.Combine(_dir, "generated.etlsql");
            await evaluator.Evaluate(script);

            var lines = File.ReadAllLines(Path.Combine(_dir, "claims.tsv"));
            Assert.Equal("ClaimId\tMember\tAmount", lines[0].Replace("\"", string.Empty));
            Assert.Equal("1\tAnn\t10.50", lines[1].Replace("\"", string.Empty));
        }
    }
}
