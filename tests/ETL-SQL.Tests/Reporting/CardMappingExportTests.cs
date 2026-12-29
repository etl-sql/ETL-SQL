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
/// GitHub #184 (FND-017a): a CARD exported to PDF shows the column MAPPINGS (VALUE = ...) names,
/// with its LABEL, FORMAT, DELTA and GOAL, the same as the Markdown export, for both #temp and
/// &amp;dataset sources. It never falls back to column 0.
/// </summary>
[Trait("Category", "Reporting")]
public sealed class CardMappingExportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etl-card-mapping-" + Guid.NewGuid().ToString("N"));

    public CardMappingExportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string Q(string name) => Path.Combine(_dir, name).Replace("'", "''");

    private async Task<(string Pdf, string Markdown)> Export(string report)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "card.rptsql"), report);
        var sql = $"""
            EXPORT REPORT '{Q("card.rptsql")}' FORMAT PDF TO '{Q("card.pdf")}';
            EXPORT REPORT '{Q("card.rptsql")}' FORMAT MARKDOWN TO '{Q("card.md")}';
            """;
        await using var provider = DashboardTestHelper.BuildScopeProvider();
        var evaluator = provider.GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        var pdf = string.Join(" ", PdfText.Pages(await File.ReadAllBytesAsync(Path.Combine(_dir, "card.pdf"))));
        return (pdf, await File.ReadAllTextAsync(Path.Combine(_dir, "card.md")));
    }

    [Fact]
    public async Task MappedValueLabelAndFormat_FromATempTable()
    {
        var (pdf, markdown) = await Export("""
            SET REPORT TITLE = 'Card Mapping';
            SELECT 101 AS col_a, CAST('1202.3' AS DECIMAL(18,4)) AS col_b, 'Label B' AS lbl_b INTO #kpi;
            CREATE VISUAL CardB AS CARD (SOURCE = #kpi, TITLE = 'Card B', MAPPINGS (VALUE = col_b, LABEL = lbl_b), OPTIONS (FORMAT = 'N4'));
            CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A', MAP ('A' = CardB));
            """);

        foreach (var text in new[] { pdf, markdown })
        {
            Assert.Contains("Label B", text);
            Assert.Contains("1,202.3000", text);
            Assert.DoesNotContain("col_a", text);
            // The export includes the report path, whose temporary directory can contain 101.
            var content = text.Replace(_dir, "", StringComparison.Ordinal)
                .Replace(_dir.Replace('\\', '/'), "", StringComparison.Ordinal);
            Assert.DoesNotContain("101", content);
        }
    }

    [Fact]
    public async Task EachCardShowsItsOwnColumn_FromADataset()
    {
        var (pdf, markdown) = await Export("""
            SET REPORT TITLE = 'Reconciliation';
            CREATE DATASET &recon AS (
                SELECT 15 AS total_txns, CAST(2500000.25 AS DECIMAL(18,2)) AS pos_total,
                       CAST(2499000.75 AS DECIMAL(18,2)) AS gl_total, CAST(999.50 AS DECIMAL(18,2)) AS net_variance
            );
            CREATE VISUAL PosCard AS CARD (SOURCE = &recon, MAPPINGS (VALUE = pos_total), OPTIONS (FORMAT = 'N2', PREFIX = 'POS '));
            CREATE VISUAL GlCard AS CARD (SOURCE = &recon, MAPPINGS (VALUE = gl_total), OPTIONS (FORMAT = 'N2', PREFIX = 'GL '));
            CREATE VISUAL VarCard AS CARD (SOURCE = &recon, MAPPINGS (VALUE = net_variance), OPTIONS (FORMAT = 'N2', PREFIX = 'VAR '));
            CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A B C', MAP ('A' = PosCard, 'B' = GlCard, 'C' = VarCard));
            """);

        foreach (var text in new[] { pdf, markdown })
        {
            Assert.Contains("POS 2,500,000.25", text);
            Assert.Contains("GL 2,499,000.75", text);
            Assert.Contains("VAR 999.50", text);
            Assert.DoesNotContain("total_txns", text);
        }
    }

    [Fact]
    public async Task UnformattedValue_IsTheCellAsStored()
    {
        var (pdf, markdown) = await Export("""
            SELECT 'TextCol0' AS str_col, CAST('19.9950' AS DECIMAL(18,4)) AS num_val INTO #kpi;
            CREATE VISUAL CardN AS CARD (SOURCE = #kpi, MAPPINGS (VALUE = num_val));
            CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A', MAP ('A' = CardN));
            """);

        foreach (var text in new[] { pdf, markdown })
        {
            Assert.Contains("19.9950", text);
            Assert.DoesNotContain("TextCol0", text);
        }
    }

    [Fact]
    public async Task DeltaAndGoal_AreShown()
    {
        var (pdf, markdown) = await Export("""
            SELECT 'x' AS first_col, 120 AS revenue, 100 AS prior_revenue, 150 AS target INTO #kpi;
            CREATE VISUAL Rev AS CARD (
                SOURCE = #kpi,
                MAPPINGS (VALUE = revenue, DELTA = prior_revenue, GOAL = target),
                OPTIONS (FORMAT = 'N0', DELTA_LABEL = 'vs prior', SHOW_GOAL = ON, SHOW_PERCENT_OF_GOAL = ON)
            );
            CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A', MAP ('A' = Rev));
            """);

        foreach (var text in new[] { pdf, markdown })
        {
            Assert.Contains("120", text);
            Assert.Contains("+20", text);
            Assert.Contains("vs prior", text);
            Assert.Contains("Target: 150", text);
            Assert.Contains("80% of target", text);
        }
    }

    [Fact]
    public async Task LabelText_CaptionsTheCard_AsInTheQuickstart()
    {
        var (pdf, markdown) = await Export("""
            SELECT 250 AS TotalOrders, 133433 AS TotalRevenue INTO #kpi;
            CREATE VISUAL OrdersKpi AS CARD (SOURCE = #kpi, MAPPINGS (VALUE = TotalOrders, LABEL = 'Total Orders'));
            CREATE VISUAL RevenueKpi AS CARD (SOURCE = #kpi, MAPPINGS (VALUE = TotalRevenue, LABEL = 'Total Revenue'), OPTIONS (FORMAT = 'C0'));
            CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A B', MAP ('A' = OrdersKpi, 'B' = RevenueKpi));
            """);

        foreach (var text in new[] { pdf, markdown })
        {
            Assert.Contains("Total Orders", text);
            Assert.Contains("250", text);
            Assert.Contains("Total Revenue", text);
            Assert.Contains("$133,433", text);
            Assert.DoesNotContain("which its source does not have", text);
        }
    }

    [Theory]
    [InlineData("DELTA")]
    [InlineData("GOAL")]
    public async Task MissingDeltaOrGoalColumn_IsStillReported(string role)
    {
        var (pdf, markdown) = await Export($"""
            SELECT 7 AS col_a INTO #kpi;
            CREATE VISUAL Bad AS CARD (SOURCE = #kpi, MAPPINGS (VALUE = col_a, LABEL = 'Caption', {role} = no_such_col));
            CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A', MAP ('A' = Bad));
            """);

        foreach (var text in new[] { pdf, markdown })
            Assert.Contains($"maps {role} to column 'no_such_col', which its source does not have", text);
    }

    [Fact]
    public async Task MappedColumnMissingFromTheSource_IsReportedNotReplaced()
    {
        var (pdf, markdown) = await Export("""
            SELECT 7 AS col_a, 8 AS col_b INTO #kpi;
            SELECT 4321 AS good_value INTO #ok;
            CREATE VISUAL Bad AS CARD (SOURCE = #kpi, MAPPINGS (VALUE = no_such_col));
            CREATE VISUAL Good AS CARD (SOURCE = #ok, MAPPINGS (VALUE = good_value));
            CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A B', MAP ('A' = Bad, 'B' = Good));
            """);

        foreach (var text in new[] { pdf, markdown })
        {
            // An actionable error naming the column and what the source does have ...
            Assert.Contains("maps VALUE to column 'no_such_col', which its source does not have", text);
            Assert.Contains("Columns: col_a, col_b", text);
            // ... and no value from another column in its place ...
            Assert.DoesNotMatch(@"\b7\b", text);
            // ... while the report's other cards still render.
            Assert.Contains("4321", text);
        }
    }

    [Fact]
    public async Task MappedColumnMissingFromTheSource_IsLoggedByThePdfExport()
    {
        var logger = new ETL_SQL.Tests.Analysis.CapturingLogger();
        var report = new ETL_SQL.Reporting.ReportManifest
        {
            Title = "Card Diagnostics",
            Visuals =
            [
                new ETL_SQL.Reporting.VisualManifest
                {
                    Name = "Bad",
                    VisualType = "CARD",
                    Columns = ["col_a"],
                    Rows = [["7"]],
                    Options = new() { ["mapping:value"] = "no_such_col" },
                },
            ],
        };

        await new ETL_SQL.Reporting.PdfExporter(logger).ExportAsync(report);

        Assert.Contains(logger.Messages, m =>
            m.Level == ETL_SQL.Common.LogLevel.Warning
            && m.Message.Contains("maps VALUE to column 'no_such_col'", StringComparison.Ordinal));
    }
}
