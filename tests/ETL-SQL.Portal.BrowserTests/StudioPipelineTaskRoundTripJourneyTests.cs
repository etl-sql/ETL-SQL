using ETL_SQL.Analysis.Services;
using ETL_SQL.Portal.Data;
using ETL_SQL.WorkstationEditor;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace ETL_SQL.Portal.BrowserTests;

/// <summary>
/// ST64 (E14) — a pipeline task's whole lifecycle on the canvas, then a hand edit in the code pane
/// and the task helper reopened over it, in desktop Studio and in Portal Studio as a Publisher.
///
/// <para>Every step is checked against the whole script, not a fragment of it: the expected text is
/// the previous script with only the change the step asked for, so any byte the canvas rewrote that
/// it was not asked to — a comment, an odd spacing, a blank line, a tag — fails the comparison.
/// The references and the task order are read back with the same service the host edits with.</para>
/// </summary>
[Trait("Category", "Browser")]
[Collection(StudioAuthoringCollection.Name)]
public sealed class StudioPipelineTaskRoundTripJourneyTests(StudioAuthoringFixture fixture)
{
    // Each statement without its trailing line break; the seed puts one blank line between them, the
    // way an author usually separates tasks. Scripts without the blank lines are pinned by
    // PipelineTaskDependencyTests.TasksWithoutBlankLinesBetweenThemMoveAndDeleteAsWholeLines.
    private const string Header = """
        -- Nightly orders load. Keep this header exactly as written.
        CREATE CONNECTION sample_data AS MOCKDB();
        """;

    private const string FetchOrders = """
        fetch_orders:
        EXECUTE sample_data BEGIN
            SELECT 1 AS fetched;
        END;
        """;

    private const string FetchRates = """
        fetch_rates:
        EXECUTE sample_data BEGIN
            SELECT 2 AS rates;
        END;
        """;

    // Waits for fetch_orders through a hand-written tag; its spacing and note are the author's own.
    private const string MergeAll = """
        -- @after: fetch_orders
        merge_all:
        EXECUTE sample_data BEGIN
            SELECT 3   AS merged; -- spacing kept on purpose
        END;
        """;

    private const string OldExport = """
        old_export:
        EXECUTE sample_data BEGIN
            SELECT 4 AS exported;
        END;
        """;

    private const string RowsArrived = """
        rows_arrived:
        ASSERT (SELECT COUNT(*) FROM sample_data.Users) > 0,
            'No rows arrived.';
        """;

    private const string Gap = "\n\n";

    private static readonly string Seed =
        Lf(string.Join(Gap, Header, FetchOrders, FetchRates, MergeAll, OldExport, RowsArrived)) + "\n";

    [Fact]
    public async Task Desktop_ATasksLifecycleAndAHandEditRoundTripExactly()
    {
        using var workspace = new StudioTempWorkspace();
        var file = Path.Combine(workspace.Root, "nightly_orders.etlsql");
        await File.WriteAllTextAsync(file, Seed);

        const string token = "round-trip-token";
        await using var host = WorkstationEditorApp.Create([], new WorkstationEditorOptions(
            workspace.Root, file, 0, false, token,
            StudioMode: true, InstanceId: Guid.NewGuid().ToString("D")));
        await host.StartAsync();

        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        await page.GotoWithDiagnosticsAsync($"{WorkstationEditorApp.GetListeningUrl(host)}/studio?token={token}");
        await page.WaitForFunctionAsync(
            "() => Boolean(window.__STUDIO__?.state?.editorInstance) && window.__STUDIO__.state.documents.some(d => d.path.endsWith('.etlsql'))",
            null, new PageWaitForFunctionOptions { Timeout = 20_000 });
        await WaitForScriptAsync(page, Seed);

        var saved = await RunJourneyAsync(page);

        // Saved byte for byte, and read back by a reload the same way.
        Assert.Equal(saved, await File.ReadAllTextAsync(file));
        await page.ReloadAsync();
        await page.WaitForFunctionAsync("() => Boolean(window.__STUDIO__?.state?.editorInstance)", null,
            new PageWaitForFunctionOptions { Timeout = 20_000 });
        await WaitForScriptAsync(page, saved);
        await AssertMapAsync(page);
        Assert.Empty(session.PageErrors);
    }

    [Fact]
    public async Task Portal_ATasksLifecycleAndAHandEditRoundTripExactly()
    {
        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        var authorId = await SignInAsPublisherAsync(page);
        var folderId = await CreateWritableFolderAsync(authorId);
        await page.GotoWithDiagnosticsAsync("/studio.html");

        var card = page.Locator("[data-create-from-home='etl']:not([data-seed-sample])");
        await Expect(card).Not.ToHaveAttributeAsync("aria-disabled", "true", new() { Timeout = 20_000 });
        await card.ClickAsync();
        var name = $"Nightly {Guid.NewGuid():N}"[..20];
        await page.Locator("[data-catalog-report-name]").FillAsync(name);
        await page.Locator("[data-catalog-report-folder]").SelectOptionAsync(folderId.ToString());
        await page.Locator("[data-catalog-create-confirm]").ClickAsync();
        await page.WaitForFunctionAsync(
            "name => (window.__STUDIO__?.state?.documents || []).some(d => d.name === name + '.etlsql' && d.reportId) && window.__STUDIO__.state.editorInstance",
            name, new PageWaitForFunctionOptions { Timeout = 20_000 });
        var reportId = await page.EvaluateAsync<int>("name => window.__STUDIO__.state.documents.find(d => d.name === name + '.etlsql').reportId", name);

        // The author's file arrives as typed text; everything after this is the canvas.
        await page.EvaluateAsync("body => window.__STUDIO__.state.editorInstance.setValue(body)", Seed);
        await SaveAsync(page);

        var saved = await RunJourneyAsync(page);

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var report = await scope.ServiceProvider.GetRequiredService<PortalDbContext>().Reports.AsNoTracking()
                .SingleAsync(r => r.Id == reportId);
            Assert.Equal(CatalogDocumentKind.Pipeline, report.Kind);
            Assert.Equal(saved, Lf(await File.ReadAllTextAsync(report.ScriptPath)));
        }

        // A fresh page reopens it from the catalog with the same text and the same map.
        await page.GotoWithDiagnosticsAsync("/studio.html");
        var open = page.Locator($"[data-open-report='{reportId}']").First;
        await Expect(open).ToBeVisibleAsync(new() { Timeout = 20_000 });
        await open.ClickAsync();
        await WaitForScriptAsync(page, saved);
        await AssertMapAsync(page);
        Assert.Empty(session.PageErrors);
    }

    // ── The journey, the same on both hosts ──────────────────────────────────

    /// <summary>Runs every step and saves. Returns the saved script.</summary>
    private static async Task<string> RunJourneyAsync(IPage page)
    {
        await page.Locator("[data-projection='split']").ClickAsync();
        await page.Locator("[data-task-key='rows_arrived']").WaitForAsync(new LocatorWaitForOptions { Timeout = 20_000 });

        // 1. Edit a task's fields: only the message literal changes.
        await OpenHelperAsync(page, "rows_arrived");
        await page.Locator("[data-task-field='message']").FillAsync("The nightly feed was empty.");
        await ApplyAsync(page);
        var expected = Change(Seed, "'No rows arrived.'", "'The nightly feed was empty.'");
        await WaitForScriptAsync(page, expected);

        // 2. Rename the task merge_all waits for: the label and the tag that names it follow, and
        //    the body — which the helper shows in its workbench — is not rewritten.
        await OpenHelperAsync(page, "fetch_orders");
        await page.Locator("[data-task-id]").FillAsync("stage_orders");
        await ApplyAsync(page);
        expected = Change(Change(expected, "fetch_orders:\n", "stage_orders:\n"),
            "-- @after: fetch_orders\n", "-- @after: stage_orders\n");
        await WaitForScriptAsync(page, expected);

        // 3. Reorder: fetch_rates runs first. The statement moves whole, above stage_orders.
        await SelectAsync(page, "fetch_rates");
        await page.Locator("[data-task-first]").ClickAsync();
        var stageOrders = Change(Lf(FetchOrders), "fetch_orders:", "stage_orders:");
        expected = Change(expected, stageOrders + Gap + Lf(FetchRates), Lf(FetchRates) + Gap + stageOrders);
        await WaitForScriptAsync(page, expected);

        // 4. Remove another task: its statement and the blank line that separated it go, nothing else.
        await SelectAsync(page, "old_export");
        await page.Locator("[data-task-remove]").ClickAsync();
        expected = Change(expected, Lf(OldExport) + Gap, string.Empty);
        await WaitForScriptAsync(page, expected);
        await Expect(page.Locator("[data-task-key='old_export']")).ToHaveCountAsync(0, new() { Timeout = 15_000 });

        // 5. Hand-edit in the code pane: a comment above the validation, and its condition.
        expected = Change(Change(expected, "rows_arrived:\n", "-- Ops reads this message at 06:00.\nrows_arrived:\n"),
            "Users) > 0,", "Users) >= 1,");
        await page.EvaluateAsync("body => window.__STUDIO__.state.editorInstance.setValue(body)", expected);
        await WaitForScriptAsync(page, expected);

        // 6. Reopen the helper: it shows the hand edit. Cancelling writes nothing.
        await OpenHelperAsync(page, "rows_arrived");
        Assert.Equal("(SELECT COUNT(*) FROM sample_data.Users) >= 1",
            await page.Locator("[data-task-field='condition']").InputValueAsync());
        Assert.Equal("The nightly feed was empty.", await page.Locator("[data-task-field='message']").InputValueAsync());
        await page.Locator("[data-dialog-action='cancel']").ClickAsync();
        await Expect(page.Locator("[data-task-field='message']")).ToHaveCountAsync(0, new() { Timeout = 10_000 });
        Assert.Equal(expected, await ScriptAsync(page));

        // 7. Reopen it again and change one field: the hand edits around it survive.
        await OpenHelperAsync(page, "rows_arrived");
        await page.Locator("[data-task-field='message']").FillAsync("No orders were staged tonight.");
        await ApplyAsync(page);
        expected = Change(expected, "'The nightly feed was empty.'", "'No orders were staged tonight.'");
        await WaitForScriptAsync(page, expected);

        AssertTasks(expected);
        await SaveAsync(page);
        Assert.Equal(expected, await ScriptAsync(page));
        return expected;
    }

    /// <summary>The order, the references and the field values, as the engine-side service reads them.</summary>
    private static void AssertTasks(string script)
    {
        var tasks = new PipelineTaskAuthoringService().Read(script);
        Assert.Equal(["fetch_rates", "stage_orders", "merge_all", "rows_arrived"], tasks.Select(task => task.Id).ToArray());
        Assert.Equal("stage_orders", Assert.Single(tasks.Single(task => task.Id == "merge_all").DependsOn).Id);
        Assert.All(tasks.Where(task => task.Id != "merge_all"), task => Assert.Empty(task.DependsOn));
        Assert.DoesNotContain("fetch_orders", script, StringComparison.Ordinal);
        Assert.DoesNotContain("old_export", script, StringComparison.Ordinal);
    }

    /// <summary>The reopened map has a card for each task and none for the removed one.</summary>
    private static async Task AssertMapAsync(IPage page)
    {
        await page.Locator("[data-projection='split']").ClickAsync();
        foreach (var id in new[] { "fetch_rates", "stage_orders", "merge_all", "rows_arrived" })
            await page.Locator($"[data-task-key='{id}']").WaitForAsync(new LocatorWaitForOptions { Timeout = 20_000 });
        await Expect(page.Locator("[data-task-key='old_export']")).ToHaveCountAsync(0);
        await Expect(page.Locator("[data-task-key='fetch_orders']")).ToHaveCountAsync(0);
    }

    // ── Steps ────────────────────────────────────────────────────────────────

    private static async Task SelectAsync(IPage page, string id)
    {
        var card = page.Locator($"[data-task-key='{id}']");
        await card.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await card.ClickAsync();
        await Expect(page.Locator(".etlsql-studio-pipeline-selected-name")).ToHaveTextAsync(id, new() { Timeout = 15_000 });
    }

    private static async Task OpenHelperAsync(IPage page, string id)
    {
        await SelectAsync(page, id);
        await page.Locator("[data-task-edit]").ClickAsync();
        var label = page.Locator("[data-task-id]");
        await label.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        Assert.Equal(id, await label.InputValueAsync());
    }

    private static async Task ApplyAsync(IPage page)
    {
        await page.Locator("[data-dialog-action='save']").ClickAsync();
        await Expect(page.Locator("[data-task-id]")).ToHaveCountAsync(0, new() { Timeout = 15_000 });
    }

    private static async Task SaveAsync(IPage page)
    {
        await page.Locator("[data-action='save']").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => { const s = window.__STUDIO__.state; return s.documents.find(d => d.id === s.activeDocId)?.isDirty === false; }",
            null, new PageWaitForFunctionOptions { Timeout = 20_000 });
    }

    private static async Task<string> ScriptAsync(IPage page) =>
        Lf(await page.EvaluateAsync<string>("() => window.__STUDIO__.state.editorInstance.getValue()"));

    /// <summary>Waits for the whole script to equal <paramref name="expected"/>, and shows the difference if it never does.</summary>
    private static async Task WaitForScriptAsync(IPage page, string expected)
    {
        try
        {
            await page.WaitForFunctionAsync(
                "body => (window.__STUDIO__.state.editorInstance?.getValue?.() ?? '').replace(/\\r\\n/g, '\\n') === body",
                expected, new PageWaitForFunctionOptions { Timeout = 15_000 });
        }
        catch (TimeoutException)
        {
            var toasts = await page.Locator(".etlsql-feedback-toast").AllInnerTextsAsync();
            Assert.Fail(
                $"The script did not become what the step asked for. Feedback: {(toasts.Count == 0 ? "(nothing)" : string.Join(" | ", toasts))}"
                + $"{Environment.NewLine}--- expected ---{Environment.NewLine}{expected}"
                + $"{Environment.NewLine}--- actual ---{Environment.NewLine}{await ScriptAsync(page)}");
        }
    }

    /// <summary>
    /// The previous script with exactly one occurrence of <paramref name="from"/> replaced. A pattern
    /// that matched nothing would leave the expectation equal to the last step and prove nothing.
    /// </summary>
    private static string Change(string text, string from, string to)
    {
        var at = text.IndexOf(from, StringComparison.Ordinal);
        Assert.True(at >= 0 && text.IndexOf(from, at + 1, StringComparison.Ordinal) < 0,
            $"Expected exactly one '{from}' in:{Environment.NewLine}{text}");
        return text[..at] + to + text[(at + from.Length)..];
    }

    private static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    // ── People ───────────────────────────────────────────────────────────────

    private async Task<int> SignInAsPublisherAsync(IPage page)
    {
        var name = $"pipeline_author_{Guid.NewGuid():N}"[..26];
        var password = $"Studio!9{Guid.NewGuid():N}";
        int userId;
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PortalUser>>();
            var user = new PortalUser { UserName = name, Email = $"{name}@example.invalid", IsActive = true, MustChangePassword = false };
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

    private async Task<int> CreateWritableFolderAsync(int authorId)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var folder = new Folder { Name = $"Pipelines {suffix}", Path = $"/RoundTrip-{suffix}", OwnerId = authorId };
        db.Folders.Add(folder);
        await db.SaveChangesAsync();
        return folder.Id;
    }
}
