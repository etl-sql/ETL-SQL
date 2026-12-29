using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Execution;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Lineage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

public sealed class RuntimeLineageBindingTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("lineage-");

    public void Dispose() => root.Delete(recursive: true);

    private string FileName(string name) => Path.Combine(root.FullName, name);

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    [Fact]
    public async Task MarkdownMergesObservationsAndRetainsSimpleCaseDetails()
    {
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        var tracker = ev.LineageTracker;
        new ETL_SQL.Analysis.Lineage.LineageAnalyzer(tracker).Analyze(Parse("""
            SELECT CASE UPPER(code) WHEN 'A|B' THEN 1 ELSE 0 END AS flag INTO #flags FROM #items;
            """));
        var entry = Assert.Single(tracker.GetFullLineage(), e => e.TargetColumn == "flag");
        Assert.Contains("UPPER", entry.FunctionsApplied!);
        tracker.Record(entry.TargetTable, entry.SourceTables, entry.Operation, entry.TargetColumn, entry.SourceColumns, line: 42);
        var path = FileName("flags.md");
        await ev.Evaluate(Parse($"EXPORT LINEAGE FOR #flags AS MARKDOWN TO '{path.Replace("'", "''")}';"));
        var lines = await File.ReadAllLinesAsync(path);
        var row = Assert.Single(lines, line => line.StartsWith('|') && line.Contains("#flags.flag"));
        Assert.Contains("CaseExpression", row);
        Assert.Contains("A&#124;B", row);
        Assert.Contains("| UPPER |", row);
        var edges = lines.Where(line => line.Contains(" --> ")).ToList();
        Assert.NotEmpty(edges);
        Assert.Equal(edges.Distinct().Count(), edges.Count);
    }

    [Fact]
    public async Task OpenLineageNamespacesUseConnectorLocationsAndPorts()
    {
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var pg = new ETL_SQL.Connectors.Postgres.PostgresDataSource(ev, "Host=pg-prod;Database=clinic;Username=test;Password=dummy");
        var sql = new ETL_SQL.Connectors.SqlServer.SqlServerDataSource(ev, "Server=prod-sql;Database=ClinicDW");
        var mysql = new ETL_SQL.Connectors.MySql.MySqlDataSource(ev, "Server=orders;Database=sales");
        var oracle = new ETL_SQL.Connectors.Oracle.OracleDataSource(ev, "", options: new() { ["HOST"] = "oradb", ["SERVICE_NAME"] = "billing" });
        Assert.Equal("postgresql://pg-prod:5432/clinic", OpenLineageExporter.ResolveConnectionNamespace("pg", pg));
        Assert.Equal("mssql://prod-sql/ClinicDW", OpenLineageExporter.ResolveConnectionNamespace("sql", sql));
        Assert.Equal("mysql://orders:3306/sales", OpenLineageExporter.ResolveConnectionNamespace("my", mysql));
        Assert.Equal("oracle://oradb:1521/billing", OpenLineageExporter.ResolveConnectionNamespace("ora", oracle));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OpenLineageNamespacesFollowEachBinding(bool suppressServer, bool sameLine)
    {
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        ev.NoSaveConnection = suppressServer;
        foreach (var i in new[] { 1, 2 })
        {
            ev.Connections["db"] = new ETL_SQL.Connectors.Postgres.PostgresDataSource(ev,
                $"Host=host{i}.invalid;Database=clinic{i}", options: new() { ["PORT"] = "5433" });
            ev.LineageTracker.Record("db.public.orders", ["db.public.items"], "SELECT INTO", "id", ["id"], line: sameLine ? 1 : i);
        }

        var json = OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job", connectionNamespaces:
            new Dictionary<string, string> { ["db"] = "postgresql://later.invalid:5432/other" });
        Assert.DoesNotContain("later.invalid", json);
        if (suppressServer) Assert.DoesNotContain(".invalid", json);
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var data = document.RootElement;
        // Without servers, an alias is all that is left, so its two databases look like one.
        Assert.Equal(suppressServer ? 1 : 2, data.GetProperty("inputs").GetArrayLength());
        Assert.Equal(suppressServer ? 1 : 2, data.GetProperty("outputs").GetArrayLength());
        foreach (var i in new[] { 1, 2 })
        {
            var expected = suppressServer ? "etl-sql://alias/db" : $"postgresql://host{i}.invalid:5433/clinic{i}";
            var output = Assert.Single(data.GetProperty("outputs").EnumerateArray(), o => o.GetProperty("namespace").GetString() == expected);
            var fields = output.GetProperty("facets").GetProperty("columnLineage").GetProperty("fields");
            Assert.Equal(expected, fields.GetProperty("id").GetProperty("inputFields")[0].GetProperty("namespace").GetString());
        }
    }

    /// <summary>The same statement reads another file in each round, so each file is a source.</summary>
    [Fact]
    public async Task ALoopKeepsTheFileOfEachRound()
    {
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        var files = new[] { FileName("one.csv"), FileName("two.csv"), FileName("three.csv") };
        foreach (var file in files) await File.WriteAllTextAsync(file, "id\n1\n", CancellationToken.None);
        string Quoted(int i) => files[i].Replace("'", "''");
        await ev.Evaluate(Parse($"""
            CREATE TABLE #all (id INT);
            DECLARE @file VARCHAR(500);
            FOR @i = 1 TO 6
            BEGIN
                SET @file = CASE @i % 3 WHEN 0 THEN '{Quoted(0)}' WHEN 1 THEN '{Quoted(1)}' ELSE '{Quoted(2)}' END;
                CREATE OR REPLACE CONNECTION feed AS FLATFILE(PATH=@file, HEADER=TRUE);
                INSERT INTO #all (id) SELECT id FROM feed.FILE;
            END;
            """));

        var entries = ev.LineageTracker.GetFullLineage().ToList();
        Assert.Equal(files.Order(), entries.Where(e => e.TargetTable == "#all" && e.TargetColumn == "id")
            .Select(e => e.SourceTableDisplay(0)["FLATFILE ".Length..]).Distinct().Order());
        Assert.All(entries.CountBy(e => (e.TargetTable, e.TargetColumn, e.Line, e.Column, e.SourceTablesPhysical.FirstOrDefault())), step => Assert.Equal(1, step.Value));
        using var document = System.Text.Json.JsonDocument.Parse(OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job"));
        Assert.Equal(files.Order(), document.RootElement.GetProperty("inputs").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Order());

        // A saved history keeps them too.
        var restored = new LineageTracker(NullLogger.Instance);
        restored.LoadState(entries);
        Assert.Equal(entries.Count, restored.GetFullLineage().Count());
    }

    [Fact]
    public void AVeryLongLoopKeepsALimitedNumberOfPlaces()
    {
        var round = 0;
        var tracker = new LineageTracker(NullLogger.Instance)
        {
            ConnectionResolver = _ => new LineageSourceDescriptor("FLATFILE", FilePath: $"/in/{round}.csv")
        };
        for (round = 0; round < LineageTracker.MaxBindings + 50; round++)
            for (var again = 0; again < 2; again++)
                tracker.Record("#all", ["feed.FILE"], "INSERT", "id", ["id"], line: 1);
        Assert.Equal(LineageTracker.MaxBindings, tracker.GetFullLineage().Count());
    }

    /// <summary>The server is left out too if the setting came on after the statement ran.</summary>
    [Fact]
    public void AnExportNamesNoServerThatWasKnownBeforeTheSetting()
    {
        var tracker = new LineageTracker(NullLogger.Instance) { NamespaceResolver = _ => "mongodb://db1.invalid:27017/shop" };
        tracker.Record("db.orders", ["#stage"], "INSERT", "id", ["id"], line: 1);
        Assert.Contains("db1.invalid", OpenLineageExporter.BuildRunEvent(tracker, "run", "job"));
        tracker.NoSaveConnection = true;
        Assert.Contains("etl-sql://alias/db", OpenLineageExporter.BuildRunEvent(tracker, "run", "job"));
    }

    /// <summary>The HOST of a connection can be a web address, which can hold a password.</summary>
    [Theory]
    [InlineData("https://user:pw-in-url@portal.invalid:8443/base?key=k1", "portal://portal.invalid:8443/default")]
    [InlineData("https://portal.invalid/base", "portal://portal.invalid/default")]
    [InlineData("https://[::1]:8443", "portal://[::1]:8443/default")]
    [InlineData("user:pw-in-url@portal.invalid", "portal://portal.invalid/default")]
    [InlineData("portal.invalid/base/path", "portal://portal.invalid/default")]
    [InlineData("https://user:pw/in-url@portal.invalid/base", "portal:///default")]
    [InlineData("https://portal.invalid/base?mail=a@b.invalid&key=k1", "portal:///default")]
    public void AnAddressAsHostShowsOnlyTheServer(string host, string expected)
    {
        var source = new Moq.Mock<ETL_SQL.Data.IDataSource>();
        source.SetupGet(s => s.ConnectorType).Returns("PORTAL");
        source.SetupGet(s => s.Options).Returns(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["HOST"] = host });
        var tracker = new LineageTracker(NullLogger.Instance)
        {
            NamespaceResolver = alias => OpenLineageExporter.ResolveConnectionNamespace(alias, source.Object)
        };
        tracker.Record("p.jobs", ["#stage"], "INSERT", "id", ["id"], line: 1);
        Assert.Contains($"\"{expected}\"", OpenLineageExporter.BuildRunEvent(tracker, "run", "job"));

        tracker.NoSaveConnection = true;
        var json = OpenLineageExporter.BuildRunEvent(tracker, "run", "job");
        Assert.Contains("\"etl-sql://alias/p\"", json);
        Assert.DoesNotContain("invalid", json);
    }

    /// <summary>An account or a project is the place of a cloud database, as a server is of the others.</summary>
    [Theory]
    [InlineData("SNOWFLAKE", "ACCOUNT", "DATABASE", "snowflake", true)]
    [InlineData("SNOWFLAKE", "ACCOUNT", "DATABASE", "snowflake", false)]
    [InlineData("BIGQUERY", "PROJECT_ID", "DATABASE", "bigquery", true)]
    [InlineData("BIGQUERY", "PROJECT_ID", "DATABASE", "bigquery", false)]
    public void AnExportWithoutServerNamesHidesTheAccountAndTheProject(string type, string placeOption, string databaseOption, string scheme, bool setBefore)
    {
        var source = new Moq.Mock<ETL_SQL.Data.IDataSource>();
        source.SetupGet(s => s.ConnectorType).Returns(type);
        source.SetupGet(s => s.Options).Returns(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [placeOption] = "hidden-place",
            [databaseOption] = "sales"
        });
        var tracker = new LineageTracker(NullLogger.Instance);
        tracker.NamespaceResolver = alias => OpenLineageExporter.ResolveConnectionNamespace(alias, source.Object, tracker.NoSaveConnection);
        tracker.NoSaveConnection = setBefore;
        tracker.Record("cloud.shop.orders", ["#stage"], "INSERT", "id", ["id"], line: 1);
        if (!setBefore)
        {
            Assert.Contains($"\"{scheme}://hidden-place/sales\"", OpenLineageExporter.BuildRunEvent(tracker, "run", "job"));
            tracker.NoSaveConnection = true;
        }

        var json = OpenLineageExporter.BuildRunEvent(tracker, "run", "job");
        Assert.DoesNotContain("hidden-place", json);
        Assert.Contains("\"etl-sql://alias/cloud\"", json);
        Assert.DoesNotContain("sales", json);
    }

    /// <summary>A BigQuery table can be written with its project, as in bq.project.dataset.table.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnExportWithoutServerNamesHidesTheProjectInATableName(bool restored)
    {
        var source = new Moq.Mock<ETL_SQL.Data.IDataSource>();
        source.SetupGet(s => s.ConnectorType).Returns("BIGQUERY");
        source.SetupGet(s => s.Options).Returns(new Dictionary<string, string>());
        var tracker = new LineageTracker(NullLogger.Instance)
        {
            NamespaceResolver = alias => OpenLineageExporter.ResolveConnectionNamespace(alias, source.Object)
        };
        tracker.Record("bq.hidden-place.shop.orders", ["bq.hidden-place.shop.items", "bq.shop.prices"], "INSERT", "id", ["id"], line: 1);
        if (restored)
        {
            var next = new LineageTracker(NullLogger.Instance);
            next.LoadState(tracker.GetFullLineage().Select(e => { e.BoundNamespaces = null; return e; }).ToList());
            tracker = next;
        }
        Assert.Contains("hidden-place", OpenLineageExporter.BuildRunEvent(tracker, "run", "job"));

        tracker.NoSaveConnection = true;
        var json = OpenLineageExporter.BuildRunEvent(tracker, "run", "job");
        Assert.DoesNotContain("hidden-place", json);
        foreach (var table in new[] { "shop.orders", "shop.items", "shop.prices" })
            Assert.Contains(restored && table == "shop.prices" ? $"\"bq.{table}\"" : $"\"{table}\"", json);
    }

    /// <summary>The formula of a column can name a table with its project, in many spellings. The setting then leaves it out.</summary>
    [Theory]
    [InlineData("(SELECT MAX(id) FROM bq.hidden-place.shop.items)", false)]
    [InlineData("(select max(id) from items)", false)]
    [InlineData("other.`hidden-place`.shop.items.id + 1", false)]
    [InlineData("hidden-place . shop . items.id", false)]
    [InlineData("`hidden-place.shop.items`.id", false)]
    [InlineData("[example.com:hidden-place.shop.items].id", false)]
    [InlineData("dw.hidden-place.shop.items.id", false)]
    [InlineData("ROUND(o.price * 1.5, 2) + [unit price]", true)]
    [InlineData("selected + o.[from]", true)]
    public void AnExportWithoutServerNamesHasNoFormulaThatNamesATable(string formula, bool kept)
    {
        var tracker = new LineageTracker(NullLogger.Instance)
        {
            NamespaceResolver = alias => alias switch { "bq" => "bigquery://p/d", "dw" => "mssql://s/Sales", _ => null }
        };
        tracker.Record("#stage", ["bq.shop.prices", "dw.dbo.Orders"], "SELECT", "id", ["id"], line: 1, transformationExpression: formula);
        Assert.Contains(Description(formula), OpenLineageExporter.BuildRunEvent(tracker, "run", "job"));

        tracker.NoSaveConnection = true;
        Assert.Contains(Description(kept ? formula : ""), OpenLineageExporter.BuildRunEvent(tracker, "run", "job"));

        static string Description(string text) => $"\"description\":{System.Text.Json.JsonSerializer.Serialize(text)}";
    }

    /// <summary>An imported BigQuery table has its project in front, and no alias of this script.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AnExportWithoutServerNamesHidesTheProjectOfAnImportedTable(bool restored, bool importedTwice)
    {
        const string json = """
            {"outputs":[{"namespace":"bigquery://hidden-place/shop","name":"hidden-place.shop.orders","facets":{"columnLineage":{"fields":{"id":{"inputFields":[
              {"namespace":"bigquery://hidden-place/shop","name":"hidden-place.shop.items","field":"id"},
              {"namespace":"mssql://s/Sales","name":"Sales.dbo.prices","field":"id"}]}}}}}]}
            """;
        var file = FileName("project.json");
        await File.WriteAllTextAsync(file, json.ReplaceLineEndings(""), CancellationToken.None);
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        await ev.Evaluate(Parse($"INSERT LINEAGE FOR TABLE #stage FROM '{file.Replace("'", "''")}';"));

        var entries = ev.LineageTracker.GetFullLineage().ToList();
        if (restored)
            entries = System.Text.Json.JsonSerializer.Deserialize<List<LineageEntry>>(System.Text.Json.JsonSerializer.Serialize(entries))!;
        var tracker = new LineageTracker(NullLogger.Instance);
        tracker.LoadState(entries);
        if (importedTwice)
        {
            var next = new LineageTracker(NullLogger.Instance);
            next.LoadState(OpenLineageImporter.Import(OpenLineageExporter.BuildRunEvent(tracker, "run", "job")));
            tracker = next;
        }
        Assert.Contains("\"hidden-place.shop.orders\"", OpenLineageExporter.BuildRunEvent(tracker, "run", "job"));

        tracker.NoSaveConnection = true;
        var export = OpenLineageExporter.BuildRunEvent(tracker, "run", "job");
        Assert.DoesNotContain("hidden-place", export);
        foreach (var table in new[] { "shop.orders", "shop.items", "Sales.dbo.prices" })
            Assert.Contains($"\"{table}\"", export);
    }

    /// <summary>The type alone does not say which connection is meant.</summary>
    [Fact]
    public async Task AnImportDoesNotGuessAConnectionWithoutADatabaseName()
    {
        const string json = """
            {"outputs":[{"namespace":"snowflake:///unknown","name":"shop.orders","facets":{"columnLineage":{"fields":{"id":{"inputFields":[]}}}}}]}
            """;
        var file = FileName("unknown.json");
        await File.WriteAllTextAsync(file, json, CancellationToken.None);
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        var source = new Moq.Mock<ETL_SQL.Data.IDataSource>();
        source.SetupGet(s => s.ConnectorType).Returns("SNOWFLAKE");
        source.SetupGet(s => s.Options).Returns(new Dictionary<string, string> { ["ACCOUNT"] = "a1" });
        ev.Connections["cloud"] = source.Object;
        await ev.Evaluate(Parse($"INSERT LINEAGE FOR TABLE #stage FROM '{file.Replace("'", "''")}';"));
        Assert.Contains(ev.LineageTracker.GetFullLineage(), e => e.TargetTable == "shop.orders");
    }

    /// <summary>An export without server names still finds the connection, if only one can be meant.</summary>
    [Theory]
    [InlineData("other", "db.public.orders")]
    [InlineData("clinic", "public.orders")]
    public async Task AnImportWithoutServerNamesFindsTheConnection(string otherDatabase, string expected)
    {
        await using var producer = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        producer.LineageEnabled = true;
        producer.NoSaveConnection = true;
        producer.Connections["source"] = new ETL_SQL.Connectors.Postgres.PostgresDataSource(producer, "Host=one.invalid;Database=clinic");
        producer.LineageTracker.Record("source.public.orders", ["#stage"], "INSERT", "id", ["id"], line: 1);
        var json = OpenLineageExporter.BuildRunEvent(producer.LineageTracker, "run", "job");
        Assert.DoesNotContain(".invalid", json);
        // Earlier versions wrote the database.
        Assert.Contains("etl-sql://alias/source", json);
        json = json.Replace("etl-sql://alias/source", "postgresql:///clinic");
        var file = FileName("lineage.json");
        await File.WriteAllTextAsync(file, json, CancellationToken.None);

        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        ev.Connections["db"] = new ETL_SQL.Connectors.Postgres.PostgresDataSource(ev, "Host=one.invalid;Database=clinic");
        ev.Connections["second"] = new ETL_SQL.Connectors.Postgres.PostgresDataSource(ev, $"Host=two.invalid;Database={otherDatabase}");
        await ev.Evaluate(Parse($"INSERT LINEAGE FOR TABLE #stage FROM '{file.Replace("'", "''")}';"));

        Assert.Contains(ev.LineageTracker.GetFullLineage(), e => e.TargetTable == expected && e.TargetColumn == "id");
    }

    /// <summary>One rule for the Markdown export, the OpenLineage export and the lineage store.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFormulaThatLeavesTheSessionShowsNoHiddenTableAndNoSecret(bool hidden)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var ev = services.GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        ev.NoSaveConnection = hidden;
        void Record(string column, string formula) => ev.LineageTracker.Record("#o", ["#s"], "SELECT INTO", column, [column],
            transformationKind: TransformationKind.FunctionCall, transformationExpression: formula);
        Record("a", "UPPER(server_x.sales.dbo.t.a)");
        Record("b", "LOWER(b)");
        Record("c", "CONCAT(c, 'password=hunter22')");
        var path = FileName("formula.md");
        await ev.Evaluate(Parse($"EXPORT LINEAGE FOR #o AS MARKDOWN TO '{path.Replace("'", "''")}';"));
        var markdown = await File.ReadAllTextAsync(path);
        Assert.Contains("| LOWER(b) |", markdown);
        var openLineage = OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job");
        var stored = string.Join("\n", ev.LineageTracker.GetLineageToStore().Select(e => e.TransformationExpression));
        foreach (var output in new[] { markdown, openLineage, stored })
        {
            Assert.Equal(!hidden, output.Contains("server_x"));
            Assert.Contains("LOWER(b)", output);
            Assert.Contains("CONCAT(c, ", output);
            Assert.DoesNotContain("hunter22", output);
        }
        // The session keeps what the script says.
        Assert.Contains(ev.LineageTracker.GetFullLineage(), e => e.TransformationExpression?.Contains("hunter22") == true);
    }

    /// <summary>Tags and descriptions follow the same rule as formulas, wherever lineage can be read.</summary>
    [Fact]
    public async Task ASecretInATagIsMaskedWhereverLineageIsRead()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var ev = services.GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        ev.LineageTracker.Record("#o", ["#s"], "SELECT INTO", "total", ["c"],
            metadata: new(StringComparer.OrdinalIgnoreCase)
            {
                ["d"] = "Uses password=hunter22",
                ["owner"] = "token=hunter22",
                ["password"] = "hunter22",
                ["steward"] = "finance",
                ["has_secret"] = "true"
            },
            derivedFromDescriptions: "Uses password=hunter22",
            transformationKind: TransformationKind.FunctionCall, transformationExpression: "CONCAT(c, 'password=hunter22')");

        var outputs = new Dictionary<string, string>();
        foreach (var format in new[] { "MARKDOWN", "OPENLINEAGE" })
        {
            var path = FileName(format);
            await ev.Evaluate(Parse($"EXPORT LINEAGE AS {format} TO '{path.Replace("'", "''")}';"));
            outputs[format] = await File.ReadAllTextAsync(path);
        }
        async Task Read(string name, string sql)
        {
            await ev.Evaluate(Parse(sql));
            outputs[name] = System.Text.Json.JsonSerializer.Serialize(ev.LastResult!.Rows.Select(row => ev.LastResult.ColumnNames.Select(c => row[c]?.ToString())));
        }
        await Read("eng.lineage", "SELECT * FROM eng.lineage;");
        await Read("eng.tags", "/* @api_token: hunter22 */\nSELECT * FROM eng.tags;");
        await Read("GET_TAG_VALUE", "SELECT GET_TAG_VALUE('#o', 'total', 'password') AS p, GET_TAG_VALUE('#o', 'total', 'd') AS d, GET_TAG_VALUE('#o', 'total', 'steward') AS s;");
        outputs["stored"] = System.Text.Json.JsonSerializer.Serialize(ev.LineageTracker.GetLineageToStore());

        Assert.All(outputs, output =>
        {
            Assert.True(output.Value.Contains("finance"), $"{output.Key} has no tags.");
            Assert.False(output.Value.Contains("hunter22"), $"{output.Key} shows a secret.");
        });
        Assert.Contains(outputs, output => output.Key == "eng.tags" && output.Value.Contains("api_token"));
        // The session keeps what the script says, and rules on tags read it.
        Assert.Equal("hunter22", ev.LineageTracker.GetColumnMetadata("#o", "total")["password"]);
    }

    [Fact]
    public async Task AuditDisplaysLogicalAndCapturedPhysicalNames()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var ev = services.GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        ev.NoSaveConnection = true;
        var logger = services.GetRequiredService<ILogger>();
        logger.SuppressConsole = true;
        var messages = new List<string>();
        logger.OnMessage += (msg, _, _) => messages.Add(msg);
        ev.LineageTracker.ConnectionResolver = _ => new LineageSourceDescriptor("MSSQL", "hidden.invalid", "warehouse", LineageName: "Sales");
        ev.LineageTracker.Record("db.dbo.orders", ["#local", "db.dbo.source"], "SELECT INTO");
        var path = FileName("audit.md");
        await ev.Evaluate(Parse($"EXPORT LINEAGE FOR db.dbo.orders AS MARKDOWN TO '{path.Replace("'", "''")}';"));
        var markdown = await File.ReadAllTextAsync(path, CancellationToken.None);
        const string target = "db.dbo.orders (Sales.dbo.orders)";
        Assert.StartsWith($"# Data Lineage Report: {target}", markdown);
        var console = string.Join("\n", messages);
        Assert.Contains($"Detailed Audit Log for {target}", console);
        foreach (var output in new[] { markdown, console })
        {
            var rows = output.Split("Detailed Audit Log").Last().Split('\n').Where(line => line.Contains("SELECT INTO"));
            var row = Assert.Single(rows);
            Assert.Contains(target, row);
            Assert.Contains("#local, db.dbo.source (Sales.dbo.source)", row);
            Assert.DoesNotContain("hidden.invalid", output);
        }
    }

    [Theory]
    [InlineData("MARKDOWN")]
    [InlineData("OPENLINEAGE")]
    public async Task AUrlConnectionNeverPutsItsAddressInLineage(string format)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var ev = services.GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        var logger = services.GetRequiredService<ILogger>();
        logger.SuppressConsole = true;
        var messages = new List<string>();
        logger.OnMessage += (msg, _, _) => messages.Add(msg);
        const string address = "https://user:pw@hooks.example.invalid/services/T000/B000/sEcReTpAtH?key=qUeRyKeY";
        foreach (var (alias, type) in new[] { ("hook", "WEBHOOK"), ("api", "API") })
        {
            var source = new Moq.Mock<ETL_SQL.Data.IDataSource>();
            source.SetupGet(s => s.Path).Returns(address);
            source.SetupGet(s => s.ConnectorType).Returns(type);
            ev.Connections[alias] = source.Object;
        }
        ev.LineageTracker.Record("hook", ["api.items"], "INSERT");
        var path = FileName("url." + format);

        await ev.Evaluate(Parse($"EXPORT LINEAGE FOR hook AS {format} TO '{path.Replace("'", "''")}';"));

        var entry = Assert.Single(ev.LineageTracker.GetFullLineage());
        var output = string.Join("\n", messages.Append(await File.ReadAllTextAsync(path, CancellationToken.None))
            .Append(entry.TargetTableDisplay).Append(entry.SourceTableDisplay(0)));

        // No syntax sets this target today, but the handler supports it.
        await new ETL_SQL.Engine.Handlers.LineageStatementHandler(logger).Execute(
            new LineageStatement(new TableReference("hook"), null, null) { IntoTable = "#lineage" }, ev);
        var captured = Assert.Single(ev.LastResult!.Rows)["source_physical_paths"]?.ToString();
        Assert.Equal("API", captured);
        output += captured;
        Assert.Contains("hook", output);
        foreach (var hidden in new[] { "sEcReTpAtH", "qUeRyKeY", "user:pw", "hooks.example" })
            Assert.DoesNotContain(hidden, output);
    }

    [Theory]
    [InlineData("first.invalid:warehouse.dbo.orders", "db.dbo.orders")]
    [InlineData("tcp:first.invalid,1433:warehouse.dbo.orders", "db.dbo.orders")]
    [InlineData("[::1]:5432:warehouse.public.orders", "db.dbo.orders")]
    [InlineData("warehouse.dbo.orders", "db.dbo.orders")]
    [InlineData(@"FLATFILE C:\data\orders.csv", @"FLATFILE C:\data\orders.csv")]
    public void SuppressingTheServerCoversRestoredLineage(string saved, string expected)
    {
        LineageEntry Saved() => new("db.dbo.orders", "INSERT")
        {
            TargetTablePhysical = saved,
            SourceTables = ["db.dbo.source"],
            SourceTablesPhysical = [saved],
        };

        // Suppression can be on before the restore, or turned on by the script after it.
        var before = new LineageTracker(NullLogger.Instance) { NoSaveConnection = true };
        before.LoadState([Saved()]);
        var after = new LineageTracker(NullLogger.Instance);
        after.LoadState([Saved()]);
        Assert.Equal(saved, Assert.Single(after.GetFullLineage()).TargetTablePhysical);
        after.NoSaveConnection = true;

        foreach (var tracker in new[] { before, after })
        {
            var entry = Assert.Single(tracker.GetFullLineage());
            Assert.Equal(expected, entry.TargetTablePhysical);
            Assert.Equal(expected.Replace("db.dbo.orders", "db.dbo.source"), Assert.Single(entry.SourceTablesPhysical));
        }
    }

    [Fact]
    public async Task ImportCapturesMappedNamespaceWithoutOpeningADatabase()
    {
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        ev.NoSaveConnection = true;
        var pg = new ETL_SQL.Connectors.Postgres.PostgresDataSource(ev, "Host=example.invalid;Database=clinic");
        ev.Connections["pg"] = pg;
        var producer = new LineageTracker(NullLogger.Instance);
        producer.Record("wh.public.orders", ["wh.public.items"], "SELECT INTO", "id", ["id"]);
        var content = OpenLineageExporter.BuildRunEvent(producer, "capture", "load", connectionNamespaces:
            new Dictionary<string, string> { ["wh"] = OpenLineageExporter.ResolveConnectionNamespace("pg", pg) });
        var path = FileName("lineage.json");
        await File.WriteAllTextAsync(path, content, CancellationToken.None);
        await ev.Evaluate(Parse($"IMPORT LINEAGE FOR pg.public.orders AS OPENLINEAGE FROM '{path.Replace("'", "''")}';"));
        var entry = Assert.Single(ev.LineageTracker.GetLineage("pg.public.orders"), e => e.Operation == "IMPORTED");
        Assert.Equal("pg.public.orders", entry.TargetTablePhysical);
        Assert.Equal("pg.public.items", Assert.Single(entry.SourceTablesPhysical));
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Connector", "POSTGRES")]
    public async Task QualifiedWritesAndUpdatesRetainThePostgresTable()
    {
        await using var postgres = new Testcontainers.PostgreSql.PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var ev = services.GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        ev.NoSaveConnection = true;
        ev.Connections["pg"] = new ETL_SQL.Connectors.Postgres.PostgresDataSource(ev, postgres.GetConnectionString());
        var csv = FileName("rows.csv");
        await File.WriteAllTextAsync(csv, "id\n2\n", CancellationToken.None);
        await ev.Evaluate(Parse($"""
            CREATE TABLE pg.public.orders (id INT);
            BEGIN TRANSACTION;
            SELECT 1 AS id INTO #stage;
            SELECT id INTO pg.public.orders FROM #stage;
            INSERT INTO pg.public.orders (id) VALUES (3);
            BULK INSERT pg.public.orders FROM '{csv.Replace("'", "''")}' WITH (FIRSTROW = 2);
            UPDATE pg.public.orders SET id = 4 WHERE id = 3;
            ROLLBACK;
            """));
        var entries = ev.LineageTracker.GetFullLineage().ToList();
        Assert.DoesNotContain(entries, e => e.TargetTable == "pg");
        foreach (var operation in new[] { "SELECT INTO", "INSERT", "BULK INSERT", "UPDATE" })
        {
            var writes = entries.Where(e => e.Operation == operation && e.TargetTable == "pg.public.orders").ToList();
            Assert.NotEmpty(writes);
            Assert.All(writes, e => Assert.Equal("pg.public.orders", e.TargetTablePhysical));
        }
    }


    [Fact]
    public async Task StandaloneSelectUsesTheFileBoundAtExecution()
    {
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        var first = FileName("first.csv");
        var second = FileName("second.csv");
        await File.WriteAllTextAsync(first, "id\n1\n", CancellationToken.None);
        await File.WriteAllTextAsync(second, "id\n2\n", CancellationToken.None);
        await ev.Evaluate(Parse($"""
            CREATE CONNECTION feed AS FLATFILE(PATH='{first.Replace("'", "''")}', HEADER=TRUE);
            SELECT id AS before_change FROM feed.FILE;
            DROP CONNECTION feed;
            CREATE CONNECTION feed AS FLATFILE(PATH='{second.Replace("'", "''")}', HEADER=TRUE);
            SELECT id AS after_change FROM feed.FILE;
            SELECT id INTO #stage FROM feed.FILE;
            """));
        var entries = ev.LineageTracker.GetFullLineage().ToList();
        var json = OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job");
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var files = document.RootElement.GetProperty("inputs").EnumerateArray().Select(input => input.GetProperty("name").GetString()).ToList();
        Assert.Contains(first, files);
        Assert.Contains(second, files);
        Assert.Contains("first.csv", Assert.Single(entries, e => e.TargetColumn == "before_change").SourceTableDisplay(0));
        Assert.Contains("second.csv", Assert.Single(entries, e => e.TargetColumn == "after_change").SourceTableDisplay(0));
        Assert.All(entries.Where(e => e.TargetTable == "#stage"), entry => Assert.Null(entry.TargetTablePhysical));
    }

    [Fact]
    public async Task SelectIntoKeepsQualifiedTargetAndSource()
    {
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        var source = FileName("input.csv");
        var target = FileName("output.csv");
        await File.WriteAllTextAsync(source, "id\n1\n", CancellationToken.None);
        await ev.Evaluate(Parse($"""
            CREATE CONNECTION feed AS FLATFILE(PATH='{source.Replace("'", "''")}', HEADER=TRUE);
            CREATE CONNECTION dest AS FLATFILE(PATH='{target.Replace("'", "''")}', HEADER=TRUE);
            SELECT f.id AS id INTO dest.FILE FROM feed.FILE f;
            """));
        var hop = Assert.Single(ev.LineageTracker.GetFullLineage(), e => e.Operation == "SELECT INTO");
        Assert.Equal("dest.FILE", hop.TargetTable);
        Assert.Contains("output.csv", hop.TargetTablePhysical);
        Assert.Equal("feed.FILE", Assert.Single(hop.SourceTables));
        Assert.Contains("input.csv", hop.SourceTableDisplay(0));
    }

    [Fact]
    public async Task SqliteRestoreKeepsCapturedLocationsWhenAnAliasIsReused()
    {
        using var store = new SqliteSessionMetadataStore("capture", root.FullName, "lineage-test");
        await store.InitializeAsync();
        var original = new LineageTracker(NullLogger.Instance)
        {
            ConnectionResolver = name => new LineageSourceDescriptor("MSSQL", "first", "warehouse")
        };
        original.Record("db.dbo.orders", ["#local", "db.dbo.source"], "SELECT INTO");
        await store.SaveLineageAsync(original.GetFullLineage());
        var restored = new LineageTracker(NullLogger.Instance)
        {
            ConnectionResolver = name => new LineageSourceDescriptor("MSSQL", "second", "other")
        };
        restored.LoadState(await store.LoadLineageAsync());
        var entry = Assert.Single(restored.GetFullLineage());
        var json = OpenLineageExporter.BuildRunEvent(restored, "run", "job", connectionNamespaces:
            new Dictionary<string, string> { ["db"] = "mssql://second/other" });
        Assert.DoesNotContain("second", json);
        Assert.Contains("first:warehouse.dbo.orders", json);
        Assert.Equal("first:warehouse.dbo.orders", entry.TargetTablePhysical);
        Assert.Null(entry.SourceTablesPhysical[0]);
        Assert.Equal("first:warehouse.dbo.source", entry.SourceTablesPhysical[1]);
    }
}
