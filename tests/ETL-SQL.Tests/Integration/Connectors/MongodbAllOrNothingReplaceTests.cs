using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using ETL_SQL.Connectors.Mongodb;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors;

/// <summary>GitHub #260: a replaced MongoDB collection keeps its documents until the new collection takes its name.</summary>
[Trait("Category", "Integration")]
[Trait("Connector", "MONGODB")]
public sealed class MongodbAllOrNothingReplaceTests(MongodbAllOrNothingReplaceTests.Server server) : IClassFixture<MongodbAllOrNothingReplaceTests.Server>
{
    private const string Kept = "7:keep,8:keep";

    public sealed class Server : ICommitTarget, IAsyncLifetime
    {
        private readonly IContainer _container = new ContainerBuilder("mongo:6.0").WithPortBinding(27017, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(27017)).Build();
        public int Port => _container.GetMappedPublicPort(27017);
        public IMongoDatabase Database { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            await _container.StartAsync();
            Database = new MongoClient($"mongodb://127.0.0.1:{Port}").GetDatabase("test_db");
        }

        public async Task DisposeAsync() => await _container.DisposeAsync();

        /// <summary>The rename is what publishes the new documents.</summary>
        public bool IsCommit(byte[] data, int count) =>
            Encoding.Latin1.GetString(data, 0, count).Contains("renameCollection", StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASourceOrAWriteThatFails_LeavesThePreviousDocuments()
    {
        foreach (var source in new[] { new ScriptedSource(0, fail: true), new ScriptedSource(3, fail: true) })
        {
            await Seed();
            Assert.NotNull(await Run("SELECT a, b INTO db.d FROM scripted;", source));
            await AssertDocuments(Kept);
        }

        await Seed();
        var twice = new DataTable();
        twice.SetColumns(["_id", "a", "b"]);
        twice.Rows.Add(new Row(twice.Schema, ["same", "1", "new"]));
        twice.Rows.Add(new Row(twice.Schema, ["same", "2", "new"])); // the server refuses the second _id
        await using var db = Source("d");
        await Assert.ThrowsAsync<ExecutionException>(() => db.WriteBatches(new[] { twice }.ToAsyncEnumerable(), append: false));
        await AssertDocuments(Kept);
    }

    /// <summary>The server does not report a rejected document to a client that asked for no acknowledgement.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // KEY_COLUMNS writes with another command
    public async Task WithoutAcknowledgedWrites_ARejectedDocumentStillStopsTheReplacement(bool keyed)
    {
        await Seed();
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DATABASE"] = "test_db" };
        if (keyed) options["KEY_COLUMNS"] = "a";
        await using var db = new MongodbDataSource(SystemExecutionContext.Instance, $"mongodb://127.0.0.1:{server.Port}/?w=0", "test_db", "d", options);
        DataTable Same(string a)
        {
            var table = new DataTable();
            table.SetColumns(["_id", "a", "b"]);
            table.Rows.Add(new Row(table.Schema, ["same", a, "new"]));
            return table;
        }

        await Assert.ThrowsAsync<ExecutionException>(() => db.WriteBatches(new[] { Same("1"), Same("2") }.ToAsyncEnumerable(), append: false));
        await AssertDocuments(Kept);

        await db.WriteBatches(new[] { Same("1") }.ToAsyncEnumerable(), append: false);
        await AssertDocuments("1:new");
    }

    [Fact]
    public async Task ACancelledWrite_LeavesThePreviousDocuments_AndReadersKeepSeeingThem()
    {
        await Seed();
        await using var db = Source("d");
        using var cts = new CancellationTokenSource();
        var seen = "";
        async IAsyncEnumerable<DataTable> CancelAfterOne()
        {
            yield return ScriptedSource.Batch("1", "new");
            seen = await Documents();
            await cts.CancelAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.WriteBatches(CancelAfterOne(), append: false, cts.Token));
        Assert.Equal(Kept, seen);
        await AssertDocuments(Kept);
    }

    [Fact]
    public async Task AReplacement_CanReadItsOwnCollection_AndCanBeEmptyOrNew()
    {
        await Seed();
        Assert.Null(await Run("SELECT a, 'new' AS b INTO db.d FROM db.d;"));
        await AssertDocuments("7:new,8:new");
        Assert.Null(await Run("SELECT a, b, 'more' AS extra INTO db.d FROM db.d;")); // a field the old documents do not have
        Assert.Equal(2, await server.Database.GetCollection<BsonDocument>("d").CountDocumentsAsync(new BsonDocument("extra", "more")));
        Assert.Null(await Run("INSERT INTO db.d SELECT CONCAT('1', a) AS a, b FROM db.d;")); // _id is generated, not null
        await AssertDocuments("17:new,18:new,7:new,8:new");
        Assert.Null(await Run("SELECT a, b INTO db.d FROM db.d WHERE a = 'none';"));
        await AssertDocuments("");

        await server.Database.DropCollectionAsync("d");
        await using var db = Source("d");
        await db.WriteBatches(new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), append: false);
        await AssertDocuments("1:new");
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task AView_IsRefusedUnchanged()
    {
        await Seed();
        await server.Database.DropCollectionAsync("v");
        await server.Database.CreateViewAsync("v", "d", new EmptyPipelineDefinition<BsonDocument>());
        await using var db = Source("v");
        await Assert.ThrowsAsync<ExecutionException>(() =>
            db.WriteBatches(new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), append: false));
        Assert.Equal(Kept, await Documents("v"));
        await server.Database.DropCollectionAsync("v");
        await AssertDocuments(Kept);
    }

    [Theory]
    [InlineData(true, "1:new")]
    [InlineData(false, Kept)]
    public async Task AConnectionLostDuringTheRename_ReportsAnUnknownOutcome_AndIsNotRetried(bool serverGetsIt, string expected)
    {
        await Seed();
        await using var proxy = new CommitCuttingProxy(server, forwardCommit: serverGetsIt);
        await using var db = Source("d", port: proxy.Port);
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            db.WriteBatches(new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), append: false));
        Assert.Contains("unknown", error.Message);
        Assert.Equal(TransientFailureKind.None, error.TransientKind);
        Assert.Equal(1, proxy.Commits);
        await AssertDocuments(expected);
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task ARewrite_NeverUndoesAnotherSessionsChange()
    {
        await using var db = Source(null);
        var d = server.Database.GetCollection<BsonDocument>("d");
        await RewriteTest.KeepsTheOtherSessionsChangeAsync("db.d", () => db, Seed, () => Documents(), "insert", "update", "delete", async change =>
        {
            if (change == "insert") await d.InsertOneAsync(new BsonDocument { ["a"] = "9", ["b"] = "other" });
            else if (change == "update") await d.UpdateOneAsync(new BsonDocument("a", "8"), new BsonDocument("$set", new BsonDocument("b", "other")));
            else await d.DeleteOneAsync(new BsonDocument("a", "8"));
        });
    }

    private MongodbDataSource Source(string? table, Evaluator? ev = null, int? port = null) =>
        new(ev ?? (IExecutionContext)SystemExecutionContext.Instance, $"mongodb://127.0.0.1:{port ?? server.Port}", "test_db", table,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DATABASE"] = "test_db" });

    private Task<Exception?> Run(string sql, ScriptedSource? source = null)
    {
        var ev = ReplaceTestRun.Evaluator(source);
        ev.Connections["db"] = Source(null, ev);
        return ReplaceTestRun.RunAsync(ev, sql);
    }

    private async Task Seed()
    {
        await server.Database.DropCollectionAsync("d");
        await server.Database.GetCollection<BsonDocument>("d").InsertManyAsync(
            [new BsonDocument { ["a"] = "7", ["b"] = "keep" }, new BsonDocument { ["a"] = "8", ["b"] = "keep" }]);
    }

    /// <summary>Checks the documents, and that no temporary collection is left behind.</summary>
    private async Task AssertDocuments(string expected)
    {
        Assert.Equal(expected, await Documents());
        var names = await (await server.Database.ListCollectionNamesAsync()).ToListAsync();
        Assert.Equal(["d"], names.Where(n => n != "system.views")); // the server keeps that one once a view existed
    }

    private async Task<string> Documents(string collection = "d")
    {
        var all = await server.Database.GetCollection<BsonDocument>(collection).Find(new BsonDocument()).ToListAsync();
        return string.Join(",", all.Select(d => $"{d["a"]}:{d["b"]}").Order());
    }
}
