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
public sealed class MongodbAllOrNothingReplaceTests(MongodbAllOrNothingReplaceTests.Server server) : ConnectorContractTests(server), IClassFixture<MongodbAllOrNothingReplaceTests.Server>
{
    public class Server : ICommitTarget, IContractFixture, IAsyncLifetime
    {
        public string Connector => "MONGODB";
        public string Table => "d";
        private IMongoCollection<BsonDocument> Documents => Database.GetCollection<BsonDocument>("d");
        public IDataSource Connect(IExecutionContext context, int? port = null) =>
            IContractFixture.Create("MONGODB", context, $"mongodb://127.0.0.1:{port ?? Port}/?directConnection=true", new(StringComparer.OrdinalIgnoreCase) { ["DATABASE"] = "test_db" });

        public async Task SeedAsync()
        {
            await Database.DropCollectionAsync("d");
            await Documents.InsertManyAsync([new BsonDocument { ["a"] = "7", ["b"] = "keep" }, new BsonDocument { ["a"] = "8", ["b"] = "keep" }]);
        }

        public Task CreateTypeTableAsync(string storedAs) => Database.DropCollectionAsync("d");

        public async Task<string> RowsAsync() =>
            string.Join(",", (await Documents.Find(new BsonDocument()).ToListAsync()).Select(d => $"{d["a"]}:{d["b"]}").Order());

        public Task OtherSessionAsync(string change) => change switch
        {
            "insert" => Documents.InsertOneAsync(new BsonDocument { ["a"] = "9", ["b"] = "other" }),
            "update" => Documents.UpdateOneAsync(new BsonDocument("a", "8"), new BsonDocument("$set", new BsonDocument("b", "other"))),
            _ => Documents.DeleteOneAsync(new BsonDocument("a", "8"))
        };

        /// <summary>Only _id is unique, and these rows do not set it. ASourceOrAWriteThatFails covers a refused document.</summary>
        public bool RefusesDuplicates => false;

        private readonly IContainer _container;
        private readonly bool _replicaSet;

        public Server() : this(replicaSet: false) { }

        protected Server(bool replicaSet)
        {
            _replicaSet = replicaSet;
            var container = new ContainerBuilder("mongo:6.0").WithPortBinding(27017, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(27017));
            _container = (replicaSet ? // An interrupted transaction stays open this long. The default is a minute.
                container.WithCommand("--replSet", "rs0", "--bind_ip_all", "--setParameter", "transactionLifetimeLimitSeconds=5") : container).Build();
        }

        public int Port => _container.GetMappedPublicPort(27017);
        public IMongoDatabase Database { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            await _container.StartAsync();
            Database = new MongoClient($"mongodb://127.0.0.1:{Port}/?directConnection=true").GetDatabase("test_db");
            if (!_replicaSet) return;
            var started = await _container.ExecAsync(["mongosh", "--quiet", "--eval",
                "rs.initiate({ _id: 'rs0', members: [{ _id: 0, host: '127.0.0.1:27017' }] }); while (!db.hello().isWritablePrimary) sleep(50);"]);
            Assert.True(started.ExitCode == 0, started.Stderr);
        }

        public async Task DisposeAsync() => await _container.DisposeAsync();

        /// <summary>The rename is what publishes a new collection.</summary>
        public bool IsCommit(byte[] data, int count) =>
            Encoding.Latin1.GetString(data, 0, count) is var text && (text.Contains("renameCollection", StringComparison.Ordinal) || text.Contains("commitTransaction", StringComparison.Ordinal));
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

    /// <summary>GitHub #341: every document is written back from its row, whose columns come from the first document.</summary>
    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task ARewriteThatWouldLoseData_IsRefused()
    {
        var d = server.Database.GetCollection<BsonDocument>("d");
        foreach (var (field, value, parse) in new (string, BsonValue, string)[]
        {
            ("rare", "only in a later document", "OFF"),
            ("b", new BsonDocument("n", 1), "OFF"), // would become text
            ("b", new BsonArray { 1 }, "OFF"),
            ("b", new BsonDocument("big", 5L), "ON"), // read as JSON text, which does not keep the integer's size
            ("b", "{\"text\": \"that looks like a document\"}", "ON")
        })
        {
            foreach (var statement in new[]
            {
                "UPDATE db.d SET b = 'new' WHERE a = '8';",
                "DELETE FROM db.d WHERE a = '8';",
                "MERGE INTO db.d AS t USING scripted AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';"
            })
            {
                await Seed();
                await d.InsertOneAsync(new BsonDocument { ["a"] = "9", [field] = value });
                var before = string.Join("\n", await d.Find(new BsonDocument()).ToListAsync());
                var error = $"{await Run(statement, new ScriptedSource(0, fail: false, lastValue: "x", lastKey: "8"), parse)}";
                Assert.True(error.Contains("REWRITE_LOSES_DATA") && error.Contains($"'{field}'"), $"{value.BsonType}, {statement}: {error}");
                Assert.Equal(before, string.Join("\n", await d.Find(new BsonDocument()).ToListAsync()));
            }
        }
        Assert.Equal(["d"], (await (await server.Database.ListCollectionNamesAsync()).ToListAsync()).Where(n => n != "system.views"));
    }

    [Fact]
    public async Task ARewrite_KeepsEveryValueType_TheIndexesAndTheValidationRules()
    {
        await server.Database.DropCollectionAsync("d");
        await server.Database.CreateCollectionAsync("d", new CreateCollectionOptions<BsonDocument> { Validator = new BsonDocument("a", new BsonDocument("$exists", true)) });
        var d = server.Database.GetCollection<BsonDocument>("d");
        await d.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument("a", 1), new CreateIndexOptions { Unique = true, Name = "one_a" }));
        BsonDocument Document(string a) => new()
        {
            ["a"] = a,
            ["b"] = "keep",
            ["i"] = 5,
            ["l"] = 5L,
            ["f"] = 1.5,
            ["m"] = new BsonDecimal128(1.10m),
            ["t"] = true,
            ["none"] = BsonNull.Value,
            ["when"] = new BsonDateTime(1_766_500_000_123),
            ["ref"] = ObjectId.GenerateNewId(),
            ["bytes"] = new BsonBinaryData([1, 2]),
            ["nested"] = new BsonDocument { ["n"] = 1, ["day"] = new BsonDateTime(1_766_500_000_123) },
            ["list"] = new BsonArray { 1, "x" },
            ["rx"] = new BsonRegularExpression("x", "i"),
            ["ts"] = new BsonTimestamp(1, 2),
            ["js"] = new BsonJavaScript("x")
        };
        await d.InsertManyAsync([Document("7"), Document("8")]);
        var before = await d.Find(new BsonDocument("a", "7")).SingleAsync();

        Assert.Null(await Run("UPDATE db.d SET b = 'new' WHERE a = '8';", null, "ON"));

        Assert.Equal(before.ToBson(), (await d.Find(new BsonDocument("a", "7")).SingleAsync()).ToBson());
        Assert.Equal("new", (await d.Find(new BsonDocument("a", "8")).SingleAsync())["b"]);
        var indexes = await (await d.Indexes.ListAsync()).ToListAsync();
        Assert.True(indexes.Single(i => i["name"] == "one_a")["unique"].ToBoolean());
        await Assert.ThrowsAnyAsync<MongoException>(() => d.InsertOneAsync(new BsonDocument("b", "no a"))); // the validation rule
    }

    private MongodbDataSource Source(string? table, Evaluator? ev = null, int? port = null, string parseJsonStrings = "OFF") =>
        new(ev ?? (IExecutionContext)SystemExecutionContext.Instance, $"mongodb://127.0.0.1:{port ?? server.Port}", "test_db", table,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DATABASE"] = "test_db", ["PARSE_JSON_STRINGS"] = parseJsonStrings });

    private Task<Exception?> Run(string sql, ScriptedSource? source = null, string parseJsonStrings = "OFF")
    {
        var ev = ReplaceTestRun.Evaluator(source);
        ev.Connections["db"] = Source(null, ev, parseJsonStrings: parseJsonStrings);
        return ReplaceTestRun.RunAsync(ev, sql);
    }

    private Task Seed() => server.SeedAsync();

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
