using ETL_SQL.Connectors.Neo4j;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Neo4j.Driver;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors;

/// <summary>GitHub #260: replaced Neo4j nodes and relationships stay until the new ones are committed.</summary>
[Trait("Category", "Integration")]
[Trait("Connector", "NEO4J")]
public sealed class Neo4jAllOrNothingReplaceTests(Neo4jAllOrNothingReplaceTests.Server server) : IClassFixture<Neo4jAllOrNothingReplaceTests.Server>
{
    private const string Kept = "7:keep,8:keep";

    public sealed class Server : ICommitTarget, IAsyncLifetime
    {
        private readonly Neo4jFixture _fixture = new();
        public IDriver Driver { get; private set; } = null!;
        public int Port => _fixture.Port;

        public async Task InitializeAsync()
        {
            await _fixture.InitializeAsync();
            Driver = GraphDatabase.Driver(_fixture.ConnectionString, AuthTokens.Basic(_fixture.Username, _fixture.Password));
            await Driver.VerifyConnectivityAsync();
        }

        public async Task DisposeAsync() { await Driver.DisposeAsync(); await _fixture.DisposeAsync(); }

        // Bolt: a two-byte chunk that holds the COMMIT message (structure B0, tag 12).
        public bool IsCommit(byte[] data, int count) => data.AsSpan(0, count).IndexOf(new byte[] { 0, 2, 0xB0, 0x12, 0, 0 }) >= 0;
    }

    [Fact]
    public async Task ASourceOrAWriteThatFails_LeavesThePreviousNodes()
    {
        foreach (var source in new[]
        {
            new ScriptedSource(0, fail: true),
            new ScriptedSource(3, fail: true),
            new ScriptedSource(3, fail: false, lastValue: "x", lastKey: "1") // breaks the uniqueness constraint
        })
        {
            await Seed();
            Assert.NotNull(await Run("SELECT a, b INTO db.NODE_D FROM scripted;", source));
            Assert.Equal(Kept, await Rows());
        }
    }

    [Fact]
    public async Task ACancelledWrite_LeavesThePreviousNodes()
    {
        await Seed();
        await using var db = Source("NODE_D");
        using var cts = new CancellationTokenSource();
        async IAsyncEnumerable<DataTable> CancelAfterOne()
        {
            yield return ScriptedSource.Batch("1", "new");
            await cts.CancelAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.WriteBatches(CancelAfterOne(), append: false, cts.Token));
        Assert.Equal(Kept, await Rows());
    }

    [Fact]
    public async Task AReplacement_CanReadItsOwnNodes_AndCanBeRolledBack()
    {
        await Seed();
        Assert.Null(await Run("BEGIN TRANSACTION;\nSELECT a, 'new' AS b INTO db.NODE_D FROM db.NODE_D;\nROLLBACK;"));
        Assert.Equal(Kept, await Rows());
        Assert.Null(await Run("SELECT a, 'new' AS b INTO db.NODE_D FROM db.NODE_D;"));
        Assert.Equal("7:new,8:new", await Rows());
        Assert.Null(await Run("SELECT a, b, 'more' AS extra INTO db.NODE_D FROM db.NODE_D;")); // a property the old nodes do not have
        Assert.Equal("more,more", await Query("MATCH (n:D) RETURN n.extra"));
        Assert.Null(await Run("SELECT a, b INTO db.NODE_D FROM db.NODE_D WHERE a = 'none';"));
        Assert.Equal("", await Rows());
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task AfterAFailedReplacementInATransaction_OnlyRollbackIsPossible()
    {
        const string script = """
            BEGIN TRANSACTION;
            BEGIN TRY
              SELECT a, b INTO db.NODE_D FROM scripted;
            END TRY
            BEGIN CATCH
              PRINT 'caught';
            END CATCH;
            """;
        ScriptedSource Duplicate() => new(3, fail: false, lastValue: "x", lastKey: "1");
        await Seed();
        Assert.NotNull(await Run(script + "\nCOMMIT;", Duplicate()));
        Assert.Equal(Kept, await Rows());
        Assert.Null(await Run(script.Replace("PRINT 'caught';", "ROLLBACK;"), Duplicate()));
        Assert.Equal(Kept, await Rows());
    }

    [Fact]
    public async Task RelationshipsWhoseEndpointsAreMissing_LeaveThePreviousOnes()
    {
        await Seed();
        await Query("MATCH (x:D {a: '7'}), (y:D {a: '8'}) CREATE (x)-[:LINK {b: 'keep'}]->(y)");
        await using var db = Source("EDGE_LINK", ("FROM_LABEL", "D"), ("TO_LABEL", "D"), ("FROM_KEY_COLUMN", "a"), ("TO_KEY_COLUMN", "a"));
        DataTable Edge(string from, string to)
        {
            var table = new DataTable();
            table.SetColumns(["_from_key", "_to_key", "b"]);
            table.Rows.Add(new Row(table.Schema, [from, to, "new"]));
            return table;
        }
        const string links = "MATCH (x)-[r:LINK]->(y) RETURN x.a + y.a + r.b AS v ORDER BY v";

        await Assert.ThrowsAsync<ExecutionException>(() => db.WriteBatches(new[] { Edge("8", "7"), Edge("8", "none") }.ToAsyncEnumerable(), append: false));
        Assert.Equal("78keep", await Query(links));
        await db.WriteBatches(new[] { Edge("8", "7") }.ToAsyncEnumerable(), append: false);
        Assert.Equal("87new", await Query(links));
    }

    [Theory]
    [InlineData(true, false, "1:new")]
    [InlineData(false, false, Kept)]
    [InlineData(true, true, "1:new," + Kept)] // the driver used to run the append again, which wrote the row twice
    [InlineData(false, true, Kept)]
    public async Task AConnectionLostDuringCommit_ReportsAnUnknownOutcome_AndIsNotRetried(bool serverGetsIt, bool append, string expected)
    {
        await Seed();
        await using var proxy = new CommitCuttingProxy(server, forwardCommit: serverGetsIt);
        await using var db = Source("NODE_D", port: proxy.Port);
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            db.WriteBatches(new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), append));
        Assert.Contains("unknown", error.Message);
        Assert.Equal(TransientFailureKind.None, error.TransientKind);
        Assert.Equal(1, proxy.Commits);
        Assert.Equal(expected, await Rows());
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task ARewrite_NeverUndoesAnotherSessionsChange_AndSeesItsOwnTransaction()
    {
        await using var db = Source(null);
        await RewriteTest.KeepsTheOtherSessionsChangeAsync("db.NODE_D", () => db, Seed, Rows,
            "CREATE (:D {a: '9', b: 'other'})", "MATCH (n:D {a: '8'}) SET n.b = 'other'", "MATCH (n:D {a: '8'}) DELETE n", cypher => Query(cypher));

        await Seed();
        const string merge = "MERGE INTO db.NODE_D AS t USING scripted AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = CONCAT(t.b, '+') WHEN NOT MATCHED THEN INSERT (a, b) VALUES (s.a, s.b);\n";
        Assert.Null(await Run($"BEGIN TRANSACTION;\n{merge}{merge}COMMIT;", new ScriptedSource(0, fail: false, lastValue: "x", lastKey: "9")));
        Assert.Equal(Kept + ",9:x+", await Rows());
    }

    /// <summary>A new node cannot be locked out, so the number removed is compared with the number checked.</summary>
    [Fact]
    public async Task ANodeAddedAfterTheCheck_IsNotLost()
    {
        await Seed();
        await using var db = Source("NODE_D");
        await Assert.ThrowsAsync<DestinationChangedException>(() => db.ReplaceAsync(
            new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(),
            async (rows, token) =>
            {
                await foreach (var batch in rows.WithCancellation(token)) Assert.NotNull(batch);
                await Query("CREATE (:D {a: '9', b: 'other'})");
            },
            CancellationToken.None));
        Assert.Equal(Kept + ",9:other", await Rows());
    }

    /// <summary>GitHub #341: a rewrite deletes the nodes and creates them again from their rows.</summary>
    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("MATCH (x:D {a: '7'}), (y:D {a: '8'}) CREATE (x)-[:R]->(y)", "relationships")]
    [InlineData("MATCH (x:D {a: '7'}) SET x:Extra", "more than one label")]
    [InlineData("MATCH (x:D {a: '7'}) SET x.day = date('2026-12-23')", "'day'")]
    [InlineData("MATCH (x:D {a: '7'}) SET x._id = 'own'", "'_id'")]
    [InlineData("MATCH (x:D {a: '7'}) SET x._LABELS = 'own'", "'_LABELS'")]
    [InlineData("MATCH (x:D {a: '7'}) SET x.place = point({x: 1, y: 2})", "'place'")]
    public async Task ARewriteThatWouldLoseData_IsRefused(string setup, string reason)
    {
        const string everything = "MATCH (n:D) RETURN n.a + n.b + toString(labels(n)) + toString(size([(n)--() | 1])) + toString(size(keys(n))) AS v ORDER BY v";
        foreach (var statement in new[]
        {
            "UPDATE db.NODE_D SET b = 'new' WHERE a = '8';",
            "DELETE FROM db.NODE_D WHERE a = '8';",
            "MERGE INTO db.NODE_D AS t USING scripted AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';"
        })
        {
            await Seed();
            await Query(setup);
            var before = await Query(everything.Replace("toString(labels(n))", "reduce(t = '', l IN labels(n) | t + l)"));
            var error = await Run(statement, new ScriptedSource(0, fail: false, lastValue: "x", lastKey: "8"));
            Assert.Contains("REWRITE_LOSES_DATA", $"{error}");
            Assert.Contains(reason, $"{error}");
            Assert.Equal(before, await Query(everything.Replace("toString(labels(n))", "reduce(t = '', l IN labels(n) | t + l)")));
        }
    }

    [Fact]
    public async Task ARewrite_SeesPropertiesOutsideTheSample_AndKeepsWhatItCanWriteBack()
    {
        await Seed();
        await Query("MATCH (n:D {a: '7'}) SET n.n = 5, n.f = 1.5, n.t = true, n.list = ['x', 'y']");
        Assert.Null(await Run("UPDATE db.NODE_D SET b = 'new' WHERE a = '8';"));
        Assert.Equal("7:keep,8:new", await Rows());
        Assert.Equal("1", await Query("MATCH (n:D {a: '7'}) WHERE n.n = 5 AND n.f = 1.5 AND n.t = true AND n.list = ['x', 'y'] RETURN count(n)"));

        await using var db = Source("NODE_D", ("SCHEMA_SAMPLE_SIZE", "1"));
        await Query("MATCH (n:D) SET n.rare7 = CASE n.a WHEN '7' THEN 'x' END, n.rare8 = CASE n.a WHEN '8' THEN 'x' END");
        var error = await Assert.ThrowsAsync<RewriteLosesDataException>(() => db.ReplaceAsync(
            new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), (_, _) => Task.CompletedTask, CancellationToken.None));
        Assert.Contains("SCHEMA_SAMPLE_SIZE", error.Message);
        Assert.Equal("7:keep,8:new", await Rows());
    }

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("_id")]
    [InlineData("_from_id")]
    [InlineData("_to_id")]
    [InlineData("_from_label")]
    [InlineData("_to_label")]
    [InlineData("_from_key")]
    [InlineData("_to_key")]
    public async Task ARewriteOfRelationships_WithAPropertyNamedLikeAnAddedColumn_IsRefused(string property)
    {
        await Seed();
        await Query($"MATCH (x:D {{a: '7'}}), (y:D {{a: '8'}}) CREATE (x)-[:R {{v: 'one', {property}: 'own'}}]->(y), (x)-[:R {{v: 'two'}}]->(y)");
        var error = $"{await Run("UPDATE db.EDGE_R SET v = 'new' WHERE v = 'two';")}";
        Assert.Contains("REWRITE_LOSES_DATA", error);
        Assert.Contains($"'{property}'", error);
        Assert.Equal("one:own,two:", await Query($"MATCH ()-[r:R]->() RETURN r.v + ':' + coalesce(r.{property}, '') AS v ORDER BY v"));
    }

    /// <summary>Upsert keys and skipped endpoints are for loading. In a rewrite they would drop what was there.</summary>
    [Fact]
    public async Task ARewriteOfRelationships_KeepsEveryOne_WhateverTheLoadOptions()
    {
        await Seed();
        await Query("MATCH (x:D {a: '7'}), (y:D {a: '8'}) CREATE (x)-[:R {k: 1, v: 'one'}]->(y), (x)-[:R {k: 1, v: 'two'}]->(y)");
        async Task<Exception?> Update(params (string, string)[] options)
        {
            var ev = ReplaceTestRun.Evaluator(null);
            ev.Connections["db"] = Source(null, null, ev, options);
            return await ReplaceTestRun.RunAsync(ev, "UPDATE db.EDGE_R SET v = 'new' WHERE v = 'two';");
        }

        Assert.Null(await Update(("KEY_COLUMNS", "k"), ("SKIP_MISSING_ENDPOINTS", "TRUE")));
        Assert.Equal("new,one", await Query("MATCH (:D {a: '7'})-[r:R]->(:D {a: '8'}) RETURN r.v AS v ORDER BY v"));
        Assert.NotNull(await Update(("FROM_LABEL", "D"), ("TO_LABEL", "D"), ("SKIP_MISSING_ENDPOINTS", "TRUE")));
        Assert.Equal("new,one", await Query("MATCH ()-[r:R]->() RETURN r.v AS v ORDER BY v"));
    }

    private Neo4jDataSource Source(string? table, params (string Key, string Value)[] extra) => Source(table, null, null, extra);

    private Neo4jDataSource Source(string? table, int? port, Evaluator? ev = null, params (string Key, string Value)[] extra)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["USER"] = "neo4j", ["PASSWORD"] = "password", ["DATABASE"] = "neo4j" };
        foreach (var (key, value) in extra) options[key] = value;
        return new Neo4jDataSource(ev ?? (IExecutionContext)SystemExecutionContext.Instance, $"bolt://127.0.0.1:{port ?? server.Port}", table, options);
    }

    private Task<Exception?> Run(string sql, ScriptedSource? source = null)
    {
        var ev = ReplaceTestRun.Evaluator(source);
        ev.Connections["db"] = Source(null, null, ev);
        return ReplaceTestRun.RunAsync(ev, sql);
    }

    private async Task Seed()
    {
        await Query("MATCH (n) DETACH DELETE n");
        await Query("CREATE CONSTRAINT d_a IF NOT EXISTS FOR (n:D) REQUIRE n.a IS UNIQUE");
        await Query("CREATE (:D {a: '7', b: 'keep'}), (:D {a: '8', b: 'keep'})");
    }

    private Task<string> Rows() => Query("MATCH (n:D) RETURN n.a + ':' + n.b AS v ORDER BY v");

    private async Task<string> Query(string cypher)
    {
        await using var session = server.Driver.AsyncSession();
        var cursor = await session.RunAsync(cypher);
        return string.Join(",", (await cursor.ToListAsync()).Select(r => $"{r[0]}"));
    }
}
