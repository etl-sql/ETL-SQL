using System.Text.Json;
using ETL_SQL.App;
using ETL_SQL.Portal.Data;
using ETL_SQL.ReportHosting;
using ETL_SQL.Reporting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace ETL_SQL.Portal.BrowserTests;

/// <summary>
/// Real-Chromium verification of <c>PAGE OPTIONS (FIT = 'SCREEN', MIN_HEIGHT, ROW_WEIGHTS)</c>
/// and card-embedded dark-theme SVGs using the real kitchen-sink report.
/// </summary>
[Trait("Category", "Browser")]
[Collection(DetailSurfaceCollection.Name)]
public sealed class FitPageSizingTests(DetailSurfaceHarnessFixture fixture) : IDisposable
{
    private readonly string workDir = Directory.CreateTempSubdirectory("fit-page-sizing-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(workDir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class FitGeometry
    {
        public double ViewportHeight { get; set; }
        public double PageHeight { get; set; }
        public double GridHeight { get; set; }
        public double GridScrollHeight { get; set; }
        public string GridRows { get; set; } = string.Empty;
        public double ChartWrapperHeight { get; set; }
        public double SvgHeight { get; set; }
        public double TableCardHeight { get; set; }
        public bool HasWhiteBgRect { get; set; }
        public double H3MarginTop { get; set; }
    }

    [Fact]
    public async Task KitchenSinkOverview_FitsViewportWithRowWeights_RespectsMinHeight_AndRendersDarkCardSvg()
    {
        var scriptPath = FindRepoFile(Path.Combine("samples", "10_Kitchen_Sinks", "report_kitchen_sink.rptsql"));
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var service = new DashboardService(scriptPath, provider.GetRequiredService<IServiceScopeFactory>());
        var manifest = await service.GetManifestAsync();
        Assert.NotEmpty(manifest.Pages);
        Assert.NotEmpty(manifest.Visuals);

        var htmlPath = Path.Combine(workDir, "kitchen-sink-fit.html");
        File.WriteAllText(htmlPath, OfflineSnapshotViewer.Build(manifest, DateTimeOffset.UnixEpoch));
        var url = new Uri(htmlPath).AbsoluteUri;

        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        await page.SetViewportSizeAsync(1440, 900);

        await page.GotoWithDiagnosticsAsync(url);
        await page.WaitForTimeoutAsync(1000);

        Assert.True(session.PageErrors.Count == 0, "PageErrors: " + string.Join(" | ", session.PageErrors));
        Assert.True(session.ConsoleErrors.Count == 0, "ConsoleErrors: " + string.Join(" | ", session.ConsoleErrors));
        var rootText = await page.EvaluateAsync<string>("() => document.body.innerText.slice(0, 500)");
        Assert.True(await page.Locator(".visual-card").CountAsync() > 0, $"No .visual-card rendered. Body: {rootText}");
        var debugState = await page.EvaluateAsync<string>(
            "() => JSON.stringify([...document.querySelectorAll('.page')].map(p => ({ id: p.id, cls: p.className, fit: p.dataset.fit, minH: p.dataset.fitMinHeight, rw: p.dataset.fitRowWeights, svgs: p.querySelectorAll('.native-chart-wrapper svg').length })))");
        Assert.True(
            await page.Locator(".page[data-fit='SCREEN'].active .native-chart-wrapper svg").CountAsync() > 0,
            $"No active fit-screen SVG found. Pages: {debugState}");

        var desktop = await MeasureAsync(page);
        Assert.Empty(session.PageErrors);
        Assert.InRange(desktop.PageHeight, 700, desktop.ViewportHeight);
        Assert.True(desktop.GridScrollHeight <= desktop.PageHeight + 2,
            $"Single-page FIT='SCREEN' overflowed: gridScrollHeight={desktop.GridScrollHeight} > pageHeight={desktop.PageHeight}");
        Assert.Equal("auto minmax(0px, 2fr) minmax(0px, 2fr) minmax(0px, 1.5fr)", desktop.GridRows);
        Assert.True(desktop.ChartWrapperHeight >= 100, $"Expected chart wrapper >= 100px, got {desktop.ChartWrapperHeight}");
        Assert.True(desktop.SvgHeight >= desktop.ChartWrapperHeight * 0.85,
            $"Expected SVG height ({desktop.SvgHeight}) to fill chart wrapper ({desktop.ChartWrapperHeight})");
        Assert.False(desktop.HasWhiteBgRect, "Embedded dark card SVG should not paint an opaque white background rect.");
        Assert.Equal(0, desktop.H3MarginTop);

        // Collapsing the first chart row switches its grid track to auto and expands the table row.
        var beforeTableHeight = desktop.TableCardHeight;
        await page.Locator(".page[data-fit='SCREEN'].active .visual-card:has(.chart-wrapper) .visual-collapse-btn").First.ClickAsync();
        await page.WaitForTimeoutAsync(450);
        var collapsed = await MeasureAsync(page);
        Assert.Equal("auto auto minmax(0px, 2fr) minmax(0px, 1.5fr)", collapsed.GridRows);
        Assert.True(collapsed.TableCardHeight > beforeTableHeight + 30,
            $"Expected table card to expand after collapsing a chart row ({beforeTableHeight} -> {collapsed.TableCardHeight})");

        // Expand it back and confirm the automatic row-budget floor holds on a short viewport.
        await page.Locator(".page[data-fit='SCREEN'].active .visual-card.visual-collapsed .visual-collapse-btn").First.ClickAsync();
        await page.SetViewportSizeAsync(1440, 600);
        await page.WaitForTimeoutAsync(450);

        var shortViewport = await MeasureAsync(page);
        Assert.True(shortViewport.PageHeight >= 710, $"Expected automatic row-budget floor >= 716px, got {shortViewport.PageHeight}");
        Assert.Empty(session.PageErrors);
    }

    [Fact]
    public async Task ScreenFit_ReleasesResizeListenersOnRefresh_AndShowsTableSubtitleOnMobile()
    {
        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        await page.SetViewportSizeAsync(1400, 900);
        await page.SetContentAsync("<main id=\"root\"></main>");
        await page.EvaluateAsync(
            """
            () => {
              const resizeListeners = new Set();
              const add = window.addEventListener.bind(window);
              const remove = window.removeEventListener.bind(window);
              window.addEventListener = (type, listener, options) => {
                if (type === 'resize') resizeListeners.add(listener);
                add(type, listener, options);
              };
              window.removeEventListener = (type, listener, options) => {
                if (type === 'resize') resizeListeners.delete(listener);
                remove(type, listener, options);
              };
              window.getResizeListenerCount = () => resizeListeners.size;
              window.acquireVsCodeApi = () => ({ postMessage() {} });
              window.__MANIFEST__ = {
                type: 'reportManifest',
                pages: [{ name: 'Overview', structure: 'tile', slotMap: { tile: 'Status' }, options: { FIT: 'SCREEN' } }],
                visuals: [{
                  name: 'Status', visualType: 'TABLE', columns: ['Status'], rows: [['Ready']],
                  options: { SUBTITLE: 'Current status' },
                }],
              };
            }
            """);
        var resources = Path.Combine("src", "ETL-SQL.ReportRuntime", "Resources", "Shared");
        await page.AddStyleTagAsync(new() { Path = FindRepoFile(Path.Combine(resources, "report-runtime.css")) });
        await page.AddScriptTagAsync(new() { Path = FindRepoFile(Path.Combine(resources, "report-runtime.bundle.js")) });

        var subtitle = page.Locator(".page[data-fit='SCREEN'] .visual-subtitle");
        await subtitle.WaitForAsync(new() { State = WaitForSelectorState.Attached });
        Assert.False(await subtitle.IsVisibleAsync());
        var initialListeners = await page.EvaluateAsync<int>("() => window.getResizeListenerCount()");
        Assert.True(initialListeners > 0);

        await page.EvaluateAsync(
            """
            async () => {
              const root = document.getElementById('root');
              for (let refresh = 0; refresh < 5; refresh++) {
                await new Promise(resolve => {
                  const observer = new MutationObserver(() => {
                    observer.disconnect();
                    resolve();
                  });
                  observer.observe(root, { childList: true });
                  window.postMessage(window.__MANIFEST__, '*');
                });
              }
            }
            """);
        Assert.Equal(initialListeners, await page.EvaluateAsync<int>("() => window.getResizeListenerCount()"));

        await page.SetViewportSizeAsync(630, 760);
        await subtitle.WaitForAsync(new() { State = WaitForSelectorState.Visible });
        Assert.Equal("Current status", await subtitle.TextContentAsync());
        Assert.Empty(session.PageErrors);
    }

    [Fact]
    public async Task Phase2Charts_WaterfallBoxPlotHeatMapFunnel_Paint1To1InChromium_AndRepaintOnResize()
    {
        var script =
            """
            SELECT 'Start' AS step, 100 AS delta INTO #wf;
            INSERT INTO #wf VALUES ('Gain', 45), ('Loss', -20), ('End', 125);

            SELECT 'North' AS grp, 10 AS val INTO #bx;
            INSERT INTO #bx VALUES ('North', 22), ('North', 35), ('North', 48), ('South', 14), ('South', 28), ('South', 42), ('South', 60);

            SELECT 'North' AS reg, 'A' AS cat, 120 AS amt INTO #hm;
            INSERT INTO #hm VALUES ('North', 'B', 80), ('South', 'A', 150), ('South', 'B', 45);

            SELECT 'Leads' AS stage, 1000 AS cnt INTO #fn;
            INSERT INTO #fn VALUES ('Qualified', 450), ('Proposal', 220), ('Won', 95);

            CREATE VISUAL WfChart AS WATERFALL (SOURCE = #wf, MAPPINGS (X = step, Y = delta), OPTIONS (TITLE = 'Waterfall'));
            CREATE VISUAL BoxChart AS BOXPLOT (SOURCE = #bx, MAPPINGS (X = grp, Y = val), OPTIONS (TITLE = 'BoxPlot', SHOW_MEAN = ON));
            CREATE VISUAL HeatChart AS HEATMAP (SOURCE = #hm, MAPPINGS (X = reg, Y = cat, VALUE = amt), OPTIONS (TITLE = 'HeatMap', SHOW_VALUES = ON));
            CREATE VISUAL FunnelChart AS FUNNEL (SOURCE = #fn, MAPPINGS (X = stage, Y = cnt), OPTIONS (TITLE = 'Funnel', SHOW_PERCENT = ON, DATA_LABELS = ON));

            CREATE PAGE Phase2 AS DASHBOARD (
                LAYOUT (
                    STRUCTURE = 'a b / c d',
                    MAP ('a' = WfChart, 'b' = BoxChart, 'c' = HeatChart, 'd' = FunnelChart)
                ),
                OPTIONS (FIT = 'SCREEN')
            );
            """;

        var scriptPath = Path.Combine(workDir, "phase2-painter.rptsql");
        File.WriteAllText(scriptPath, script);

        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var service = new DashboardService(scriptPath, provider.GetRequiredService<IServiceScopeFactory>());
        var manifest = await service.GetManifestAsync();

        var htmlPath = Path.Combine(workDir, "phase2-painter.html");
        File.WriteAllText(htmlPath, OfflineSnapshotViewer.Build(manifest, DateTimeOffset.UnixEpoch));

        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        var layoutRequests = 0;
        page.Request += (_, req) =>
        {
            if (req.Url.Contains("/layout", StringComparison.OrdinalIgnoreCase)) layoutRequests++;
        };

        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoWithDiagnosticsAsync(new Uri(htmlPath).AbsoluteUri);
        await page.WaitForTimeoutAsync(600);

        Assert.Empty(session.PageErrors);
        Assert.Empty(session.ConsoleErrors);

        async Task<Dictionary<string, JsonElement>> MeasureAllAsync()
        {
            var raw = await page.EvaluateAsync<string>(
                """
                () => {
                  const result = {};
                  for (const name of ['WfChart', 'BoxChart', 'HeatChart', 'FunnelChart']) {
                    const card = document.querySelector(`[data-visual-name="${name}"]`);
                    const wrapper = card?.querySelector('.native-chart-wrapper');
                    const svg = wrapper?.querySelector('svg[data-painter="1to1"]');
                    const wRect = wrapper?.getBoundingClientRect();
                    const sRect = svg?.getBoundingClientRect();
                    result[name] = {
                      hasPainter: Boolean(svg),
                      svgW: sRect ? Math.round(sRect.width) : 0,
                      svgH: sRect ? Math.round(sRect.height) : 0,
                      wrapW: wRect ? Math.round(wRect.width) : 0,
                      wrapH: wRect ? Math.round(wRect.height) : 0,
                      interactiveMarks: svg ? svg.querySelectorAll('[data-row-index]').length : 0,
                    };
                  }
                  return JSON.stringify(result);
                }
                """);
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(raw)!;
        }

        var initial = await MeasureAllAsync();
        foreach (var name in new[] { "WfChart", "BoxChart", "HeatChart", "FunnelChart" })
        {
            var m = initial[name];
            Assert.True(m.GetProperty("hasPainter").GetBoolean(), $"{name} did not render with 1:1 painter.");
            Assert.True(m.GetProperty("interactiveMarks").GetInt32() > 0, $"{name} missing [data-row-index] marks.");
            var svgW = m.GetProperty("svgW").GetDouble();
            var wrapW = m.GetProperty("wrapW").GetDouble();
            var svgH = m.GetProperty("svgH").GetDouble();
            var wrapH = m.GetProperty("wrapH").GetDouble();
            Assert.True(Math.Abs(svgW - wrapW) <= Math.Max(4, wrapW * 0.02), $"{name} width mismatch: svg={svgW} vs wrap={wrapW}");
            Assert.True(Math.Abs(svgH - wrapH) <= Math.Max(4, wrapH * 0.02), $"{name} height mismatch: svg={svgH} vs wrap={wrapH}");
        }

        // Resize viewport and verify 1:1 repaint with zero /layout round-trips.
        await page.SetViewportSizeAsync(980, 720);
        await page.WaitForTimeoutAsync(450);

        var resized = await MeasureAllAsync();
        foreach (var name in new[] { "WfChart", "BoxChart", "HeatChart", "FunnelChart" })
        {
            var beforeW = initial[name].GetProperty("svgW").GetDouble();
            var afterW = resized[name].GetProperty("svgW").GetDouble();
            Assert.True(afterW < beforeW - 40, $"{name} did not repaint narrower on resize ({beforeW} -> {afterW}).");
        }
        Assert.Equal(0, layoutRequests);
        Assert.Empty(session.PageErrors);
    }

    [Fact]
    public async Task CardShellSlices2And3_BookshelfHorizontalCollapse_AndContainerQueryKpiDensity_WorkInChromium()
    {
        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        await page.SetViewportSizeAsync(1280, 800);
        await page.SetContentAsync("<main id=\"root\"></main>");
        await page.EvaluateAsync(
            """
            () => {
              window.acquireVsCodeApi = () => ({ postMessage() {} });
              window.__MANIFEST__ = {
                type: 'reportManifest',
                pages: [{
                  name: 'ShellLab',
                  structure: 'side main main / side kpiFull kpiCompact / side kpiMicro kpiShort',
                  slotMap: {
                    side: 'SidePanel',
                    main: 'MainTable',
                    kpiFull: 'KpiFull',
                    kpiCompact: 'KpiCompact',
                    kpiMicro: 'KpiMicro',
                    kpiShort: 'KpiShort',
                  },
                }],
                visuals: [
                  {
                    name: 'SidePanel', visualType: 'TABLE', columns: ['Filter'], rows: [['North'], ['South']],
                    options: { TITLE: 'Filters', HEADER_POSITION: 'LEFT' },
                  },
                  {
                    name: 'MainTable', visualType: 'TABLE', columns: ['Region', 'Sales'], rows: [['North', 120], ['South', 95]],
                    options: { TITLE: 'Sales' },
                  },
                  {
                    name: 'KpiFull', visualType: 'CARD', columns: ['val', 'prev'], rows: [[12500, 10000]],
                    options: { TITLE: 'Revenue', SUBTITLE: 'FY26 YTD', 'mapping:value': 'val', 'mapping:delta': 'prev', goal: '12000', show_goal: 'ON', show_progress: 'ON' },
                    styles: { WIDTH: '260px', HEIGHT: '150px' },
                  },
                  {
                    name: 'KpiCompact', visualType: 'CARD', columns: ['val', 'prev'], rows: [[12500, 10000]],
                    options: { TITLE: 'Revenue', SUBTITLE: 'FY26 YTD', 'mapping:value': 'val', 'mapping:delta': 'prev', goal: '12000', show_goal: 'ON', show_progress: 'ON' },
                    styles: { WIDTH: '160px', HEIGHT: '150px' },
                  },
                  {
                    name: 'KpiMicro', visualType: 'CARD', columns: ['val', 'prev'], rows: [[12500, 10000]],
                    options: { TITLE: 'Revenue', SUBTITLE: 'FY26 YTD', 'mapping:value': 'val', 'mapping:delta': 'prev', goal: '12000', show_goal: 'ON', show_progress: 'ON' },
                    styles: { WIDTH: '110px', HEIGHT: '150px' },
                  },
                  {
                    name: 'KpiShort', visualType: 'CARD', columns: ['val', 'prev'], rows: [[12500, 10000]],
                    options: { TITLE: 'Revenue', SUBTITLE: 'FY26 YTD', 'mapping:value': 'val', 'mapping:delta': 'prev', goal: '12000', show_goal: 'ON', show_progress: 'ON' },
                    styles: { WIDTH: '260px', HEIGHT: '64px' },
                  },
                ],
              };
            }
            """);

        var resources = Path.Combine("src", "ETL-SQL.ReportRuntime", "Resources", "Shared");
        await page.AddStyleTagAsync(new() { Path = FindRepoFile(Path.Combine(resources, "report-runtime.css")) });
        await page.AddScriptTagAsync(new() { Path = FindRepoFile(Path.Combine(resources, "report-runtime.bundle.js")) });

        var sideCard = page.Locator("[data-visual-name='SidePanel']");
        await sideCard.WaitForAsync(new() { State = WaitForSelectorState.Visible });

        // Slice 2: Left-header card collapses horizontally into a vertical spine and frees grid column width.
        var beforeMainWidth = await page.EvaluateAsync<double>(
            "() => document.querySelector('[data-visual-name=\"MainTable\"]').getBoundingClientRect().width");

        await sideCard.Locator(".visual-collapse-btn").ClickAsync();
        await page.WaitForTimeoutAsync(200);

        var collapsedState = await page.EvaluateAsync<string>(
            """
            () => {
              const grid = document.querySelector('.page-grid');
              const side = document.querySelector('[data-visual-name="SidePanel"]');
              const main = document.querySelector('[data-visual-name="MainTable"]');
              const headerText = side.querySelector('.visual-header-text');
              return JSON.stringify({
                hasHorizClass: side.classList.contains('visual-collapsed-horizontal'),
                sideWidth: Math.round(side.getBoundingClientRect().width),
                mainWidth: Math.round(main.getBoundingClientRect().width),
                gridCols: grid.style.gridTemplateColumns,
                writingMode: getComputedStyle(headerText).writingMode,
              });
            }
            """);
        using (var doc = JsonDocument.Parse(collapsedState))
        {
            var r = doc.RootElement;
            Assert.True(r.GetProperty("hasHorizClass").GetBoolean());
            Assert.True(r.GetProperty("sideWidth").GetDouble() <= 60, $"Collapsed spine too wide: {collapsedState}");
            Assert.True(r.GetProperty("mainWidth").GetDouble() > beforeMainWidth + 200,
                $"Neighbor visual did not expand into freed width ({beforeMainWidth} -> {r.GetProperty("mainWidth").GetDouble()}).");
            Assert.StartsWith("auto ", r.GetProperty("gridCols").GetString(), StringComparison.Ordinal);
            Assert.Equal("vertical-rl", r.GetProperty("writingMode").GetString());
        }

        // Expand back restores equal columns.
        await sideCard.Locator(".visual-collapse-btn").ClickAsync();
        await page.WaitForTimeoutAsync(200);
        var restoredCols = await page.EvaluateAsync<string>("() => document.querySelector('.page-grid').style.gridTemplateColumns");
        Assert.Equal("repeat(3, 1fr)", restoredCols);

        // Slice 3: @container KPI density steps (Full, Compact, Micro width, Micro height).
        var kpiRaw = await page.EvaluateAsync<string>(
            """
            () => {
              const inspect = (name) => {
                const c = document.querySelector(`[data-visual-name="${name}"]`);
                const vis = (sel) => {
                  const el = c.querySelector(sel);
                  return Boolean(el && getComputedStyle(el).display !== 'none');
                };
                return {
                  label: vis('.card-label'),
                  number: vis('.card-number'),
                  delta: vis('.card-delta'),
                  subtitle: vis('.card-subtitle'),
                  goal: vis('.card-goal'),
                  progress: vis('.card-progress'),
                };
              };
              return JSON.stringify({
                full: inspect('KpiFull'),
                compact: inspect('KpiCompact'),
                micro: inspect('KpiMicro'),
                short: inspect('KpiShort'),
              });
            }
            """);
        using (var doc = JsonDocument.Parse(kpiRaw))
        {
            var full = doc.RootElement.GetProperty("full");
            Assert.True(full.GetProperty("subtitle").GetBoolean());
            Assert.True(full.GetProperty("goal").GetBoolean());
            Assert.True(full.GetProperty("progress").GetBoolean());
            Assert.True(full.GetProperty("delta").GetBoolean());

            var compact = doc.RootElement.GetProperty("compact");
            Assert.True(compact.GetProperty("label").GetBoolean());
            Assert.True(compact.GetProperty("number").GetBoolean());
            Assert.True(compact.GetProperty("delta").GetBoolean());
            Assert.False(compact.GetProperty("subtitle").GetBoolean());
            Assert.False(compact.GetProperty("goal").GetBoolean());
            Assert.False(compact.GetProperty("progress").GetBoolean());

            foreach (var key in new[] { "micro", "short" })
            {
                var m = doc.RootElement.GetProperty(key);
                Assert.True(m.GetProperty("label").GetBoolean(), $"{key} should keep label.");
                Assert.True(m.GetProperty("number").GetBoolean(), $"{key} should keep number.");
                Assert.False(m.GetProperty("delta").GetBoolean(), $"{key} should hide delta.");
                Assert.False(m.GetProperty("goal").GetBoolean(), $"{key} should hide goal.");
            }
        }

        Assert.Empty(session.PageErrors);
    }

    private static async Task<FitGeometry> MeasureAsync(IPage page) =>
        await page.EvaluateAsync<FitGeometry>(
            """
            () => {
              const p = document.querySelector('.page[data-fit="SCREEN"].active');
              const grid = p.querySelector('.page-grid');
              const wrapper = p.querySelector('.native-chart-wrapper');
              const svg = wrapper.querySelector('svg');
              const h3 = p.querySelector('.visual-card > h3');
              const tableCard = p.querySelector('.visual-card:has(.table-wrapper)');
              const pRect = p.getBoundingClientRect();
              const gRect = grid.getBoundingClientRect();
              const wRect = wrapper.getBoundingClientRect();
              const sRect = svg.getBoundingClientRect();
              const tRect = tableCard ? tableCard.getBoundingClientRect() : { height: 0 };
              const hasWhiteBgRect = Array.from(svg.querySelectorAll('rect'))
                .some(r => (r.getAttribute('fill') || '').toLowerCase() === 'white');
              return {
                viewportHeight: window.innerHeight,
                pageHeight: pRect.height,
                gridHeight: gRect.height,
                gridScrollHeight: grid.scrollHeight,
                gridRows: grid.style.gridTemplateRows || '',
                chartWrapperHeight: wRect.height,
                svgHeight: sRect.height,
                tableCardHeight: tRect.height,
                hasWhiteBgRect,
                h3MarginTop: parseFloat(getComputedStyle(h3).marginTop) || 0,
              };
            }
            """);

    private static string FindRepoFile(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "ETL-SQL.slnx")))
                return Path.Combine(current.FullName, relativePath);
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}

/// <summary>
/// End-to-end kitchen-sink Overview layout acceptance fixture in Studio and live Portal viewer:
/// arrange Overview visuals in Studio, save and reopen, verify screen-fit geometry and internal
/// table scrolling at 1440 × 900 and 1280 × 800, verify slicer/cross-filter/drill-down, and
/// confirm the remaining pages render without regressions.
/// </summary>
[Trait("Category", "Browser")]
[Collection(StudioAuthoringCollection.Name)]
public sealed class KitchenSinkOverviewStudioLayoutTests(StudioAuthoringFixture fixture)
{
    private sealed class OverviewViewportGeometry
    {
        public double ViewportWidth { get; set; }
        public double ViewportHeight { get; set; }
        public double PageHeight { get; set; }
        public double GridHeight { get; set; }
        public double GridScrollHeight { get; set; }
        public string GridRows { get; set; } = string.Empty;
        public double TableCardHeight { get; set; }
        public double TableWrapperClientHeight { get; set; }
        public double TableWrapperScrollHeight { get; set; }
        public string TableWrapperOverflowY { get; set; } = string.Empty;
        public List<TileRect> Tiles { get; set; } = [];
    }

    private sealed class TileRect
    {
        public string Name { get; set; } = string.Empty;
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public double SvgHeight { get; set; }
        public double Right => Left + Width;
        public double Bottom => Top + Height;
    }

    [Fact]
    public async Task KitchenSinkOverview_ArrangeInStudio_SurvivesReopen_FitsBothViewports_AndKeepsInteractionsWorking()
    {
        var scriptPath = FindRepoFile(Path.Combine("samples", "10_Kitchen_Sinks", "report_kitchen_sink.rptsql"));
        var originalScript = await File.ReadAllTextAsync(scriptPath);

        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        await page.SetViewportSizeAsync(1440, 900);
        await fixture.SignInAsync(page);

        var reportId = await CreateKitchenSinkReportAsync(page, originalScript);

        // ── 1. Open in Studio and inspect Overview canvas ────────────────────
        await page.GotoWithDiagnosticsAsync($"/studio.html?reportId={reportId}");
        await page.WaitForFunctionAsync("() => Boolean(window.__STUDIO__)", null, new() { Timeout = 20_000 });
        await page.Locator("[data-projection='canvas']").ClickAsync();

        var barCard = page.Locator(".etlsql-dsgn-visual-card[data-vid*='BarByRegion']");
        var lineCard = page.Locator(".etlsql-dsgn-visual-card[data-vid*='LineTrend']");
        var drillCard = page.Locator(".etlsql-dsgn-visual-card[data-vid*='DrillRegionDetail']");
        var slicerCard = page.Locator(".etlsql-dsgn-visual-card[data-vid*='RegionSlicer']");
        var tableCard = page.Locator(".etlsql-dsgn-visual-card[data-vid*='TxnTable']");

        await barCard.WaitForAsync(new() { Timeout = 20_000 });
        await lineCard.WaitForAsync(new() { Timeout = 15_000 });
        await drillCard.WaitForAsync(new() { Timeout = 15_000 });
        await slicerCard.WaitForAsync(new() { Timeout = 15_000 });
        await tableCard.WaitForAsync(new() { Timeout = 15_000 });

        var lineBefore = await PlacementAsync(page, "LineTrend");
        var drillBefore = await PlacementAsync(page, "DrillRegionDetail");
        Assert.False(string.IsNullOrWhiteSpace(lineBefore));
        Assert.False(string.IsNullOrWhiteSpace(drillBefore));

        // ── 2. Arrange Overview in Studio (swap LineTrend and DrillRegionDetail) ─
        // Use the inspector's numeric grid column control on both charts so the arrangement
        // goes through the real Studio canvas/inspector + canonical patcher pipeline.
        var (lineCol, _, _, _) = ParsePlacement(lineBefore);
        var (drillCol, _, _, _) = ParsePlacement(drillBefore);
        Assert.NotEqual(lineCol, drillCol);

        await SetVisualGridColAsync(page, lineCard, drillCol);
        await SetVisualGridColAsync(page, drillCard, lineCol);

        await page.WaitForFunctionAsync(
            """
            ([expectedLineCol, expectedDrillCol]) => {
                const visuals = window.__STUDIO__.state.designerInstance.getState().pages[0]?.visuals || [];
                const line = visuals.find(v => v.name === 'LineTrend');
                const drill = visuals.find(v => v.name === 'DrillRegionDetail');
                return line?.gridCol === expectedLineCol && drill?.gridCol === expectedDrillCol;
            }
            """,
            new[] { drillCol, lineCol },
            new() { Timeout = 15_000 });

        // ── 3. Save, reload, and verify arrangement + all pages survive ──────
        await page.WaitForFunctionAsync("() => window.__STUDIO__.state.documents[0].isDirty === true",
            null, new() { Timeout = 15_000 });
        var preSaveScript = await page.EvaluateAsync<string>(
            "() => window.__STUDIO__.state.editorInstance.getValue()");
        await page.Locator("[data-action='save']").ClickAsync();
        await page.WaitForFunctionAsync("() => window.__STUDIO__.state.documents[0].isDirty === false",
            null, new() { Timeout = 20_000 });

        var savedScript = await page.EvaluateAsync<string>(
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

        Assert.Equal(NormalizeEndings(preSaveScript), NormalizeEndings(savedScript));

        // Reopen in Studio and confirm the arranged positions persisted.
        await page.GotoWithDiagnosticsAsync($"/studio.html?reportId={reportId}");
        await page.WaitForFunctionAsync("() => Boolean(window.__STUDIO__)", null, new() { Timeout = 20_000 });
        await page.Locator("[data-projection='canvas']").ClickAsync();
        await lineCard.WaitForAsync(new() { Timeout = 20_000 });

        var reopenedScript = await page.EvaluateAsync<string>(
            "() => window.__STUDIO__.state.editorInstance.getValue()");
        Assert.Equal(NormalizeEndings(preSaveScript), NormalizeEndings(reopenedScript));
        var reopenedLine = ParsePlacement(await PlacementAsync(page, "LineTrend"));
        var reopenedDrill = ParsePlacement(await PlacementAsync(page, "DrillRegionDetail"));
        Assert.Equal(reopenedLine.Row, reopenedDrill.Row);
        Assert.True(reopenedDrill.Col < reopenedLine.Col,
            $"Expected DrillRegionDetail (col={reopenedDrill.Col}) to stay left of LineTrend (col={reopenedLine.Col}) after reopen.");

        // Confirm screen-fit options and all other kitchen-sink pages survived untouched.
        Assert.Contains("FIT = 'SCREEN'", savedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ROW_WEIGHTS", savedScript, StringComparison.OrdinalIgnoreCase);
        foreach (var pageName in new[] { "Overview", "Trends", "Composition", "Controls", "Detail", "FeatureLab", "BusinessSignals", "MapCharts", "FlowPlanning", "Drilldown" })
            Assert.Contains($"CREATE PAGE {pageName}", savedScript, StringComparison.OrdinalIgnoreCase);

        // ── 4. Preview reopened report at 1440 × 900 and 1280 × 800 ──────────
        await page.GotoWithDiagnosticsAsync($"/index.html#report-{reportId}");
        var execute = page.Locator("#execBtn");
        var refresh = page.Locator("#refreshBtn");
        await Expect(execute.Or(refresh).First).ToBeVisibleAsync(new() { Timeout = 30_000 });
        if (await execute.IsVisibleAsync()) await execute.ClickAsync();
        else await refresh.ClickAsync();

        var report = page.FrameLocator("#reportFrame iframe");
        await Expect(report.Locator(".page[data-fit='SCREEN'].active [data-visual-name='BarByRegion'] svg").First)
            .ToBeVisibleAsync(new() { Timeout = 60_000 });
        await Expect(report.Locator(".page[data-fit='SCREEN'].active [data-visual-name='TxnTable'] tbody tr").First)
            .ToBeVisibleAsync(new() { Timeout = 30_000 });

        foreach (var (width, height) in new[] { (1440, 900), (1280, 800) })
        {
            await page.SetViewportSizeAsync(width, height);
            await page.WaitForTimeoutAsync(500);
            var geom = await MeasureOverviewAsync(report);
            AssertOverviewGeometry(geom, $"{width}x{height}");
        }

        // Restore 1440 × 900 for interaction checks.
        await page.SetViewportSizeAsync(1440, 900);
        await page.WaitForTimeoutAsync(400);

        // ── 5. Verify live slicer, cross-filter, and drill-down ──────────────
        var initialRegions = await TxnTableRegionsAsync(report);
        Assert.True(initialRegions.Count > 1,
            $"Expected TxnTable to start with multiple regions, got: {string.Join(", ", initialRegions)}");

        // 5a. Region slicer narrows TxnTable to North, then resets to All.
        var regionSelect = report.Locator("[data-visual-name='RegionSlicer'] select").First;
        if (await regionSelect.CountAsync() > 0 && await regionSelect.IsVisibleAsync())
        {
            await regionSelect.SelectOptionAsync("North");
        }
        else
        {
            await report.Locator("[data-visual-name='RegionSlicer']").GetByText("North", new() { Exact = true }).ClickAsync();
        }
        await WaitForTxnRegionsAsync(report, regions => regions.SetEquals(["North"]),
            "RegionSlicer selecting North should narrow TxnTable to North only");

        if (await regionSelect.CountAsync() > 0 && await regionSelect.IsVisibleAsync())
        {
            await regionSelect.SelectOptionAsync("All");
        }
        else
        {
            await report.Locator("[data-visual-name='RegionSlicer']").GetByText("All", new() { Exact = true }).ClickAsync();
        }
        await WaitForTxnRegionsAsync(report, regions => regions.Count > 1,
            "RegionSlicer resetting to All should restore multiple regions in TxnTable");

        // 5b. Cross-filter / drill-down on BarByRegion filters TxnTable to the clicked region.
        var firstBar = report.Locator("[data-visual-name='BarByRegion'] [data-row-index]").First;
        await firstBar.WaitForAsync(new() { Timeout = 15_000 });
        var clickedRegion = await report.Locator("[data-visual-name='BarByRegion']").EvaluateAsync<string>(
            """
            el => {
                const mark = el.querySelector('[data-row-index]');
                return mark?.getAttribute('data-label')
                    || mark?.getAttribute('data-category')
                    || mark?.getAttribute('data-x')
                    || '';
            }
            """);
        await firstBar.ClickAsync();
        await WaitForTxnRegionsAsync(
            report,
            regions => regions.Count == 1 && (string.IsNullOrEmpty(clickedRegion) || regions.Contains(clickedRegion)),
            $"Clicking a bar in BarByRegion (region='{clickedRegion}') should drill down / filter TxnTable to that region");

        // ── 6. Spot-check another page to verify no regressions ──────────────
        var trendsTab = report.Locator(".page-tab, [data-page-tab]").Filter(new() { HasText = "Trends" }).First;
        if (await trendsTab.CountAsync() > 0)
        {
            await trendsTab.ClickAsync();
            await Expect(report.Locator(".page.active svg").First).ToBeVisibleAsync(new() { Timeout = 15_000 });
        }

        Assert.Empty(session.PageErrors);
    }

    private static void AssertOverviewGeometry(OverviewViewportGeometry geom, string label)
    {
        Assert.True(geom.GridScrollHeight <= geom.PageHeight + 4,
            $"[{label}] Screen-fit Overview overflowed: gridScrollHeight={geom.GridScrollHeight} > pageHeight={geom.PageHeight}");

        var byName = geom.Tiles.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var tileName in new[] { "BarByRegion", "RegionSlicer", "LineTrend", "DrillRegionDetail", "TxnTable" })
        {
            Assert.True(byName.TryGetValue(tileName, out var rect), $"[{label}] Missing Overview tile '{tileName}'. Found: {string.Join(", ", byName.Keys)}");
            Assert.True(rect!.Width >= 120 && rect.Height >= 60,
                $"[{label}] Tile '{tileName}' collapsed: {rect.Width}x{rect.Height}");
        }

        // Arranged row order: DrillRegionDetail was moved to the left of LineTrend on the same row.
        var drillRect = byName["DrillRegionDetail"];
        var lineRect = byName["LineTrend"];
        Assert.True(drillRect.Left < lineRect.Left,
            $"[{label}] Expected rearranged DrillRegionDetail (left={drillRect.Left}) to the left of LineTrend (left={lineRect.Left}).");
        Assert.True(Math.Abs(drillRect.Top - lineRect.Top) <= 6,
            $"[{label}] Expected DrillRegionDetail (top={drillRect.Top}) and LineTrend (top={lineRect.Top}) aligned on the same row.");

        // Non-overlapping tiles on Overview.
        for (var i = 0; i < geom.Tiles.Count; i++)
        {
            for (var j = i + 1; j < geom.Tiles.Count; j++)
            {
                var a = geom.Tiles[i];
                var b = geom.Tiles[j];
                var overlapX = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
                var overlapY = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
                Assert.False(overlapX > 2 && overlapY > 2,
                    $"[{label}] Tiles '{a.Name}' and '{b.Name}' overlap by {overlapX:F1}x{overlapY:F1}px.");
            }
        }

        // Charts render visible SVGs.
        foreach (var chart in new[] { "BarByRegion", "LineTrend", "DrillRegionDetail" })
        {
            var svgH = byName[chart].SvgHeight;
            Assert.True(svgH >= 80,
                $"[{label}] Expected chart '{chart}' SVG height >= 80px, got {svgH}.");
        }

        // TxnTable scrolls inside its tile rather than expanding the page.
        Assert.True(geom.TableWrapperOverflowY is "auto" or "scroll",
            $"[{label}] Expected TxnTable wrapper overflow-y auto/scroll, got '{geom.TableWrapperOverflowY}'.");
        Assert.True(geom.TableWrapperScrollHeight > geom.TableWrapperClientHeight,
            $"[{label}] Expected TxnTable to scroll inside its tile (scrollHeight={geom.TableWrapperScrollHeight} <= clientHeight={geom.TableWrapperClientHeight}).");
    }

    private static readonly JsonSerializerOptions GeometryJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static async Task<OverviewViewportGeometry> MeasureOverviewAsync(IFrameLocator report)
    {
        var json = await report.Locator(".page[data-fit='SCREEN'].active").EvaluateAsync<string>(
            """
            p => {
                const grid = p.querySelector('.page-grid');
                const pRect = p.getBoundingClientRect();
                const gRect = grid.getBoundingClientRect();
                const tiles = [];
                for (const name of ['BarByRegion', 'RegionSlicer', 'LineTrend', 'DrillRegionDetail', 'TxnTable']) {
                    const el = p.querySelector(`[data-visual-name="${name}"]`);
                    if (!el) continue;
                    const r = el.getBoundingClientRect();
                    const svg = el.querySelector('.native-chart-wrapper svg');
                    tiles.push({
                        name,
                        left: r.left,
                        top: r.top,
                        width: r.width,
                        height: r.height,
                        svgHeight: svg ? svg.getBoundingClientRect().height : 0,
                    });
                }
                const tableCard = p.querySelector('[data-visual-name="TxnTable"]');
                const wrapper = tableCard?.querySelector('.table-wrapper');
                const wrapperStyle = wrapper ? getComputedStyle(wrapper) : null;
                return JSON.stringify({
                    viewportWidth: window.innerWidth,
                    viewportHeight: window.innerHeight,
                    pageHeight: pRect.height,
                    gridHeight: gRect.height,
                    gridScrollHeight: grid.scrollHeight,
                    gridRows: grid.style.gridTemplateRows || '',
                    tableCardHeight: tableCard ? tableCard.getBoundingClientRect().height : 0,
                    tableWrapperClientHeight: wrapper ? wrapper.clientHeight : 0,
                    tableWrapperScrollHeight: wrapper ? wrapper.scrollHeight : 0,
                    tableWrapperOverflowY: wrapperStyle ? wrapperStyle.overflowY : '',
                    tiles,
                });
            }
            """);
        return JsonSerializer.Deserialize<OverviewViewportGeometry>(json, GeometryJsonOptions)!;
    }

    private static async Task<HashSet<string>> TxnTableRegionsAsync(IFrameLocator report)
    {
        var values = await report.Locator("[data-visual-name='TxnTable']").EvaluateAsync<string[]>(
            """
            el => {
                const headers = [...el.querySelectorAll('thead th')].map(th => (th.textContent || '').trim().toLowerCase());
                const col = headers.findIndex(h => h === 'region');
                if (col < 0) return [];
                return [...el.querySelectorAll('tbody tr')]
                    .map(tr => (tr.children[col]?.textContent || '').trim())
                    .filter(Boolean);
            }
            """);
        return new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task WaitForTxnRegionsAsync(IFrameLocator report, Func<HashSet<string>, bool> done, string because)
    {
        await ETL_SQL.TestSupport.LoadAwareWait.UntilAsync<HashSet<string>?>(
            because,
            async cancellationToken =>
            {
                try
                {
                    return await TxnTableRegionsAsync(report).WaitAsync(cancellationToken);
                }
                catch (PlaywrightException)
                {
                    return null;
                }
            },
            regions => regions is not null && done(regions),
            TimeSpan.FromSeconds(30),
            pollInterval: TimeSpan.FromMilliseconds(250),
            describe: regions => regions is null ? "TxnTable re-rendering" : $"Regions: {string.Join(", ", regions)}");
    }

    private static async Task SetVisualGridColAsync(IPage page, ILocator card, int newCol)
    {
        await card.ClickAsync();
        var colInput = page.Locator("#pp-col");
        await colInput.WaitForAsync(new() { Timeout = 10_000 });
        var generateResponse = page.WaitForResponseAsync(
            response => response.Url.EndsWith("/api/designer/generate", StringComparison.Ordinal)
                && response.Request.Method == "POST",
            new() { Timeout = 15_000 });
        await colInput.FillAsync(newCol.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await colInput.DispatchEventAsync("change");
        var resp = await generateResponse;
        Assert.True(resp.Ok, $"Generate failed with HTTP {resp.Status}: {await resp.TextAsync()}");
    }

    private static Task<string> PlacementAsync(IPage page, string visualName) =>
        page.EvaluateAsync<string>(
            """
            name => {
                const visual = window.__STUDIO__.state.designerInstance.getState().pages
                    .flatMap(page => page.visuals || [])
                    .find(item => item.name === name);
                return visual ? `${visual.gridCol}/${visual.gridRow}/${visual.gridColSpan}/${visual.gridRowSpan}` : '';
            }
            """, visualName);

    private static (int Col, int Row, int ColSpan, int RowSpan) ParsePlacement(string raw)
    {
        var parts = raw.Split('/');
        return (int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
    }

    private static string NormalizeEndings(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private async Task<int> CreateKitchenSinkReportAsync(IPage page, string scriptText)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var adminId = await db.Users.Where(user => user.UserName == PortalBrowserFixture.AdminUsername)
            .Select(user => user.Id)
            .SingleAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var folder = new Folder { Name = $"KitchenSink {suffix}", Path = $"/KitchenSink-{suffix}", OwnerId = adminId };
        db.Folders.Add(folder);
        await db.SaveChangesAsync();

        var report = await page.EvaluateAsync<JsonElement>(
            """
            async request => {
                const { studioApi } = await import('/js/api.js');
                return studioApi.createReport(request);
            }
            """,
            new
            {
                folderId = folder.Id,
                name = $"Kitchen Sink Overview {suffix}",
                scriptText
            });
        return report.GetProperty("id").GetInt32();
    }

    private static string FindRepoFile(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "ETL-SQL.slnx")))
                return Path.Combine(current.FullName, relativePath);
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public async Task VisualCardShell_HeaderPositionsAndCssTokenCascade_WorkInChromium()
    {
        const string scriptText = """
            SELECT 'North' AS Region, 120 AS Revenue INTO #Sales;
            INSERT INTO #Sales VALUES ('South', 210), ('West', 165);

            CREATE VISUAL LeftBar AS BAR (
              SOURCE = #Sales,
              MAPPINGS (X = Region, Y = Revenue),
              OPTIONS (TITLE = 'Left Header', HEADER_POSITION = 'LEFT'),
              STYLE (
                HEADER_BACKGROUND = 'rgb(30, 58, 138)',
                HEADER_BORDER = '2px solid rgb(59, 130, 246)',
                '--etl-chart-muted' = 'rgb(22, 163, 74)',
                '--etl-chart-grid' = 'rgb(239, 68, 68)'
              )
            );
            CREATE VISUAL BottomBar AS BAR (
              SOURCE = #Sales,
              MAPPINGS (X = Region, Y = Revenue),
              OPTIONS (TITLE = 'Bottom Header', HEADER_POSITION = 'BOTTOM')
            );
            CREATE VISUAL NoHeaderBar AS BAR (
              SOURCE = #Sales,
              MAPPINGS (X = Region, Y = Revenue),
              OPTIONS (TITLE = 'Hidden Header', HEADER_POSITION = 'NONE')
            );
            CREATE VISUAL TopBar AS BAR (
              SOURCE = #Sales,
              MAPPINGS (X = Region, Y = Revenue),
              OPTIONS (TITLE = 'Top Header'),
              STYLE (BORDER = '2px solid rgb(124, 58, 237)')
            );
            CREATE PAGE Shell AS DASHBOARD (
              LAYOUT (STRUCTURE = 'A B / C D', MAP ('A' = LeftBar, 'B' = BottomBar, 'C' = NoHeaderBar, 'D' = TopBar))
            );
            """;

        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        await page.SetViewportSizeAsync(1440, 900);
        await fixture.SignInAsync(page);
        var reportId = await CreateKitchenSinkReportAsync(page, scriptText);

        await page.GotoWithDiagnosticsAsync($"/index.html#report-{reportId}");
        var execute = page.Locator("#execBtn");
        var refresh = page.Locator("#refreshBtn");
        await Expect(execute.Or(refresh).First).ToBeVisibleAsync(new() { Timeout = 30_000 });
        if (await execute.IsVisibleAsync()) await execute.ClickAsync();
        else await refresh.ClickAsync();

        var report = page.FrameLocator("#reportFrame iframe");
        await Expect(report.Locator(".visual-card[data-name='LeftBar'] svg[data-painter='1to1']").First)
            .ToBeVisibleAsync(new() { Timeout = 30_000 });

        var probe = await report.Locator(".page.active").EvaluateAsync<JsonElement>(
            """
            p => {
                const measure = name => {
                    const card = p.querySelector(`.visual-card[data-name="${name}"]`);
                    const header = card?.querySelector(':scope > .visual-header');
                    const body = card?.querySelector(':scope > .visual-body');
                    const toolbarInHeader = Boolean(header?.querySelector(':scope > .visual-toolbar'));
                    const toolbarDirect = Boolean(card?.querySelector(':scope > .visual-toolbar'));
                    const svg = body?.querySelector('svg[data-painter="1to1"]');
                    // Tick labels are the first text in a single-series bar and use the muted ink token.
                    const tickText = svg?.querySelector('text');
                    const gridLine = svg?.querySelector('line');
                    return {
                        headerPosition: card?.getAttribute('data-header-position') ?? null,
                        hasHeader: Boolean(header),
                        hasBody: Boolean(body),
                        toolbarInHeader,
                        toolbarDirect,
                        headerRect: header ? header.getBoundingClientRect().toJSON() : null,
                        bodyRect: body ? body.getBoundingClientRect().toJSON() : null,
                        headerBg: header ? getComputedStyle(header).backgroundColor : null,
                        cardBorderColor: card ? getComputedStyle(card).borderTopColor : null,
                        svgTextFill: tickText ? getComputedStyle(tickText).fill : null,
                        svgGridStroke: gridLine ? getComputedStyle(gridLine).stroke : null,
                    };
                };
                return {
                    left: measure('LeftBar'),
                    bottom: measure('BottomBar'),
                    none: measure('NoHeaderBar'),
                    top: measure('TopBar'),
                };
            }
            """);

        // Left header rail sits to the left of body and picks up custom CSS variables + chart tokens.
        var left = probe.GetProperty("left");
        Assert.Equal("left", left.GetProperty("headerPosition").GetString());
        Assert.True(left.GetProperty("hasHeader").GetBoolean());
        Assert.True(left.GetProperty("hasBody").GetBoolean());
        Assert.True(left.GetProperty("toolbarInHeader").GetBoolean());
        Assert.True(left.GetProperty("headerRect").GetProperty("right").GetDouble() <= left.GetProperty("bodyRect").GetProperty("left").GetDouble() + 1);
        Assert.Equal("rgb(30, 58, 138)", left.GetProperty("headerBg").GetString());
        Assert.Equal("rgb(22, 163, 74)", left.GetProperty("svgTextFill").GetString());
        Assert.Equal("rgb(239, 68, 68)", left.GetProperty("svgGridStroke").GetString());

        // Bottom header sits below body.
        var bottom = probe.GetProperty("bottom");
        Assert.Equal("bottom", bottom.GetProperty("headerPosition").GetString());
        Assert.True(bottom.GetProperty("headerRect").GetProperty("top").GetDouble() >= bottom.GetProperty("bodyRect").GetProperty("bottom").GetDouble() - 1);

        // None omits .visual-header and keeps floating toolbar directly on card.
        var none = probe.GetProperty("none");
        Assert.Equal("none", none.GetProperty("headerPosition").GetString());
        Assert.False(none.GetProperty("hasHeader").GetBoolean());
        Assert.True(none.GetProperty("hasBody").GetBoolean());
        Assert.True(none.GetProperty("toolbarDirect").GetBoolean());

        // Top header sits above body with scoped --visual-border cascade and working collapse toggle.
        var top = probe.GetProperty("top");
        Assert.Equal("top", top.GetProperty("headerPosition").GetString());
        Assert.True(top.GetProperty("toolbarInHeader").GetBoolean());
        Assert.True(top.GetProperty("headerRect").GetProperty("bottom").GetDouble() <= top.GetProperty("bodyRect").GetProperty("top").GetDouble() + 1);
        Assert.Equal("rgb(124, 58, 237)", top.GetProperty("cardBorderColor").GetString());

        var topCard = report.Locator(".visual-card[data-name='TopBar']");
        await topCard.Locator(".visual-collapse-btn").ClickAsync();
        await Expect(topCard.Locator(":scope > .visual-body")).ToBeHiddenAsync();
        await topCard.Locator(".visual-collapse-btn").ClickAsync();
        await Expect(topCard.Locator(":scope > .visual-body")).ToBeVisibleAsync();

        Assert.Empty(session.PageErrors);
    }
}
