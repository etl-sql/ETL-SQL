using System.Text.Json;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Lineage;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>LINEAGE_NAME on a connection: docs/architecture/decisions/lineage-names.md.</summary>
public sealed class LineageNameTests : IAsyncDisposable
{
    private const string Named = "CREATE CONNECTION dw AS MSSQL(SERVER='hidden-place.invalid', DATABASE='Sales', LINEAGE_NAME='Sales Warehouse');";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("lineage-name-");
    private readonly List<Evaluator> _evaluators = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var ev in _evaluators) await ev.DisposeAsync();
        _root.Delete(recursive: true);
    }

    private string FileName(string name) => Path.Combine(_root.FullName, name).Replace('\\', '/');

    private async Task<Evaluator> RunAsync(string sql, Evaluator? ev = null)
    {
        if (ev == null)
        {
            ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            _evaluators.Add(ev);
            ev.LineageEnabled = true;
            ev.PreviewLimit = 0;
        }
        await ev.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return ev;
    }

    private static string? Shown(Evaluator ev, string table, int line = 1)
    {
        ev.LineageTracker.Record("#stage", [table], "SELECT", "id", ["id"], line: line);
        return ev.LineageTracker.GetFullLineage().Last(e => e.SourceTables.Contains(table) && e.Line == line).SourceTableDisplay(0);
    }

    [Theory]
    [InlineData("dw.dbo.Orders", "Sales Warehouse.dbo.Orders")]
    [InlineData("dw.Sales.dbo.Orders", "Sales Warehouse.dbo.Orders")]
    [InlineData("dw.sales.dbo.Orders", "Sales Warehouse.dbo.Orders")]
    [InlineData("dw.Archive.dbo.Orders", "Sales Warehouse.Archive.dbo.Orders")]
    [InlineData("dw.Orders", "Sales Warehouse.Orders")]
    public async Task ANameReplacesTheServerAndTheDatabase(string table, string expected)
    {
        var ev = await RunAsync(Named);
        Assert.Equal(expected, Shown(ev, table));
        ev.LineageTracker.NoSaveConnection = true;
        Assert.Equal(expected, ev.LineageTracker.GetFullLineage().Single().SourceTableDisplay(0));
    }

    /// <summary>A name can start with the word for a file type, which a file's own label starts with too.</summary>
    [Fact]
    public async Task ANameReplacesTheFilePath()
    {
        var ev = await RunAsync($"CREATE CONNECTION pats AS FLATFILE('{FileName("hidden-place.csv")}', LINEAGE_NAME='CSV Feed');");
        Assert.Equal("CSV Feed", Shown(ev, "pats.FILE"));
        foreach (var hidden in new[] { false, true })
        {
            ev.LineageTracker.NoSaveConnection = hidden;
            var json = OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job");
            Assert.Contains("\"namespace\":\"etl-sql://connection/CSV%20Feed\",\"name\":\"FILE\"", json);
            Assert.DoesNotContain("hidden-place", json);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a.b")]
    [InlineData("a:b")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a\tb")]
    public async Task AnInvalidNameIsAnError(string name)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Named.Replace("Sales Warehouse", name)));
        Assert.Contains("LINEAGE_NAME", error.Message);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public async Task ANameHasAMaximumLength(int length, bool valid)
    {
        var error = await Record.ExceptionAsync(() => RunAsync(Named.Replace("Sales Warehouse", new string('n', length))));
        Assert.Equal(valid, error == null);
    }

    [Fact]
    public async Task AProtectedValueIsNotAName()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(
            "DECLARE @n SENSITIVE = 'secret value';" + Named.Replace("'Sales Warehouse'", "@n")));
        Assert.Contains("PROTECTED_VALUE_TO_DESTINATION", error.Message);
        Assert.DoesNotContain("secret value", error.Message);
    }

    [Fact]
    public async Task CreateOrAlterKeepsTheName()
    {
        var ev = await RunAsync(Named + "CREATE OR ALTER CONNECTION dw AS MSSQL(DATABASE='Other');");
        Assert.Equal("Sales Warehouse.dbo.Orders", Shown(ev, "dw.dbo.Orders"));
        await RunAsync("CREATE OR ALTER CONNECTION dw AS MSSQL(LINEAGE_NAME=' New Name ');", ev);
        Assert.Equal("New Name.dbo.Orders", Shown(ev, "dw.dbo.Orders", line: 2));
        await RunAsync("ALTER CONNECTION dw WITH (LINEAGE_NAME='Third');", ev);
        Assert.Equal("Third.dbo.Orders", Shown(ev, "dw.dbo.Orders", line: 3));
        Assert.False(ev.Connections["dw"].Options?.ContainsKey("LINEAGE_NAME") ?? false);
    }

    [Fact]
    public async Task AReplacedAliasKeepsTheNameOfEachStatement()
    {
        var ev = await RunAsync(Named);
        Shown(ev, "dw.dbo.Orders");
        await RunAsync("CREATE OR ALTER CONNECTION dw AS MSSQL(LINEAGE_NAME='Second');", ev);
        Shown(ev, "dw.dbo.Orders");
        Assert.Equal(["Sales Warehouse.dbo.Orders", "Second.dbo.Orders"],
            ev.LineageTracker.GetFullLineage().Select(e => e.SourceTableDisplay(0)));
        var json = OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job");
        Assert.Contains("etl-sql://connection/Sales%20Warehouse", json);
        Assert.Contains("etl-sql://connection/Second", json);
    }

    /// <summary>One name for two databases, or one alias for two while servers are hidden, makes two places look like one.</summary>
    [Theory]
    [InlineData("CREATE CONNECTION other AS MSSQL(SERVER='hidden-place.invalid', DATABASE='Archive', LINEAGE_NAME='sales warehouse');", "other.dbo.Orders", false, true)]
    [InlineData("CREATE CONNECTION other AS MSSQL(SERVER='hidden-place.invalid', DATABASE='Sales', LINEAGE_NAME='Sales Warehouse');", "other.dbo.Orders", false, false)]
    [InlineData("CREATE CONNECTION other AS MSSQL(SERVER='hidden-place.invalid', DATABASE='Archive');", "other.dbo.Orders", true, false)]
    public async Task TwoDatabasesWithOneNameGiveAWarning(string second, string table, bool hidden, bool warns)
    {
        var log = new WarningLog();
        var ev = await RunAsync(Named + second);
        var tracker = new LineageTracker(log) { ConnectionResolver = ev.LineageTracker.ConnectionResolver, NoSaveConnection = hidden };
        tracker.Record("#a", ["dw.dbo.Orders"], "SELECT", "id", ["id"], line: 1);
        tracker.Record("#b", [table], "SELECT", "id", ["id"], line: 2);
        tracker.Record("#c", [table], "SELECT", "id", ["id"], line: 3);
        Assert.Equal(warns ? 1 : 0, log.Warnings.Count);
        Assert.All(log.Warnings, w => Assert.DoesNotContain("hidden-place", w));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAliasForTwoDatabasesGivesAWarningWhenServersAreHidden(bool hiddenLater)
    {
        var log = new WarningLog();
        var ev = await RunAsync("CREATE CONNECTION dw AS MSSQL(SERVER='a.invalid', DATABASE='One');");
        var tracker = new LineageTracker(log) { ConnectionResolver = ev.LineageTracker.ConnectionResolver, NoSaveConnection = !hiddenLater };
        tracker.Record("#a", ["dw.dbo.Orders"], "SELECT", "id", ["id"], line: 1);
        await RunAsync("CREATE OR ALTER CONNECTION dw AS MSSQL(DATABASE='Two');", ev);
        tracker.Record("#b", ["dw.dbo.Orders"], "SELECT", "id", ["id"], line: 2);
        if (hiddenLater)
        {
            Assert.Empty(log.Warnings);
            tracker.NoSaveConnection = true;
        }
        Assert.Contains("LINEAGE_NAME", Assert.Single(log.Warnings));
    }

    /// <summary>It was Sales.dbo.Orders before.</summary>
    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("MSSQL(SERVER='hidden-place.invalid', DATABASE='Sales')", "db.dbo.Orders", "db.dbo.Orders")]
    [InlineData("MSSQL(SERVER='hidden-place.invalid', DATABASE='Sales')", "db.Archive.dbo.Orders", "db.Archive.dbo.Orders")]
    [InlineData("SNOWFLAKE(ACCOUNT='hidden-place', DATABASE='Sales', USER='u', PASSWORD='p')", "db.dbo.Orders", "db.dbo.Orders")]
    [InlineData("BIGQUERY(PROJECT_ID='hidden-place', DATASET='shop')", "db.shop.Orders", "db.shop.Orders")]
    [InlineData("BIGQUERY(PROJECT_ID='hidden-place', DATASET='shop')", "db.hidden-place.shop.Orders", "db.shop.Orders")]
    public async Task HiddenServersShowTheAlias(string connection, string table, string expected)
    {
        foreach (var when in new[] { "before", "after", "restored" })
        {
            var ev = await RunAsync($"CREATE CONNECTION db AS {connection};");
            var tracker = ev.LineageTracker;
            if (when == "before") tracker.NoSaveConnection = true;
            tracker.Record("#stage", [table], "SELECT", "id", ["id"], line: 1);
            if (when == "restored")
            {
                var saved = JsonSerializer.Serialize(tracker.GetFullLineage());
                tracker = new LineageTracker(ETL_SQL.Common.NullLogger.Instance);
                tracker.LoadState(JsonSerializer.Deserialize<List<LineageEntry>>(saved)!);
            }
            tracker.NoSaveConnection = true;

            var shown = Assert.Single(tracker.GetFullLineage()).SourceTableDisplay(0);
            Assert.Equal(expected, shown);
            var json = OpenLineageExporter.BuildRunEvent(tracker, "run", "job");
            Assert.DoesNotContain("hidden-place", json);
            Assert.DoesNotContain("Sales", json);
            Assert.Contains(expected[3..], json);
        }
    }

    [Theory]
    [InlineData("dw.dbo.Orders", "dbo.Orders")]
    [InlineData("dw.Sales.dbo.Orders", "dbo.Orders")]
    [InlineData("dw.Archive.dbo.Orders", "Archive.dbo.Orders")]
    public async Task TheExportUsesTheName(string table, string name)
    {
        var ev = await RunAsync(Named);
        ev.LineageTracker.Record(table, ["#stage"], "INSERT", "id", ["id"], line: 1);
        var saved = JsonSerializer.Serialize(ev.LineageTracker.GetFullLineage());
        var restored = new LineageTracker(ETL_SQL.Common.NullLogger.Instance);
        restored.LoadState(JsonSerializer.Deserialize<List<LineageEntry>>(saved)!);
        foreach (var tracker in new[] { ev.LineageTracker, restored })
            foreach (var hidden in new[] { false, true })
            {
                tracker.NoSaveConnection = hidden;
                var output = JsonDocument.Parse(OpenLineageExporter.BuildRunEvent(tracker, "run", "job")).RootElement.GetProperty("outputs")[0];
                Assert.Equal("etl-sql://connection/Sales%20Warehouse", output.GetProperty("namespace").GetString());
                Assert.Equal(name, output.GetProperty("name").GetString());
            }
    }

    private async Task<string> ExportAsync(string connection, string table, bool hidden = false)
    {
        var ev = await RunAsync(connection);
        ev.LineageTracker.NoSaveConnection = hidden;
        ev.LineageTracker.Record(table, ["#stage"], "INSERT", "id", ["id"], line: 1);
        var file = FileName(Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(file, OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job"), CancellationToken.None);
        return file;
    }

    private static string Import(string file) => $"INSERT LINEAGE FOR TABLE #x FROM '{file}';";

    [Fact]
    public async Task TwoScriptsWithDifferentAliasesConnectByName()
    {
        var file = await ExportAsync(Named, "dw.dbo.Orders");
        var ev = await RunAsync("CREATE CONNECTION shop AS MSSQL(SERVER='moved.invalid', DATABASE='NewSales', LINEAGE_NAME='sales warehouse');" + Import(file));
        Assert.Contains(ev.LineageTracker.GetFullLineage(), e => e.TargetTable == "shop.dbo.Orders");
    }

    [Fact]
    public async Task AFileThatWasExportedBeforeStillImports()
    {
        var file = FileName("old.json");
        await File.WriteAllTextAsync(file, """{"outputs":[{"namespace":"mssql:///Sales","name":"dbo.Orders","facets":{"columnLineage":{"fields":{"id":{"inputFields":[]}}}}}]}""", CancellationToken.None);
        var ev = await RunAsync(Named + Import(file));
        Assert.Contains(ev.LineageTracker.GetFullLineage(), e => e.TargetTable == "dw.dbo.Orders");
    }

    /// <summary>A script in the middle of a chain may not have the connection, and must not lose the name.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnImportedNameWithoutAConnectionKeepsIt(bool hidden)
    {
        var ev = await RunAsync(Import(await ExportAsync(Named, "dw.dbo.Orders")));
        ev.LineageTracker.NoSaveConnection = hidden;
        Assert.Equal("Sales Warehouse.dbo.Orders", Assert.Single(ev.LineageTracker.GetFullLineage(), e => e.TargetColumn != null).TargetTableDisplay);
        Assert.Contains("\"namespace\":\"etl-sql://connection/Sales%20Warehouse\",\"name\":\"dbo.Orders\"",
            OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job"));
    }

    /// <summary>The name can be an alias here that means another database.</summary>
    [Fact]
    public async Task AnImportedNameIsNotMatchedToAnAlias()
    {
        var file = await ExportAsync(Named.Replace("Sales Warehouse", "Shop"), "dw.dbo.Orders");
        var ev = await RunAsync("CREATE CONNECTION shop AS MSSQL(SERVER='other.invalid', DATABASE='Other');" + Import(file));
        Assert.Equal("dbo.Orders", Assert.Single(ev.LineageTracker.GetFullLineage(), e => e.TargetColumn != null).TargetTable);
    }

    /// <summary>Two aliases for one place: the table goes to the one that the statement names.</summary>
    [Theory]
    [InlineData("a", "LINEAGE_NAME='Sales Warehouse'")]
    [InlineData("b", "LINEAGE_NAME='Sales Warehouse'")]
    [InlineData("a", "PORT='1433'")]
    [InlineData("b", "PORT='1433'")]
    public async Task AnImportPrefersTheAliasOfTheStatement(string alias, string option)
    {
        string Connection(string name) => $"CREATE CONNECTION {name} AS MSSQL(SERVER='s.invalid', DATABASE='Sales', {option});";
        var file = await ExportAsync(Connection("dw"), "dw.dbo.Orders");
        var ev = await RunAsync(Connection("a") + Connection("b") + $"IMPORT LINEAGE FOR {alias}.dbo.Orders FROM '{file}';");
        Assert.Equal($"{alias}.dbo.Orders", Assert.Single(ev.LineageTracker.GetFullLineage(), e => e.TargetColumn != null).TargetTable);
    }

    /// <summary>Only BigQuery has projects: another database of a server stays in the name.</summary>
    [Theory]
    [InlineData("MSSQL(SERVER='s.invalid', DATABASE='Sales')", "dw.Archive.dbo.Orders", "dw.Archive.dbo.Orders", true)]
    [InlineData("MSSQL(SERVER='s.invalid', DATABASE='Sales')", "dw.Archive.dbo.Orders", "dw.Archive.dbo.Orders", false)]
    [InlineData("MSSQL(SERVER='s.invalid', DATABASE='Sales', LINEAGE_NAME='Shop')", "dw.Archive.dbo.Orders", "Shop.Archive.dbo.Orders", true)]
    [InlineData("BIGQUERY(PROJECT_ID='p', DATASET='shop')", "dw.hidden.shop.Orders", "dw.shop.Orders", true)]
    [InlineData("BIGQUERY(PROJECT_ID='p', DATASET='shop')", "dw.hidden.shop.Orders", "dw.shop.Orders", false)]
    [InlineData("BIGQUERY(PROJECT_ID='p', DATASET='shop', LINEAGE_NAME='Shop')", "dw.hidden.shop.Orders", "Shop.shop.Orders", false)]
    public void APublishedScriptHidesOnlyProjects(string connection, string table, string stored, bool settingFirst)
    {
        const string setting = "SET NO_SAVE_CONNECTION = ON;";
        var sql = $"{(settingFirst ? setting : "")} CREATE CONNECTION dw AS {connection}; SELECT id INTO {table} FROM #x; {(settingFirst ? "" : setting)}";
        var tracker = new LineageTracker(NullLogger.Instance);
        new ETL_SQL.Analysis.Lineage.LineageAnalyzer(tracker).Analyze(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        Assert.All(tracker.GetLineageToStore(), e => Assert.Equal(stored, e.TargetTable));
        Assert.Contains(stored.Split('.')[0] == "Shop" ? "dw" + stored[4..] : stored,
            tracker.GetFullLineage().Select(e => tracker.NameInScript(e, e.TargetTable)));
    }

    /// <summary>An alias of another script can mean another database here.</summary>
    [Theory]
    [InlineData("", "dw.dbo.Orders", "etl-sql://alias/dw")]
    [InlineData("CREATE CONNECTION dw AS MSSQL(SERVER='b.invalid', DATABASE='Other');", "dbo.Orders", "etl-sql://external")]
    public async Task AnImportedAliasIsNotMatched(string connection, string table, string space)
    {
        var file = await ExportAsync("CREATE CONNECTION dw AS MSSQL(SERVER='a.invalid', DATABASE='Sales');", "dw.dbo.Orders", hidden: true);
        var ev = await RunAsync(connection + Import(file));
        Assert.Equal(table, Assert.Single(ev.LineageTracker.GetFullLineage(), e => e.TargetColumn != null).TargetTable);
        Assert.Contains($"\"namespace\":\"{space}\",\"name\":\"dbo.Orders\"", OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job"));
    }

    private const string OtherAlias = "CREATE CONNECTION wh AS MSSQL(SERVER='hidden-place.invalid', DATABASE='Sales', LINEAGE_NAME='Sales Warehouse');";

    /// <summary>Two scripts that call the same database differently write one history.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScriptsWithDifferentAliasesShareTheHistory(bool hidden)
    {
        var store = new SQLiteJobHistoryStore(FileName("history.db"));
        await store.InitializeAsync();
        foreach (var (script, alias) in new[] { (Named, "dw"), (OtherAlias, "wh") })
        {
            var ev = await RunAsync(script);
            ev.LineageTracker.NoSaveConnection = hidden;
            ev.LineageTracker.Record($"{alias}.dbo.Orders", ["#stage", $"{alias}.Archive.dbo.Items"], "INSERT", "id", ["id"], line: 1);
            await store.SaveLineageAsync(ev.LineageTracker.GetLineageToStore(), alias, alias + ".etlsql", DateTime.UtcNow);

            // Storing changes nothing for the rest of the run.
            var entry = Assert.Single(ev.LineageTracker.GetFullLineage());
            Assert.Equal($"{alias}.dbo.Orders", entry.TargetTable);
            Assert.Equal(["#stage", $"{alias}.Archive.dbo.Items"], entry.SourceTables);
        }

        var history = (await store.GetHistoryForTableAsync("Sales Warehouse.dbo.Orders")).ToList();
        Assert.Equal(["dw", "wh"], history.Select(h => h.JobName).Order());
        Assert.All(history, h => Assert.Contains("Sales Warehouse.Archive.dbo.Items", JsonSerializer.Serialize(h.SourceTables)));
        Assert.Empty(await store.GetHistoryForTableAsync("dw.dbo.Orders"));
    }

    [Theory]
    [InlineData("bq.hidden-place.shop.Orders", "bq.shop.Orders")]
    [InlineData("bq.shop.Orders", "bq.shop.Orders")]
    public async Task AHiddenProjectIsNotStored(string table, string stored)
    {
        var ev = await RunAsync("CREATE CONNECTION bq AS BIGQUERY(PROJECT_ID='hidden-place', DATASET='shop', AUTH_MODE='ADC');");
        ev.LineageTracker.Record(table, ["#stage"], "INSERT", "id", ["id"], line: 1,
            transformationExpression: "(SELECT MAX(id) FROM hidden-place.shop.Items)");
        Assert.Contains("hidden-place", JsonSerializer.Serialize(ev.LineageTracker.GetLineageToStore()));
        ev.LineageTracker.NoSaveConnection = true;
        var entry = Assert.Single(ev.LineageTracker.GetLineageToStore());
        Assert.Equal(stored, entry.TargetTable);
        Assert.DoesNotContain("hidden-place", JsonSerializer.Serialize(entry));
    }

    /// <summary>The names of all outputs that a person can read, with servers hidden.</summary>
    [Theory]
    [InlineData("", "dw")]
    [InlineData(", LINEAGE_NAME='Sales Warehouse'", "Sales Warehouse")]
    public async Task NoOutputNamesTheServer(string option, string shown)
    {
        var ev = await RunAsync($"SET NO_SAVE_CONNECTION = ON; CREATE CONNECTION dw AS MSSQL(SERVER='hidden-place.invalid', DATABASE='hidden-place'{option});");
        ev.LineageTracker.Record("dw.dbo.Orders", ["dw.dbo.Items"], "INSERT", "id", ["id"], line: 1);
        var outputs = new List<string>();
        foreach (var type in new[] { "MARKDOWN", "MERMAID", "OPENLINEAGE" })
        {
            await RunAsync($"EXPORT LINEAGE FOR dw.dbo.Orders AS {type} TO '{FileName(type)}';", ev);
            outputs.Add(await File.ReadAllTextAsync(FileName(type)));
        }
        ev.PreviewLimit = 100;
        await RunAsync("SELECT target_table, target_physical, source_physical FROM eng.lineage;", ev);
        outputs.Add(string.Join('|', ev.LastResult!.Rows.SelectMany(r => ev.LastResult.ColumnNames.Select(c => r[c]?.ToString()))));

        Assert.All(outputs, output => Assert.DoesNotContain("hidden-place", output));
        Assert.All(outputs, output => Assert.Contains(shown, Uri.UnescapeDataString(output)));
    }

    /// <summary>A named file has one label, also when another script exported it.</summary>
    [Fact]
    public async Task AnImportedFileIsStoredLikeALocalOne()
    {
        var producer = await RunAsync($"CREATE CONNECTION pats AS FLATFILE('{FileName("a.csv")}', LINEAGE_NAME='CSV Feed');" + Named);
        producer.LineageTracker.Record("dw.dbo.Orders", ["pats.FILE"], "INSERT", "id", ["id"], line: 1);
        await File.WriteAllTextAsync(FileName("file.jsonl"), OpenLineageExporter.BuildRunEvent(producer.LineageTracker, "run", "job"));
        var ev = await RunAsync($"IMPORT LINEAGE FOR #stage AS OPENLINEAGE FROM '{FileName("file.jsonl")}';");
        foreach (var run in new[] { producer, ev })
            Assert.Equal("CSV Feed", Assert.Single(run.LineageTracker.GetLineageToStore(), e => e.SourceTables.Count > 0).SourceTables[0]);
        Assert.Contains("\"namespace\":\"etl-sql://connection/CSV%20Feed\",\"name\":\"FILE\"",
            OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job"));
    }

    /// <summary>The report shows the name that the script uses next to the other one.</summary>
    [Theory]
    [InlineData("MARKDOWN")]
    [InlineData("MERMAID")]
    [InlineData("OPENLINEAGE")]
    public async Task NoReportNamesAProjectOfTheScript(string type)
    {
        var ev = await RunAsync("SET NO_SAVE_CONNECTION = ON; CREATE CONNECTION bq AS BIGQUERY(PROJECT_ID='hidden-place', DATASET='shop', AUTH_MODE='ADC');");
        ev.LineageTracker.Record("bq.hidden-place.shop.Orders", ["bq.hidden-place.shop.Items"], "INSERT", "id", ["id"], line: 1);
        ev.LineageTracker.Record("bq.hiddenplace.shop.Orders", ["bq.hiddenplace.shop.Items"], "INSERT", "id", ["id"], line: 2);
        await RunAsync($"EXPORT LINEAGE FOR bq.hiddenplace.shop.Orders AS {type} TO '{FileName(type)}';", ev);
        var output = await File.ReadAllTextAsync(FileName(type));
        Assert.DoesNotContain("hiddenplace", output);
        Assert.DoesNotContain("hidden-place", output);
        Assert.Contains("shop.Orders", output);
    }

    [Fact]
    public async Task APublishedScriptUsesTheNameWrittenInIt()
    {
        var store = new SQLiteJobHistoryStore(FileName("bundles.db"));
        await store.InitializeAsync();
        var script = Named + "SELECT id INTO dw.dbo.Orders FROM dw.dbo.Items;";
        await store.PublishBundleAsync(new BundlePublishRequest("load", "main.etlsql",
            [new BundlePublishFile("main.etlsql", script, "sha256:file1", script.Length, "application/etlsql")],
            [], "sha256:bundle1", "MACHINE", null, "tester", null), BundlePublishAuthority.Unchecked);
        var entry = (await store.GetHistoryForTableAsync("Sales Warehouse.dbo.Orders")).First();
        Assert.Contains("Sales Warehouse.dbo.Items", JsonSerializer.Serialize(entry.SourceTables));
    }

    [Fact]
    public void SavingWithoutConnectionsKeepsTheName()
    {
        var saved = new SecurityService(NullLogger.Instance).SecureScriptForSave(
            "SET NO_SAVE_CONNECTION = ON;\n" + Named + "\nCREATE CONNECTION f AS CSV(LINEAGE_NAME='Feed', PATH='hidden-place.csv');", "");
        Assert.Contains("LINEAGE_NAME='Sales Warehouse'", saved);
        Assert.Contains("LINEAGE_NAME='Feed'", saved);
        Assert.DoesNotContain("hidden-place", saved);
    }

    /// <summary>A name is shown, so a sealed password that someone moved to it must not be opened.</summary>
    [Theory]
    [InlineData("CREATE CONNECTION x AS MOCKDB(LINEAGE_NAME='{0}');")]
    [InlineData("CREATE CONNECTION x AS MOCKDB(); ALTER CONNECTION x WITH (LINEAGE_NAME='{0}');")]
    [InlineData("CREATE CONNECTION x AS MOCKDB(LINEAGE_NAME='{0}' + '');")]
    [InlineData("DECLARE @p SENSITIVE = '{0}'; CREATE CONNECTION x AS MOCKDB(LINEAGE_NAME='${{@p}}');")]
    public async Task ASealedValueIsNotAName(string sql)
    {
        var text = string.Format(System.Globalization.CultureInfo.InvariantCulture, sql, ETL_SQL.Common.CryptoUtils.Encrypt("secret value", "save-pass"));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync("USE PASSWORD = 'save-pass';\n" + text));
        Assert.DoesNotContain("secret value", error.ToString());
        Assert.DoesNotContain("Unexpected token", error.Message);
    }

    /// <summary>The name is public, so it must not tell what NO_SAVE_CONNECTION hides.</summary>
    [Theory]
    [InlineData("MSSQL(SERVER='prod-sql01', DATABASE='Sales', LINEAGE_NAME='prod-sql01')", "server name")]
    [InlineData("MSSQL(SERVER='tcp:PROD-SQL01.corp.example,1433', DATABASE='Sales', LINEAGE_NAME='Sales (prod-sql01)')", "server name")]
    [InlineData("MSSQL(SERVER='prod-sql01\\inst', DATABASE='Sales', LINEAGE_NAME='prod-sql01_sales')", "server name")]
    [InlineData("MSSQL('Server=prod-sql01;Database=Sales', LINEAGE_NAME='prod-sql01')", "server name")]
    [InlineData("MSSQL('Data Source=prod-sql01.corp.example;Initial Catalog=Sales', LINEAGE_NAME='prod-sql01')", "server name")]
    [InlineData("POSTGRES(HOST='pg7.corp.example', DATABASE='Sales', LINEAGE_NAME='pg7 Sales')", "server name")]
    [InlineData("MSSQL(SERVER='prod-sql01', DATABASE='Sales', LINEAGE_NAME='Server=other;Database=Sales')", "connection string")]
    [InlineData("MSSQL(SERVER='prod-sql01', DATABASE='Sales', LINEAGE_NAME='Sales Warehouse')", null)]
    [InlineData("MSSQL(SERVER='prod', DATABASE='Sales', LINEAGE_NAME='Products')", null)]
    [InlineData("MSSQL(SERVER='10.0.0.5', DATABASE='Sales', LINEAGE_NAME='Top 10')", null)]
    [InlineData("MSSQL(SERVER='localhost', DATABASE='Sales', LINEAGE_NAME='localhost')", null)]
    [InlineData("SQLITE('Data Source=orders.db', LINEAGE_NAME='Orders')", null)]
    public async Task ANameThatShowsTheServerGivesAWarning(string connection, string? reason)
    {
        var sql = $"CREATE CONNECTION dw AS {connection};";
        var linter = new ETL_SQL.Analysis.Linting.Linter();
        linter.AddRule(new ETL_SQL.Analysis.Linting.Rules.LineageNameRule());
        var found = (await linter.AnalyzeAsync(new Parser(new Lexer(sql).Tokenize(), sql).Parse(), new ETL_SQL.Analysis.Linting.DefaultLintContext()))
            .Select(r => r.Message).ToList();
        foreach (var messages in new[] { found, await NameWarningsAsync(sql) })
        {
            if (reason == null) Assert.Empty(messages);
            else Assert.Contains(reason, Assert.Single(messages));
            Assert.All(messages, m => Assert.DoesNotContain("sql01", m, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData("DECLARE @s VARCHAR(50) = 'prod-sql01'; CREATE CONNECTION dw AS MSSQL(SERVER=@s, DATABASE='d', LINEAGE_NAME='prod-sql01');", 1)]
    [InlineData("CREATE CONNECTION dw AS MSSQL(SERVER='prod-sql01', DATABASE='d'); ALTER CONNECTION dw WITH (LINEAGE_NAME='prod-sql01');", 1)]
    [InlineData("CREATE CONNECTION dw AS MSSQL(SERVER='other', DATABASE='d', LINEAGE_NAME='prod-sql01'); CREATE OR ALTER CONNECTION dw AS MSSQL(SERVER='prod-sql01');", 1)]
    // A warning would confirm a server that the script keeps secret.
    [InlineData("CREATE CONNECTION dw AS MSSQL(SERVER='{0}', DATABASE='d', LINEAGE_NAME='secret-place');", 0)]
    [InlineData("CREATE CONNECTION dw AS MSSQL(SERVER='{0}', DATABASE='d'); ALTER CONNECTION dw WITH (LINEAGE_NAME='secret-place');", 0)]
    [InlineData("DECLARE @c VARCHAR(200) = 'Server=secret-place;User Id=u;Password=p'; CREATE CONNECTION dw AS MSSQL(@c, LINEAGE_NAME='secret-place');", 1)]
    [InlineData("DECLARE @c SENSITIVE = 'Server=secret-place;User Id=u;Password=p'; CREATE CONNECTION dw AS MSSQL(@c, LINEAGE_NAME='secret-place');", 0)]
    [InlineData("DECLARE @c SENSITIVE = 'Server=secret-place;User Id=u;Password=p'; CREATE CONNECTION dw AS MSSQL(@c); ALTER CONNECTION dw WITH (LINEAGE_NAME='secret-place');", 0)]
    public async Task TheWarningKnowsWhatTheRunKnows(string sql, int warnings)
    {
        var text = string.Format(System.Globalization.CultureInfo.InvariantCulture, sql, ETL_SQL.Common.CryptoUtils.Encrypt("secret-place", "save-pass"));
        Assert.Equal(warnings, (await NameWarningsAsync("USE PASSWORD = 'save-pass';\n" + text)).Count);
    }

    /// <summary>An organization can treat any option as a credential. A protected value is then opened for it.</summary>
    [Fact]
    public async Task AWarningDoesNotConfirmAnOptionThatTheOrganizationProtects()
    {
        const string sql = "DECLARE @s SENSITIVE = 'secret-place'; CREATE CONNECTION dw AS MSSQL(SERVER=@s, DATABASE='d', LINEAGE_NAME='secret-place');";
        var ev = await RunAsync("");
        SecretResolvableFields.ConfigureOrganizationFields(["SERVER"]);
        try { Assert.Empty(await NameWarningsAsync(sql, ev)); }
        finally { SecretResolvableFields.ConfigureOrganizationFields(null); }
    }

    /// <summary>A resumed run compares the server, also if it comes from a protected connection string.</summary>
    [Fact]
    public async Task AResumedRunStillSeesAnotherServerInAProtectedTarget()
    {
        async Task<string> DigestAsync(string server, string password) => SessionStateManager.DigestPublicSettings((await RunAsync(
            $"DECLARE @c SENSITIVE = 'Server={server};User Id=u;Password={password}'; CREATE CONNECTION dw AS MSSQL(@c);")).Connections["dw"]!);
        var first = await DigestAsync("one", "p");
        Assert.Equal(first, await DigestAsync("one", "changed"));
        Assert.NotEqual(first, await DigestAsync("two", "p"));
    }

    [Fact]
    public async Task AWarningDoesNotConfirmTheServerOfASharedConnection()
    {
        var ev = await WithSharedAsync("", ("SERVER", "secret-place"));
        Assert.Empty(await NameWarningsAsync("CREATE CONNECTION dw AS MOCKDB('SHARED:sales', LINEAGE_NAME='secret-place');", ev));
        Assert.Single(await NameWarningsAsync("CREATE CONNECTION open AS MOCKDB(SERVER='secret-place', LINEAGE_NAME='secret-place');", ev));
    }

    [Theory]
    [InlineData("USE PASSWORD = 'save-pass'; CREATE CONNECTION x AS MOCKDB(LINEAGE_NAME='{0}');")]
    [InlineData("DECLARE @n SENSITIVE = 'secret value'; CREATE CONNECTION x AS MOCKDB(LINEAGE_NAME=@n);")]
    public async Task TheErrorForAProtectedNameSaysWhatToDo(string sql)
    {
        var text = string.Format(System.Globalization.CultureInfo.InvariantCulture, sql, ETL_SQL.Common.CryptoUtils.Encrypt("secret value", "save-pass"));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(text));
        Assert.Contains("Use a general name that tells your users where the data comes from, such as 'Sales Warehouse'", error.Message);
    }

    private async Task<List<string>> NameWarningsAsync(string sql, Evaluator? ev = null)
    {
        ev ??= await RunAsync("");
        var messages = new List<string>();
        void Keep(string message, string? session, ConsoleColor color) => messages.Add(message);
        ev.Logger.OnMessage += Keep;
        await RunAsync(sql, ev);
        ev.Logger.OnMessage -= Keep;
        Assert.Contains(messages, m => m.Contains("created"));
        return messages.Where(m => m.Contains("LINEAGE_NAME")).ToList();
    }

    /// <summary>A tag has an entry of its own, which must know its connection as the others do.</summary>
    [Theory]
    [InlineData("BIGQUERY(PROJECT_ID='p', DATASET='shop', LINEAGE_NAME='Shop')", "Shop.shop.Orders", "etl-sql://connection/Shop", "shop.Orders")]
    [InlineData("BIGQUERY(PROJECT_ID='p', DATASET='shop')", "dw.shop.Orders", "etl-sql://alias/dw", "shop.Orders")]
    [InlineData("MSSQL(SERVER='s.invalid', DATABASE='Sales', LINEAGE_NAME='Shop')", "Shop.hidden.shop.Orders", "etl-sql://connection/Shop", "hidden.shop.Orders")]
    public async Task ATagHidesTheProjectToo(string connection, string shown, string space, string name)
    {
        foreach (var remove in new[] { false, true })
        {
            var tracker = (await RunAsync($"CREATE CONNECTION dw AS {connection};")).LineageTracker;
            if (remove) tracker.RemoveTags("dw.hidden.shop.Orders", null, ["owner"]);
            else tracker.ApplyTags("dw.hidden.shop.Orders", null, new Dictionary<string, string> { ["owner"] = "me" });
            tracker.NoSaveConnection = true;

            Assert.Equal(shown, Assert.Single(tracker.GetFullLineage()).TargetTableDisplay);
            Assert.Equal(shown, Assert.Single(tracker.GetLineageToStore()).TargetTable);
            Assert.Contains($"\"namespace\":\"{space}\",\"name\":\"{name}\"", OpenLineageExporter.BuildRunEvent(tracker, "run", "job"));
        }
    }

    /// <summary>An entry of an older session has no names of its own, so the export gets them from the live connections.</summary>
    [Fact]
    public void ANameFromALiveConnectionHidesTheProject()
    {
        var tracker = new LineageTracker(NullLogger.Instance) { NoSaveConnection = true };
        tracker.ApplyTags("dw.hidden.shop.Orders", null, new Dictionary<string, string> { ["owner"] = "me" });
        var json = OpenLineageExporter.BuildRunEvent(tracker, "run", "job",
            connectionNamespaces: new Dictionary<string, string> { ["dw"] = LineageName.ToNamespace("Shop") });
        Assert.DoesNotContain("hidden", json);
        Assert.Contains("\"name\":\"shop.Orders\"", json);
    }

    /// <summary>CONNECTION_ENCRYPTION seals every other option.</summary>
    [Fact]
    public async Task ASavedScriptKeepsTheNameReadable()
    {
        var saved = new SecurityService(NullLogger.Instance).SecureScriptForSave("SET CONNECTION_ENCRYPTION = ON;\n" + Named, "save-pass");
        Assert.Contains("LINEAGE_NAME='Sales Warehouse'", saved);
        Assert.DoesNotContain("DATABASE='Sales'", saved);
        var ev = await RunAsync("USE PASSWORD = 'save-pass';\n" + saved);
        Assert.Equal("Sales Warehouse.dbo.Orders", Shown(ev, "dw.dbo.Orders"));
    }

    private async Task<Evaluator> WithSharedAsync(string sql, params (string Key, string Value)[] options)
    {
        var services = DependencyInjectionSetup.BuildServiceProvider(new Dictionary<string, string?>
        {
            ["Governance:ConnectionCatalog:Provider"] = "Local",
            ["Governance:ConnectionCatalog:LocalRoot"] = FileName("catalog"),
            ["Governance:ConnectionCatalog:ProtectionScope"] = "CurrentUser"
        });
        await ((LocalConnectionCatalogProvider)services.GetRequiredService<IConnectionCatalogProvider>()).StoreAsync(
            new SharedConnectionDefinition("sales", "MOCKDB", null, options.ToDictionary(o => o.Key, o => o.Value), false));
        var ev = services.GetRequiredService<Evaluator>();
        _evaluators.Add(ev);
        ev.LineageEnabled = true;
        return await RunAsync(sql, ev);
    }

    [Fact]
    public async Task ASharedConnectionBringsItsName()
    {
        const string sql = "CREATE CONNECTION dw AS MOCKDB('SHARED:sales');";
        var ev = await WithSharedAsync(sql, ("LINEAGE_NAME", "Sales Warehouse"));
        Assert.Equal("Sales Warehouse.dbo.Orders", Shown(ev, "dw.dbo.Orders"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => WithSharedAsync(
            sql.Replace("sales'", "sales', LINEAGE_NAME='Mine'"), ("LINEAGE_NAME", "Sales Warehouse")));
        Assert.Contains("LINEAGE_NAME", error.Message);
    }

    [Fact]
    public async Task AScriptCanNameASharedConnectionThatHasNoName()
    {
        var ev = await WithSharedAsync("CREATE CONNECTION dw AS MOCKDB('SHARED:sales', LINEAGE_NAME='Mine');");
        Assert.Equal("Mine.dbo.Orders", Shown(ev, "dw.dbo.Orders"));
    }

    [Fact]
    public async Task AGatewayConnectionHasTheSharedName()
    {
        var catalog = new LocalConnectionCatalogProvider(FileName("gateway"), LocalVaultProtectionScope.CurrentUser);
        await catalog.StoreAsync(new SharedConnectionDefinition("sales", "POSTGRES", null,
            new Dictionary<string, string> { ["lineage_name"] = "Sales Warehouse" }, false, null, new GatewayResourceBinding("hq-gateway", "corp-sales")));
        var expanded = await new SharedConnectionExpander(catalog).ExpandAsync(
            "POSTGRES", "SHARED:sales", new Dictionary<string, string>(), null, CancellationToken.None);
        Assert.Equal("Sales Warehouse", Assert.Single(expanded.Options).Value);
        Assert.NotNull(expanded.Gateway);
    }

    /// <summary>A resumed run skips the statement that made the connection.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(", USER='u', PASSWORD='p'")]
    public async Task ResumeKeepsTheName(string credential)
    {
        var script = Named.Replace(");", credential + ");") + "\nstart:\nPRINT 'x';";
        var root = Directory.CreateDirectory(FileName("sessions")).FullName;
        async Task<(Evaluator, SessionStateManager)> SessionAsync(bool resume)
        {
            var services = DependencyInjectionSetup.BuildServiceProvider(new Dictionary<string, string?> { ["Session:Root"] = root });
            services.GetRequiredService<SecurityService>().IsTestMode = true;
            var ev = services.GetRequiredService<Evaluator>();
            _evaluators.Add(ev);
            (ev.IsPersistentSession, ev.SessionId, ev.SessionRoot, ev.LineageEnabled, ev.IsResuming) = (true, "names", root, true, resume);
            return (ev, services.GetRequiredService<SessionStateManager>());
        }

        var (first, _) = await SessionAsync(false);
        await RunAsync(script, first);
        var (second, manager) = await SessionAsync(true);
        await second.LoadSessionState((await manager.LoadSession("names"))!);
        await RunAsync(script, second);
        Assert.Equal("Sales Warehouse.dbo.Orders", Shown(second, "dw.dbo.Orders"));
    }

    private sealed class WarningLog : ILogger
    {
        public List<string> Warnings { get; } = [];
        public void Log(LogLevel level, string message, Exception? ex = null)
        {
            if (level == LogLevel.Warning) Warnings.Add(message);
        }
        public string? SessionId { get; set; }
        public bool IsDebugEnabled => false;
        public bool IsVerboseEnabled => false;
        public bool IsVerbose { get; set; }
        public bool SuppressConsole { get; set; }
        public bool IsJsonMode { get; set; }
        public event Action<string, string?, ConsoleColor>? OnMessage { add { } remove { } }
    }
}
