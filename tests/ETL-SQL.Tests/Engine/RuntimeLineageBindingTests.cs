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
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenLineageNamespacesFollowEachBinding(bool suppressServer)
    {
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        ev.LineageEnabled = true;
        ev.NoSaveConnection = suppressServer;
        foreach (var i in new[] { 1, 2 })
        {
            ev.Connections["db"] = new ETL_SQL.Connectors.Postgres.PostgresDataSource(ev,
                $"Host=host{i}.invalid;Database=clinic{i}", options: new() { ["PORT"] = "5433" });
            ev.LineageTracker.Record("db.public.orders", ["db.public.items"], "SELECT INTO", "id", ["id"], line: i);
        }

        var json = OpenLineageExporter.BuildRunEvent(ev.LineageTracker, "run", "job", connectionNamespaces:
            new Dictionary<string, string> { ["db"] = "postgresql://later.invalid:5432/other" });
        Assert.DoesNotContain("later.invalid", json);
        if (suppressServer) Assert.DoesNotContain(".invalid", json);
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var data = document.RootElement;
        Assert.Equal(2, data.GetProperty("inputs").GetArrayLength());
        Assert.Equal(2, data.GetProperty("outputs").GetArrayLength());
        foreach (var i in new[] { 1, 2 })
        {
            var expected = suppressServer ? $"postgresql:///clinic{i}" : $"postgresql://host{i}.invalid:5433/clinic{i}";
            var output = Assert.Single(data.GetProperty("outputs").EnumerateArray(), o => o.GetProperty("namespace").GetString() == expected);
            var fields = output.GetProperty("facets").GetProperty("columnLineage").GetProperty("fields");
            Assert.Equal(expected, fields.GetProperty("id").GetProperty("inputFields")[0].GetProperty("namespace").GetString());
        }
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
        ev.LineageTracker.ConnectionResolver = _ => new LineageSourceDescriptor("MSSQL", "hidden.invalid", "warehouse");
        ev.LineageTracker.Record("db.dbo.orders", ["#local", "db.dbo.source"], "SELECT INTO");
        var path = FileName("audit.md");
        await ev.Evaluate(Parse($"EXPORT LINEAGE FOR db.dbo.orders AS MARKDOWN TO '{path.Replace("'", "''")}';"));
        var markdown = await File.ReadAllTextAsync(path, CancellationToken.None);
        const string target = "db.dbo.orders (warehouse.dbo.orders)";
        Assert.StartsWith($"# Data Lineage Report: {target}", markdown);
        var console = string.Join("\n", messages);
        Assert.Contains($"Detailed Audit Log for {target}", console);
        foreach (var output in new[] { markdown, console })
        {
            var rows = output.Split("Detailed Audit Log").Last().Split('\n').Where(line => line.Contains("SELECT INTO"));
            var row = Assert.Single(rows);
            Assert.Contains(target, row);
            Assert.Contains("#local, db.dbo.source (warehouse.dbo.source)", row);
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
    [InlineData("first.invalid:warehouse.dbo.orders", "warehouse.dbo.orders")]
    [InlineData("tcp:first.invalid,1433:warehouse.dbo.orders", "warehouse.dbo.orders")]
    [InlineData("[::1]:5432:warehouse.public.orders", "warehouse.public.orders")]
    [InlineData("warehouse.dbo.orders", "warehouse.dbo.orders")]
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
            Assert.Equal(expected, Assert.Single(entry.SourceTablesPhysical));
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
        Assert.Equal("clinic.public.orders", entry.TargetTablePhysical);
        Assert.Equal("clinic.public.items", Assert.Single(entry.SourceTablesPhysical));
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
            Assert.All(writes, e => Assert.Equal("postgres.public.orders", e.TargetTablePhysical));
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
