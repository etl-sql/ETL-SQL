using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Reporting;

/// <summary>
/// GitHub #185 (FND-017b): TABLE cells in the PDF and Markdown exports keep the stored value,
/// with its DECIMAL scale, and only a column FORMAT changes it. Both exports used to round every
/// non-integer to two places, including numeric-looking VARCHAR text, and ignored FORMAT.
/// </summary>
[Trait("Category", "Reporting")]
public sealed class TableDecimalExportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etl-table-decimal-" + Guid.NewGuid().ToString("N"));

    public TableDecimalExportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string Q(string name) => Path.Combine(_dir, name).Replace("'", "''");

    private async Task<(string Pdf, string Markdown, string Csv)> Export(string report)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "t.rptsql"), report);
        var sql = $"""
            EXPORT REPORT '{Q("t.rptsql")}' FORMAT PDF TO '{Q("t.pdf")}';
            EXPORT REPORT '{Q("t.rptsql")}' FORMAT MARKDOWN TO '{Q("t.md")}';
            EXPORT REPORT '{Q("t.rptsql")}' FORMAT CSV TO '{Q("t.csv")}';
            """;
        await using var provider = DashboardTestHelper.BuildScopeProvider();
        var evaluator = provider.GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        var pdf = string.Join(" ", PdfText.Pages(await File.ReadAllBytesAsync(Path.Combine(_dir, "t.pdf"))));
        return (pdf,
            await File.ReadAllTextAsync(Path.Combine(_dir, "t.md")),
            await File.ReadAllTextAsync(Path.Combine(_dir, "t.csv")));
    }

    [Fact]
    public async Task UnformattedColumns_KeepTheirStoredValue()
    {
        var (pdf, markdown, csv) = await Export("""
            SET REPORT TITLE = 'Table Decimals';
            SELECT
                CAST('123456789012.3456' AS DECIMAL(18,4)) AS big,
                CAST('19.9950' AS DECIMAL(18,4)) AS boundary,
                CAST('0.0000' AS DECIMAL(18,4)) AS zero,
                CAST('-75.2500' AS DECIMAL(18,4)) AS negative,
                CAST('10.50' AS DECIMAL(18,2)) AS two_places,
                '987654321098.7654' AS code_text
            INTO #t;
            CREATE VISUAL Tbl AS TABLE (SOURCE = #t);
            CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A', MAP ('A' = Tbl));
            """);

        foreach (var text in new[] { pdf, markdown, csv })
        {
            Assert.Contains("123456789012.3456", text);
            Assert.Contains("19.9950", text);
            Assert.Contains("0.0000", text);
            Assert.Contains("-75.2500", text);
            Assert.Contains("10.50", text);
            Assert.Contains("987654321098.7654", text);
        }
        foreach (var text in new[] { pdf, markdown })
        {
            Assert.DoesNotContain("123456789012.35", text);
            Assert.DoesNotContain("987654321098.77", text);
        }
    }

    [Fact]
    public async Task ColumnFormat_ControlsTheDisplayedDigits()
    {
        var (pdf, markdown, _) = await Export("""
            SET REPORT TITLE = 'Table Formats';
            SELECT
                CAST('123456789012.3456' AS DECIMAL(18,4)) AS a_n4,
                CAST('19.9950' AS DECIMAL(18,4)) AS a_f4,
                CAST('19.9950' AS DECIMAL(18,4)) AS a_n2,
                CAST('-75.2500' AS DECIMAL(18,4)) AS a_g
            INTO #t;
            CREATE VISUAL Tbl AS TABLE (
                SOURCE = #t,
                MAPPINGS (a_n4 FORMAT 'N4', a_f4 FORMAT 'F4', a_n2 FORMAT 'N2', a_g FORMAT 'G')
            );
            CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A', MAP ('A' = Tbl));
            """);

        foreach (var text in new[] { pdf, markdown })
        {
            Assert.Contains("123,456,789,012.3456", text);
            Assert.Contains("19.9950", text);
            Assert.Contains("20.00", text);
            Assert.Contains("-75.2500", text);
        }
    }

    [Fact]
    public async Task ColumnFormat_AppliesToTheGrandTotalRow()
    {
        var (pdf, markdown, _) = await Export("""
            SET REPORT TITLE = 'Table Totals';
            SELECT CAST('1000.1234' AS DECIMAL(18,4)) AS amount INTO #t;
            INSERT INTO #t (amount) VALUES (CAST('1000.1234' AS DECIMAL(18,4)));
            CREATE VISUAL Tbl AS TABLE (
                SOURCE = #t,
                MAPPINGS (amount FORMAT 'N2'),
                OPTIONS (GRAND_TOTAL = SUM)
            );
            CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A', MAP ('A' = Tbl));
            """);

        foreach (var text in new[] { pdf, markdown })
        {
            Assert.Contains("1,000.12", text);
            Assert.Contains("2,000.25", text);
            Assert.DoesNotContain("2000.2468", text);
        }
    }
}
