using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ETL_SQL.App;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Portal.Data;
using ETL_SQL.ReportHosting;
using ETL_SQL.Reporting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit.Abstractions;
using static Microsoft.Playwright.Assertions;

namespace ETL_SQL.Portal.BrowserTests;

/// <summary>
/// Side-by-side pilot benchmark comparing the client-side 1:1 GoG chart painter against
/// server-rendered SVGs on <c>BarByRegion</c> and <c>LineTrend</c> from the kitchen-sink
/// report across 1440 × 900 and 1280 × 800 viewports.
/// </summary>
[Trait("Category", "Browser")]
[Collection(StudioAuthoringCollection.Name)]
public sealed class ChartPainterPilotTests(StudioAuthoringFixture fixture, ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private sealed class ChartMetric
    {
        public string Name { get; set; } = string.Empty;
        public string Painter { get; set; } = string.Empty;
        public double WrapperWidth { get; set; }
        public double WrapperHeight { get; set; }
        public double ViewBoxWidth { get; set; }
        public double ViewBoxHeight { get; set; }
        public double EffectiveContentWidth { get; set; }
        public double EffectiveContentHeight { get; set; }
        public double UnusedTilePercent { get; set; }
        public double EffectiveTickFontPx { get; set; }
        public bool HasWhiteBgRect { get; set; }
        public int InteractiveMarkCount { get; set; }
    }

    [Fact]
    public async Task Pilot1to1Painter_BarByRegionAndLineTrend_EliminatesLetterboxingAndLayoutRequests_WhilePreservingInteractionsAndStaticExport()
    {
        var scriptPath = FindRepoFile(Path.Combine("samples", "10_Kitchen_Sinks", "report_kitchen_sink.rptsql"));
        var scriptText = await File.ReadAllTextAsync(scriptPath);

        // ── 1. Measure compressed payload size & verify static export preservation ─
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var service = new DashboardService(scriptPath, provider.GetRequiredService<IServiceScopeFactory>());
        var manifest = await service.GetManifestAsync();

        var barVisual = manifest.Visuals.Single(v => v.Name == "BarByRegion");
        var lineVisual = manifest.Visuals.Single(v => v.Name == "LineTrend");
        Assert.NotNull(barVisual.RenderPlan);
        Assert.NotNull(lineVisual.RenderPlan);
        Assert.False(string.IsNullOrWhiteSpace(barVisual.NativeSvg));
        Assert.False(string.IsNullOrWhiteSpace(lineVisual.NativeSvg));

        // Static export preservation: standalone PlotPlanSvgRenderer still renders valid SVG.
        var renderer = new SvgChartRenderer();
        var staticBarSvg = renderer.Render(barVisual.PlotPlan!);
        var staticLineSvg = renderer.Render(lineVisual.PlotPlan!);
        Assert.Contains("<svg", staticBarSvg, StringComparison.Ordinal);
        Assert.Contains("<svg", staticLineSvg, StringComparison.Ordinal);

        var barSvgRaw = Encoding.UTF8.GetByteCount(barVisual.NativeSvg!);
        var barSvgGz = GzipSize(barVisual.NativeSvg!);
        var barPlanJson = JsonSerializer.Serialize(barVisual.RenderPlan, BrowserDeliveryProjection.Options);
        var barPlanRaw = Encoding.UTF8.GetByteCount(barPlanJson);
        var barPlanGz = GzipSize(barPlanJson);

        var lineSvgRaw = Encoding.UTF8.GetByteCount(lineVisual.NativeSvg!);
        var lineSvgGz = GzipSize(lineVisual.NativeSvg!);
        var linePlanJson = JsonSerializer.Serialize(lineVisual.RenderPlan, BrowserDeliveryProjection.Options);
        var linePlanRaw = Encoding.UTF8.GetByteCount(linePlanJson);
        var linePlanGz = GzipSize(linePlanJson);

        output.WriteLine($"PAYLOAD BarByRegion: nativeSvg={barSvgRaw}B ({barSvgGz}B gz) vs renderPlan={barPlanRaw}B ({barPlanGz}B gz)");
        output.WriteLine($"PAYLOAD LineTrend:   nativeSvg={lineSvgRaw}B ({lineSvgGz}B gz) vs renderPlan={linePlanRaw}B ({linePlanGz}B gz)");

        Assert.True(barPlanGz < barSvgGz,
            $"Expected BarByRegion renderPlan ({barPlanGz}B gz) to be smaller than nativeSvg ({barSvgGz}B gz).");
        Assert.True(linePlanGz < lineSvgGz,
            $"Expected LineTrend renderPlan ({linePlanGz}B gz) to be smaller than nativeSvg ({lineSvgGz}B gz).");

        // Browser delivery drops nativeSvg for painted charts so manifests carry renderPlan only.
        var browserJson = BrowserDeliveryProjection.Serialize(manifest);
        using (var doc = JsonDocument.Parse(browserJson))
        {
            var visuals = doc.RootElement.GetProperty("visuals").EnumerateArray()
                .ToDictionary(v => v.GetProperty("name").GetString()!, StringComparer.OrdinalIgnoreCase);
            Assert.False(visuals["BarByRegion"].TryGetProperty("nativeSvg", out _), "BarByRegion should not ship nativeSvg on the wire.");
            Assert.False(visuals["LineTrend"].TryGetProperty("nativeSvg", out _), "LineTrend should not ship nativeSvg on the wire.");
            Assert.True(visuals["BarByRegion"].TryGetProperty("renderPlan", out _));
            Assert.True(visuals["LineTrend"].TryGetProperty("renderPlan", out _));
        }

        // ── 2. Run browser verification on Portal viewer (renderPlan-only wire payload) ──
        await using var setupSession = await fixture.NewSessionAsync();
        await fixture.SignInAsync(setupSession.Page);
        var reportId = await CreateReportAsync(setupSession.Page, scriptText);

        var pilotResult = await RunViewerComparisonAsync(reportId, disableClientPainter: false);

        foreach (var (vp, metrics) in pilotResult.ByViewport)
        {
            foreach (var m in metrics)
            {
                output.WriteLine($"PILOT_1TO1 [{vp}] {m.Name}: wrapper={m.WrapperWidth:F0}x{m.WrapperHeight:F0}, content={m.EffectiveContentWidth:F0}x{m.EffectiveContentHeight:F0}, unused={m.UnusedTilePercent:F1}%, tickFont={m.EffectiveTickFontPx:F1}px, marks={m.InteractiveMarkCount}");
                Assert.Equal("1to1", m.Painter);
                Assert.True(m.UnusedTilePercent <= 2.0,
                    $"[{vp}] {m.Name} 1:1 painter had {m.UnusedTilePercent:F1}% unused tile space (expected <= 2%).");
                Assert.InRange(m.EffectiveTickFontPx, 10.5, 11.5);
                Assert.False(m.HasWhiteBgRect, $"[{vp}] {m.Name} dark-theme 1:1 SVG should not have a white background rect.");
                Assert.True(m.InteractiveMarkCount > 0, $"[{vp}] {m.Name} 1:1 SVG must emit interactive [data-row-index] marks.");
            }
        }
        output.WriteLine($"PILOT_1TO1 resize /layout requests (BarByRegion/LineTrend): {pilotResult.ResizeLayoutRequests}");

        Assert.Equal(0, pilotResult.ResizeLayoutRequests);

        // The painter kill switch falls back to the server SVG only where one shipped. Painted charts
        // no longer carry it, so with the switch on they must keep painting instead of going blank.
        var killSwitchResult = await RunViewerComparisonAsync(reportId, disableClientPainter: true);
        Assert.All(killSwitchResult.ByViewport.Values.SelectMany(metrics => metrics),
            metric => Assert.Equal("1to1", metric.Painter));
    }

    [Fact]
    public async Task TrendAndCompositionCharts_PaintComboScatterHBarAndPie1to1WithZeroLayoutRequests()
    {
        var scriptPath = FindRepoFile(Path.Combine("samples", "10_Kitchen_Sinks", "report_kitchen_sink.rptsql"));
        var scriptText = await File.ReadAllTextAsync(scriptPath);

        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        await page.SetViewportSizeAsync(1440, 900);
        await fixture.SignInAsync(page);
        var reportId = await CreateReportAsync(page, scriptText);

        var layoutRequests = 0;
        var countingResizes = false;
        page.Request += (_, req) =>
        {
            if (!countingResizes) return;
            if (req.Method == "POST" && req.Url.Contains("/layout", StringComparison.OrdinalIgnoreCase))
            {
                var body = req.PostData ?? string.Empty;
                if (body.Contains("ComboRevenueReturns", StringComparison.OrdinalIgnoreCase)
                    || body.Contains("ScatterQtyRev", StringComparison.OrdinalIgnoreCase)
                    || body.Contains("BubbleSalesPerson", StringComparison.OrdinalIgnoreCase)
                    || body.Contains("HBarRep", StringComparison.OrdinalIgnoreCase)
                    || body.Contains("PieUnits", StringComparison.OrdinalIgnoreCase))
                {
                    layoutRequests++;
                }
            }
        };

        await page.GotoWithDiagnosticsAsync($"/index.html?pilot=phase1#report-{reportId}");
        var execute = page.Locator("#execBtn");
        var refresh = page.Locator("#refreshBtn");
        await Expect(execute.Or(refresh).First).ToBeVisibleAsync(new() { Timeout = 30_000 });
        if (await execute.IsVisibleAsync()) await execute.ClickAsync();
        else await refresh.ClickAsync();

        var report = page.FrameLocator("#reportFrame iframe");
        await Expect(report.Locator(".page.active .native-chart-wrapper svg").First)
            .ToBeVisibleAsync(new() { Timeout = 60_000 });

        // Switch to Trends and verify COMBO, SCATTER, and HBAR paint 1:1.
        await report.Locator("[data-page='Trends']").First.ClickAsync();
        await Expect(report.Locator(".page.active [data-visual-name='ScatterQtyRev'] svg[data-painter='1to1']").First)
            .ToBeVisibleAsync(new() { Timeout = 15_000 });

        countingResizes = true;
        foreach (var (w, h) in new[] { (1440, 900), (1280, 800) })
        {
            await page.SetViewportSizeAsync(w, h);
            await page.WaitForTimeoutAsync(450);
            var metrics = await MeasureNamedChartsAsync(report, ["ComboRevenueReturns", "ScatterQtyRev", "HBarRep"]);
            Assert.Equal(3, metrics.Count);
            foreach (var m in metrics)
            {
                output.WriteLine($"PHASE1_TRENDS [{w}x{h}] {m.Name}: wrapper={m.WrapperWidth:F0}x{m.WrapperHeight:F0}, unused={m.UnusedTilePercent:F1}%, tickFont={m.EffectiveTickFontPx:F1}px, marks={m.InteractiveMarkCount}");
                Assert.Equal("1to1", m.Painter);
                Assert.True(m.UnusedTilePercent <= 2.0, $"[{w}x{h}] {m.Name} had {m.UnusedTilePercent:F1}% unused space.");
                Assert.InRange(m.EffectiveTickFontPx, 10.5, 11.5);
                Assert.True(m.InteractiveMarkCount > 0, $"[{w}x{h}] {m.Name} emitted no interactive marks.");
            }
        }

        // Switch to Composition and verify PIE paints 1:1.
        await report.Locator("[data-page='Composition']").First.ClickAsync();
        await Expect(report.Locator(".page.active [data-visual-name='PieUnits'] svg[data-painter='1to1']").First)
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
        await page.SetViewportSizeAsync(1440, 900);
        await page.WaitForTimeoutAsync(400);
        var pieMetrics = await MeasureNamedChartsAsync(report, ["PieUnits"]);
        var pie = Assert.Single(pieMetrics);
        output.WriteLine($"PHASE1_COMP [1440x900] {pie.Name}: wrapper={pie.WrapperWidth:F0}x{pie.WrapperHeight:F0}, unused={pie.UnusedTilePercent:F1}%, marks={pie.InteractiveMarkCount}");
        Assert.Equal("1to1", pie.Painter);
        Assert.True(pie.UnusedTilePercent <= 2.0, $"PieUnits had {pie.UnusedTilePercent:F1}% unused space.");
        Assert.True(pie.InteractiveMarkCount >= 3);
        // Switch to BusinessSignals and verify BubbleSalesPerson paints SIZE radii and size legend 1:1.
        await report.Locator("[data-page='BusinessSignals']").First.ClickAsync();
        await Expect(report.Locator(".page.active [data-visual-name='BubbleSalesPerson'] svg[data-painter='1to1']").First)
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
        foreach (var (w, h) in new[] { (1440, 900), (1280, 800) })
        {
            await page.SetViewportSizeAsync(w, h);
            await ETL_SQL.TestSupport.LoadAwareWait.UntilAsync(
                $"BubbleSalesPerson 1:1 painter should resize to wrapper dimensions at {w}x{h}",
                async ct =>
                {
                    var metrics = await MeasureNamedChartsAsync(report, ["BubbleSalesPerson"]).WaitAsync(ct);
                    return metrics.Count == 1 && metrics[0].UnusedTilePercent <= 2.0;
                },
                ok => ok,
                TimeSpan.FromSeconds(10),
                pollInterval: TimeSpan.FromMilliseconds(100));
            var bubbleMetrics = await MeasureNamedChartsAsync(report, ["BubbleSalesPerson"]);
            var bubble = Assert.Single(bubbleMetrics);
            output.WriteLine($"PHASE1_BUBBLE [{w}x{h}] {bubble.Name}: wrapper={bubble.WrapperWidth:F0}x{bubble.WrapperHeight:F0}, unused={bubble.UnusedTilePercent:F1}%, tickFont={bubble.EffectiveTickFontPx:F1}px, marks={bubble.InteractiveMarkCount}");
            Assert.Equal("1to1", bubble.Painter);
            Assert.True(bubble.UnusedTilePercent <= 2.0, $"[{w}x{h}] BubbleSalesPerson had {bubble.UnusedTilePercent:F1}% unused space.");
            Assert.InRange(bubble.EffectiveTickFontPx, 10.5, 11.5);
            Assert.True(bubble.InteractiveMarkCount >= 3);
        }
        var bubbleInspection = await report.Locator(".page.active [data-visual-name='BubbleSalesPerson'] svg[data-painter='1to1']").EvaluateAsync<JsonElement>(
            """
            svg => ({
                radii: Array.from(svg.querySelectorAll('circle.plot-point')).map(c => Number(c.getAttribute('r'))),
                legendStops: svg.querySelectorAll('.plot-size-legend circle').length,
                legendLabels: Array.from(svg.querySelectorAll('.plot-size-legend text')).map(t => t.textContent)
            })
            """);
        var radii = bubbleInspection.GetProperty("radii").EnumerateArray().Select(e => e.GetDouble()).ToList();
        Assert.True(radii.Distinct().Count() > 1, "BubbleSalesPerson circles should carry distinct radii from SIZE encoding.");
        Assert.True(bubbleInspection.GetProperty("legendStops").GetInt32() >= 2, "BubbleSalesPerson must render a size legend.");
        countingResizes = false;

        Assert.Equal(0, layoutRequests);
        Assert.Empty(session.PageErrors);
    }

    [Fact]
    public async Task PainterFontParity_AppliesAuthoredAxisAndDataLabelFontSizes_1to1AcrossPortalAndOfflineViewer()
    {
        const string scriptText = """
            SELECT 'North' AS Region, 'A' AS Product, 30373.67 AS Revenue INTO #sales
            UNION ALL SELECT 'LATAM', 'A', 33089.14
            UNION ALL SELECT 'APAC', 'B', 38485.76
            UNION ALL SELECT 'EMEA', 'B', 31484.87;

            CREATE VISUAL RegionalSalesChart AS BAR (
                SOURCE = #sales,
                TITLE = 'Revenue by Region',
                MAPPINGS (X = Region, Y = Revenue),
                OPTIONS (
                    AXIS_FONT_SIZE = 44,
                    AXIS_FONT_COLOR = '#1e293b',
                    DATA_LABELS = ON WITH (POSITION = INSIDE_TOP, FONT_SIZE = 44, COLOR = '#FFFFFF')
                )
            );

            CREATE VISUAL PieShare AS PIE (
                SOURCE = #sales,
                TITLE = 'Share by Region',
                MAPPINGS (LABEL = Region, VALUE = Revenue),
                OPTIONS (DATA_LABELS = ON WITH (FONT_SIZE = 19))
            );

            CREATE VISUAL FunnelStages AS FUNNEL (
                SOURCE = #sales,
                TITLE = 'Stage Funnel',
                MAPPINGS (CATEGORY = Region, VALUE = Revenue),
                OPTIONS (DATA_LABELS = ON WITH (FONT_SIZE = 18))
            );

            CREATE VISUAL HeatMatrix AS HEATMAP (
                SOURCE = #sales,
                TITLE = 'Region x Product',
                MAPPINGS (X = Region, Y = Product, VALUE = Revenue),
                OPTIONS (DATA_LABELS = ON WITH (FONT_SIZE = 16))
            );

            CREATE PAGE Overview AS DASHBOARD (
                TITLE = 'Font Parity Overview',
                STRUCTURE = 'A A / B C / D D',
                MAP ('A' = RegionalSalesChart, 'B' = PieShare, 'C' = FunnelStages, 'D' = HeatMatrix)
            );

            CREATE NAVIGATION MainNav AS TAB (DEFAULT = Overview, PAGES (Overview));
            """;

        // 1. Offline snapshot viewer at 1760x750: verify synchronous repaint on mount (no 600x260 stretch)
        //    and exact 44px / 19px / 18px / 16px computed sizes right when export-ready resolves.
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = provider.GetRequiredService<Evaluator>();
        evaluator.RedirectOutput = true;
        evaluator.DisplayExecuteTree = false;
        await evaluator.Evaluate(new Parser(new Lexer(scriptText).Tokenize(), scriptText).Parse());
        var manifest = await new ManifestBuilder(evaluator).BuildAsync("font-parity.rptsql");
        var offlineHtml = OfflineSnapshotViewer.Build(manifest, new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero));

        await using (var offlineSession = await fixture.NewSessionAsync())
        {
            var offlinePage = offlineSession.Page;
            await offlinePage.SetViewportSizeAsync(1760, 750);
            await offlinePage.SetContentAsync(offlineHtml);
            await offlinePage.EvaluateAsync("() => window.__etlSqlReportWhenExportReady(10000)");

            var inspectOffline = await offlinePage.EvaluateAsync<JsonElement>(
                """
                () => ['RegionalSalesChart', 'PieShare', 'FunnelStages', 'HeatMatrix'].map(name => {
                    const wrapper = document.querySelector(`[data-visual-name="${name}"] .native-chart-wrapper`);
                    const svg = wrapper?.querySelector('svg');
                    const wRect = wrapper?.getBoundingClientRect();
                    const sRect = svg?.getBoundingClientRect();
                    const vb = (svg?.getAttribute('viewBox') || '').trim().split(/\s+/).map(Number);
                    const scale = (vb.length === 4 && vb[2] > 0 && sRect) ? Math.min(sRect.width / vb[2], sRect.height / vb[3]) : 0;
                    const readFonts = sel => Array.from(svg?.querySelectorAll(sel) || []).map(el => Number(parseFloat(getComputedStyle(el).fontSize).toFixed(2)));
                    return {
                        name,
                        painter: svg?.getAttribute('data-painter') || null,
                        svgW: Number(svg?.getAttribute('width') || 0),
                        wrapperW: Math.round(wRect?.width || 0),
                        scale: Number(scale.toFixed(4)),
                        axisFonts: readFonts('.plot-axis text'),
                        markFonts: readFonts('.plot-marks text'),
                        legendFonts: readFonts('.plot-legend text')
                    };
                })
                """);

            var results = inspectOffline.EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString()!);
            var bar = results["RegionalSalesChart"];
            Assert.Equal("1to1", bar.GetProperty("painter").GetString());
            Assert.True(bar.GetProperty("wrapperW").GetInt32() > 1000, "Offline viewer chart wrapper should fill the 1760px viewport.");
            Assert.InRange(Math.Abs(bar.GetProperty("svgW").GetInt32() - bar.GetProperty("wrapperW").GetInt32()), 0, 2);
            Assert.InRange(bar.GetProperty("scale").GetDouble(), 0.98, 1.02);
            Assert.All(bar.GetProperty("axisFonts").EnumerateArray().Select(e => e.GetDouble()), f => Assert.InRange(f, 43.5, 44.5));
            Assert.All(bar.GetProperty("markFonts").EnumerateArray().Select(e => e.GetDouble()), f => Assert.InRange(f, 43.5, 44.5));

            Assert.All(results["PieShare"].GetProperty("markFonts").EnumerateArray().Select(e => e.GetDouble()), f => Assert.InRange(f, 18.5, 19.5));
            Assert.All(results["FunnelStages"].GetProperty("markFonts").EnumerateArray().Select(e => e.GetDouble()), f => Assert.InRange(f, 17.5, 18.5));
            Assert.All(results["HeatMatrix"].GetProperty("markFonts").EnumerateArray().Select(e => e.GetDouble()), f => Assert.InRange(f, 15.5, 16.5));
            Assert.Empty(offlineSession.PageErrors);
        }

        // 2. Portal viewer at 1760x750: verify live hosted dashboard paints the exact same sizes 1:1.
        await using var portalSession = await fixture.NewSessionAsync();
        var portalPage = portalSession.Page;
        await portalPage.SetViewportSizeAsync(1760, 750);
        await fixture.SignInAsync(portalPage);
        var reportId = await CreateReportAsync(portalPage, scriptText);
        await portalPage.GotoWithDiagnosticsAsync($"/index.html?pilot=1to1#report-{reportId}");
        var execute = portalPage.Locator("#execBtn");
        var refresh = portalPage.Locator("#refreshBtn");
        await Expect(execute.Or(refresh).First).ToBeVisibleAsync(new() { Timeout = 30_000 });
        if (await execute.IsVisibleAsync()) await execute.ClickAsync();
        else await refresh.ClickAsync();

        var report = portalPage.FrameLocator("#reportFrame iframe");
        await Expect(report.Locator(".page.active [data-visual-name='RegionalSalesChart'] svg[data-painter='1to1']").First)
            .ToBeVisibleAsync(new() { Timeout = 60_000 });
        var metrics = await MeasureNamedChartsAsync(report, ["RegionalSalesChart", "PieShare", "FunnelStages", "HeatMatrix"]);
        Assert.Equal(4, metrics.Count);
        foreach (var m in metrics)
        {
            Assert.Equal("1to1", m.Painter);
            Assert.True(m.UnusedTilePercent <= 2.0, $"Portal {m.Name} had {m.UnusedTilePercent:F1}% unused space.");
        }
        var portalBar = metrics.Single(m => m.Name == "RegionalSalesChart");
        Assert.InRange(portalBar.EffectiveTickFontPx, 43.5, 44.5);
        Assert.Empty(portalSession.PageErrors);
    }

    private static async Task<List<ChartMetric>> MeasureNamedChartsAsync(IFrameLocator report, string[] names)
    {
        var json = await report.Locator(".page.active").EvaluateAsync<string>(
            """
            (p, names) => {
                const results = [];
                for (const name of names) {
                    const card = p.querySelector(`[data-visual-name="${name}"]`);
                    const wrapper = card?.querySelector('.native-chart-wrapper');
                    const svg = wrapper?.querySelector('svg');
                    if (!wrapper || !svg) continue;
                    const wRect = wrapper.getBoundingClientRect();
                    const sRect = svg.getBoundingClientRect();
                    const vb = (svg.getAttribute('viewBox') || '').trim().split(/\s+/).map(Number);
                    const vbW = vb.length === 4 && vb[2] > 0 ? vb[2] : sRect.width;
                    const vbH = vb.length === 4 && vb[3] > 0 ? vb[3] : sRect.height;
                    const scale = Math.min(sRect.width / vbW, sRect.height / vbH);
                    const effW = vbW * scale;
                    const effH = vbH * scale;
                    const wrapperArea = Math.max(1, wRect.width * wRect.height);
                    const unusedPct = Math.max(0, (1 - (effW * effH) / wrapperArea) * 100);
                    const tickText = svg.querySelector('.plot-axis text, text');
                    const declaredFont = tickText ? (parseFloat(tickText.getAttribute('font-size') || getComputedStyle(tickText).fontSize) || 11) : 11;
                    results.push({
                        name,
                        painter: svg.getAttribute('data-painter') || 'server-svg',
                        wrapperWidth: wRect.width,
                        wrapperHeight: wRect.height,
                        viewBoxWidth: vbW,
                        viewBoxHeight: vbH,
                        effectiveContentWidth: effW,
                        effectiveContentHeight: effH,
                        unusedTilePercent: unusedPct,
                        effectiveTickFontPx: declaredFont * scale,
                        hasWhiteBgRect: false,
                        interactiveMarkCount: svg.querySelectorAll('[data-row-index]').length,
                    });
                }
                return JSON.stringify(results);
            }
            """, names);
        return JsonSerializer.Deserialize<List<ChartMetric>>(json, JsonOpts)!;
    }

    private sealed record ViewerRunResult(
        Dictionary<string, List<ChartMetric>> ByViewport,
        int ResizeLayoutRequests);

    private async Task<ViewerRunResult> RunViewerComparisonAsync(int reportId, bool disableClientPainter)
    {
        await using var session = await fixture.NewSessionAsync();
        var page = session.Page;
        if (disableClientPainter)
        {
            await page.AddInitScriptAsync("window.__ETLSQL_DISABLE_1TO1_PAINTER__ = true;");
        }

        await page.SetViewportSizeAsync(1440, 900);
        await fixture.SignInAsync(page);

        var layoutRequests = 0;
        var countingResizes = false;
        page.Request += (_, req) =>
        {
            if (!countingResizes) return;
            if (req.Method == "POST" && req.Url.Contains("/layout", StringComparison.OrdinalIgnoreCase))
            {
                var body = req.PostData ?? string.Empty;
                if (body.Contains("BarByRegion", StringComparison.OrdinalIgnoreCase)
                    || body.Contains("LineTrend", StringComparison.OrdinalIgnoreCase))
                {
                    layoutRequests++;
                }
            }
        };

        await page.GotoWithDiagnosticsAsync($"/index.html?pilot={(disableClientPainter ? "svg" : "1to1")}#report-{reportId}");
        var execute = page.Locator("#execBtn");
        var refresh = page.Locator("#refreshBtn");
        await Expect(execute.Or(refresh).First).ToBeVisibleAsync(new() { Timeout = 30_000 });
        if (await execute.IsVisibleAsync()) await execute.ClickAsync();
        else await refresh.ClickAsync();

        var report = page.FrameLocator("#reportFrame iframe");
        await Expect(report.Locator(".page[data-fit='SCREEN'].active [data-visual-name='BarByRegion'] .native-chart-wrapper svg").First)
            .ToBeVisibleAsync(new() { Timeout = 60_000 });
        await Expect(report.Locator(".page[data-fit='SCREEN'].active [data-visual-name='TxnTable'] tbody tr").First)
            .ToBeVisibleAsync(new() { Timeout = 30_000 });

        await page.WaitForTimeoutAsync(500);
        var byViewport = new Dictionary<string, List<ChartMetric>>();

        countingResizes = true;
        foreach (var (w, h) in new[] { (1440, 900), (1280, 800) })
        {
            await page.SetViewportSizeAsync(w, h);
            await page.WaitForTimeoutAsync(500);
            byViewport[$"{w}x{h}"] = await MeasurePilotChartsAsync(report);
        }

        // Exercise additional resize transitions to verify /layout request behavior.
        await page.SetViewportSizeAsync(1024, 768);
        await page.WaitForTimeoutAsync(450);
        await page.SetViewportSizeAsync(1440, 900);
        await page.WaitForTimeoutAsync(450);
        countingResizes = false;

        // Verify live interactions work under the 1:1 painter.
        if (!disableClientPainter)
        {
            var firstBar = report.Locator("[data-visual-name='BarByRegion'] [data-row-index]").First;
            await firstBar.WaitForAsync(new() { Timeout = 15_000 });
            await firstBar.ClickAsync();

            await ETL_SQL.TestSupport.LoadAwareWait.UntilAsync(
                "Clicking a 1:1 painter BarByRegion bar should drill down / filter TxnTable to one region",
                async ct =>
                {
                    try
                    {
                        var regions = await report.Locator("[data-visual-name='TxnTable']").EvaluateAsync<string[]>(
                            """
                            el => {
                                const headers = [...el.querySelectorAll('thead th')].map(th => (th.textContent || '').trim().toLowerCase());
                                const col = headers.findIndex(h => h === 'region');
                                if (col < 0) return [];
                                return [...new Set([...el.querySelectorAll('tbody tr')]
                                    .map(tr => (tr.children[col]?.textContent || '').trim())
                                    .filter(Boolean))];
                            }
                            """).WaitAsync(ct);
                        return regions.Length == 1;
                    }
                    catch (PlaywrightException)
                    {
                        return false;
                    }
                },
                ok => ok,
                TimeSpan.FromSeconds(25),
                pollInterval: TimeSpan.FromMilliseconds(250));
        }

        Assert.Empty(session.PageErrors);
        return new ViewerRunResult(byViewport, layoutRequests);
    }

    private static async Task<List<ChartMetric>> MeasurePilotChartsAsync(IFrameLocator report)
    {
        var json = await report.Locator(".page[data-fit='SCREEN'].active").EvaluateAsync<string>(
            """
            p => {
                const results = [];
                for (const name of ['BarByRegion', 'LineTrend']) {
                    const card = p.querySelector(`[data-visual-name="${name}"]`);
                    const wrapper = card?.querySelector('.native-chart-wrapper');
                    const svg = wrapper?.querySelector('svg');
                    if (!wrapper || !svg) continue;
                    const wRect = wrapper.getBoundingClientRect();
                    const sRect = svg.getBoundingClientRect();
                    const vb = (svg.getAttribute('viewBox') || '').trim().split(/\s+/).map(Number);
                    const vbW = vb.length === 4 && vb[2] > 0 ? vb[2] : sRect.width;
                    const vbH = vb.length === 4 && vb[3] > 0 ? vb[3] : sRect.height;
                    const scale = Math.min(sRect.width / vbW, sRect.height / vbH);
                    const effW = vbW * scale;
                    const effH = vbH * scale;
                    const wrapperArea = Math.max(1, wRect.width * wRect.height);
                    const contentArea = effW * effH;
                    const unusedPct = Math.max(0, (1 - contentArea / wrapperArea) * 100);
                    const tickText = svg.querySelector('.plot-axis text, text');
                    const declaredFont = tickText ? (parseFloat(tickText.getAttribute('font-size') || getComputedStyle(tickText).fontSize) || 11) : 11;
                    const hasWhiteBgRect = Array.from(svg.querySelectorAll('rect'))
                        .some(r => (r.getAttribute('fill') || '').toLowerCase() === 'white');
                    results.push({
                        name,
                        painter: svg.getAttribute('data-painter') || 'server-svg',
                        wrapperWidth: wRect.width,
                        wrapperHeight: wRect.height,
                        viewBoxWidth: vbW,
                        viewBoxHeight: vbH,
                        effectiveContentWidth: effW,
                        effectiveContentHeight: effH,
                        unusedTilePercent: unusedPct,
                        effectiveTickFontPx: declaredFont * scale,
                        hasWhiteBgRect,
                        interactiveMarkCount: svg.querySelectorAll('[data-row-index]').length,
                    });
                }
                return JSON.stringify(results);
            }
            """);
        return JsonSerializer.Deserialize<List<ChartMetric>>(json, JsonOpts)!;
    }

    private static int GzipSize(string text)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            gz.Write(bytes, 0, bytes.Length);
        }
        return (int)ms.Length;
    }

    private async Task<int> CreateReportAsync(IPage page, string scriptText)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var adminId = await db.Users.Where(user => user.UserName == PortalBrowserFixture.AdminUsername)
            .Select(user => user.Id)
            .SingleAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var folder = new Folder { Name = $"PainterPilot {suffix}", Path = $"/PainterPilot-{suffix}", OwnerId = adminId };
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
                name = $"Painter Pilot {suffix}",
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
}
