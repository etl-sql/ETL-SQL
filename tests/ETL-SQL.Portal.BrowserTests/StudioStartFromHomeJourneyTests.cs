using ETL_SQL.Portal.Data;
using ETL_SQL.WorkstationEditor;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace ETL_SQL.Portal.BrowserTests;

/// <summary>
/// ST63 (R01 remainder) — an ordinary author starts each kind of document from Studio Home. A
/// Publisher creates a paginated report in Portal and in desktop Studio, and a pipeline in desktop
/// Studio; each is saved, reopened, and opens in the workflow Studio infers from its script. A
/// report with both page modes asks which surface to use, and answering does not touch the script.
/// The dashboard and the Portal pipeline from Home are covered by the keyboard and pipeline journeys.
/// </summary>
[Trait("Category", "Browser")]
[Collection(StudioAuthoringCollection.Name)]
public sealed class StudioStartFromHomeJourneyTests(StudioAuthoringFixture fixture)
{
    private const string PaginatedAddition = "\n-- Monthly statement, one customer per page.\n";
    private const string PipelineBody = "CREATE TABLE #staged (Id INT);\nINSERT INTO #staged VALUES (1);\nASSERT (SELECT COUNT(*) FROM #staged) = 1;\n";

    private const string MixedReport = """
        -- One overview page for the screen and one printout for paper.
        CREATE PAGE [Overview] AS DASHBOARD ( LAYOUT ( STRUCTURE = '.' ) );
        CREATE PAGE [Printout] AS PAGINATED (
          LAYOUT ( STRUCTURE = '.' ),
          PRINT_LAYOUT ( PAGE_SIZE = 'Letter', ORIENTATION = 'PORTRAIT', MARGINS = (0.75, 0.75, 0.75, 0.75), UNITS = 'in', OVERFLOW = 'SPLIT' )
        );
        """;

    [Fact]
    public async Task Portal_APaginatedReportFromHomeReopensAsAPaginatedReport()
    {
        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        var authorId = await SignInAsPublisherAsync(page);
        var folderId = await CreateWritableFolderAsync(authorId);
        await page.GotoWithDiagnosticsAsync("/studio.html");
        await WaitForHomeAsync(session);

        await page.Locator("[data-create-from-home='paginated']").ClickAsync();
        var name = $"Statement {Guid.NewGuid():N}"[..20];
        await page.Locator("[data-catalog-report-name]").FillAsync(name);
        await page.Locator("[data-catalog-report-folder]").SelectOptionAsync(folderId.ToString());
        await page.Locator("[data-catalog-create-confirm]").ClickAsync();
        await page.WaitForFunctionAsync(
            "name => (window.__STUDIO__?.state?.documents || []).some(d => d.name === name + '.rptsql' && d.reportId) && window.__STUDIO__.state.editorInstance",
            name, new PageWaitForFunctionOptions { Timeout = 20_000 });
        var reportId = await page.EvaluateAsync<int>("name => window.__STUDIO__.state.documents.find(d => d.name === name + '.rptsql').reportId", name);

        var saved = await AppendAndSaveAsync(page, "d => d.reportId === " + reportId);

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var report = await scope.ServiceProvider.GetRequiredService<PortalDbContext>().Reports.AsNoTracking()
                .SingleAsync(r => r.Id == reportId);
            Assert.Equal(CatalogDocumentKind.Report, report.Kind);
            Assert.Equal(Normalize(saved), Normalize(await File.ReadAllTextAsync(report.ScriptPath)));
        }

        // A fresh page reopens it from the catalog: Studio reads the workflow from the script.
        await page.GotoWithDiagnosticsAsync("/studio.html");
        await WaitForHomeAsync(session);
        var open = page.Locator($"[data-open-report='{reportId}']").First;
        await Expect(open).ToBeVisibleAsync(new() { Timeout = 20_000 });
        await open.ClickAsync();
        await AssertOpensAsPaginatedAsync(page, $"d => d.reportId === {reportId}", saved);
        Assert.Empty(session.PageErrors);
    }

    [Fact]
    public async Task Desktop_APaginatedReportFromHomeReopensAsAPaginatedReport()
    {
        await using var desktop = await DesktopAsync();
        var page = desktop.Session.Page;

        await page.Locator("[data-create-from-home='paginated']").ClickAsync();
        await WaitForDocumentAsync(page, "d => d.path.endsWith('.rptsql')");
        Assert.Equal("paginated", await page.EvaluateAsync<string>(
            "() => window.__STUDIO__.state.documents.find(d => d.path.endsWith('.rptsql')).reportWorkflow"));

        const string fileName = "statement.rptsql";
        var saved = await AppendAndSaveAsAsync(page, fileName, PaginatedAddition);
        Assert.Equal(Normalize(saved), Normalize(await File.ReadAllTextAsync(Path.Combine(desktop.Workspace.Root, fileName))));

        await ReopenAsync(desktop, fileName);
        await AssertOpensAsPaginatedAsync(page, $"d => d.path === '{fileName}'", saved);
        Assert.Empty(desktop.Session.PageErrors);
    }

    [Fact]
    public async Task Desktop_APipelineFromHomeReopensAsAPipeline()
    {
        await using var desktop = await DesktopAsync();
        var page = desktop.Session.Page;

        var card = page.Locator("[data-create-from-home='etl']:not([data-seed-sample])");
        await Expect(card).Not.ToHaveAttributeAsync("aria-disabled", "true", new() { Timeout = 20_000 });
        await card.ClickAsync();
        await WaitForDocumentAsync(page, "d => d.path.endsWith('.etlsql')");
        await page.EvaluateAsync("body => window.__STUDIO__.state.editorInstance.setValue(body)", PipelineBody);

        const string fileName = "load_orders.etlsql";
        await SaveAsAsync(page, fileName);
        Assert.Equal(Normalize(PipelineBody), Normalize(await File.ReadAllTextAsync(Path.Combine(desktop.Workspace.Root, fileName))));

        await ReopenAsync(desktop, fileName);
        await WaitForDocumentAsync(page, $"d => d.path === '{fileName}'");
        await page.WaitForFunctionAsync(
            "body => (window.__STUDIO__.state.editorInstance?.getValue?.() ?? '').replace(/\\r\\n/g, '\\n') === body",
            PipelineBody, new PageWaitForFunctionOptions { Timeout = 20_000 });
        // A pipeline gets the engine's flow projection and no report workflow or surface question.
        await Expect(page.Locator("[data-dag-view] [data-dag-status]")).ToHaveTextAsync("Engine projection", new() { Timeout = 20_000 });
        Assert.Null(await page.EvaluateAsync<string?>(
            $"() => window.__STUDIO__.state.documents.find(d => d.path === '{fileName}').reportWorkflow ?? null"));
        await Expect(page.Locator("[data-choose-workflow]")).ToHaveCountAsync(0);
        Assert.Empty(desktop.Session.PageErrors);
    }

    [Fact]
    public async Task Desktop_ChoosingAWorkflowForAMixedModeReportDoesNotDirtyTheScript()
    {
        await using var desktop = await DesktopAsync(seed: workspace =>
            File.WriteAllText(Path.Combine(workspace, "mixed.rptsql"), MixedReport));
        var page = desktop.Session.Page;

        await page.Locator("[data-open-file='mixed.rptsql']").First.ClickAsync();

        // Both modes are declared, so Studio cannot infer one and asks.
        var paginated = page.Locator("[data-choose-workflow='paginated']");
        await Expect(paginated).ToBeVisibleAsync(new() { Timeout = 20_000 });
        await paginated.ClickAsync();
        await page.WaitForFunctionAsync(
            "() => window.__STUDIO__.state.documents.find(d => d.path === 'mixed.rptsql')?.reportWorkflow === 'paginated'",
            null, new PageWaitForFunctionOptions { Timeout = 20_000 });
        await Expect(page.Locator(".etlsql-workflow-kind")).ToHaveTextAsync("Paginated Report");

        // The choice changes Studio's tools only.
        Assert.False(await page.EvaluateAsync<bool>(
            "() => window.__STUDIO__.state.documents.find(d => d.path === 'mixed.rptsql').isDirty"));
        Assert.Equal(Normalize(MixedReport), Normalize(await page.EvaluateAsync<string>(
            "() => window.__STUDIO__.state.editorInstance.getValue()")));
        Assert.Equal(MixedReport, await File.ReadAllTextAsync(Path.Combine(desktop.Workspace.Root, "mixed.rptsql")));
        Assert.Empty(desktop.Session.PageErrors);
    }

    // ── Shared steps ─────────────────────────────────────────────────────────

    private static async Task AssertOpensAsPaginatedAsync(IPage page, string match, string expectedScript)
    {
        await WaitForDocumentAsync(page, match);
        await page.WaitForFunctionAsync(
            "body => (window.__STUDIO__.state.editorInstance?.getValue?.() ?? '').replace(/\\r\\n/g, '\\n') === body",
            Normalize(expectedScript), new PageWaitForFunctionOptions { Timeout = 20_000 });
        await page.WaitForFunctionAsync(
            $"() => window.__STUDIO__.state.documents.find({match})?.reportWorkflow === 'paginated'",
            null, new PageWaitForFunctionOptions { Timeout = 20_000 });
        await Expect(page.Locator(".etlsql-workflow-kind")).ToHaveTextAsync("Paginated Report", new() { Timeout = 20_000 });
        // Inferred from the script's single page mode, so the surface question is never asked.
        await Expect(page.Locator("[data-choose-workflow]")).ToHaveCountAsync(0);
        Assert.False(await page.EvaluateAsync<bool>($"() => window.__STUDIO__.state.documents.find({match}).isDirty"));
    }

    private static async Task<string> AppendAndSaveAsync(IPage page, string match)
    {
        var script = await page.EvaluateAsync<string>("() => window.__STUDIO__.state.editorInstance.getValue()");
        var saved = script + PaginatedAddition;
        await page.EvaluateAsync("body => window.__STUDIO__.state.editorInstance.setValue(body)", saved);
        await page.Locator("[data-action='save']").ClickAsync();
        await page.WaitForFunctionAsync($"() => window.__STUDIO__.state.documents.find({match})?.isDirty === false",
            null, new PageWaitForFunctionOptions { Timeout = 15_000 });
        return saved;
    }

    private static async Task<string> AppendAndSaveAsAsync(IPage page, string fileName, string addition)
    {
        var script = await page.EvaluateAsync<string>("() => window.__STUDIO__.state.editorInstance.getValue()");
        var saved = script + addition;
        await page.EvaluateAsync("body => window.__STUDIO__.state.editorInstance.setValue(body)", saved);
        await SaveAsAsync(page, fileName);
        return saved;
    }

    /// <summary>An untitled desktop document saves through the Save As prompt.</summary>
    private static async Task SaveAsAsync(IPage page, string fileName)
    {
        await page.Locator("[data-action='save']").ClickAsync();
        var dialog = page.Locator(".etlsql-feedback-dialog");
        await dialog.WaitForAsync(new() { Timeout = 10_000 });
        await dialog.Locator("input").FillAsync(fileName);
        await dialog.Locator("button", new() { HasText = "Save" }).ClickAsync();
        await page.WaitForFunctionAsync(
            "name => window.__STUDIO__.state.documents.some(d => d.path === name && d.isDirty === false)",
            fileName, new PageWaitForFunctionOptions { Timeout = 20_000 });
    }

    private static async Task ReopenAsync(DesktopStudio desktop, string fileName)
    {
        var page = desktop.Session.Page;
        await page.ReloadAsync();
        await WaitForHomeAsync(desktop.Session);
        var open = page.Locator($"[data-open-file='{fileName}']").First;
        await open.WaitForAsync(new() { Timeout = 10_000 });
        await open.ClickAsync();
    }

    private static Task WaitForDocumentAsync(IPage page, string match) =>
        page.WaitForFunctionAsync(
            $"() => {{ const s = window.__STUDIO__?.state; const d = s?.documents?.find({match}); return Boolean(d && s.activeDocId === d.id && s.editorInstance); }}",
            null, new PageWaitForFunctionOptions { Timeout = 20_000 });

    private static async Task WaitForHomeAsync(BrowserSession session)
    {
        try
        {
            await session.Page.WaitForFunctionAsync("() => window.__STUDIO__?.state?.activeDocId === '__home__'", null,
                new PageWaitForFunctionOptions { Timeout = 20_000 });
        }
        catch (TimeoutException exception)
        {
            throw new Xunit.Sdk.XunitException(
                $"Studio Home did not open at {session.Page.Url}. Page errors: {string.Join(" | ", session.PageErrors)}. "
                + $"Failed requests: {string.Join(" | ", session.FailedRequests)}.", exception);
        }
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    // ── Hosts and people ─────────────────────────────────────────────────────

    private sealed class DesktopStudio(StudioTempWorkspace workspace, IAsyncDisposable host, BrowserSession session) : IAsyncDisposable
    {
        public StudioTempWorkspace Workspace => workspace;
        public BrowserSession Session => session;

        public async ValueTask DisposeAsync()
        {
            await session.DisposeAsync();
            await host.DisposeAsync();
            workspace.Dispose();
        }
    }

    private async Task<DesktopStudio> DesktopAsync(Action<string>? seed = null)
    {
        var workspace = new StudioTempWorkspace();
        seed?.Invoke(workspace.Root);
        var token = $"desktop-{Guid.NewGuid():N}";
        var host = WorkstationEditorApp.Create([],
            new WorkstationEditorOptions(workspace.Root, null, 0, false, token,
                StudioMode: true, InstanceId: Guid.NewGuid().ToString("D")));
        await host.StartAsync();
        var session = await fixture.NewSessionAsync();
        await session.Page.GotoWithDiagnosticsAsync($"{WorkstationEditorApp.GetListeningUrl(host)}/studio?token={token}");
        await WaitForHomeAsync(session);
        return new DesktopStudio(workspace, host, session);
    }

    private async Task<int> SignInAsPublisherAsync(IPage page)
    {
        var name = $"home_author_{Guid.NewGuid():N}"[..26];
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
        var folder = new Folder { Name = $"Home Folder {suffix}", Path = $"/HomeFolder-{suffix}", OwnerId = authorId };
        db.Folders.Add(folder);
        await db.SaveChangesAsync();
        return folder.Id;
    }
}
