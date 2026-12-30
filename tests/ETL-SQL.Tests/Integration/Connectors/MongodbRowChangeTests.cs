using ETL_SQL.Connectors.Mongodb;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using MongoDB.Bson;
using MongoDB.Driver;

namespace ETL_SQL.Tests.Integration.Connectors;

/// <summary>GitHub #342: a replica set has transactions, so UPDATE, DELETE and MERGE change only the matching documents there.</summary>
[Trait("Category", "Integration")]
[Trait("Connector", "MONGODB")]
public sealed class MongodbRowChangeTests(MongodbRowChangeTests.ReplicaSet server) : ConnectorContractTests(server), IClassFixture<MongodbRowChangeTests.ReplicaSet>
{
    public sealed class ReplicaSet() : MongodbAllOrNothingReplaceTests.Server(replicaSet: true);

    private const string Kept7And8 = "7:keep,8:keep";
    private IMongoCollection<BsonDocument> D => server.Database.GetCollection<BsonDocument>("d");

    private static readonly BsonDocument Rich = new()
    {
        ["i"] = 5,
        ["l"] = 5L,
        ["f"] = 1.5,
        ["m"] = new BsonDecimal128(1.10m),
        ["none"] = BsonNull.Value,
        ["when"] = new BsonDateTime(1_766_500_000_123),
        ["bytes"] = new BsonBinaryData([1, 2]),
        ["nested"] = new BsonDocument { ["big"] = 5L, ["b"] = "inner", ["day"] = new BsonDateTime(1) },
        ["list"] = new BsonArray { 1, new BsonDocument("x", 1L) },
        ["rx"] = new BsonRegularExpression("x", "i"),
        ["ts"] = new BsonTimestamp(1, 2),
        ["text"] = "{\"looks\": \"like a document\"}",
        ["nested.b"] = "a name with a dot"
    };

    /// <summary>All of this was refused, because every document was written back from its row.</summary>
    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("OFF")]
    [InlineData("ON")]
    public async Task WhatAStatementDoesNotName_StaysAsItIs(string parseJsonStrings)
    {
        foreach (var statement in new[]
        {
            "UPDATE db.d SET b = 'new' WHERE a = '8';",
            "UPDATE db.d SET B = 'new' WHERE A = '8';",
            "MERGE INTO db.d AS t USING scripted AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';"
        })
        {
            await server.SeedAsync();
            await D.InsertOneAsync(new BsonDocument { ["a"] = "9", ["b"] = "keep" }.AddRange(Rich));
            await D.UpdateOneAsync(new BsonDocument("a", "8"), new BsonDocument("$set", new BsonDocument("nested", Rich["nested"])));
            var before = await D.Find(new BsonDocument()).ToListAsync();

            Assert.Null(await Run(statement, "8", ("PARSE_JSON_STRINGS", parseJsonStrings)));

            before.Single(d => d["a"] == "8")["b"] = "new";
            Assert.Equal(before.Select(d => Convert.ToHexString(d.ToBson())), (await D.Find(new BsonDocument()).ToListAsync()).Select(d => Convert.ToHexString(d.ToBson())));
        }
    }

    [Fact]
    public async Task AFieldWithADotInItsName_IsNotTakenForAPath()
    {
        await server.SeedAsync();
        await D.InsertOneAsync(new BsonDocument { ["a"] = "9", ["b"] = "keep" }.AddRange(Rich));
        Assert.Null(await Run("UPDATE db.d SET [nested.b] = 'new' WHERE a = '9';"));
        var changed = await D.Find(new BsonDocument("a", "9")).SingleAsync();
        Assert.Equal("inner", changed["nested"]["b"]);
        Assert.Equal("new", changed["nested.b"]);
    }

    /// <summary>The condition, and the guard for quarantined rows, must see every field, not only those of the first document.</summary>
    [Theory]
    [InlineData("DELETE FROM db.d WHERE rare IS NULL;", "8:keep", null)]
    [InlineData("UPDATE db.d SET b = 'new' WHERE rare = 'x';", "7:keep,8:new", null)]
    [InlineData("DELETE FROM db.d;", Kept7And8, "Cannot delete 'quarantined'")]
    public async Task AStatementSeesFieldsThatTheFirstDocumentLacks(string statement, string expected, string? refusal)
    {
        await server.SeedAsync();
        await D.UpdateOneAsync(new BsonDocument("a", "8"), new BsonDocument("$set", new BsonDocument { ["rare"] = "x", ["__dq_status"] = "quarantined" }));
        var error = await Run(statement);
        if (refusal == null) Assert.Null(error);
        else Assert.Contains(refusal, $"{error}");
        Assert.Equal(expected, await server.RowsAsync());
    }

    [Fact]
    public async Task ManyChanges_AreAllMade_OrNone()
    {
        await server.Database.DropCollectionAsync("d");
        await D.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument("b", 1), new CreateIndexOptions<BsonDocument> { Unique = true, PartialFilterExpression = new BsonDocument("b", "taken") }));
        await D.InsertManyAsync(Enumerable.Range(1, 2500).Select(i => new BsonDocument { ["_id"] = i, ["a"] = $"{i}", ["b"] = "keep" }));

        // The server refuses the second 'taken', after two requests that it accepted.
        Assert.NotNull(await Run("UPDATE db.d SET b = CASE WHEN a IN ('2400', '2401') THEN 'taken' ELSE 'new' END;"));
        Assert.Equal(2500, await D.CountDocumentsAsync(new BsonDocument("b", "keep")));

        Assert.Null(await Run("UPDATE db.d SET b = 'new' WHERE a <> '1';"));
        Assert.Equal(2499, await D.CountDocumentsAsync(new BsonDocument("b", "new")));
        Assert.Null(await Run("DELETE FROM db.d WHERE b = 'new';"));
        Assert.Equal("1:keep", await server.RowsAsync());
    }

    /// <summary>The other session writes after the transaction has read, so only the server can notice it.</summary>
    [Fact]
    public async Task AChangeDuringTheTransaction_IsNoticed()
    {
        await server.SeedAsync();
        await using var db = Source(null, "d");
        var read = await db.ReadForChangeAsync(await db.GetColumnsForChangeAsync(CancellationToken.None), 10, CancellationToken.None).ToListAsync();
        var keys = read.Single().Keys;
        var set = new Dictionary<string, object?> { ["b"] = "new" };
        async IAsyncEnumerable<RowChange> Changes()
        {
            for (var i = 0; i < 1000; i++) yield return new RowChange(RowChangeKind.Insert, null, new Dictionary<string, object?> { ["a"] = "x", ["b"] = "x" });
            yield return new RowChange(RowChangeKind.Update, keys[0], set); // the first request is sent now, and the snapshot is taken
            await server.OtherSessionAsync("update");
            yield return new RowChange(RowChangeKind.Delete, keys[1], new Dictionary<string, object?>());
        }
        await Assert.ThrowsAsync<DestinationChangedException>(() => db.ApplyAsync(Changes(), CancellationToken.None));
        Assert.Equal("7:keep,8:other", await server.RowsAsync());
    }

    [Fact]
    public async Task IdsOfAnyType_AreFoundAgain_AndAnIdCannotChange()
    {
        await server.Database.DropCollectionAsync("d");
        BsonValue[] ids = [1, 2L, 2.5, "text", ObjectId.GenerateNewId(), new BsonDocument { ["x"] = 1, ["y"] = "z" }, new BsonDateTime(5), new BsonBinaryData(Guid.NewGuid(), GuidRepresentation.Standard), true, BsonNull.Value];
        await D.InsertManyAsync(ids.Select(id => new BsonDocument { ["_id"] = id, ["a"] = "1", ["b"] = "keep" }));
        Assert.Null(await Run("UPDATE db.d SET b = 'new';"));
        Assert.Equal(ids.Length, await D.CountDocumentsAsync(new BsonDocument("b", "new")));
        Assert.NotNull(await Run("UPDATE db.d SET _id = 'other' WHERE _id = 'text';"));
        Assert.Equal(1, await D.CountDocumentsAsync(new BsonDocument("_id", "text")));
        Assert.Null(await Run("DELETE FROM db.d;"));
        Assert.Equal("", await server.RowsAsync());
    }

    /// <summary>A transaction cannot write to a capped collection, so that one is rewritten as before.</summary>
    [Fact]
    public async Task ACappedCollection_IsRewritten_AndAViewIsRefused()
    {
        await server.Database.DropCollectionAsync("d");
        await server.Database.CreateCollectionAsync("d", new CreateCollectionOptions { Capped = true, MaxSize = 100_000 });
        await D.InsertManyAsync([new BsonDocument { ["a"] = "7", ["b"] = "keep" }, new BsonDocument { ["a"] = "8", ["b"] = "keep" }]);
        Assert.Null(await Run("UPDATE db.d SET b = 'new' WHERE a = '8';"));
        Assert.Equal("7:keep,8:new", await server.RowsAsync());

        await server.Database.CreateViewAsync("v", "d", new EmptyPipelineDefinition<BsonDocument>());
        Assert.NotNull(await Run("DELETE FROM db.v WHERE a = '8';"));
        Assert.Equal("7:keep,8:new", await server.RowsAsync());
        await server.Database.DropCollectionAsync("v");
    }

    /// <summary>With w=0 the driver does not read the answers, unless the transaction asks for them.</summary>
    /// <summary>#636: a DATETIME was moved from the time zone of this computer to UTC, so it came back as another time.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task ADateTime_KeepsItsClockTime_WhateverItsKind()
    {
        foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Local, DateTimeKind.Utc })
        {
            await server.SeedAsync();
            await using var ev = Evaluator();
            var table = new DataTable();
            table.SetColumns(["a", "at"]);
            table.Rows.Add(new Row(table.Schema, ["x", new DateTime(2026, 7, 1, 10, 0, 0, kind)]));
            await server.Connect(ev).WithTable("d").WriteBatches(new[] { table }.ToAsyncEnumerable(), append: true);
            Assert.Equal(1, await D.CountDocumentsAsync(new BsonDocument("at", new BsonDateTime(new DateTime(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc)))));
        }
    }

    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("CAST('2026-12-23 01:02:03.1234567' AS DATETIME2(7))", "DATETIME2(3)")]
    [InlineData("CAST('2026-12-23T01:02:03-06:00' AS DATETIMEOFFSET)", "VARCHAR")]
    public async Task AValueThatMongoDbWouldChange_IsRefused(string value, string instead)
    {
        foreach (var statement in new[]
        {
            $"INSERT INTO db.d (a, b) SELECT '9', {value};",
            $"SELECT '9' AS a, {value} AS b INTO db.d;",
            $"UPDATE db.d SET b = {value} WHERE a = '7';",
            $"MERGE INTO db.d AS t USING scripted AS s ON t.a = s.a WHEN NOT MATCHED THEN INSERT (a, b) VALUES (s.a, {value});"
        })
        {
            await server.SeedAsync();
            var error = await Run(statement, "9");
            Assert.True($"{error}".Contains($"MONGODB [VALUE_NOT_STORABLE]: the column 'b' has a value in row 1 ") && error!.Message.Contains($"CAST(b AS {instead})"), $"{statement}: {error}");
            Assert.DoesNotContain("2026", error!.Message);
            Assert.Equal(Kept7And8, await server.RowsAsync());
        }
        Assert.Null(await Run($"UPDATE db.d SET b = CAST({value} AS {instead}) WHERE a = '7';", "9"));
    }

    [Fact]
    public async Task WithoutAcknowledgedWrites_TheChangesAreStillConfirmed()
    {
        await server.SeedAsync();
        Assert.Null(await Run("UPDATE db.d SET b = 'new' WHERE a = '8';", url: "&w=0"));
        Assert.Equal("7:keep,8:new", await server.RowsAsync());
    }

    private MongodbDataSource Source(IExecutionContext? context, string? table, string url = "", params (string Key, string Value)[] options) =>
        new(context ?? SystemExecutionContext.Instance, $"mongodb://127.0.0.1:{server.Port}/?directConnection=true{url}", "test_db", table,
            options.Append((Key: "DATABASE", Value: "test_db")).ToDictionary(o => o.Key, o => o.Value, StringComparer.OrdinalIgnoreCase));

    private Task<Exception?> Run(string sql, string sourceKey = "none", (string, string)? option = null, string url = "")
    {
        var ev = ReplaceTestRun.Evaluator(new ScriptedSource(0, fail: false, lastValue: "x", lastKey: sourceKey));
        ev.Connections["db"] = Source(ev, null, url, option is { } given ? [given] : []);
        return ReplaceTestRun.RunAsync(ev, sql);
    }
}
