using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Reporting;

/// <summary>
/// GitHub #186 (FND-018): EXPORT REPORT … FORMAT PDF builds PAGINATED pages with their data. The
/// export used the screen default, which leaves a paginated page's visuals unfetched until a reader
/// clicks Run, so chart visuals had no PlotPlan and the export failed, and tables exported empty.
/// </summary>
[Trait("Category", "Reporting")]
public sealed class PaginatedChartExportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etl-paginated-chart-" + Guid.NewGuid().ToString("N"));

    public PaginatedChartExportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string Q(string name) => Path.Combine(_dir, name).Replace("'", "''");

    private async Task<byte[]> ExportPdf(string report) => await Export(report, "PDF", "paginated.pdf");

    private async Task<byte[]> Export(string report, string format, string outputName)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "paginated.rptsql"), report);
        var sql = $"EXPORT REPORT '{Q("paginated.rptsql")}' FORMAT {format} TO '{Q(outputName)}';";
        await using var provider = DashboardTestHelper.BuildScopeProvider();
        var evaluator = provider.GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return await File.ReadAllBytesAsync(Path.Combine(_dir, outputName));
    }

    [Theory]
    [InlineData("BAR", "X = region, Y = amt")]
    [InlineData("LINE", "X = region, Y = amt")]
    [InlineData("PIE", "LABEL = region, VALUE = amt")]
    public async Task ChartOnAPaginatedPage_ExportsWithItsChart(string chartType, string mappings)
    {
        var pdf = await ExportPdf($"""
            SET REPORT TITLE = 'Paginated Chart';
            SELECT 'NORTH' AS region, CAST(100.00 AS DECIMAL(12,2)) AS amt INTO #c;
            INSERT INTO #c (region, amt) VALUES ('SOUTH', 60.00);
            CREATE VISUAL VChart AS {chartType} (SOURCE = #c, MAPPINGS ({mappings}));
            CREATE PAGE P1 AS PAGINATED (TITLE = 'P1', LAYOUT (STRUCTURE = 'A', MAP ('A' = VChart)));
            """);

        Assert.Equal("%PDF"u8.ToArray(), pdf[..4]);
        Assert.True(PdfText.ImagesPerPage(pdf).Sum() > 0, $"{chartType} chart was not drawn.");
        Assert.DoesNotContain("PlotPlan", string.Join(" ", PdfText.Pages(pdf)));
    }

    [Fact]
    public async Task MixedTableChartAndCard_UnderNavigation_ExportWithTheirData()
    {
        var pdf = await ExportPdf("""
            SET REPORT TITLE = 'Paginated Mixed';
            SELECT 'NORTH' AS region, CAST(100.00 AS DECIMAL(12,2)) AS amt INTO #c;
            INSERT INTO #c (region, amt) VALUES ('SOUTH', 60.00);
            SELECT 987654 AS total INTO #k;
            CREATE VISUAL VBar AS BAR (SOURCE = #c, MAPPINGS (X = region, Y = amt));
            CREATE VISUAL VTable AS TABLE (SOURCE = #c);
            CREATE VISUAL VCard AS CARD (SOURCE = #k, MAPPINGS (VALUE = total));
            CREATE PAGE P1 AS PAGINATED (TITLE = 'P1', LAYOUT (STRUCTURE = 'A B C', MAP ('A' = VBar, 'B' = VTable, 'C' = VCard)));
            CREATE NAVIGATION Nav AS TAB (PAGES (P1 (LABEL = 'Main')));
            """);

        var text = string.Join(" ", PdfText.Pages(pdf));
        Assert.True(PdfText.ImagesPerPage(pdf).Sum() > 0, "BAR chart was not drawn.");
        // The table and card carry their rows, not the empty shell of an unfetched visual.
        Assert.Contains("SOUTH", text);
        Assert.Contains("987654", text);
    }

    [Theory]
    [InlineData("MARKDOWN", "paginated.md")]
    [InlineData("CSV", "paginated.csv")]
    public async Task TableOnAPaginatedPage_ExportsItsRows_ToTextFormats(string format, string outputName)
    {
        var bytes = await Export("""
            SET REPORT TITLE = 'Paginated Text';
            SELECT 'NORTH' AS region, CAST(100.00 AS DECIMAL(12,2)) AS amt INTO #c;
            INSERT INTO #c (region, amt) VALUES ('SOUTH', 60.00);
            CREATE VISUAL VTable AS TABLE (SOURCE = #c);
            CREATE PAGE P1 AS PAGINATED (TITLE = 'P1', LAYOUT (STRUCTURE = 'A', MAP ('A' = VTable)));
            """, format, outputName);

        var text = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.Contains("NORTH", text);
        Assert.Contains("SOUTH", text);
    }
}
