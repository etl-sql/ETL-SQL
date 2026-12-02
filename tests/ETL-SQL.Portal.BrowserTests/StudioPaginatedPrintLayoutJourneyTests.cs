using System.Globalization;
using System.Text.RegularExpressions;
using ETL_SQL.WorkstationEditor;
using Microsoft.Playwright;

namespace ETL_SQL.Portal.BrowserTests;

/// <summary>
/// ST61 (R17) — paginated print layout, through the page-setup controls, in Portal Studio as a
/// Publisher and in desktop Studio. The R16 products table is extended so the detail table spans
/// pages; the author sets A4, landscape and one-inch margins, adds a header, a footer and a break,
/// and the exported PDF itself is read: every page's size from its MediaBox, nothing drawn inside the
/// side margins, the header and footer on every page, and every row whole on exactly one page in
/// order — including the row that opens the second page of the table.
/// </summary>
public sealed partial class StudioPaginatedJourneyTests
{
    private const string PrintHeader = "Product price list";
    private const string PrintFooter = "Prices in USD";
    private const decimal PrintMarginInches = 1.0m;

    // A4 is 210 x 297 mm. Landscape swaps the sides the reader sees.
    private const double A4ShortPoints = 595.28;
    private const double A4LongPoints = 841.89;

    /// <summary>The R16 products, then enough more that the detail table cannot fit on one page.</summary>
    private static readonly SeededProduct[] PrintProducts =
    [
        .. R16Products,
        .. Enumerable.Range(1, 85).Select(index => new SeededProduct(
            $"Part {index:000}",
            index % 2 == 0 ? "Hardware" : "Electronics",
            10m + index + (index % 4) * 0.25m)),
    ];

    [Fact]
    public async Task PortalPublisher_PaginatedPrintLayout_SizesMarginsBandsAndPageBoundaries()
    {
        var dbPath = Path.Combine(fixture.Factory.TempDir, $"st61-products-{Guid.NewGuid():N}.db");
        var target = await SeedR16ProductsDatabaseAsync(dbPath, PrintProducts);
        var alias = $"paginated_st61_{Guid.NewGuid():N}";

        await using (var setup = await fixture.NewSessionAsync())
        {
            await fixture.SignInAsync(setup.Page);
            await CreateSharedSqliteConnectionAsync(setup.Page, alias, target);
        }

        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        var authorId = await SignInAsPublisherAsync(page);
        await GrantConnectionUseAsync(alias, authorId);
        var reportId = await CreateMinimalPaginatedReportAsync(page, authorId);

        await page.GotoWithDiagnosticsAsync($"/studio.html?reportId={reportId}");
        await WaitForStudioAsync(page);
        await page.Locator("[data-workflow-step='parameter']").WaitForAsync(new LocatorWaitForOptions { Timeout = 20_000 });

        await AuthorPrintLayoutAsync(session, alias);
        await AssertPrintedLayoutAsync(session);
        Assert.Empty(session.PageErrors);
    }

    [Fact]
    public async Task DesktopStudio_PaginatedPrintLayout_SizesMarginsBandsAndPageBoundaries()
    {
        using var workspace = new StudioTempWorkspace();
        var target = await SeedR16ProductsDatabaseAsync(Path.Combine(workspace.Root, "st61-products.db"), PrintProducts);
        const string alias = "st61_products";
        var file = Path.Combine(workspace.Root, "price-list.rptsql");
        await File.WriteAllTextAsync(file, $"""
            CREATE CONNECTION {alias} AS SQLITE('{target.Replace("'", "''", StringComparison.Ordinal)}', ENCRYPT=OFF);
            CREATE PAGE [Main] AS PAGINATED (
              LAYOUT (STRUCTURE = '.')
            );
            """);

        var token = $"st61-desktop-{Guid.NewGuid():N}";
        await using var host = WorkstationEditorApp.Create([], new WorkstationEditorOptions(
            workspace.Root, file, 0, false, token, StudioMode: true, InstanceId: Guid.NewGuid().ToString("D")));
        await host.StartAsync();

        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        await page.GotoWithDiagnosticsAsync($"{WorkstationEditorApp.GetListeningUrl(host)}/studio?token={token}");
        await WaitForStudioAsync(page);
        await page.Locator("[data-workflow-step='parameter']").WaitForAsync(new LocatorWaitForOptions { Timeout = 20_000 });

        await AuthorPrintLayoutAsync(session, alias);
        await AssertPrintedLayoutAsync(session);
        Assert.Empty(session.PageErrors);
    }

    // ── The journey, the same on both hosts ──────────────────────────────────

    private static async Task AuthorPrintLayoutAsync(BrowserSession session, string alias)
    {
        var page = session.Page;
        await AuthorR16PaginatedReportAsync(session, alias, PrintProducts.Length);

        // Step 5 · A header and a footer of the author's own, and a break after the details.
        await page.Locator("[data-workflow-step='furniture']").ClickAsync();
        await page.Locator("[data-furniture-add='header']").CheckAsync();
        await page.Locator("[data-band-text='header']").FillAsync(PrintHeader);
        await page.Locator("[data-furniture-add='footer']").CheckAsync();
        await page.Locator("[data-band-text='footer']").FillAsync(PrintFooter);
        await page.Locator("[data-furniture-break]").CheckAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        await WaitForScriptAsync(page, "BAND = HEADER", "the page header band");
        await WaitForScriptAsync(page, "BAND = FOOTER", "the page footer band");
        await WaitForScriptAsync(page, "PAGE_BREAK_AFTER = ON", "the page break after the details");
        await WaitForDialogClosedAsync(page);

        // Step 6 · Page setup, one control at a time, each written before the next is touched.
        await page.Locator("[data-page-setup='pageSize']").SelectOptionAsync("A4");
        await WaitForScriptAsync(page, "PAGE_SIZE = 'A4'", "the page size");
        await page.Locator("[data-page-setup='orientation']").SelectOptionAsync("LANDSCAPE");
        await WaitForScriptAsync(page, "ORIENTATION = 'LANDSCAPE'", "the orientation");
        var margin = page.Locator("[data-page-setup='margin']");
        await margin.FillAsync(PrintMarginInches.ToString(CultureInfo.InvariantCulture));
        await margin.PressAsync("Tab");
        await WaitForScriptAsync(page, "MARGINS = (1, 1, 1, 1)", "the margins");
    }

    private static async Task AssertPrintedLayoutAsync(BrowserSession session)
    {
        var pdf = await ExportPdfBytesAsync(session, "@category", "All");
        using var stream = new MemoryStream(pdf);
        using var document = PdfSharp.Pdf.IO.PdfReader.Open(stream, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        var pages = Enumerable.Range(0, document.PageCount).Select(index => PrintedLines(document.Pages[index])).ToList();
        var margin = (double)PrintMarginInches * 72;
        var bodyTop = A4ShortPoints - margin;
        string Where(int index) => $"Page {index + 1} of {pages.Count}: {string.Join(" / ", pages[index].Select(line => line.Text))}";

        for (var index = 0; index < pages.Count; index++)
        {
            // A4 landscape, as drawn: the MediaBox itself is wide, not a portrait box rotated for viewing.
            var page = document.Pages[index];
            Assert.Equal(A4LongPoints, page.MediaBox.Width, 0.5);
            Assert.Equal(A4ShortPoints, page.MediaBox.Height, 0.5);
            Assert.Equal(0, page.Rotate);

            // The author's own bands on every page, in the margins above and below the body.
            var lines = pages[index];
            var header = Assert.Single(lines, line => line.Text == PrintHeader);
            var footer = Assert.Single(lines, line => line.Text == PrintFooter);
            Assert.True(header.Y > bodyTop, $"The header sits at y={header.Y:0.0}, inside the body. {Where(index)}");
            Assert.True(footer.Y < margin, $"The footer sits at y={footer.Y:0.0}, inside the body. {Where(index)}");

            // Nothing in the side margins, nothing of the body in the top or bottom one.
            foreach (var line in lines)
            {
                Assert.True(line.X >= margin - 0.5, $"'{line.Text}' starts at x={line.X:0.0}, inside the left margin. {Where(index)}");
                Assert.True(line.X <= A4LongPoints - margin, $"'{line.Text}' starts at x={line.X:0.0}, inside the right margin. {Where(index)}");
                if (line == header || line == footer) continue;
                Assert.True(line.Y >= margin && line.Y <= bodyTop,
                    $"'{line.Text}' is drawn at y={line.Y:0.0}, outside the body between {margin} and {bodyTop:0.0}. {Where(index)}");
            }

            // A page is never only its bands: the break after the detail table, which ends the
            // report, used to print one.
            Assert.True(lines.Count > 2, $"A page with nothing but its header and footer. {Where(index)}");
            Assert.DoesNotContain(lines, line => line.Text.Contains("{{", StringComparison.Ordinal));
        }

        // An untitled report is titled from its source's name on both hosts. The Portal used to
        // pass the script itself as that name, and the PDF opened with a run of its PRINT_LAYOUT.
        Assert.Equal("preview", pages[0].First(line => line.Text != PrintHeader).Text);

        // Every row whole on one line, printed exactly once, in order.
        var rows = PrintProducts.Select(product =>
            $"{product.ProductName} {product.Category} {FormatWholeOrDecimal(product.Price)}").ToList();
        var printed = pages
            .SelectMany((lines, index) => lines.Select(line => (Page: index, line.Text)))
            .Where(line => rows.Contains(line.Text))
            .ToList();
        Assert.Equal(rows, printed.Select(line => line.Text));
        Assert.Contains(pages[^1], line => line.Text == FormatWholeOrDecimal(PrintProducts.Sum(product => product.Price)));

        // The table crosses at least one page. At each crossing the next page repeats the column
        // headings and then carries on with the very next row: none dropped, none printed twice.
        var crossings = printed.Zip(printed.Skip(1)).Where(pair => pair.First.Page != pair.Second.Page).ToList();
        Assert.NotEmpty(crossings);
        foreach (var (last, first) in crossings)
        {
            Assert.Equal(last.Page + 1, first.Page);
            var next = pages[first.Page];
            var headings = next.FindIndex(line => line.Text == "ProductName Category Price");
            var opening = next.FindIndex(line => line.Text == first.Text);
            Assert.True(headings >= 0 && headings < opening,
                $"Page {first.Page + 1} continues the table at '{first.Text}' without its column headings. {Where(first.Page)}");
            Assert.Equal(rows.IndexOf(last.Text) + 1, rows.IndexOf(first.Text));
        }
    }

    private sealed record PrintedLine(double X, double Y, string Text);

    /// <summary>
    /// The lines drawn on one PDF page, top to bottom: words on one baseline joined by a space, each
    /// line placed at its first word. Reads the <c>Td</c>/<c>Tm</c> moves and <c>Tj</c> strings the
    /// static exporter writes; a shallow reader, not a PDF text extractor.
    /// </summary>
    private static List<PrintedLine> PrintedLines(PdfSharp.Pdf.PdfPage page)
    {
        var content = new System.Text.StringBuilder();
        for (var index = 0; index < page.Contents.Elements.Count; index++)
            content.Append(System.Text.Encoding.Latin1.GetString(page.Contents.Elements.GetDictionary(index)?.Stream?.UnfilteredValue ?? []));

        static double Number(Group group) => double.Parse(group.Value, CultureInfo.InvariantCulture);
        var words = new List<(double X, double Y, string Text)>();
        double x = 0, y = 0;
        foreach (Match match in PdfTextOperators().Matches(content.ToString()))
        {
            if (match.Value == "BT") (x, y) = (0, 0);
            else if (match.Groups["dx"].Success) (x, y) = (x + Number(match.Groups["dx"]), y + Number(match.Groups["dy"]));
            else if (match.Groups["tx"].Success) (x, y) = (Number(match.Groups["tx"]), Number(match.Groups["ty"]));
            else words.Add((x, y, match.Groups["text"].Value));
        }

        return [.. words
            .GroupBy(word => Math.Round(word.Y, 1))
            .OrderByDescending(line => line.Key)
            .Select(line => new PrintedLine(
                line.Min(word => word.X),
                line.Key,
                string.Join(' ', line.OrderBy(word => word.X).Select(word => word.Text)).Trim()))];
    }

    [GeneratedRegex(@"\bBT\b|(?<dx>-?[\d.]+)\s+(?<dy>-?[\d.]+)\s+Td\b|(?:-?[\d.]+\s+){4}(?<tx>-?[\d.]+)\s+(?<ty>-?[\d.]+)\s+Tm\b|\((?<text>(?:\\.|[^\\()])*)\)\s*Tj")]
    private static partial Regex PdfTextOperators();

    private static async Task<byte[]> ExportPdfBytesAsync(BrowserSession session, string parameterName, string parameterValue)
    {
        var page = session.Page;
        await page.Locator("[data-workflow-step='export']").ClickAsync();
        var downloadTask = page.WaitForDownloadAsync(new PageWaitForDownloadOptions { Timeout = 60_000 });
        await page.Locator("[data-dialog-action='export']").ClickAsync();
        var answer = page.Locator($"[data-parameter-answer='{parameterName}']");
        await answer.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await answer.FillAsync(parameterValue);
        await page.Locator("[data-dialog-action='accept']").ClickAsync();

        return await DownloadBytesAsync(await downloadTask);
    }
}
