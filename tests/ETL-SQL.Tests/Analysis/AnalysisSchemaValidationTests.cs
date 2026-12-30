using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.Analysis
{
    public class AnalysisSchemaValidationTests
    {
        private Script Parse(string sql)
        {
            var lexer = new Lexer(sql);
            var tokens = lexer.Tokenize();
            var parser = new ETL_SQL.Core.Parser.Parser(tokens, sql);
            return parser.Parse();
        }

        [Fact]
        [Trait("CompatBreak", "0.25")]
        public async Task AlterTempColumnsAppliesInStatementOrder()
        {
            var linter = new Linter();
            linter.AddRule(new SchemaValidationRule());
            var script = Parse("""
                CREATE TABLE #items (id INT);
                UPDATE #items SET extra = 2 WHERE id = 1;
                ALTER TABLE #items ADD extra INT;
                INSERT INTO #items (id, extra) VALUES (1, 3);
                UPDATE #items SET EXTRA = 5 WHERE id = 1;
                ALTER TABLE #items RENAME COLUMN extra TO updated;
                UPDATE #items SET extra = 6 WHERE id = 1;
                UPDATE #items SET updated = 7 WHERE id = 1;
                ALTER TABLE #items DROP updated;
                UPDATE #items SET updated = 8 WHERE id = 1;
                """);
            var results = await linter.AnalyzeAsync(script, new DefaultLintContext { Metadata = new MockFileMetadataProvider() });
            Assert.Equal(new[] { 2, 7, 10 }, results.Where(r => r.Message.Contains("not found in target table")).Select(r => r.LineNumber));
        }

        [Fact]
        public async Task UpdateValidatesOnlyKnownTempColumnsAtAssignmentPosition()
        {
            var linter = new Linter();
            linter.AddRule(new SchemaValidationRule());
            var script = Parse("""
                CREATE TABLE #items (id INT);
                UPDATE #items SET ID = 1, missing = 2 WHERE id = 0;
                UPDATE #external SET id = 1 WHERE id = 0;
                """);
            var results = await linter.AnalyzeAsync(script, new DefaultLintContext { Metadata = new MockFileMetadataProvider() });
            var warning = Assert.Single(results, r => r.Message.Contains("not found in target table"));
            Assert.Contains("missing", warning.Message);
            Assert.Equal(2, warning.LineNumber);
            Assert.Equal(27, warning.ColumnNumber);
        }

        [Fact]
        public async Task TestInsertIntoMissingFile_NoWarning()
        {
            var linter = new Linter();
            linter.AddRule(new SchemaValidationRule());

            var metadata = new MockFileMetadataProvider();
            var context = new DefaultLintContext { Metadata = metadata };

            var sql = @"
                CREATE CONNECTION MockGenerator AS FLATFILE('test.csv');
                INSERT INTO MockGenerator.FILE (TransactionID, Amount) VALUES ('TXN1', 100);
            ";

            var script = Parse(sql);
            var results = await linter.AnalyzeAsync(script, context);

            // Should have NO warnings for the columns because FLATFILE is a file connector and schema is empty
            var warnings = results.Where(r => r.Message.Contains("not found in target table")).ToList();
            Assert.Empty(warnings);
        }

        [Fact]
        public async Task TestInsertIntoExistingFile_WithWarningIfMissing()
        {
            var linter = new Linter();
            linter.AddRule(new SchemaValidationRule());

            var metadata = new MockFileMetadataProvider();
            metadata.Columns["FILE"] = new List<string> { "TransactionID" };

            var context = new DefaultLintContext { Metadata = metadata };

            var sql = @"
                CREATE CONNECTION MockGenerator AS FLATFILE('test.csv');
                INSERT INTO MockGenerator.FILE (TransactionID, Amount) VALUES ('TXN1', 100);
            ";

            var script = Parse(sql);
            var results = await linter.AnalyzeAsync(script, context);

            // Should have 1 warning for 'Amount' because 'FILE' already exists and has columns, but 'Amount' is missing
            var warnings = results.Where(r => r.Message.Contains("Column 'Amount' not found")).ToList();
            Assert.Single(warnings);
        }

        [Fact]
        public async Task TestInsertIntoDatabaseTable_WithWarningIfMissing()
        {
            var linter = new Linter();
            linter.AddRule(new SchemaValidationRule());

            var metadata = new MockDbMetadataProvider();
            metadata.Tables.Add("Users");
            metadata.Columns["Users"] = new List<string> { "ID" };

            var context = new DefaultLintContext { Metadata = metadata };

            var sql = @"
                CREATE CONNECTION MyDb AS MSSQL();
                INSERT INTO MyDb.Users (ID, Name) VALUES (1, 'Bob');
            ";

            var script = Parse(sql);
            var results = await linter.AnalyzeAsync(script, context);

            // Should have 1 warning for 'Name' even if table exists but column is missing in DB
            var warnings = results.Where(r => r.Message.Contains("Column 'Name' not found")).ToList();
            Assert.Single(warnings);
        }

        [Fact]
        public async Task TestSelectFromMissingFile_RaisesWarning()
        {
            var linter = new Linter();
            linter.AddRule(new SchemaValidationRule());

            var metadata = new MockFileMetadataProvider();
            var context = new DefaultLintContext { Metadata = metadata, DocumentUri = "file:///C:/test_dir/script.etlsql" };

            var missingFile = $"missing-file-{Guid.NewGuid()}.csv";
            var sql = $@"
                CREATE CONNECTION MockGenerator AS FLATFILE('{missingFile}');
                SELECT * FROM MockGenerator.FILE;
            ";

            var script = Parse(sql);
            var results = await linter.AnalyzeAsync(script, context);

            // Should have 1 warning about file not existing
            var warnings = results.Where(r => r.Message.Contains($"File '{missingFile}' for connection 'MockGenerator' does not exist.")).ToList();
            Assert.Single(warnings);
        }

        [Fact]
        public async Task TestInsertIntoMissingFile_NoMissingFileWarning()
        {
            var linter = new Linter();
            linter.AddRule(new SchemaValidationRule());

            var metadata = new MockFileMetadataProvider();
            var context = new DefaultLintContext { Metadata = metadata, DocumentUri = "file:///C:/test_dir/script.etlsql" };

            var missingFile = $"missing-file-{Guid.NewGuid()}.csv";
            var sql = $@"
                CREATE CONNECTION MockGenerator AS FLATFILE('{missingFile}');
                INSERT INTO MockGenerator.FILE (TransactionID, Amount) VALUES ('TXN1', 100);
            ";

            var script = Parse(sql);
            var results = await linter.AnalyzeAsync(script, context);

            // Should NOT have a warning about file not existing
            var warnings = results.Where(r => r.Message.Contains("does not exist")).ToList();
            Assert.Empty(warnings);
        }

        [Fact]
        public async Task SelectFromEscapingFilePath_SkipsExistenceProbeAndLogsWarning()
        {
            var linter = new Linter();
            linter.AddRule(new SchemaValidationRule());

            var metadata = new MockFileMetadataProvider();
            var logger = new CapturingLogger();
            var baseDir = Path.Combine(Path.GetTempPath(), "etl-sql-lint-root", Guid.NewGuid().ToString("N"));
            var documentPath = Path.Combine(baseDir, "script.etlsql");
            var context = new DefaultLintContext
            {
                Metadata = metadata,
                DocumentUri = new Uri(documentPath).AbsoluteUri,
                Logger = logger
            };

            var sql = @"
                CREATE CONNECTION MockGenerator AS FLATFILE('../outside.csv');
                SELECT * FROM MockGenerator.FILE;
            ";

            var script = Parse(sql);
            var results = await linter.AnalyzeAsync(script, context);

            Assert.DoesNotContain(results, r => r.Message.Contains("outside.csv") && r.Message.Contains("does not exist"));
            Assert.Contains(logger.Messages, m => m.Level == LogLevel.Warning && m.Message.Contains("outside document root"));
        }

        public class MockFileMetadataProvider : IMetadataProvider
        {
            public Dictionary<string, List<string>> Columns { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public Task<IEnumerable<string>> GetTablesAsync(string connectionName) => Task.FromResult<IEnumerable<string>>(new[] { "FILE" });
            public Task<IEnumerable<string>> GetColumnsAsync(string connectionName, string tableName) => Task.FromResult(Columns.TryGetValue(tableName, out var cols) ? cols.AsEnumerable() : Enumerable.Empty<string>());
            public IEnumerable<string> GetConnections() => new[] { "MockGenerator" };
            public string? GetConnectionType(string connectionName) => "FLATFILE";
        }

        public class MockDbMetadataProvider : IMetadataProvider
        {
            public List<string> Tables { get; set; } = new();
            public Dictionary<string, List<string>> Columns { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public Task<IEnumerable<string>> GetTablesAsync(string connectionName) => Task.FromResult<IEnumerable<string>>(Tables);
            public Task<IEnumerable<string>> GetColumnsAsync(string connectionName, string tableName) => Task.FromResult(Columns.TryGetValue(tableName, out var cols) ? cols.AsEnumerable() : Enumerable.Empty<string>());
            public IEnumerable<string> GetConnections() => new[] { "MyDb" };
            public string? GetConnectionType(string connectionName) => "MSSQL";
        }
    }
}
