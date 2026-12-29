using System.Globalization;
using System.Text.Json;
using ETL_SQL.Portal.Data;
using ETL_SQL.WorkstationEditor;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace ETL_SQL.Portal.BrowserTests;

/// <summary>
/// The SSRS-like paginated journey, driven from the GUI on a production host.
///
/// <para>A parameterized grouped report with details, totals, a page header and footer, a page
/// break, and a PDF that really has more than one page — built through the paginated workflow's own
/// numbered steps, which is the surface Studio offers for exactly this, and then handed to
/// <see cref="StudioCertification"/>.</para>
///
/// <para><b>Why the Portal.</b> A paginated report is a catalog artifact: it is published, granted,
/// subscribed to, and exported from the Portal. The desktop host serves the same routes and the
/// SSIS journey certifies it; running this one against the Portal is what makes the pair of
/// certified journeys cover both hosts rather than one twice.</para>
///
/// <para><b>The PDF is read, not just requested.</b> A 200 with some bytes proves the route answered.
/// The phase asks for a <i>correct multi-page</i> PDF, so the download is parsed far enough to count
/// its page objects and assert there is more than one — otherwise a one-page PDF of a truncated
/// report passes a test named for pagination.</para>
/// </summary>
[Trait("Category", "Browser")]
[Collection(StudioAuthoringCollection.Name)]
public sealed partial class StudioPaginatedJourneyTests(StudioAuthoringFixture fixture) : IDisposable
{
    private sealed record SeededProduct(string ProductName, string Category, decimal Price);

    private static readonly SeededProduct[] R16Products =
    [
        new("Widget Alpha", "Hardware", 12.50m),
        new("Widget Beta", "Hardware", 27.50m),
        new("Widget Gamma", "Hardware", 65.00m),
        new("Gadget Delta", "Electronics", 45.25m),
        new("Gadget Epsilon", "Electronics", 134.75m),
    ];

    public void Dispose() => SqliteConnection.ClearAllPools();
    [Fact]
    public async Task Certifies_TheSsrsLikePaginatedJourney()
    {
        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        await fixture.SignInAsync(page);

        var alias = $"paginated_{Guid.NewGuid():N}";
        await CreateSharedConnectionAsync(page, alias);
        var reportId = await CreateReportAsync(page, alias);

        await page.GotoWithDiagnosticsAsync($"/studio.html?reportId={reportId}");
        await WaitForStudioAsync(page);

        // The workflow bar only appears once Studio knows this is a paginated report. The seeded
        // script says so with `AS PAGINATED`, so it is inferred rather than asked.
        await page.Locator("[data-workflow-step='parameter']").WaitForAsync(
            new LocatorWaitForOptions { Timeout = 20_000 });

        // ── Step 1 · Choose data ─────────────────────────────────────────────
        await page.Locator("[data-activity='catalog']").ClickAsync();
        await page.Locator($"[data-connection='{alias}']").ClickAsync();
        await page.Locator("[data-table='Products']").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => window.__STUDIO__.state.documents[0].studioContext.snapshot?.rowCount > 0",
            null, new PageWaitForFunctionOptions { Timeout = 20_000 });

        // ── Step 2 · Define parameters ───────────────────────────────────────
        await page.Locator("[data-workflow-step='parameter']").ClickAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        // Only the name. The form already defaults the type to VARCHAR and the value to 'All', and
        // filling a second field re-rendered the form mid-edit and concatenated the two values into
        // the name box.
        await page.Locator("[data-parameter-name]").FillAsync("category");
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        try
        {
            await page.WaitForFunctionAsync(
                "() => window.__STUDIO__.state.editorInstance.getValue().includes('DECLARE @category')",
                null, new PageWaitForFunctionOptions { Timeout = 15_000 });
        }
        catch (TimeoutException exception)
        {
            var box = await page.Locator("[data-modal-box]").InnerHTMLAsync();
            var toasts = await page.Locator(".etlsql-feedback-toast").AllInnerTextsAsync();
            throw new Xunit.Sdk.XunitException(
                $"PARAM STEP. Toasts: {string.Join(" | ", toasts)}{Environment.NewLine}Dialog:{Environment.NewLine}{box[..Math.Min(box.Length, 2500)]}",
                exception);
        }
        await CloseDialogAsync(page);

        // A parameter nothing reads is a prompt with no effect, so the staging query is pointed at
        // it. The declaration has to exist first, which is why this is not in the seeded script.
        await page.EvaluateAsync(
            """
            () => {
                const editor = window.__STUDIO__.state.editorInstance;
                editor.setValue(editor.getValue().replace(
                    'INTO #catalog FROM',
                    "INTO #catalog FROM"));
                editor.setValue(editor.getValue().replace(
                    /(INTO #catalog FROM [^;]+);/,
                    "$1 WHERE @category = 'All' OR Category = @category;"));
            }
            """);
        await page.WaitForFunctionAsync(
            "() => window.__STUDIO__.state.editorInstance.getValue().includes('OR Category = @category')",
            null, new PageWaitForFunctionOptions { Timeout = 10_000 });

        // ── Step 3 · Groups and details ──────────────────────────────────────
        await page.Locator("[data-workflow-step='details']").ClickAsync();
        var matrix = page.Locator("[data-details-matrix]");
        await matrix.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await matrix.CheckAsync();
        await page.Locator("[data-details-group]").SelectOptionAsync("Category");
        await page.Locator("[data-details-measure]").SelectOptionAsync("Price");
        foreach (var column in new[] { "ProductName", "Category", "Price" })
            await page.Locator($"[data-detail-column='{column}']").CheckAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        await WaitForScriptAsync(page, "CREATE VISUAL", "the detail bands");

        // ── Step 4 · Totals ──────────────────────────────────────────────────
        await page.Locator("[data-workflow-step='totals']").ClickAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        await WaitForScriptAsync(page, "GRAND_TOTAL", "the grand total");

        // The bands are written against the sampled table, because that is what the author picked in
        // step 1 — so at this point the parameter filters #catalog and nothing renders from it. A
        // prompt that changes nothing on the page is not a parameterized report, so the bands are
        // pointed at the staged table, which is the one the parameter governs.
        // The rewrite below only means something if the bands really did write a subquery source.
        // Asserting that first is what keeps the negative wait honest: `!includes(...)` is satisfied
        // by a script that never contained the text, so on its own it would go quiet — not red — the
        // day step 3 stops writing one, and this step would silently stop testing anything.
        var beforeRewrite = await page.EvaluateAsync<string>(
            "() => window.__STUDIO__.state.editorInstance.getValue()");
        Assert.Contains("SOURCE = (SELECT", beforeRewrite, StringComparison.Ordinal);

        await page.EvaluateAsync(
            """
            () => {
                const editor = window.__STUDIO__.state.editorInstance;
                editor.setValue(editor.getValue().replace(/\(SELECT \* FROM [^)]+\)/g, '#catalog'));
            }
            """);
        await page.WaitForFunctionAsync(
            "() => !window.__STUDIO__.state.editorInstance.getValue().includes('SOURCE = (SELECT')",
            null, new PageWaitForFunctionOptions { Timeout = 10_000 });

        // ── Step 5 · Header, footer and page break ───────────────────────────
        await page.Locator("[data-workflow-step='furniture']").ClickAsync();
        await page.Locator("[data-furniture-add='header']").CheckAsync();
        await page.Locator("[data-furniture-add='footer']").CheckAsync();
        await page.Locator("[data-furniture-break]").CheckAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        // Real bands, not ordinary visuals that happen to be called header and footer.
        await WaitForScriptAsync(page, "BAND = HEADER", "the page header band");
        await WaitForScriptAsync(page, "BAND = FOOTER", "the page footer band");

        // ── Step 6 · Page setup ──────────────────────────────────────────────
        await page.Locator("[data-page-setup='pageSize']").SelectOptionAsync("A4");
        await page.Locator("[data-page-setup='orientation']").SelectOptionAsync("LANDSCAPE");
        await WaitForScriptAsync(page, "A4", "the page size");

        // ── Step 8 · Export a PDF ────────────────────────────────────────────
        await page.Locator("[data-workflow-step='export']").ClickAsync();
        var downloadTask = page.WaitForDownloadAsync(new PageWaitForDownloadOptions { Timeout = 60_000 });
        await page.Locator("[data-dialog-action='export']").ClickAsync();

        // The export asks for the parameter it is about to run with.
        var answer = page.Locator("[data-parameter-answer='@category']");
        await answer.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await answer.FillAsync("All");
        await page.Locator("[data-dialog-action='accept']").ClickAsync();

        IDownload download;
        try
        {
            download = await downloadTask;
        }
        catch (TimeoutException exception)
        {
            var toasts = await page.Locator(".etlsql-feedback-toast").AllInnerTextsAsync();
            var box = await page.Locator("[data-modal-box]").InnerTextAsync();
            var why = await page.EvaluateAsync<string>(
                """
                async () => {
                    const { auth } = await import('/js/api.js');
                    const response = await fetch('/api/designer/preview/pdf', {
                        method: 'POST',
                        headers: { Authorization: `Bearer ${auth.getToken()}`, 'Content-Type': 'application/json' },
                        body: JSON.stringify({
                            script: window.__STUDIO__.state.editorInstance.getValue(),
                            page: null,
                            parameters: { '@category': 'All' },
                        }),
                    });
                    return response.status + ' ' + (await response.text()).slice(0, 600);
                }
                """);
            throw new Xunit.Sdk.XunitException(
                $"Export produced no file. Toasts: {(toasts.Count == 0 ? "(nothing)" : string.Join(" | ", toasts))}"
                + $"{Environment.NewLine}Dialog: {box[..Math.Min(box.Length, 600)]}"
                + $"{Environment.NewLine}Failed requests: {string.Join(" | ", session.FailedRequests)}"
                + $"{Environment.NewLine}Route said: {why}"
                + $"{Environment.NewLine}Script:{Environment.NewLine}{await page.EvaluateAsync<string>("() => window.__STUDIO__.state.editorInstance.getValue()")}", exception);
        }
        var pdf = await DownloadBytesAsync(download);
        Assert.True(pdf.Length > 1024, $"The exported PDF is {pdf.Length} bytes, which is not a report.");
        var pages = CountPdfPages(pdf);
        Assert.True(pages > 1,
            $"The exported PDF has {pages} page(s). A paginated report of 120 grouped rows with a "
            + "page break after its details is not one page, so either the break or the pagination "
            + "did not reach the renderer.");

        // The footer the helper wrote prints on every page, numbered, with nothing left in braces.
        using var stream = new MemoryStream(pdf);
        using var document = PdfSharp.Pdf.IO.PdfReader.Open(stream, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        for (var index = 0; index < document.PageCount; index++)
        {
            var text = PageText(document.Pages[index]);
            Assert.Matches($@"Page ?{index + 1} ?of ?{document.PageCount}", text);
            Assert.DoesNotContain("{{", text, StringComparison.Ordinal);
            // The built-in footer also says "Page N of M", so the band is told apart by what it
            // replaces: the default "Generated:" line is gone, and the header's date is there.
            Assert.DoesNotContain("Generated:", text, StringComparison.Ordinal);
            Assert.True(System.Text.RegularExpressions.Regex.IsMatch(text, @"\d{4}- ?\d{2}- ?\d{2}"), $"Page {index + 1} has no header date: {text}");
        }

        // ── Save, reload, certify ────────────────────────────────────────────
        await page.Locator("[data-action='save']").ClickAsync();
        await page.WaitForFunctionAsync("() => window.__STUDIO__.state.documents[0].isDirty === false");

        var reloaded = await page.EvaluateAsync<string>(
            """
            async id => {
                const { auth } = await import('/js/api.js');
                const response = await fetch(`/api/reports/${id}/script-content`, {
                    headers: { Authorization: `Bearer ${auth.getToken()}` }
                });
                if (!response.ok) throw new Error(`script-content returned ${response.status}`);
                const payload = await response.json();
                return payload.scriptText ?? payload.script ?? payload.content ?? '';
            }
            """, reportId);

        Assert.Contains("DECLARE @category", reloaded, StringComparison.Ordinal);
        Assert.Contains("PAGINATED", reloaded, StringComparison.OrdinalIgnoreCase);
        StudioCertification.Certify(
            new CertifiedArtifact("SSRS-like paginated", StudioHost.Portal, $"report-{reportId}.rptsql", reloaded),
            reloaded);
        Assert.Empty(session.PageErrors);
    }

    [Fact]
    public async Task OrdinaryAuthor_GuidedParameterBinding_FiltersPaginatedPdfWithoutEditorRewrites()
    {
        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        var alias = $"paginated_r15_{Guid.NewGuid():N}";
        await using (var setup = await fixture.NewSessionAsync())
        {
            await fixture.SignInAsync(setup.Page);
            await CreateSharedConnectionAsync(setup.Page, alias);
        }

        var authorId = await SignInAsPublisherAsync(page);
        await GrantConnectionUseAsync(alias, authorId);
        var reportId = await CreateMinimalPaginatedReportAsync(page, authorId);

        await page.GotoWithDiagnosticsAsync($"/studio.html?reportId={reportId}");
        await WaitForStudioAsync(page);
        await page.Locator("[data-workflow-step='parameter']").WaitForAsync(
            new LocatorWaitForOptions { Timeout = 20_000 });

        // ── Step 1 · Choose data ─────────────────────────────────────────────
        await page.Locator("[data-activity='catalog']").ClickAsync();
        await page.Locator($"[data-connection='{alias}']").ClickAsync();
        await page.Locator("[data-table='Products']").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => window.__STUDIO__.state.documents[0].studioContext.snapshot?.rowCount > 0",
            null, new PageWaitForFunctionOptions { Timeout = 20_000 });

        var categories = await page.EvaluateAsync<string[]>(
            """
            () => {
                const rows = window.__STUDIO__.state.documents[0].studioContext.snapshot?.rows ?? [];
                return [...new Set(rows.map(row => String(row.Category ?? '')).filter(Boolean))];
            }
            """);
        Assert.True(categories.Length >= 2, $"Expected at least two product categories in MOCKDB.Products, got: {string.Join(", ", categories)}");
        var targetCategory = categories[0];
        var otherCategories = categories.Skip(1).ToArray();

        // ── Step 2 · Define parameter bound to Category (no editor.setValue) ─
        await page.Locator("[data-workflow-step='parameter']").ClickAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        await page.Locator("[data-parameter-name]").FillAsync("category");
        await page.Locator("[data-parameter-filter-column]").SelectOptionAsync("Category");
        Assert.True(await page.Locator("[data-parameter-all-wildcard]").IsCheckedAsync());
        await page.Locator("[data-dialog-action='add']").ClickAsync();

        try
        {
            await WaitForScriptAsync(page, "DECLARE @category", "the @category parameter");
            await WaitForScriptAsync(page, "CREATE DATASET &filtered_products", "the parameter-filtered dataset");
            await WaitForScriptAsync(page, "Category = @category", "the parameter filter predicate");
        }
        catch (Xunit.Sdk.XunitException ex)
        {
            throw new Xunit.Sdk.XunitException(
                $"{ex.Message}{Environment.NewLine}PageErrors: {string.Join(" | ", session.PageErrors)}"
                + $"{Environment.NewLine}FailedRequests: {string.Join(" | ", session.FailedRequests)}", ex);
        }
        await CloseDialogAsync(page);

        // ── Step 3 · Groups and details (defaults to &filtered_products) ─────
        await page.Locator("[data-workflow-step='details']").ClickAsync();
        var matrix = page.Locator("[data-details-matrix]");
        await matrix.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        var sourceSelect = page.Locator("[data-details-source]");
        Assert.Equal("&filtered_products", await sourceSelect.InputValueAsync());
        await matrix.CheckAsync();
        await page.Locator("[data-details-group]").SelectOptionAsync("Category");
        await page.Locator("[data-details-measure]").SelectOptionAsync("Price");
        foreach (var column in new[] { "ProductName", "Category", "Price" })
            await page.Locator($"[data-detail-column='{column}']").CheckAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        await WaitForScriptAsync(page, "CREATE VISUAL", "the detail bands");

        var afterDetails = await page.EvaluateAsync<string>(
            "() => window.__STUDIO__.state.editorInstance.getValue()");
        Assert.Contains("SOURCE = &filtered_products", afterDetails, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SOURCE = (SELECT", afterDetails, StringComparison.OrdinalIgnoreCase);

        // ── Step 4 · Totals ──────────────────────────────────────────────────
        await page.Locator("[data-workflow-step='totals']").ClickAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        await WaitForScriptAsync(page, "GRAND_TOTAL", "the grand total");

        // ── Step 5 · Header, footer and page break ───────────────────────────
        await page.Locator("[data-workflow-step='furniture']").ClickAsync();
        await page.Locator("[data-furniture-add='header']").CheckAsync();
        await page.Locator("[data-furniture-add='footer']").CheckAsync();
        await page.Locator("[data-furniture-break]").CheckAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        await WaitForScriptAsync(page, "BAND = HEADER", "the page header band");
        await WaitForScriptAsync(page, "BAND = FOOTER", "the page footer band");

        // ── Step 6 · Page setup ──────────────────────────────────────────────
        await page.Locator("[data-page-setup='pageSize']").SelectOptionAsync("A4");
        await page.Locator("[data-page-setup='orientation']").SelectOptionAsync("LANDSCAPE");
        await WaitForScriptAsync(page, "A4", "the page size");

        // ── Step 8 · Export PDF with @category = 'All' vs concrete category ──
        var (allPages, allText) = await ExportAndReadPdfAsync(session, "@category", "All");
        Assert.True(allPages > 1, $"Expected multi-page PDF for 'All', got {allPages} page(s).");
        Assert.Contains(targetCategory, allText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(otherCategories, category => allText.Contains(category, StringComparison.OrdinalIgnoreCase));

        var (filteredPages, filteredText) = await ExportAndReadPdfAsync(session, "@category", targetCategory);
        Assert.True(filteredPages >= 1, $"Expected at least 1 page for '{targetCategory}', got {filteredPages}.");
        Assert.True(filteredPages < allPages,
            $"Filtered PDF ({filteredPages} pages for '{targetCategory}') should have fewer pages than 'All' ({allPages} pages).");
        Assert.Contains(targetCategory, filteredText, StringComparison.OrdinalIgnoreCase);
        foreach (var excluded in otherCategories)
            Assert.DoesNotContain(excluded, filteredText, StringComparison.OrdinalIgnoreCase);

        // ── Save, reload, certify ────────────────────────────────────────────
        var preSaveScript = await page.EvaluateAsync<string>(
            "() => window.__STUDIO__.state.editorInstance.getValue()");
        await page.Locator("[data-action='save']").ClickAsync();
        await page.WaitForFunctionAsync("() => window.__STUDIO__.state.documents[0].isDirty === false");

        var reloaded = await page.EvaluateAsync<string>(
            """
            async id => {
                const { auth } = await import('/js/api.js');
                const response = await fetch(`/api/reports/${id}/script-content`, {
                    headers: { Authorization: `Bearer ${auth.getToken()}` }
                });
                if (!response.ok) throw new Error(`script-content returned ${response.status}`);
                const payload = await response.json();
                return payload.scriptText ?? payload.script ?? payload.content ?? '';
            }
            """, reportId);

        Assert.Equal(
            preSaveScript.Replace("\r\n", "\n", StringComparison.Ordinal),
            reloaded.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Contains("DECLARE @category", reloaded, StringComparison.Ordinal);
        Assert.Contains("CREATE DATASET &filtered_products", reloaded, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SOURCE = (SELECT", reloaded, StringComparison.OrdinalIgnoreCase);
        StudioCertification.Certify(
            new CertifiedArtifact("SSRS-like paginated (R15 guided)", StudioHost.Portal, $"report-{reportId}.rptsql", reloaded),
            reloaded);
        Assert.Empty(session.PageErrors);
    }

    [Fact]
    public async Task PortalPublisher_PaginatedDetailRowsAndTotals_PersistAcrossReopenForAllAndFilteredCategory()
    {
        var dbPath = Path.Combine(fixture.Factory.TempDir, $"r16-products-{Guid.NewGuid():N}.db");
        var target = await SeedR16ProductsDatabaseAsync(dbPath);
        var alias = $"paginated_r16_{Guid.NewGuid():N}";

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
        await page.Locator("[data-workflow-step='parameter']").WaitForAsync(
            new LocatorWaitForOptions { Timeout = 20_000 });

        await AuthorR16PaginatedReportAsync(session, alias);

        // Save, verify host-persisted bytes, then reopen the report in Studio.
        var preSaveScript = await ScriptAsync(page);
        await page.Locator("[data-action='save']").ClickAsync();
        await page.WaitForFunctionAsync("() => window.__STUDIO__.state.documents[0].isDirty === false");

        var savedScript = await FetchPortalReportScriptAsync(page, reportId);
        Assert.Equal(NormalizeEndings(preSaveScript), NormalizeEndings(savedScript));

        await page.GotoWithDiagnosticsAsync($"/studio.html?reportId={reportId}");
        await WaitForStudioAsync(page);
        await page.Locator("[data-workflow-step='preview']").WaitForAsync(
            new LocatorWaitForOptions { Timeout = 20_000 });

        var reopenedScript = await ScriptAsync(page);
        Assert.Equal(NormalizeEndings(preSaveScript), NormalizeEndings(reopenedScript));
        AssertR16Bindings(reopenedScript);

        // Verify group summary, detail rows, and grand total after reopening for All and Hardware.
        await VerifyR16PreviewAndPdfAsync(session, "All", R16Products);
        await VerifyR16PreviewAndPdfAsync(session, "Hardware",
            R16Products.Where(p => p.Category == "Hardware").ToArray());

        StudioCertification.Certify(
            new CertifiedArtifact("R16 paginated detail rows and totals", StudioHost.Portal, $"report-{reportId}.rptsql", preSaveScript),
            savedScript);
        Assert.Empty(session.PageErrors);
    }

    [Fact]
    public async Task DesktopStudio_PaginatedDetailRowsAndTotals_PersistAcrossReopenForAllAndFilteredCategory()
    {
        using var workspace = new StudioTempWorkspace();
        var dbPath = Path.Combine(workspace.Root, "r16-products.db");
        var target = await SeedR16ProductsDatabaseAsync(dbPath);
        const string alias = "r16_products";
        var file = Path.Combine(workspace.Root, "paginated-r16.rptsql");
        var initialScript = $"""
            CREATE CONNECTION {alias} AS SQLITE('{target.Replace("'", "''", StringComparison.Ordinal)}', ENCRYPT=OFF);
            CREATE PAGE [Main] AS PAGINATED (
              LAYOUT (STRUCTURE = '.')
            );
            """;
        await File.WriteAllTextAsync(file, initialScript);

        var token = $"r16-desktop-{Guid.NewGuid():N}";
        await using var host = WorkstationEditorApp.Create(
            [],
            new WorkstationEditorOptions(workspace.Root, file, 0, false, token,
                StudioMode: true, InstanceId: Guid.NewGuid().ToString("D")));
        await host.StartAsync();

        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        var studioUrl = $"{WorkstationEditorApp.GetListeningUrl(host)}/studio?token={token}";
        await page.GotoWithDiagnosticsAsync(studioUrl);
        await WaitForStudioAsync(page);
        await page.Locator("[data-workflow-step='parameter']").WaitForAsync(
            new LocatorWaitForOptions { Timeout = 20_000 });

        await AuthorR16PaginatedReportAsync(session, alias);

        // Save, verify file on disk, then reopen the report in Desktop Studio.
        var preSaveScript = await ScriptAsync(page);
        await page.Locator("[data-action='save']").ClickAsync();
        try
        {
            await page.WaitForFunctionAsync("() => window.__STUDIO__.state.documents[0].isDirty === false",
                null, new PageWaitForFunctionOptions { Timeout = 15_000 });
        }
        catch (TimeoutException ex)
        {
            var toasts = await page.Locator(".etlsql-feedback-toast").AllInnerTextsAsync();
            var modal = await page.Locator("[data-modal-box]").InnerTextAsync();
            var docInfo = await page.EvaluateAsync<string>(
                "() => JSON.stringify({ path: window.__STUDIO__.state.documents[0]?.path, isDirty: window.__STUDIO__.state.documents[0]?.isDirty, canSave: window.__STUDIO__.state.documents[0]?.canSave })");
            throw new Xunit.Sdk.XunitException(
                $"Desktop save did not clear isDirty. Doc={docInfo}{Environment.NewLine}"
                + $"Toasts: {string.Join(" | ", toasts)}{Environment.NewLine}"
                + $"Modal: {modal[..Math.Min(modal.Length, 800)]}{Environment.NewLine}"
                + $"FailedRequests: {string.Join(" | ", session.FailedRequests)}{Environment.NewLine}"
                + $"PageErrors: {string.Join(" | ", session.PageErrors)}", ex);
        }

        var savedScript = await File.ReadAllTextAsync(file);
        Assert.Equal(NormalizeEndings(preSaveScript), NormalizeEndings(savedScript));

        await page.ReloadAsync();
        await WaitForStudioAsync(page);
        await page.Locator("[data-workflow-step='preview']").WaitForAsync(
            new LocatorWaitForOptions { Timeout = 20_000 });

        var reopenedScript = await ScriptAsync(page);
        Assert.Equal(NormalizeEndings(preSaveScript), NormalizeEndings(reopenedScript));
        AssertR16Bindings(reopenedScript);

        // Verify group summary, detail rows, and grand total after reopening for All and Hardware.
        await VerifyR16PreviewAndPdfAsync(session, "All", R16Products);
        await VerifyR16PreviewAndPdfAsync(session, "Hardware",
            R16Products.Where(p => p.Category == "Hardware").ToArray());

        StudioCertification.Certify(
            new CertifiedArtifact("R16 paginated detail rows and totals", StudioHost.Desktop, "paginated-r16.rptsql", preSaveScript),
            savedScript);
        Assert.Empty(session.PageErrors);
    }

    private static async Task<string> SeedR16ProductsDatabaseAsync(string dbPath, SeededProduct[]? products = null)
    {
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = """
                CREATE TABLE Products (
                    ProductName TEXT NOT NULL,
                    Category TEXT NOT NULL,
                    Price REAL NOT NULL
                );
                """;
            await create.ExecuteNonQueryAsync();

            foreach (var product in products ?? R16Products)
            {
                await using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO Products (ProductName, Category, Price) VALUES ($name, $category, $price);";
                insert.Parameters.AddWithValue("$name", product.ProductName);
                insert.Parameters.AddWithValue("$category", product.Category);
                insert.Parameters.AddWithValue("$price", (double)product.Price);
                await insert.ExecuteNonQueryAsync();
            }
        }
        SqliteConnection.ClearAllPools();
        return new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly }.ToString();
    }

    private static async Task AuthorR16PaginatedReportAsync(BrowserSession session, string alias, int? expectedRows = null)
    {
        var page = session.Page;

        // ── Step 1 · Choose data ─────────────────────────────────────────────
        await page.Locator("[data-activity='catalog']").ClickAsync();
        var connection = page.Locator($"[data-connection='{alias}']");
        await connection.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await connection.ClickAsync();
        await page.Locator("[data-table='Products']").ClickAsync();
        await page.WaitForFunctionAsync(
            "expected => window.__STUDIO__.state.documents[0].studioContext.snapshot?.rowCount === expected",
            expectedRows ?? R16Products.Length,
            new PageWaitForFunctionOptions { Timeout = 20_000 });

        // ── Step 2 · Define @category parameter bound to Category ────────────
        await page.Locator("[data-workflow-step='parameter']").ClickAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        await page.Locator("[data-parameter-name]").FillAsync("category");
        await page.Locator("[data-parameter-filter-column]").SelectOptionAsync("Category");
        Assert.True(await page.Locator("[data-parameter-all-wildcard]").IsCheckedAsync());
        await page.Locator("[data-dialog-action='add']").ClickAsync();

        await WaitForScriptAsync(page, "DECLARE @category", "the @category parameter");
        await WaitForScriptAsync(page, "CREATE DATASET &filtered_products", "the parameter-filtered dataset");
        await WaitForScriptAsync(page, "Category = @category", "the parameter filter predicate");
        await CloseDialogAsync(page);

        // ── Step 3 · Group summary (MATRIX) and detail table (TABLE) ─────────
        await page.Locator("[data-workflow-step='details']").ClickAsync();
        var matrix = page.Locator("[data-details-matrix]");
        await matrix.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        Assert.Equal("&filtered_products", await page.Locator("[data-details-source]").InputValueAsync());
        await matrix.CheckAsync();
        await page.Locator("[data-details-group]").SelectOptionAsync("Category");
        await page.Locator("[data-details-measure]").SelectOptionAsync("Price");
        foreach (var column in new[] { "ProductName", "Category", "Price" })
            await page.Locator($"[data-detail-column='{column}']").CheckAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        await WaitForScriptAsync(page, "CREATE VISUAL", "the group summary and detail table");
        await WaitForDialogClosedAsync(page);

        // ── Step 4 · Grand total ─────────────────────────────────────────────
        await page.Locator("[data-workflow-step='totals']").ClickAsync();
        await page.Locator("[data-dialog-action='add']").ClickAsync();
        await WaitForScriptAsync(page, "GRAND_TOTAL", "the grand total");
        await WaitForDialogClosedAsync(page);
    }

    private static void AssertR16Bindings(string script)
    {
        Assert.Contains("DECLARE @category", script, StringComparison.Ordinal);
        Assert.Contains("CREATE DATASET &filtered_products", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Category = @category", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AS MATRIX", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AS TABLE", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SOURCE = &filtered_products", script, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(@"GRAND_TOTAL\s*=\s*'?SUM'?", script);
        Assert.DoesNotContain("SOURCE = (SELECT", script, StringComparison.OrdinalIgnoreCase);
    }

    private static Task WaitForDialogClosedAsync(IPage page) =>
        page.WaitForFunctionAsync(
            "() => { const backdrop = document.querySelector('[data-modal-backdrop]'); return !backdrop || backdrop.hidden; }",
            null, new PageWaitForFunctionOptions { Timeout = 15_000 });

    private static async Task VerifyR16PreviewAndPdfAsync(
        BrowserSession session,
        string categoryAnswer,
        SeededProduct[] expectedProducts)
    {
        var page = session.Page;
        var expectedGroups = expectedProducts
            .GroupBy(p => p.Category, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.Price), StringComparer.Ordinal);
        var expectedGrandTotal = expectedProducts.Sum(p => p.Price);
        var excludedProducts = R16Products
            .Where(p => !expectedProducts.Contains(p))
            .ToArray();

        // ── Step 7 · Preview pagination (inspect real host manifest) ─────────
        await page.Locator("[data-workflow-step='preview']").ClickAsync();
        var previewAnswer = page.Locator("[data-parameter-answer='@category']");
        await previewAnswer.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await previewAnswer.FillAsync(categoryAnswer);

        var previewResponseTask = page.WaitForResponseAsync(
            response => response.Url.EndsWith("/api/designer/preview", StringComparison.Ordinal)
                && response.Request.Method == "POST",
            new PageWaitForResponseOptions { Timeout = 60_000 });
        await page.Locator("[data-dialog-action='accept']").ClickAsync();

        var previewResponse = await previewResponseTask;
        Assert.True(previewResponse.Ok, $"Preview returned HTTP {previewResponse.Status} for @category='{categoryAnswer}'.");
        var manifest = await previewResponse.JsonAsync();
        Assert.NotNull(manifest);

        // Wait for the Step 7 breakdown dialog to render, then dismiss it cleanly.
        await page.Locator(".etlsql-studio-guided-list").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await CloseDialogAsync(page);

        var visuals = manifest.Value
            .GetProperty("visuals")
            .EnumerateArray()
            .ToList();

        // 1. Group summary (MATRIX)
        var matrixVisual = visuals.Single(v =>
            string.Equals(v.GetProperty("visualType").GetString(), "MATRIX", StringComparison.OrdinalIgnoreCase));
        var matrixJson = matrixVisual.TryGetProperty("chartConfig", out var chartConfigProp) && chartConfigProp.ValueKind == JsonValueKind.String
            ? chartConfigProp.GetString()
            : null;
        Assert.False(string.IsNullOrWhiteSpace(matrixJson), $"MATRIX visual payload missing for @category='{categoryAnswer}'. Raw: {matrixVisual.GetRawText()}");
        using (var matrixDoc = JsonDocument.Parse(matrixJson!))
        {
            var actualGroups = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var row in matrixDoc.RootElement.GetProperty("rows").EnumerateArray())
            {
                var cells = row.EnumerateArray().ToArray();
                Assert.True(cells.Length >= 2, $"Unexpected MATRIX row shape: {row.GetRawText()}");
                var category = cells[0].GetString()!;
                var total = ParseDecimal(cells[1].GetString()!);
                actualGroups[category] = total;
            }
            Assert.Equal(expectedGroups.Count, actualGroups.Count);
            foreach (var (category, expectedTotal) in expectedGroups)
            {
                Assert.True(actualGroups.TryGetValue(category, out var actualTotal),
                    $"Missing group '{category}' in MATRIX for @category='{categoryAnswer}'. Actual: {string.Join(", ", actualGroups)}");
                Assert.Equal(expectedTotal, actualTotal);
            }
        }

        // 2. Detail table (TABLE) — every expected row + grand total
        var tableVisual = visuals.Single(v =>
            string.Equals(v.GetProperty("visualType").GetString(), "TABLE", StringComparison.OrdinalIgnoreCase));
        var columns = tableVisual.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!).ToList();
        var nameIdx = columns.FindIndex(c => c.Equals("ProductName", StringComparison.OrdinalIgnoreCase));
        var catIdx = columns.FindIndex(c => c.Equals("Category", StringComparison.OrdinalIgnoreCase));
        var priceIdx = columns.FindIndex(c => c.Equals("Price", StringComparison.OrdinalIgnoreCase));
        Assert.True(nameIdx >= 0 && catIdx >= 0 && priceIdx >= 0, $"Unexpected TABLE columns: {string.Join(", ", columns)}");

        var actualRows = tableVisual.GetProperty("rows").EnumerateArray()
            .Select(row =>
            {
                var cells = row.EnumerateArray().ToArray();
                return new SeededProduct(
                    cells[nameIdx].GetString()!,
                    cells[catIdx].GetString()!,
                    ParseDecimal(cells[priceIdx].GetString()!));
            })
            .ToList();

        Assert.Equal(expectedProducts.Length, actualRows.Count);
        foreach (var expected in expectedProducts)
            Assert.Contains(expected, actualRows);
        foreach (var excluded in excludedProducts)
            Assert.DoesNotContain(excluded, actualRows);

        var grandTotals = tableVisual.GetProperty("summaryData").GetProperty("grandTotals");
        var priceTotalKey = grandTotals.EnumerateObject()
            .Select(p => p.Name)
            .FirstOrDefault(n => n.Equals("Price", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(priceTotalKey);
        Assert.Equal(expectedGrandTotal, ParseDecimal(grandTotals.GetProperty(priceTotalKey!).GetString()!));

        // ── Step 8 · Export PDF and verify rendered group totals, detail rows & grand total ─
        // The export helper also asserts "Page N of M" on every page (ST62). The group summary
        // prints as a text table of the same pivot as the preview (ST65), so each group's total is
        // read from the PDF itself: its category followed by its total on one row.
        var (_, pdfText) = await ExportAndReadPdfAsync(
            session, "@category", categoryAnswer, assertCustomHeaderFooter: false);
        var pdfWords = System.Text.RegularExpressions.Regex.Replace(pdfText, @"\s+", " ");
        foreach (var (category, total) in expectedGroups)
        {
            Assert.True(pdfWords.Contains($"{category} {FormatWholeOrDecimal(total)}", StringComparison.Ordinal),
                $"The PDF for @category='{categoryAnswer}' has no '{category} {FormatWholeOrDecimal(total)}' group total row. Text: {pdfWords}");
        }

        foreach (var expected in expectedProducts)
        {
            Assert.Contains(expected.ProductName, pdfText, StringComparison.Ordinal);
            Assert.Contains(expected.Category, pdfText, StringComparison.Ordinal);
            Assert.Contains(FormatWholeOrDecimal(expected.Price), pdfText, StringComparison.Ordinal);
        }
        Assert.Contains(FormatWholeOrDecimal(expectedGrandTotal), pdfText, StringComparison.Ordinal);

        foreach (var excluded in excludedProducts)
        {
            Assert.DoesNotContain(excluded.ProductName, pdfText, StringComparison.Ordinal);
            Assert.DoesNotContain(excluded.Category, pdfText, StringComparison.Ordinal);
        }
    }

    private static decimal ParseDecimal(string raw) =>
        decimal.Parse(raw.Replace(",", string.Empty, StringComparison.Ordinal).Trim(), NumberStyles.Any, CultureInfo.InvariantCulture);

    private static string FormatWholeOrDecimal(decimal value) =>
        value == Math.Truncate(value)
            ? decimal.Truncate(value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The downloaded file's bytes, read from the browser's download without a temp file.</summary>
    private static async Task<byte[]> DownloadBytesAsync(IDownload download)
    {
        await using var source = await download.CreateReadStreamAsync();
        using var bytes = new MemoryStream();
        await source.CopyToAsync(bytes);
        return bytes.ToArray();
    }

    private static Task<string> ScriptAsync(IPage page) =>
        page.EvaluateAsync<string>("() => window.__STUDIO__.state.editorInstance.getValue()");

    private static string NormalizeEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static Task<string> FetchPortalReportScriptAsync(IPage page, int reportId) =>
        page.EvaluateAsync<string>(
            """
            async id => {
                const { auth } = await import('/js/api.js');
                const response = await fetch(`/api/reports/${id}/script-content`, {
                    headers: { Authorization: `Bearer ${auth.getToken()}` }
                });
                if (!response.ok) throw new Error(`script-content returned ${response.status}`);
                const payload = await response.json();
                return payload.scriptText ?? payload.script ?? payload.content ?? '';
            }
            """, reportId);

    private static async Task CreateSharedSqliteConnectionAsync(IPage page, string alias, string target)
    {
        var status = await page.EvaluateAsync<int>(
            """
            async data => {
                const { auth } = await import('/js/api.js');
                const response = await fetch(`/api/admin/connections/${encodeURIComponent(data.alias)}`, {
                    method: 'PUT',
                    headers: {
                        Authorization: `Bearer ${auth.getToken()}`,
                        'Content-Type': 'application/json'
                    },
                    body: JSON.stringify({ connectorType: 'SQLITE', target: data.target, options: {} })
                });
                return response.status;
            }
            """, new { alias, target });
        Assert.InRange(status, 200, 299);
    }

    private static async Task<(int Pages, string FullText)> ExportAndReadPdfAsync(
        BrowserSession session, string parameterName, string parameterValue, bool assertCustomHeaderFooter = true)
    {
        var page = session.Page;
        await page.Locator("[data-workflow-step='export']").ClickAsync();
        var downloadTask = page.WaitForDownloadAsync(new PageWaitForDownloadOptions { Timeout = 60_000 });
        await page.Locator("[data-dialog-action='export']").ClickAsync();

        var answer = page.Locator($"[data-parameter-answer='{parameterName}']");
        await answer.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await answer.FillAsync(parameterValue);
        await page.Locator("[data-dialog-action='accept']").ClickAsync();

        IDownload download;
        try
        {
            download = await downloadTask;
        }
        catch (TimeoutException exception)
        {
            var toasts = await page.Locator(".etlsql-feedback-toast").AllInnerTextsAsync();
            var box = await page.Locator("[data-modal-box]").InnerTextAsync();
            throw new Xunit.Sdk.XunitException(
                $"Export for {parameterName}={parameterValue} produced no file. "
                + $"Toasts: {(toasts.Count == 0 ? "(nothing)" : string.Join(" | ", toasts))}"
                + $"{Environment.NewLine}Dialog: {box[..Math.Min(box.Length, 600)]}"
                + $"{Environment.NewLine}Failed requests: {string.Join(" | ", session.FailedRequests)}"
                + $"{Environment.NewLine}Script:{Environment.NewLine}{await page.EvaluateAsync<string>("() => window.__STUDIO__.state.editorInstance.getValue()")}",
                exception);
        }

        var pdf = await DownloadBytesAsync(download);
        Assert.True(pdf.Length > 1024, $"The exported PDF is {pdf.Length} bytes, which is not a report.");
        var pages = CountPdfPages(pdf);
        using var stream = new MemoryStream(pdf);
        using var document = PdfSharp.Pdf.IO.PdfReader.Open(stream, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        var combined = new System.Text.StringBuilder();
        for (var index = 0; index < document.PageCount; index++)
        {
            var text = PageText(document.Pages[index]);
            Assert.Matches($@"Page ?{index + 1} ?of ?{document.PageCount}", text);
            Assert.DoesNotContain("{{", text, StringComparison.Ordinal);
            if (assertCustomHeaderFooter)
            {
                Assert.DoesNotContain("Generated:", text, StringComparison.Ordinal);
                Assert.True(System.Text.RegularExpressions.Regex.IsMatch(text, @"\d{4}- ?\d{2}- ?\d{2}"), $"Page {index + 1} has no header date: {text}");
            }
            combined.AppendLine(text);
        }
        return (pages, combined.ToString());
    }

    private async Task GrantConnectionUseAsync(string alias, int userId)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var connection = db.PortalSharedConnections.Single(c => c.Alias == alias);
        var group = new Group { Name = $"paginated_authors_{Guid.NewGuid():N}" };
        db.Groups.Add(group);
        await db.SaveChangesAsync();
        db.UserGroups.Add(new UserGroup { UserId = userId, GroupId = group.Id });
        db.SharedConnectionAcls.Add(new SharedConnectionAcl { SharedConnectionId = connection.Id, GroupId = group.Id });
        await db.SaveChangesAsync();
    }

    private async Task<int> SignInAsPublisherAsync(IPage page)
    {
        var name = $"paginated_author_{Guid.NewGuid():N}"[..28];
        var password = $"Studio!9{Guid.NewGuid():N}";
        int userId;
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PortalUser>>();
            var user = new PortalUser
            {
                UserName = name,
                Email = $"{name}@example.invalid",
                IsActive = true,
                MustChangePassword = false
            };
            Assert.True((await users.CreateAsync(user, password)).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, "Publisher")).Succeeded);
            Assert.Equal("Publisher", Assert.Single(await users.GetRolesAsync(user)));
            userId = user.Id;
        }
        await page.GotoWithDiagnosticsAsync("/login.html");
        await page.FillAsync("#username", name);
        await page.FillAsync("#password", password);
        await page.ClickAsync("#loginBtn");
        await page.WaitForURLWithDiagnosticsAsync("**/index.html");
        return userId;
    }

    private async Task<int> CreateMinimalPaginatedReportAsync(IPage page, int authorId, string? scriptText = null)
    {
        var folderId = await CreateWritableFolderAsync(authorId);
        var report = await page.EvaluateAsync<JsonElement>(
            """
            async request => {
                const { studioApi } = await import('/js/api.js');
                return studioApi.createReport(request);
            }
            """,
            new
            {
                folderId,
                name = $"Paginated R15 {Guid.NewGuid():N}",
                scriptText = scriptText ?? """
                    CREATE PAGE [Main] AS PAGINATED (
                      LAYOUT (STRUCTURE = '.')
                    );
                    """
            });
        return report.GetProperty("id").GetInt32();
    }

    /// <summary>
    /// Counts page objects in a PDF.
    ///
    /// <para>Deliberately crude, and only ever used to tell "one page" from "more than one": it
    /// counts <c>/Type /Page</c> objects while skipping <c>/Type /Pages</c>, the tree node. Pulling
    /// in a PDF library to answer a yes/no question would be a dependency the repository would then
    /// have to license, inventory, and keep.</para>
    /// </summary>
    /// <summary>The strings drawn on one PDF page, whitespace collapsed. A shallow read of its content stream.</summary>
    private static string PageText(PdfSharp.Pdf.PdfPage page)
    {
        var raw = new List<byte>();
        var contents = page.Contents;
        for (var index = 0; index < contents.Elements.Count; index++)
        {
            var bytes = contents.Elements.GetDictionary(index)?.Stream?.Value;
            if (bytes is null) continue;
            if (bytes.Length > 2 && bytes[0] == 0x78)
            {
                using var input = new MemoryStream(bytes);
                using var inflate = new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress);
                using var output = new MemoryStream();
                inflate.CopyTo(output);
                raw.AddRange(output.ToArray());
            }
            else
            {
                raw.AddRange(bytes);
            }
        }

        var content = System.Text.Encoding.Latin1.GetString(raw.ToArray());
        var text = new System.Text.StringBuilder();
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(content, @"\((?<text>(?:\\.|[^\\()])*)\)\s*Tj"))
            text.Append(match.Groups["text"].Value).Append(' ');
        return System.Text.RegularExpressions.Regex.Replace(text.ToString(), @"\s+", " ");
    }

    private static int CountPdfPages(byte[] pdf)
    {
        var text = System.Text.Encoding.Latin1.GetString(pdf);
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf("/Type", index, StringComparison.Ordinal)) >= 0)
        {
            var rest = text.AsSpan(index + "/Type".Length).TrimStart();
            if (rest.StartsWith("/Page") && !rest.StartsWith("/Pages")) count++;
            index += "/Type".Length;
        }
        return count;
    }

    private static async Task WaitForScriptAsync(IPage page, string expected, string what)
    {
        try
        {
            await page.WaitForFunctionAsync(
                "text => window.__STUDIO__.state.editorInstance.getValue().toUpperCase().includes(text.toUpperCase())",
                expected, new PageWaitForFunctionOptions { Timeout = 15_000 });
        }
        catch (TimeoutException exception)
        {
            var toasts = await page.Locator(".etlsql-feedback-toast").AllInnerTextsAsync();
            var script = await page.EvaluateAsync<string>("() => window.__STUDIO__.state.editorInstance.getValue()");
            throw new Xunit.Sdk.XunitException(
                $"The step that writes {what} put no '{expected}' in the script. "
                + $"Feedback said: {(toasts.Count == 0 ? "(nothing)" : string.Join(" | ", toasts))}"
                + $"{Environment.NewLine}Script:{Environment.NewLine}{script}", exception);
        }
    }

    /// <summary>
    /// Closes the guided dialog and waits for it to be gone.
    ///
    /// <para>The dismiss button rather than a named action, because the parameter step returns to its
    /// list after a write and the list's own "Done" appears a beat later — and waits for the backdrop,
    /// because until it is hidden it swallows the click meant for the next step.</para>
    /// </summary>
    private static async Task CloseDialogAsync(IPage page)
    {
        var dismiss = page.Locator("[data-dialog-dismiss]");
        if (await dismiss.CountAsync() > 0 && await dismiss.IsVisibleAsync()) await dismiss.ClickAsync();
        await page.WaitForFunctionAsync(
            "() => { const backdrop = document.querySelector('[data-modal-backdrop]');"
            + " return !backdrop || backdrop.hidden; }",
            null, new PageWaitForFunctionOptions { Timeout = 15_000 });
    }

    private static async Task CreateSharedConnectionAsync(IPage page, string alias)
    {
        var status = await page.EvaluateAsync<int>(
            """
            async alias => {
                const { auth } = await import('/js/api.js');
                const response = await fetch(`/api/admin/connections/${encodeURIComponent(alias)}`, {
                    method: 'PUT',
                    headers: {
                        Authorization: `Bearer ${auth.getToken()}`,
                        'Content-Type': 'application/json'
                    },
                    body: JSON.stringify({ connectorType: 'MOCKDB', options: {} })
                });
                return response.status;
            }
            """, alias);
        Assert.Equal(204, status);
    }

    private async Task<int> CreateReportAsync(IPage page, string alias)
    {
        var folderId = await CreateWritableFolderAsync();
        var report = await page.EvaluateAsync<JsonElement>(
            """
            async request => {
                const { studioApi } = await import('/js/api.js');
                return studioApi.createReport(request);
            }
            """,
            new
            {
                folderId,
                name = $"Paginated Journey {Guid.NewGuid():N}",
                // `AS PAGINATED` is what tells Studio which workflow to offer, so it is declared up
                // front rather than answered in a modal the journey would have to dismiss.
                scriptText = $"""
                    SELECT ProductName, Category, Price INTO #catalog FROM {alias}.Products;
                    CREATE PAGE [Main] AS PAGINATED (
                      LAYOUT (STRUCTURE = '.')
                    );
                    """
            });
        return report.GetProperty("id").GetInt32();
    }

    private async Task<int> CreateWritableFolderAsync(int? ownerId = null)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var resolvedOwnerId = ownerId ?? await db.Users.Where(user => user.UserName == PortalBrowserFixture.AdminUsername)
            .Select(user => user.Id)
            .SingleAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var folder = new Folder { Name = $"Paginated {suffix}", Path = $"/Paginated-{suffix}", OwnerId = resolvedOwnerId };
        db.Folders.Add(folder);
        await db.SaveChangesAsync();
        return folder.Id;
    }

    private static async Task WaitForStudioAsync(IPage page) =>
        await page.WaitForFunctionAsync("() => Boolean(window.__STUDIO__)", null,
            new PageWaitForFunctionOptions { Timeout = 20_000 });
}
