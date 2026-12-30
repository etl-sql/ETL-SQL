using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Reporting;
using ETL_SQL.Tests.Reporting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests
{
    /// <summary>
    /// Exercises the PDF exporter's font path. Without the custom IFontResolver this
    /// throws "The font 'Courier New' cannot be resolved" on any host lacking the
    /// Windows fonts; with it, a valid PDF is produced from an available OS font.
    /// </summary>
    public class PdfExportTests
    {
        [Fact]
        public async Task PdfExporter_RendersTableManifest_AsValidPdf()
        {
            var manifest = new ReportManifest
            {
                Title = "Sales",
                Source = "sales.rptsql",
                Visuals = new List<VisualManifest>
                {
                    new() { Name = "Summary", VisualType = "TABLE",
                            Columns = new List<string> { "region", "revenue" },
                            Rows = new List<List<string?>> { new() { "North", "1,000" }, new() { "South", "2,000" } } },
                }
            };

            var bytes = await new PdfExporter().ExportAsync(manifest);

            Assert.NotNull(bytes);
            Assert.True(bytes.Length > 100, "PDF output is implausibly small");
            // PDF files start with the "%PDF" magic number.
            Assert.Equal(new byte[] { 0x25, 0x50, 0x44, 0x46 }, bytes[..4]);
        }

        [Fact]
        public async Task PdfExporter_RendersChart_ViaNativeSvg()
        {
            var manifest = new ReportManifest
            {
                Title = "Charts",
                Source = "charts.rptsql",
                Visuals = new List<VisualManifest>
                {
                    new()
                    {
                        Name = "Bars",
                        VisualType = "BAR",
                        Columns = ["Category", "Value"],
                        Rows = [["A", "5"], ["B", "20"], ["C", "36"]],
                        PlotPlan = ETL_SQL.Tests.Reporting.GrammarOfGraphics.GrammarOfGraphicsContractFixtures.PlotPlan()
                    },
                }
            };

            var bytes = await new PdfExporter().ExportAsync(manifest);

            Assert.Equal(new byte[] { 0x25, 0x50, 0x44, 0x46 }, bytes[..4]);
            // The chart is drawn as an image. When SVG rendering fails the exporter prints the rows
            // as a table instead, which is still a valid PDF.
            Assert.Equal(1, PdfText.ImagesPerPage(bytes).Sum());
            Assert.DoesNotContain("Category", string.Join(" ", PdfText.Pages(bytes)), System.StringComparison.Ordinal);
        }

        [Fact]
        public async Task PdfExporter_RendersFilterSelection_AndFormatsCells()
        {
            var manifest = new ReportManifest
            {
                Title = "Filtered",
                Source = "f.rptsql",
                Parameters = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
                {
                    ["@region"] = "West",
                },
                Visuals = new List<VisualManifest>
                {
                    new() { Name = "Region", VisualType = "SLICER",
                            Actions = new List<VisualActionManifest> { new() { Type = "SET_PARAMETER", ParameterName = "@region" } } },
                    new() { Name = "Rows", VisualType = "TABLE",
                            Columns = new List<string> { "label", "amount" },
                            Rows = new List<List<string?>> { new() { "x", "581.12099471939179253810846960" } } },
                }
            };

            var bytes = await new PdfExporter().ExportAsync(manifest);

            var text = string.Join(" ", PdfText.Pages(bytes));
            Assert.Matches(@"@region ?= ?West", text);
            // Without a column FORMAT the stored value prints unrounded, as in the CSV export (#185);
            // the PDF cell length cap, not rounding, keeps long values from overflowing.
            Assert.Contains("581.1209947", text, System.StringComparison.Ordinal);
            Assert.DoesNotContain("581.12 ", text, System.StringComparison.Ordinal);
        }

        [Fact]
        public async Task ReportPdfExporter_DefaultsToStaticPdf()
        {
            var manifest = new ReportManifest
            {
                Title = "Default PDF",
                Visuals = new List<VisualManifest>
                {
                    new() { Name = "Summary", VisualType = "CARD",
                            Columns = new List<string> { "metric" },
                            Rows = new List<List<string?>> { new() { "42" } } },
                }
            };

            var bytes = await new ReportPdfExporter().ExportAsync(manifest);

            Assert.True(bytes.Length > 100);
            Assert.Equal(new byte[] { 0x25, 0x50, 0x44, 0x46 }, bytes[..4]);
        }

        [Fact]
        public async Task ReportPdfExporter_AutoFallsBackToStaticWithWarning()
        {
            string? warning = null;
            var manifest = new ReportManifest
            {
                Title = "Auto PDF",
                Visuals = new List<VisualManifest>
                {
                    new() { Name = "Summary", VisualType = "CARD",
                            Columns = new List<string> { "metric" },
                            Rows = new List<List<string?>> { new() { "42" } } },
                }
            };

            var bytes = await new ReportPdfExporter().ExportAsync(
                manifest,
                new PdfExportOptions { Mode = PdfExportMode.Auto, Warn = message => warning = message });

            Assert.True(bytes.Length > 100);
            Assert.Equal(new byte[] { 0x25, 0x50, 0x44, 0x46 }, bytes[..4]);
            Assert.Contains("falling back to STATIC", warning);
        }

        [Theory]
        [InlineData(PdfExportMode.Hosted)]
        [InlineData(PdfExportMode.Browser)]
        public async Task ReportPdfExporter_ExplicitHighFidelityModesUseConfiguredExporter(PdfExportMode mode)
        {
            var manifest = new ReportManifest { Title = "Explicit PDF" };
            var expected = new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D };
            var exporter = new ReportPdfExporter(highFidelityExporter: new StubReportPdfExporter(expected));

            var bytes = await exporter.ExportAsync(manifest, new PdfExportOptions { Mode = mode, Host = "http://localhost/report" });

            Assert.Same(expected, bytes);
        }

        [Fact]
        public async Task ReportPdfExporter_AutoTriesConfiguredHighFidelityExporter()
        {
            var manifest = new ReportManifest { Title = "Auto PDF" };
            var expected = new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D };
            var exporter = new ReportPdfExporter(highFidelityExporter: new StubReportPdfExporter(expected));

            var bytes = await exporter.ExportAsync(manifest, new PdfExportOptions
            {
                Mode = PdfExportMode.Auto,
                Host = "http://localhost/report"
            });

            Assert.Same(expected, bytes);
        }

        [Fact]
        public async Task ReportPdfExporter_AutoFallsBackWhenHighFidelityExporterFails()
        {
            string? warning = null;
            var manifest = new ReportManifest
            {
                Title = "Auto PDF",
                Visuals = new List<VisualManifest>
                {
                    new() { Name = "Summary", VisualType = "CARD",
                            Columns = new List<string> { "metric" },
                            Rows = new List<List<string?>> { new() { "42" } } },
                }
            };
            var exporter = new ReportPdfExporter(highFidelityExporter: new ThrowingReportPdfExporter());

            var bytes = await exporter.ExportAsync(manifest, new PdfExportOptions
            {
                Mode = PdfExportMode.Auto,
                Host = "http://localhost/report",
                Warn = message => warning = message
            });

            Assert.True(bytes.Length > 100);
            Assert.Equal(new byte[] { 0x25, 0x50, 0x44, 0x46 }, bytes[..4]);
            Assert.Contains("falling back to STATIC", warning);
        }

        [Fact]
        public void PdfExporter_ResolvesTextVisualContentOption()
        {
            var visual = new VisualManifest
            {
                Name = "Narrative",
                VisualType = "TEXT",
                Options = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
                {
                    ["CONTENT"] = "Revenue grew **12%**.",
                },
            };

            Assert.Equal("Revenue grew **12%**.", ResolvePdfTextContent(visual));
        }

        [Fact]
        public void PdfExporter_ResolvesMappedTextVisualContent()
        {
            var visual = new VisualManifest
            {
                Name = "Narrative",
                VisualType = "TEXT",
                Columns = new List<string> { "content", "other" },
                Rows = new List<List<string?>> { new() { "Revenue grew 12%.", "ignored" } },
                Options = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
                {
                    ["mapping:content"] = "content",
                },
            };

            Assert.Equal("Revenue grew 12%.", ResolvePdfTextContent(visual));
        }

        [Fact]
        public void MarkdownRenderer_PreservesLongTableCellValues()
        {
            var longValue = "Customer note with enough detail to exceed the PDF table cell safety limit";
            var manifest = new ReportManifest
            {
                Title = "Markdown",
                Source = "markdown.rptsql",
                Visuals = new List<VisualManifest>
                {
                    new() { Name = "Rows", VisualType = "TABLE",
                            Columns = new List<string> { "note" },
                            Rows = new List<List<string?>> { new() { longValue } } },
                }
            };

            var markdown = new MarkdownRenderer().Render(manifest);

            Assert.Contains(longValue, markdown);
        }

        [Fact]
        public async Task PdfExporter_TallestBarOutsideLabel_IsRenderedUnclippedAbovePlotArea()
        {
            var path = Path.Combine(FindRepoRoot(), "samples", "00_QuickStart", "first_dashboard.rptsql");
            var manifest = await BuildManifestAsync(path);
            var bar = manifest.Visuals.Single(v => v.Name == "RegionalBarChart");

            var svg = new SvgChartRenderer().Render(bar)!;
            var clipEnd = svg.IndexOf("</g>", svg.IndexOf("plot-clip", StringComparison.Ordinal), StringComparison.Ordinal);
            var labelIndex = svg.IndexOf(">$18,500</text>", StringComparison.Ordinal);
            Assert.True(clipEnd > 0 && labelIndex > clipEnd,
                "OUTSIDE bar data labels must be emitted after closing the plot clip group.");

            // If $18,500 is clipped by Svg.Skia, removing that text produces identical rasterized PNG bytes.
            var withoutLabelSvg = svg.Replace(">$18,500</text>", "></text>", StringComparison.Ordinal);
            Assert.False(PdfExporter.SvgToPng(svg).SequenceEqual(PdfExporter.SvgToPng(withoutLabelSvg)),
                "Tallest bar label '$18,500' was clipped out of the rasterized PDF chart PNG.");
        }

        [Fact]
        public async Task PdfExporter_VisualHeading_StaysWithChartAcrossPageBreak()
        {
            var path = Path.Combine(FindRepoRoot(), "samples", "08_Reporting", "custom_statistical_financial_layers.rptsql");
            var manifest = await BuildManifestAsync(path);

            // Fix the available height so the two charts cannot share a page.
            manifest.Pages[0].PrintLayout = new() { PageSize = "Letter", Orientation = "Landscape" };
            var pdf = await new PdfExporter().ExportAsync(manifest);
            var pages = PdfText.Pages(pdf);
            var imagesPerPage = PdfText.ImagesPerPage(pdf);

            Assert.Equal(2, pages.Count);
            Assert.DoesNotContain("Box plot plus mean tick", pages[0], StringComparison.Ordinal);
            Assert.Contains("Candlestick plus volume", pages[0], StringComparison.Ordinal);
            Assert.Equal(1, imagesPerPage[0]);
            Assert.Contains("Box plot plus mean tick", pages[1], StringComparison.Ordinal);
            Assert.Equal(1, imagesPerPage[1]);
        }

        private static async Task<ReportManifest> BuildManifestAsync(string scriptPath)
        {
            var sql = await File.ReadAllTextAsync(scriptPath);
            var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            evaluator.RedirectOutput = true;
            evaluator.DisplayExecuteTree = false;
            await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
            return await new ManifestBuilder(evaluator).BuildAsync(scriptPath);
        }

        private static string FindRepoRoot()
        {
            var current = new DirectoryInfo(AppContext.BaseDirectory);
            while (current != null)
            {
                if (File.Exists(Path.Combine(current.FullName, "AGENTS.md")) && Directory.Exists(Path.Combine(current.FullName, "samples")))
                    return current.FullName;
                current = current.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate repository root.");
        }

        private static string? ResolvePdfTextContent(VisualManifest visual)
        {
            // TEXT content resolution now lives in the shared ReportVisualContent (used by both the
            // PDF and Markdown renderers); reach it by assembly type name since it is internal.
            var type = typeof(PdfExporter).Assembly.GetType("ETL_SQL.Reporting.ReportVisualContent");
            Assert.NotNull(type);
            var method = type!.GetMethod("ResolveTextContent", BindingFlags.Public | BindingFlags.Static);

            Assert.NotNull(method);
            return (string?)method!.Invoke(null, new object[] { visual });
        }

        private sealed class StubReportPdfExporter(byte[] bytes) : IReportPdfExporter
        {
            public Task<byte[]> ExportAsync(ReportManifest manifest, PdfExportOptions? options = null, CancellationToken cancellationToken = default) => Task.FromResult(bytes);
        }

        private sealed class ThrowingReportPdfExporter : IReportPdfExporter
        {
            public Task<byte[]> ExportAsync(ReportManifest manifest, PdfExportOptions? options = null, CancellationToken cancellationToken = default) =>
                throw new System.InvalidOperationException("boom");
        }
    }
}
