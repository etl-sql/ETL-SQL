using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.App
{
    /// <summary>
    /// GitHub #182 (FND-015a): a script generated from a valid spec keeps the spec's intent for the
    /// duplicate policy, the destination file path and the header setting. Each run test generates
    /// the script, completes its <c>#staging</c> step, runs it and reads the file it wrote.
    /// </summary>
    [Trait("CompatBreak", "0.24")]
    public sealed class GenScriptSpecIntentTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql_genscript_intent_" + Guid.NewGuid().ToString("N"));

        public GenScriptSpecIntentTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }

        // Id 1 and 2 arrive twice; the later row carries the later value.
        private const string Staging = """
            CREATE TABLE #staging (Id INT, Val VARCHAR(10));
            INSERT INTO #staging VALUES (1, 'a');
            INSERT INTO #staging VALUES (2, 'b');
            INSERT INTO #staging VALUES (1, 'c');
            INSERT INTO #staging VALUES (3, 'd');
            INSERT INTO #staging VALUES (2, 'e');
            BEGIN TRY
            """;

        private static string Spec(string sourceExtra, string destination, bool idIsKey = true) => $$"""
            {
              "pipeline_name": "dups",
              "metadata": { "description": "Synthetic duplicates", "classification": "internal", "owner": "Demo" },
              "source": { "connector_type": "FLATFILE", "format": "CSV"{{sourceExtra}} },
              "destination": {{destination}},
              "schema": [
                { "column_name": "Id", "type_family": "INT", "nullable": false{{(idIsKey ? ", \"is_key\": true" : "")}} },
                { "column_name": "Val", "type_family": "VARCHAR", "max_length": 10, "nullable": true }
              ]
            }
            """;

        private const string FileDestination = """{ "connector_type": "FLATFILE", "format": "CSV", "path": "staged.csv", "has_header": true }""";

        private async Task<string> Generate(string spec)
        {
            var specPath = Path.Combine(_dir, "spec.json");
            var scriptPath = Path.Combine(_dir, "generated.etlsql");
            await File.WriteAllTextAsync(specPath, spec);
            Assert.Equal(0, await PipelineGenerator.Generate(specPath, scriptPath, NullLogger.Instance));
            return await File.ReadAllTextAsync(scriptPath);
        }

        private async Task RunCompleted(string generated)
        {
            var completed = generated.Replace("BEGIN TRY", Staging);
            var script = new Parser(new Lexer(completed).Tokenize(), completed).Parse();
            Assert.Empty(script.Diagnostics);
            await using var provider = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            var evaluator = provider.GetRequiredService<Evaluator>();
            evaluator.CurrentScriptPath = Path.Combine(_dir, "generated.etlsql");
            await evaluator.Evaluate(script);
        }

        private string[] DataLines(string file = "staged.csv") =>
            File.ReadAllLines(Path.Combine(_dir, file)).Skip(1).Select(l => l.Replace("\"", string.Empty)).OrderBy(l => l, StringComparer.Ordinal).ToArray();

        [Theory]
        [InlineData("last_wins", "LAST", new[] { "1,c", "2,e", "3,d" })]
        [InlineData("first_wins", "FIRST", new[] { "1,a", "2,b", "3,d" })]
        public async Task FirstOrLastWins_DeduplicatesOnTheKey_InArrivalOrder(string policy, string keep, string[] expected)
        {
            var generated = await Generate(Spec($$""", "primary_keys": ["Id"], "duplicate_policy": "{{policy}}", "reject_policy": "warn" """, FileDestination));

            Assert.Contains("USING DEDUPLICATE", generated);
            Assert.Contains($"KEEP = '{keep}'", generated);
            Assert.DoesNotContain("UNIQUE", generated);

            await RunCompleted(generated);
            Assert.Equal(expected, DataLines());
        }

        [Fact]
        public async Task LastWins_WithoutPrimaryKeys_UsesTheIsKeyColumns()
        {
            var generated = await Generate(Spec(""", "duplicate_policy": "last_wins" """, FileDestination));
            Assert.Contains("KEY_COLS = 'Id'", generated);
        }

        [Fact]
        public async Task LastWins_WithNoKeyAtAll_WarnsInsteadOfGuessing()
        {
            var generated = await Generate(Spec(""", "duplicate_policy": "last_wins" """, FileDestination, idIsKey: false));
            Assert.DoesNotContain("USING DEDUPLICATE", generated);
            Assert.DoesNotContain("UNIQUE", generated);
            Assert.Contains("WARNING: duplicate_policy 'last_wins' needs", generated);
        }

        [Fact]
        public async Task Allow_KeepsEveryRow()
        {
            var generated = await Generate(Spec(""", "primary_keys": ["Id"], "duplicate_policy": "allow", "reject_policy": "warn" """, FileDestination));
            Assert.DoesNotContain("UNIQUE", generated);
            Assert.DoesNotContain("USING DEDUPLICATE", generated);

            await RunCompleted(generated);
            Assert.Equal(5, DataLines().Length);
        }

        [Theory]
        [InlineData(""", "duplicate_policy": "reject" """)]
        [InlineData("")]
        public async Task RejectOrNoPolicy_KeepsTheUniqueRule(string sourceExtra)
        {
            var generated = await Generate(Spec(sourceExtra, FileDestination));
            Assert.Contains("NOT NULL AND UNIQUE", generated);
            Assert.DoesNotContain("USING DEDUPLICATE", generated);
        }

        [Fact]
        public async Task DestinationPathWithoutANamingPattern_IsTheFileWritten()
        {
            var generated = await Generate(Spec(""", "duplicate_policy": "allow" """, FileDestination));
            Assert.DoesNotContain("DIRECTORY(", generated);

            await RunCompleted(generated);
            Assert.True(File.Exists(Path.Combine(_dir, "staged.csv")));
            Assert.False(Directory.Exists(Path.Combine(_dir, "staged.csv")));
        }

        [Fact]
        public async Task DestinationPathWithANamingPattern_IsTheDirectory()
        {
            Directory.CreateDirectory(Path.Combine(_dir, "out"));
            var generated = await Generate(Spec(""", "duplicate_policy": "allow" """,
                """{ "connector_type": "FLATFILE", "format": "CSV", "path": "out", "naming_pattern": "named.csv" }"""));
            Assert.Contains("DIRECTORY('out')", generated);

            await RunCompleted(generated);
            Assert.True(File.Exists(Path.Combine(_dir, "out", "named.csv")));
        }

        // #182 Option A: naming_pattern alone decides. Without one the path is the file, whatever
        // its extension; with one the path is the directory, whatever dots its name has.
        [Fact]
        public async Task ExtensionlessDestinationPath_IsTheFileWritten()
        {
            var generated = await Generate(Spec(""", "duplicate_policy": "allow" """,
                """{ "connector_type": "FLATFILE", "format": "CSV", "path": "claims", "has_header": true }"""));
            Assert.DoesNotContain("DIRECTORY(", generated);
            Assert.DoesNotContain("_output", generated);

            await RunCompleted(generated);
            Assert.True(File.Exists(Path.Combine(_dir, "claims")));
            Assert.Equal(5, DataLines("claims").Length);
        }

        [Fact]
        public async Task DottedDestinationPathWithoutANamingPattern_IsTheFile()
        {
            // The dot is not read as "file" or "folder": without a naming_pattern the path is the
            // file. Running it is left to the extensionless case above, since the file-type
            // allow-list rejects an unlisted extension such as '.v2' when the script runs.
            var generated = await Generate(Spec(""", "duplicate_policy": "allow" """,
                """{ "connector_type": "FLATFILE", "format": "CSV", "path": "out/data.v2" }"""));
            Assert.DoesNotContain("DIRECTORY(", generated);
            Assert.Contains("PATH = 'out/data.v2'", generated);
        }

        [Theory]
        [InlineData("data.v2")]
        [InlineData("data.v2/")]
        public async Task DottedDirectoryWithANamingPattern_IsTheDirectory(string directory)
        {
            Directory.CreateDirectory(Path.Combine(_dir, "data.v2"));
            var generated = await Generate(Spec(""", "duplicate_policy": "allow" """,
                $$"""{ "connector_type": "FLATFILE", "format": "CSV", "path": "{{directory}}", "naming_pattern": "named.csv" }"""));
            Assert.Contains($"DIRECTORY('{directory}')", generated);

            await RunCompleted(generated);
            Assert.True(File.Exists(Path.Combine(_dir, "data.v2", "named.csv")));
        }

        [Theory]
        [InlineData("outdir/")]
        [InlineData("outdir\\\\")]
        public async Task DirectoryPathWithoutANamingPattern_IsRejectedNotGivenADefaultName(string directory)
        {
            // No filename is invented: a path that names only a directory needs a naming_pattern.
            var specPath = Path.Combine(_dir, "spec.json");
            var scriptPath = Path.Combine(_dir, "generated.etlsql");
            var spec = Spec(""", "duplicate_policy": "allow" """,
                $$"""{ "connector_type": "FLATFILE", "format": "CSV", "path": "{{directory}}" }""");
            await File.WriteAllTextAsync(specPath, spec);

            Assert.Equal(1, await PipelineGenerator.Generate(specPath, scriptPath, NullLogger.Instance));
            Assert.False(File.Exists(scriptPath));

            var parsed = System.Text.Json.JsonSerializer.Deserialize<SpecPipeline>(spec,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            var error = Assert.Single(SpecPipelineValidator.Validate(parsed));
            Assert.Equal(
                "root.destination.path ends with a path separator, so it names a directory. Set root.destination.naming_pattern to the file name to write there, or give the output file's path.",
                error);
        }

        [Fact]
        public async Task HasHeaderFalse_WritesNoHeaderRow()
        {
            var generated = await Generate(Spec(""", "duplicate_policy": "allow" """,
                """{ "connector_type": "FLATFILE", "format": "CSV", "path": "staged.csv", "has_header": false }"""));
            Assert.Contains("HEADER = OFF", generated);
            Assert.DoesNotContain("HAS_HEADER", generated);

            await RunCompleted(generated);
            Assert.Equal(5, File.ReadAllLines(Path.Combine(_dir, "staged.csv")).Length);
        }

        [Fact]
        public async Task SourceHasHeader_IsWrittenAsHeaderInTheSourceTemplate()
        {
            var generated = await Generate(Spec(""", "has_header": false, "duplicate_policy": "allow" """, FileDestination));
            Assert.Contains("HEADER = OFF", generated);
            Assert.DoesNotContain("HAS_HEADER", generated);
        }
    }
}
