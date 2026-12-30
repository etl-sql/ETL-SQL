using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.ReportHosting;
using ETL_SQL.Reporting.Semantics;
using Xunit;

namespace ETL_SQL.Tests.Reporting;

/// <summary>DashboardService defects from the 2026-11-01 review.</summary>
[Trait("CompatBreak", "0.25")]
public sealed class DashboardServiceReviewTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dash-review-" + Guid.NewGuid().ToString("N"));

    public DashboardServiceReviewTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Write(string name, string sql)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, sql);
        return path;
    }

    private const string RegionReport = """
        DECLARE @Region VARCHAR INPUT = 'All';
        SELECT 'West' AS region, 100 AS revenue INTO #sales;
        INSERT INTO #sales (region, revenue) VALUES ('East', 200);
        CREATE VISUAL SalesTable AS TABLE (
            SOURCE = (SELECT region, revenue FROM #sales WHERE region = @Region OR @Region = 'All')
        );
        CREATE PAGE Main AS DASHBOARD (LAYOUT (STRUCTURE = 'A', MAP ('A' = SalesTable)));
        CREATE BOOKMARK EastOnly AS (PARAMETERS (@Region = 'East'));
        """;

    [Fact]
    public async Task AtPrefixedAndBareParameterNamesAreOneParameter()
    {
        var path = Write("region.rptsql", RegionReport);
        await using var svc = new DashboardService(path, DashboardTestHelper.CreateMockScopeFactory());
        await svc.GetManifestAsync();

        await svc.SetParameterAsync("@Region", "West");
        await svc.ApplyBookmarkAsync("EastOnly");

        Assert.Single(svc.Parameters);
        Assert.Equal("East", svc.Parameters.Single().Value);

        // A full rebuild re-declares parameters from the cache: it must carry the latest value.
        var rebuilt = await svc.RebuildAsync();
        Assert.Equal("East", rebuilt.Parameters["@Region"]);
        Assert.Single(rebuilt.Visuals.Single(v => v.Name == "SalesTable").Rows);
    }

    [Fact]
    public async Task ManifestKeepsTheReportDefaultsAfterTheReaderChangesAParameter()
    {
        var path = Write("defaults.rptsql", RegionReport);
        await using var svc = new DashboardService(path, DashboardTestHelper.CreateMockScopeFactory());
        Assert.Equal("All", (await svc.GetManifestAsync()).DefaultParameters!["@Region"]);

        var changed = await svc.SetParameterAsync("@Region", "West");
        Assert.Equal("West", changed.Parameters["@Region"]);
        Assert.Equal("All", changed.DefaultParameters!["@Region"]);

        // A page reload reads the live manifest, and a refresh runs the script with the reader's value.
        Assert.Equal("All", (await svc.GetManifestAsync()).DefaultParameters!["@Region"]);
        Assert.Equal("All", (await svc.ApplyBookmarkAsync("EastOnly")).DefaultParameters!["@Region"]);
        var rebuilt = await svc.RebuildAsync();
        Assert.Equal("East", rebuilt.Parameters["@Region"]);
        Assert.Equal("All", rebuilt.DefaultParameters!["@Region"]);
    }

    [Fact]
    public async Task DefaultParametersNeverCarryAProtectedValue()
    {
        var path = Write("protected.rptsql", RegionReport
            + "\nDECLARE @Token SECRET INPUT;\nDECLARE @Copy VARCHAR = @Token;");
        await using var svc = new DashboardService(path, DashboardTestHelper.CreateMockScopeFactory());
        await svc.SetParameterAsync("@Region", "West");
        await svc.SetParameterAsync("@Token", "hidden-value-1");
        var manifest = await svc.RebuildAsync();
        Assert.Null(manifest.Error);
        Assert.Equal(manifest.Parameters.Keys, manifest.DefaultParameters!.Keys);
        Assert.DoesNotContain("@Token", manifest.DefaultParameters.Keys);
        Assert.DoesNotContain("hidden-value-1", string.Join("|", manifest.DefaultParameters.Values.Concat(manifest.Parameters.Values)));
    }

    [Fact]
    public async Task RunScriptBeforeTheReportIsViewedUsesTheReportSession()
    {
        var path = Write("report.rptsql", """
            SELECT 1 AS id INTO #items;
            CREATE VISUAL Items AS TABLE (SOURCE = (SELECT * FROM #items));
            """);
        Write("add.etlsql", "INSERT INTO #items (id) VALUES (2);");
        await using var svc = new DashboardService(path, DashboardTestHelper.CreateMockScopeFactory());

        // No GetManifestAsync first: the old fallback ran this on a bare evaluator that had neither
        // the report's temp tables nor the session's storage and path policy.
        var (message, _) = await svc.RunScriptAsync("add.etlsql", new Dictionary<string, string>());

        Assert.Equal("Script executed successfully.", message);
    }

    [Fact]
    public async Task RunScriptResolvesRelativePathsFromTheActionScript()
    {
        var path = Write("report.rptsql", """
            SELECT 1 AS id INTO #items;
            CREATE VISUAL Items AS TABLE (SOURCE = (SELECT * FROM #items));
            """);
        Write(Path.Combine("actions", "export.etlsql"), """
            CREATE CONNECTION outFile AS FLATFILE(PATH = 'exported-review.csv', HEADER = ON);
            INSERT INTO outFile SELECT id FROM #items;
            """);
        var cwdCopy = Path.Combine(Directory.GetCurrentDirectory(), "exported-review.csv");
        try
        {
            await using var svc = new DashboardService(path, DashboardTestHelper.CreateMockScopeFactory());
            await svc.GetManifestAsync();

            var (message, _) = await svc.RunScriptAsync(Path.Combine("actions", "export.etlsql"), new Dictionary<string, string>());

            Assert.Equal("Script executed successfully.", message);
            Assert.True(File.Exists(Path.Combine(_dir, "actions", "exported-review.csv")));
            Assert.False(File.Exists(cwdCopy));
        }
        finally
        {
            if (File.Exists(cwdCopy)) File.Delete(cwdCopy);
        }
    }

    [Fact]
    public async Task RootTotalsMatchTheDrilledRowsBeforeAndAfterNavigation()
    {
        var path = Write("totals.rptsql", """
            SELECT 2025 AS yr, 'Q1' AS quarter_name, 18 AS minutes INTO #periods;
            INSERT INTO #periods VALUES (2025,'Q1',12),(2025,'Q2',14),(2026,'Q1',24),(2026,'Q2',11);
            CREATE VISUAL Periods AS BAR (
                SOURCE = (SELECT * FROM #periods),
                MAPPINGS (X = yr, Y = minutes),
                ACTIONS (ON_CLICK = DRILL_IN(HIERARCHY = (yr, quarter_name)))
            );
            """);
        await using var svc = new DashboardService(path, DashboardTestHelper.CreateMockScopeFactory());
        var first = (await svc.GetManifestAsync()).Visuals.Single(v => v.Name == "Periods");
        Assert.Equal(2, first.Rows.Count);
        Assert.Equal("44", first.Rows.Single(r => r[0] == "2025")[2]);
        Assert.Equal("35", first.Rows.Single(r => r[0] == "2026")[2]);
        var child = (await svc.DrillInAsync("Periods", "2026"))!.Visuals.Single(v => v.Name == "Periods");
        Assert.Equal(35m, child.Rows.Sum(r => Convert.ToDecimal(r[2])));
        var root = (await svc.DrillUpAsync("Periods", 0))!.Visuals.Single(v => v.Name == "Periods");
        Assert.Equal(2, root.Rows.Count);
        Assert.Equal("35", root.Rows.Single(r => r[0] == "2026")[2]);
        Assert.False(root.DrillState?.CanDrillUp ?? false);
    }

    [Fact]
    public async Task ConcurrentDrillCallsDoNotCorruptState()
    {
        var path = Write("drill.rptsql", """
            SELECT 'West' AS region, 'CA' AS state, 'LA' AS city, 10 AS amount INTO #geo;
            INSERT INTO #geo VALUES ('West', 'WA', 'Seattle', 20);
            INSERT INTO #geo VALUES ('East', 'NY', 'NYC', 30);
            CREATE VISUAL Geo AS BAR (
                SOURCE = (SELECT * FROM #geo),
                MAPPINGS (X = region, Y = amount),
                ACTIONS (ON_CLICK = DRILL_IN(HIERARCHY = (region, state, city)))
            );
            """);
        await using var svc = new DashboardService(path, DashboardTestHelper.CreateMockScopeFactory());
        var manifest = await svc.GetManifestAsync();
        Assert.Contains(manifest.Visuals.Single(v => v.Name == "Geo").Actions, a => a.Type == "DRILL_IN");

        var calls = Enumerable.Range(0, 64).Select(i => Task.Run(async () =>
        {
            if (i % 3 == 0) await svc.DrillUpAsync("Geo", 0);
            else await svc.DrillInAsync("Geo", i % 2 == 0 ? "West" : "CA");
        }));
        await Task.WhenAll(calls);

        // Drilling from any reachable state never indexes past the hierarchy.
        for (var i = 0; i < 5; i++)
            Assert.NotNull(await svc.DrillInAsync("Geo", "West"));
    }

    [Fact]
    public async Task CustomVisualDrillIn_RebindsAdvancedChartEncodingsToCurrentLevel()
    {
        var path = Write("custom-drill.rptsql", """
            SELECT 'West' AS region, 'CA' AS state, 'LA' AS city, 10 AS amount INTO #geo;
            INSERT INTO #geo VALUES ('West', 'WA', 'Seattle', 20);
            INSERT INTO #geo VALUES ('East', 'NY', 'NYC', 30);
            CREATE VISUAL CustomGeo AS CUSTOM (
                SOURCE = (SELECT * FROM #geo),
                ACTIONS (ON_CLICK = DRILL_IN(HIERARCHY = (region, state, city))),
                CHART (
                    COORDINATE (TYPE = CARTESIAN),
                    LAYERS (
                        bars = RECT (
                            ENCODINGS (
                                X = region (TYPE = NOMINAL),
                                Y = amount (TYPE = QUANTITATIVE),
                                TOOLTIP = region (TYPE = NOMINAL)
                            )
                        )
                    )
                )
            );
            """);
        await using var svc = new DashboardService(path, DashboardTestHelper.CreateMockScopeFactory());
        var root = await svc.GetManifestAsync();
        var rootVisual = Assert.Single(root.Visuals, v => v.Name == "CustomGeo");
        Assert.Null(rootVisual.Error);
        Assert.Equal("region", rootVisual.Interaction?.Key);
        Assert.Equal(["West", "East"], rootVisual.PlotPlan!.Scales.First(s => s.Channel == FieldChannel.X).Categories.ToArray());

        var drilled = await svc.DrillInAsync("CustomGeo", "West");
        Assert.NotNull(drilled);
        var stateVisual = Assert.Single(drilled!.Visuals, v => v.Name == "CustomGeo");
        Assert.Null(stateVisual.Error);
        Assert.Equal("state", stateVisual.DrillState?.CurrentLevel);
        Assert.Equal("state", stateVisual.Interaction?.Key);
        Assert.Equal(["CA", "WA"], stateVisual.PlotPlan!.Scales.First(s => s.Channel == FieldChannel.X).Categories.ToArray());
        Assert.Contains("CA", stateVisual.NativeSvg);
        Assert.Contains("WA", stateVisual.NativeSvg);
    }
}
