using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.Analysis;

/// <summary>
/// GitHub #180 (FND-013a): an <c>INSERT INTO #t (cols)</c> naming columns the temp table has raises no
/// column warning, while a column the table lacks still does. The CLI, the LSP and LINT all build their
/// linter from <see cref="LinterFactory.CreateWithAllRules"/>, so one analysis covers every surface.
/// </summary>
public class InsertTempColumnListLintTests
{
    private static async Task<string[]> ColumnFindings(string sql)
    {
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        var results = await LinterFactory.CreateWithAllRules(readDependencyFiles: false)
            .AnalyzeAsync(script, new DefaultLintContext { DocumentUri = "fnd-013a.etlsql" });
        return results
            .Where(r => r.Message.Contains("column", System.StringComparison.OrdinalIgnoreCase))
            .Select(r => $"{r.Severity}: {r.Message}")
            .ToArray();
    }

    [Theory]
    [InlineData("CREATE TABLE #t (a INT, b VARCHAR(10));\nINSERT INTO #t (a, b) SELECT 1, 'x';")]
    [InlineData("CREATE TABLE #t (a INT, b VARCHAR(10));\nINSERT INTO #t (a, b) VALUES (2, 'y');")]
    [InlineData("SELECT 1 AS a, 'x' AS b INTO #t;\nINSERT INTO #t (b, a) VALUES ('y', 2);")]
    public async Task KnownColumnsRaiseNoColumnFinding(string sql)
        => Assert.Empty(await ColumnFindings(sql));

    [Fact]
    public async Task AnUnknownColumnStillRaisesOne()
    {
        var findings = await ColumnFindings("CREATE TABLE #t (a INT, b VARCHAR(10));\nINSERT INTO #t (a, zz) VALUES (3, 'z');");
        Assert.Contains(findings, f => f.Contains("zz", System.StringComparison.OrdinalIgnoreCase));
    }
}
