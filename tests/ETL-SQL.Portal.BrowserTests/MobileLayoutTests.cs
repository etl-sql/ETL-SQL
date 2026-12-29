using System.Text.RegularExpressions;
using ETL_SQL.App;
using ETL_SQL.ReportHosting;
using ETL_SQL.Reporting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace ETL_SQL.Portal.BrowserTests;

/// <summary>A page with a <c>MOBILE_LAYOUT</c> uses its slots and columns on a phone, not the single-column fallback (#596).</summary>
[Trait("Category", "Browser")]
[Collection(DetailSurfaceCollection.Name)]
public sealed class MobileLayoutTests(DetailSurfaceHarnessFixture fixture)
{
    private sealed class Box
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Bottom { get; set; }
    }

    private static Task<Box> BoxAsync(IPage page, string slot) => page.EvaluateAsync<Box>(
        "slot => { const r = [...document.querySelectorAll('.page-grid > div')].find(d => d.style.gridArea.split(' ')[0] === slot).getBoundingClientRect(); return { x: r.x, y: r.y, bottom: r.bottom }; }", slot);

    /// <summary>The Report Player adds its own rules before the shared ones.</summary>
    [Theory]
    [InlineData(false, "NONE")]
    [InlineData(true, "NONE")]
    [InlineData(false, "SCREEN")]
    [InlineData(true, "SCREEN")]
    public async Task OnAPhone_TheMobileLayoutDecidesOrderAndColumns(bool player, string fit)
    {
        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;

        // One column in another order than on the desktop.
        await RenderAsync(page, player, fit, "T / C", 1024, 1200);
        Box c = await BoxAsync(page, "C"), t = await BoxAsync(page, "T");
        Assert.True(c.X < t.X && c.Y == t.Y, "desktop: C and T side by side");
        foreach (var width in new[] { 900, 540 })
        {
            await page.SetViewportSizeAsync(width, 800);
            await page.WaitForFunctionAsync("() => document.querySelector('.page-grid').dataset.activeLayout === 'MOBILE'");
            await page.WaitForTimeoutAsync(450);
            c = await BoxAsync(page, "C");
            t = await BoxAsync(page, "T");
            Assert.True(t.Bottom <= c.Y && t.X == c.X, $"{width}: T above C, but T ends at {t.Bottom} and C starts at {c.Y}");
        }

        // Back to the desktop layout.
        await page.SetViewportSizeAsync(1200, 800);
        await page.WaitForFunctionAsync("() => document.querySelector('.page-grid').dataset.activeLayout === 'DEFAULT'");
        c = await BoxAsync(page, "C");
        t = await BoxAsync(page, "T");
        Assert.True(c.X < t.X && c.Y == t.Y, "desktop again: C and T side by side");

        // Two columns.
        await RenderAsync(page, player, fit, "T C", 768, 540);
        c = await BoxAsync(page, "C");
        t = await BoxAsync(page, "T");
        Assert.True(t.X < c.X && t.Y == c.Y, "540: T beside C");
        Assert.Empty(session.PageErrors);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(480)]
    public async Task OnAPhone_WithoutAnActiveMobileLayout_EverythingIsInOneColumn(int? breakpoint)
    {
        await using var session = await fixture.NewSessionAsync();
        await RenderAsync(session.Page, true, "NONE", breakpoint == null ? null : "T C", breakpoint ?? 0, 600);
        Box c = await BoxAsync(session.Page, "C"), t = await BoxAsync(session.Page, "T");
        Assert.True(c.Bottom <= t.Y && c.X == t.X, "C above T, in the order of the page");
    }

    /// <summary>The report of the issue, as an offline file.</summary>
    [Fact]
    public async Task AnOfflineReport_UsesItsMobileLayoutOnAPhone()
    {
        var folder = Directory.CreateTempSubdirectory("mobile-layout-").FullName;
        try
        {
            var script = Path.Combine(folder, "clinic.rptsql");
            await File.WriteAllTextAsync(script, """
                SELECT visit_id, clinic, wait_minutes INTO #visits FROM (
                  SELECT 'V-101' AS visit_id, 'North' AS clinic, 3 AS wait_minutes UNION ALL SELECT 'V-103', 'South', 4) AS seed;
                CREATE VISUAL WaitMinutesBar AS BAR (
                  SOURCE = (SELECT clinic, SUM(wait_minutes) AS total FROM #visits GROUP BY clinic), MAPPINGS (X = clinic, Y = total));
                CREATE VISUAL VisitDetailsTable AS TABLE (SOURCE = (SELECT visit_id, clinic FROM #visits ORDER BY visit_id));
                CREATE PAGE ClinicResponsive AS DASHBOARD (
                  LAYOUT (STRUCTURE = 'C T', MAP ('C' = WaitMinutesBar, 'T' = VisitDetailsTable)),
                  MOBILE_LAYOUT (STRUCTURE = 'T / C', MAP ('C' = WaitMinutesBar, 'T' = VisitDetailsTable), BREAKPOINT = 768));
                """);
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var service = new DashboardService(script, provider.GetRequiredService<IServiceScopeFactory>());
            var html = Path.Combine(folder, "clinic.html");
            await File.WriteAllTextAsync(html, OfflineSnapshotViewer.Build(await service.GetManifestAsync(), DateTimeOffset.UnixEpoch));

            await using var session = await fixture.NewSessionAsync();
            await session.Page.SetViewportSizeAsync(540, 800);
            await session.Page.GotoWithDiagnosticsAsync(new Uri(html).AbsoluteUri);
            await session.Page.Locator(".page-grid > div .visual-card").Nth(1).WaitForAsync();
            Box c = await BoxAsync(session.Page, "C"), t = await BoxAsync(session.Page, "T");
            Assert.True(t.Bottom <= c.Y, $"T above C, but T ends at {t.Bottom} and C starts at {c.Y}");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task RenderAsync(IPage page, bool player, string fit, string? structure, int breakpoint, int width)
    {
        await page.GotoAsync("about:blank");
        await page.SetViewportSizeAsync(width, 800);
        await page.SetContentAsync("<main id=\"root\"></main>");
        await page.EvaluateAsync(
            """
            ([fit, structure, breakpoint]) => {
              const slotMap = { C: 'First', T: 'Second' };
              const visual = name => ({ name, visualType: 'TABLE', columns: ['Status'], rows: [['Ready'], ['Done']] });
              window.acquireVsCodeApi = () => ({ postMessage() {} });
              window.__MANIFEST__ = {
                type: 'reportManifest',
                pages: [{ name: 'Overview', structure: 'C T', slotMap, options: { FIT: fit },
                          mobileLayout: structure ? { structure, slotMap, breakpoint } : undefined }],
                visuals: [visual('First'), visual('Second')],
              };
            }
            """, new object?[] { fit, structure, breakpoint });
        if (player)
        {
            var source = await File.ReadAllTextAsync(FindRepoFile(Path.Combine("src", "ETL-SQL.ReportPlayer", "Program.cs")));
            var css = Regex.Match(source, "const string SharedCss = @\"(?<css>(?:[^\"]|\"\")*)\"").Groups["css"].Value;
            Assert.Contains(".page-grid", css);
            await page.AddStyleTagAsync(new() { Content = css.Replace("\"\"", "\"") });
        }
        var shared = Path.Combine("src", "ETL-SQL.ReportRuntime", "Resources", "Shared");
        await page.AddStyleTagAsync(new() { Path = FindRepoFile(Path.Combine(shared, "report-runtime.css")) });
        await page.AddScriptTagAsync(new() { Path = FindRepoFile(Path.Combine(shared, "report-runtime.bundle.js")) });
        await page.Locator(".page-grid > div .visual-card").Nth(1).WaitForAsync();
        await page.WaitForTimeoutAsync(450);
    }

    private static string FindRepoFile(string relativePath)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, relativePath))) return Path.Combine(folder.FullName, relativePath);
        throw new FileNotFoundException(relativePath);
    }
}
