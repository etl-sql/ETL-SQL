using System.Globalization;
using System.Text.Json;
using ETL_SQL.WorkstationEditor;
using Microsoft.Playwright;

namespace ETL_SQL.Portal.BrowserTests;

/// <summary>
/// ST60 (R14) — report failure and repair, in desktop Studio and in Portal Studio as a Publisher,
/// for one dashboard and one paginated report over the R16 products table.
///
/// <para>In split view the author types a change in the code, selects two lines and scrolls; reopens a
/// helper and cancels it; then renames a chart on the canvas. After each step the whole script is
/// compared with the previous one plus only that change, and the selection and scroll position must
/// be where the author left them. Then the author types a syntax error: the error is reported with its
/// line, and the canvas keeps the last valid design. Backspace repairs it, and the report previews to
/// exact values.</para>
///
/// <para>Lives beside the paginated journeys because it shares their Publisher, shared-connection
/// and seeded-database setup.</para>
/// </summary>
public sealed partial class StudioPaginatedJourneyTests
{
    private const string RepairNote = "reviewed with the product team.";

    private static string RepairScript(string kind, string connection, string alias)
    {
        var notes = string.Join("\n", Enumerable.Range(1, 60).Select(index => $"-- Note {index:00}: {RepairNote}"));
        var mode = kind == "dashboard" ? "DASHBOARD" : "PAGINATED";
        return $"""
            {connection}
            {notes}
            CREATE DATASET &products AS (
                SELECT ProductName, Category, Price FROM {alias}.Products
            );

            CREATE VISUAL price_list AS TABLE (
                SOURCE = &products,
                TITLE = 'Price list'
            );

            CREATE VISUAL category_totals AS BAR (
                SOURCE = (SELECT Category, SUM(Price) AS Total FROM &products GROUP BY Category),
                TITLE = 'Category totals',
                MAPPINGS (X = Category, Y = Total)
            );

            CREATE PAGE [Main] AS {mode} (
              LAYOUT (STRUCTURE = 'A B', MAP ('A' = price_list, 'B' = category_totals))
            );

            """;
    }

    [Theory]
    [InlineData("dashboard")]
    [InlineData("paginated")]
    public async Task DesktopStudio_ReportFailureAndRepair_KeepsTheAuthorsPlaceAndTheLastValidCanvas(string kind)
    {
        using var workspace = new StudioTempWorkspace();
        var target = await SeedR16ProductsDatabaseAsync(Path.Combine(workspace.Root, "st60-products.db"));
        const string alias = "shop";
        var file = Path.Combine(workspace.Root, $"repair-{kind}.rptsql");
        await File.WriteAllTextAsync(file, RepairScript(kind,
            $"CREATE CONNECTION {alias} AS SQLITE('{target.Replace("'", "''", StringComparison.Ordinal)}');", alias));

        var token = $"st60-{Guid.NewGuid():N}";
        await using var host = WorkstationEditorApp.Create([], new WorkstationEditorOptions(
            workspace.Root, file, 0, false, token, StudioMode: true, InstanceId: Guid.NewGuid().ToString("D")));
        await host.StartAsync();

        await using var session = await fixture.NewSessionAsync();
        await session.Page.GotoWithDiagnosticsAsync($"{WorkstationEditorApp.GetListeningUrl(host)}/studio?token={token}");
        await FailAndRepairAsync(session, kind);
    }

    [Theory]
    [InlineData("dashboard")]
    [InlineData("paginated")]
    public async Task PortalPublisher_ReportFailureAndRepair_KeepsTheAuthorsPlaceAndTheLastValidCanvas(string kind)
    {
        var target = await SeedR16ProductsDatabaseAsync(Path.Combine(fixture.Factory.TempDir, $"st60-{Guid.NewGuid():N}.db"));
        var alias = $"repair_{Guid.NewGuid():N}";
        await using (var setup = await fixture.NewSessionAsync())
        {
            await fixture.SignInAsync(setup.Page);
            await CreateSharedSqliteConnectionAsync(setup.Page, alias, target);
        }

        await using var session = await fixture.NewSessionAsync();
        var authorId = await SignInAsPublisherAsync(session.Page);
        await GrantConnectionUseAsync(alias, authorId);
        var reportId = await CreateMinimalPaginatedReportAsync(session.Page, authorId,
            RepairScript(kind, $"CREATE CONNECTION {alias} AS SQLITE('SHARED:{alias}');", alias));
        await session.Page.GotoWithDiagnosticsAsync($"/studio.html?reportId={reportId}");
        await FailAndRepairAsync(session, kind);
    }

    /// <summary>The requests that read the code into the canvas, counted from its construction.</summary>
    private sealed class ParseRequests
    {
        private readonly IPage _page;
        private int _sent;
        private int _answered;

        public ParseRequests(IPage page)
        {
            _page = page;
            page.Request += (_, request) => { if (IsParse(request)) Interlocked.Increment(ref _sent); };
            page.RequestFinished += (_, request) => { if (IsParse(request)) Interlocked.Increment(ref _answered); };
            page.RequestFailed += (_, request) => { if (IsParse(request)) Interlocked.Increment(ref _answered); };
        }

        private static bool IsParse(IRequest request) => request.Url.EndsWith("/api/designer/parse", StringComparison.Ordinal);

        /// <summary>Waits until at least one request was sent, all have their answer, and the page has drawn it.</summary>
        public async Task AppliedAsync()
        {
            await ETL_SQL.TestSupport.LoadAwareWait.UntilAsync(
                "the canvas to read the code",
                _ => Task.FromResult((Answered: Volatile.Read(ref _answered), Sent: Volatile.Read(ref _sent))),
                parses => parses.Sent > 0 && parses.Answered >= parses.Sent,
                TimeSpan.FromSeconds(20));
            await _page.EvaluateAsync("() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(null))))");
        }
    }

    private static async Task FailAndRepairAsync(BrowserSession session, string kind)
    {
        var page = session.Page;
        // Step 1, Choose data, is the helper both workflows reopen: it opens on a reopened report
        // without a session sample, where every later step first asks the author to choose data.
        const string helperStep = "[data-workflow-step='catalog']";
        await WaitForStudioAsync(page);
        await page.Locator(helperStep).WaitForAsync(new LocatorWaitForOptions { Timeout = 20_000 });
        await WaitForCanvasAsync(page, "Price list", "Category totals");
        var editor = page.Locator("[data-code-stage] .cm-content");
        var loaded = await ScriptAsync(page);

        // ── 1 · A code change typed in the middle of the notes ──────────────
        var parses = new ParseRequests(page);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync("**/api/designer/parse", async route =>
        {
            if (release.Task.IsCompleted || route.Request.PostData?.Contains("Revised.") != true)
            {
                await route.ContinueAsync();
                return;
            }
            var response = await route.FetchAsync();
            pending.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await route.FulfillAsync(new() { Response = response });
        });
        await editor.ClickAsync();
        await GoToLineAsync(page, $"-- Note 31: {RepairNote}");
        await page.Keyboard.PressAsync("End");
        await page.Keyboard.InsertTextAsync(" Revised.");
        await WaitForScriptAsync(page, "Revised.", "the typed change");
        var typed = await ScriptAsync(page);
        Assert.Equal(Change(loaded, $"-- Note 31: {RepairNote}", $"-- Note 31: {RepairNote} Revised."), typed);

        // The author's place: two lines selected with the keyboard, the code scrolled with the wheel.
        await GoToLineAsync(page, $"-- Note 40: {RepairNote}");
        await page.Keyboard.PressAsync("Shift+ArrowDown");
        await page.Keyboard.PressAsync("Shift+ArrowDown");
        await page.Locator("[data-code-stage] .cm-scroller").HoverAsync();
        await page.Mouse.WheelAsync(0, 120);
        // Wheel scrolling is animated; the place is read once the position has stopped moving.
        await page.WaitForFunctionAsync(
            """
            () => {
              const top = window.__STUDIO__.state.editorInstance.getScrollPosition().top;
              const settled = top > 0 && window.__st60ScrollTop === top;
              window.__st60ScrollTop = top;
              return settled;
            }
            """,
            null, new PageWaitForFunctionOptions { PollingInterval = 250, Timeout = 10_000 });
        var place = await PlaceAsync(page);
        Assert.Equal($"-- Note 40: {RepairNote}\n-- Note 41: {RepairNote}\n", NormalizeEndings(place.Selected));

        // ── 2 · Reopen a helper, look, cancel ───────────────────────────────
        await page.Locator(helperStep).ClickAsync();
        var cancel = page.Locator("[data-dialog-action='cancel']");
        await cancel.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await cancel.ClickAsync();
        await WaitForDialogClosedAsync(page);
        Assert.Equal(typed, await ScriptAsync(page));
        Assert.Equal(place, await PlaceAsync(page));

        // ── 3 · A visual edit: rename the table on the canvas ───────────────
        await pending.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await page.Locator(".etlsql-dsgn-visual-card", new PageLocatorOptions { HasText = "Price list" }).First.ClickAsync();
        var title = page.Locator("#pp-title");
        await title.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await title.FillAsync("Product prices");
        release.TrySetResult();
        await parses.AppliedAsync();
        Assert.Equal("Product prices", await title.InputValueAsync());
        Assert.True(await title.EvaluateAsync<bool>("field => field === document.activeElement"));
        await title.PressAsync("Tab");
        await WaitForScriptAsync(page, "'Product prices'", "the renamed table");
        var renamed = await ScriptAsync(page);
        Assert.Equal(Change(typed, "TITLE = 'Price list'", "TITLE = 'Product prices'"), renamed);
        Assert.Equal(place, await PlaceAsync(page));

        // ── 4 · A syntax error, typed ───────────────────────────────────────
        await editor.ClickAsync();
        var brokenLine = await GoToLineAsync(page, "CREATE VISUAL category_totals AS BAR (");
        await page.Keyboard.InsertTextAsync("OOPS ");
        // What the author sees: the error marked in the code, and a notice naming its line.
        await page.WaitForFunctionAsync("() => document.querySelectorAll('.cm-lint-marker-error').length > 0",
            null, new PageWaitForFunctionOptions { Timeout = 15_000 });
        await page.Locator(".etlsql-feedback-toast", new PageLocatorOptions { HasText = $"Line {brokenLine}, column 1:" })
            .First.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        // The last valid canvas: both visuals, the rename included.
        await WaitForCanvasAsync(page, "Product prices", "Category totals");
        Assert.Equal(["category_totals", "price_list"], await DesignedVisualsAsync(page));

        // ── 5 · Repaired with the keyboard ──────────────────────────────────
        for (var index = 0; index < "OOPS ".Length; index++)
            await page.Keyboard.PressAsync("Backspace");
        await page.WaitForFunctionAsync("() => document.querySelectorAll('.cm-lint-marker-error').length === 0",
            null, new PageWaitForFunctionOptions { Timeout = 15_000 });
        Assert.Equal(renamed, await ScriptAsync(page));
        await WaitForCanvasAsync(page, "Product prices", "Category totals");

        // ── 6 · Preview to exact values ─────────────────────────────────────
        var expectedRows = R16Products
            .Select(product => $"{product.ProductName}|{product.Category}|{FormatWholeOrDecimal(product.Price)}")
            .ToArray();
        if (kind == "dashboard")
        {
            // A dashboard previews on its canvas: the table card shows the host's rows under the
            // table's own columns.
            var card = page.Locator(".etlsql-dsgn-visual-card", new PageLocatorOptions { HasText = "Product prices" }).First;
            await Microsoft.Playwright.Assertions.Expect(card.Locator("th"))
                .ToHaveTextAsync(["ProductName", "Category", "Price"], new() { Timeout = 20_000 });
            var cells = await card.Locator("tbody tr").EvaluateAllAsync<string[]>(
                "rows => rows.map(row => [...row.querySelectorAll('td')].map(cell => cell.innerText.trim()).join('|'))");
            Assert.Equal(expectedRows, cells);
        }
        else
        {
            var manifest = await PreviewAsync(page);
            var visuals = manifest.GetProperty("visuals").EnumerateArray()
                .ToDictionary(visual => visual.GetProperty("name").GetString()!, visual => visual, StringComparer.OrdinalIgnoreCase);
            Assert.True(visuals.ContainsKey("price_list") && visuals.ContainsKey("category_totals"),
                $"The preview has visuals: {string.Join(", ", visuals.Keys)}");
            var table = visuals["price_list"];
            Assert.Equal(["ProductName", "Category", "Price"], table.GetProperty("columns").EnumerateArray().Select(column => column.GetString()!));
            Assert.Equal(expectedRows,
                table.GetProperty("rows").EnumerateArray().Select(row => string.Join('|', row.EnumerateArray().Select(Cell))));
            var totals = visuals["category_totals"].GetProperty("rows").EnumerateArray()
                .ToDictionary(row => row[0].GetString()!, row => ParseDecimal(row[1].ToString()));
            Assert.Equal(new Dictionary<string, decimal> { ["Hardware"] = 105m, ["Electronics"] = 180m }, totals);
        }

        Assert.Empty(session.PageErrors);
    }

    private sealed record EditorPlace(int Anchor, int Head, string Selected, double ScrollTop);

    private static async Task<EditorPlace> PlaceAsync(IPage page)
    {
        var place = await page.EvaluateAsync<JsonElement>("""
            () => {
              const editor = window.__STUDIO__.state.editorInstance;
              const selection = editor.getState().selection.main;
              return { anchor: selection.anchor, head: selection.head, selected: editor.getSelection(), top: editor.getScrollPosition().top };
            }
            """);
        return new EditorPlace(place.GetProperty("anchor").GetInt32(), place.GetProperty("head").GetInt32(),
            place.GetProperty("selected").GetString()!, place.GetProperty("top").GetDouble());
    }

    /// <summary>Puts the caret at the start of the one line that reads <paramref name="text"/>; returns its number.</summary>
    private static Task<int> GoToLineAsync(IPage page, string text) => page.EvaluateAsync<int>("""
        async text => {
          const lines = window.__STUDIO__.state.editorInstance.getValue().split(/\r?\n/);
          const matches = lines.map((line, index) => line === text ? index + 1 : 0).filter(Boolean);
          if (matches.length !== 1) throw new Error(`${matches.length} lines read: ${text}`);
          window.__STUDIO__.state.editorInstance.gotoLine(matches[0], 1);
          // The editor scrolls in the next frame, also sideways when a line is wide. A key before that moves from the old position.
          await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
          return matches[0];
        }
        """, text);

    private static async Task WaitForCanvasAsync(IPage page, params string[] titles)
    {
        foreach (var title in titles)
        {
            await page.Locator(".etlsql-dsgn-visual-card", new PageLocatorOptions { HasText = title })
                .First.WaitForAsync(new LocatorWaitForOptions { Timeout = 20_000 });
        }
    }

    private static async Task<string[]> DesignedVisualsAsync(IPage page) =>
        (await page.EvaluateAsync<string[]>(
            "() => (window.__STUDIO__.state.designerInstance.getState().pages[0].visuals || []).map(v => v.name)"))
        .Order(StringComparer.Ordinal).ToArray();

    /// <summary>Runs Step 7, Preview pagination, the way the author does and returns the host's manifest.</summary>
    private static async Task<JsonElement> PreviewAsync(IPage page)
    {
        var response = page.WaitForResponseAsync(
            r => r.Url.EndsWith("/api/designer/preview", StringComparison.Ordinal) && r.Request.Method == "POST",
            new PageWaitForResponseOptions { Timeout = 60_000 });
        await page.Locator("[data-workflow-step='preview']").ClickAsync();
        var preview = await response;
        Assert.True(preview.Ok, $"Preview returned HTTP {preview.Status}.");
        await page.Locator(".etlsql-studio-guided-list").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await CloseDialogAsync(page);
        return (await preview.JsonAsync())!.Value;
    }

    /// <summary>A preview cell as the report shows it: numbers without trailing zeros, text as is.</summary>
    private static string Cell(JsonElement cell)
    {
        var text = cell.ToString();
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? FormatWholeOrDecimal(number)
            : text;
    }

    private static string Change(string text, string from, string to)
    {
        var at = text.IndexOf(from, StringComparison.Ordinal);
        Assert.True(at >= 0 && text.IndexOf(from, at + 1, StringComparison.Ordinal) < 0, $"Expected exactly one '{from}'.");
        return string.Concat(text.AsSpan(0, at), to, text.AsSpan(at + from.Length));
    }
}
