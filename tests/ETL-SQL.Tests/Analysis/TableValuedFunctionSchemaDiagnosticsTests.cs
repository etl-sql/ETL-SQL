using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Metadata;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.Analysis;

/// <summary>
/// Schema diagnostics around table-valued functions. Their output schema is not inferred, so a
/// column that can only be judged against it is indeterminate and stays silent. Everything that is
/// determinate keeps its diagnostic: qualified ordinary columns and unknown physical tables.
/// </summary>
public sealed class TableValuedFunctionSchemaDiagnosticsTests
{
    private sealed class Metadata : IMetadataProvider
    {
        public IEnumerable<string> GetConnections() => ["eng"];
        public string? GetConnectionType(string name) => name.Equals("eng", StringComparison.OrdinalIgnoreCase) ? "ENG" : null;
        public Task<IEnumerable<string>> GetTablesAsync(string name) => Task.FromResult<IEnumerable<string>>(["patient", "queue"]);
        public Task<IEnumerable<string>> GetColumnsAsync(string name, string table) => Task.FromResult<IEnumerable<string>>(
            table.Equals("patient", StringComparison.OrdinalIgnoreCase) ? ["PatientId", "Status"] : ["QueueId"]);
    }

    private static async Task<string[]> Lint(string sql)
    {
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.DoesNotContain(script.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        var linter = new Linter();
        linter.AddRule(new SchemaValidationRule());
        var results = await linter.AnalyzeAsync(script, new DefaultLintContext { Metadata = new Metadata() });
        return results.Select(r => r.Message).ToArray();
    }

    [Theory]
    [InlineData("SELECT d.NAME FROM DIRECTORY('inbound') AS d;")]
    [InlineData("SELECT f.NAME FROM FILE_LIST('inbound') AS f;")]
    [InlineData("SELECT r.file_name FROM REMOTE_FILE_LIST('review_only', '/in') AS r;")]
    [InlineData("SELECT v.* FROM (VALUES (1), (2)) AS v;")]
    [InlineData("SELECT p.PatientId, d.NAME FROM eng.patient AS p JOIN DIRECTORY('inbound') AS d ON p.PatientId > 0;")]
    [InlineData("SELECT NAME FROM DIRECTORY('inbound') AS d;")]
    public async Task ValidTableValuedFunctionQueries_ProduceNoDiagnostics(string sql) =>
        Assert.Empty(await Lint(sql));

    [Fact]
    public async Task QualifiedOrdinaryColumn_InAMixedQuery_StillWarns()
    {
        var findings = await Lint("SELECT p.MissingColumn FROM eng.patient AS p JOIN FILE_LIST('inbound') AS f ON f.SIZE > 0;");
        Assert.Contains("Column 'MissingColumn' not found in table 'patient'.", findings);
    }

    [Fact]
    public async Task QualifiedOrdinaryColumn_AlongsideValues_StillWarns()
    {
        var findings = await Lint("SELECT p.MissingColumn FROM eng.patient AS p JOIN (VALUES (1)) AS v ON p.PatientId > 0;");
        Assert.Contains("Column 'MissingColumn' not found in table 'patient'.", findings);
    }

    [Fact]
    public async Task PhysicalTableDiagnostics_AreUnchanged()
    {
        Assert.Contains(await Lint("SELECT MissingColumn FROM eng.patient AS p;"),
            m => m.Contains("Column 'MissingColumn' not found", StringComparison.Ordinal));
        Assert.Contains(await Lint("SELECT * FROM eng.missing AS m JOIN DIRECTORY('inbound') AS d ON d.SIZE > 0;"),
            m => m.Contains("Table 'missing' not found in connection 'eng'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnqualifiedColumn_InAMixedQuery_IsIndeterminateAndStaysSilent()
    {
        // The unqualified name might be a column of the function's unknown output schema, so a
        // missing-column warning would be a possible false positive. Documented limitation; see
        // docs/reference/functions/file-path/directory.md and the ROADMAP schema-inference item.
        Assert.Empty(await Lint("SELECT MissingColumn FROM eng.patient AS p JOIN FILE_LIST('inbound') AS f ON f.SIZE > 0;"));
    }

    [Fact]
    public async Task QualifiedColumnOnAFunctionAlias_IsNeverCheckedAgainstAGuessedSchema() =>
        Assert.Empty(await Lint("SELECT d.ANY_COLUMN_AT_ALL FROM DIRECTORY('inbound') AS d;"));
}
