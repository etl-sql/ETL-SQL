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
public sealed class Neo4jAllOrNothingReplaceTests(Neo4jAllOrNothingReplaceTests.Server server) : ConnectorContractTests(server), IClassFixture<Neo4jAllOrNothingReplaceTests.Server>
{
    public sealed class Server : ICommitTarget, IContractFixture, IAsyncLifetime
    {
        public string Connector => "NEO4J";
        public string Table => "NODE_D";
        public IDataSource Connect(IExecutionContext context, int? port = null) => IContractFixture.Create("NEO4J", context, $"bolt://127.0.0.1:{port ?? Port}",
            new(StringComparer.OrdinalIgnoreCase) { ["USER"] = "neo4j", ["PASSWORD"] = "password", ["DATABASE"] = "neo4j" });

        public async Task SeedAsync()
        {
            await QueryAsync("MATCH (n) DETACH DELETE n");
            await QueryAsync("CREATE CONSTRAINT d_a IF NOT EXISTS FOR (n:D) REQUIRE n.a IS UNIQUE");
            await QueryAsync("CREATE (:D {a: '7', b: 'keep'}), (:D {a: '8', b: 'keep'})");
        }

        public Task<string> RowsAsync() => QueryAsync("MATCH (n:D) RETURN n.a + ':' + n.b AS v ORDER BY v");

        public Task OtherSessionAsync(string change) => QueryAsync(change switch
        {
            "insert" => "CREATE (:D {a: '9', b: 'other'})",
            "update" => "MATCH (n:D {a: '8'}) SET n.b = 'other'",
            _ => "MATCH (n:D {a: '8'}) DELETE n"
        });

        public async Task<string> QueryAsync(string cypher)
        {
            await using var session = Driver.AsyncSession();
            var cursor = await session.RunAsync(cypher);
            return string.Join(",", (await cursor.ToListAsync()).Select(r => $"{r[0]}"));
        }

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
    public async Task AMerge_SeesItsOwnTransaction()
    {
        await Seed();
        const string merge = "MERGE INTO db.NODE_D AS t USING scripted AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = CONCAT(t.b, '+') WHEN NOT MATCHED THEN INSERT (a, b) VALUES (s.a, s.b);\n";
        Assert.Null(await Run($"BEGIN TRANSACTION;\n{merge}{merge}COMMIT;", new ScriptedSource(0, fail: false, lastValue: "x", lastKey: "9")));
        Assert.Equal(Kept + ",9:x+", await Rows());
    }

    /// <summary>A TRANSFORM of its own target still writes every node back, so it stops for any change of another session.</summary>
    [Theory]
    [InlineData("CREATE (:D {a: '9', b: 'other'})", Kept + ",9:other")]
    [InlineData("MATCH (n:D {a: '8'}) SET n.b = 'other'", "7:keep,8:other")]
    public async Task ATransform_NeverUndoesAnotherSessionsChange(string change, string expected)
    {
        await Seed();
        var ev = ReplaceTestRun.Evaluator(null);
        ev.Connections["db"] = new ChangedAfterRead(Source(null, null, ev), () => Query(change));
        Assert.Contains("DESTINATION_CHANGED", $"{await ReplaceTestRun.RunAsync(ev, "TRANSFORM db.NODE_D USING DEDUPLICATE (KEY_COLS = 'a');")}");
        Assert.Equal(expected, await Rows());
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

    /// <summary>Everything about each node and relationship, except the property b, which the tests change.</summary>
    private async Task<string> Everything(bool withIds = true)
    {
        await using var session = server.Driver.AsyncSession();
        var items = await (await session.RunAsync("MATCH (n:D) RETURN n AS item UNION ALL MATCH ()-[r]->() RETURN r AS item")).ToListAsync(record => record["item"].As<IEntity>());
        return string.Join("\n", items.Select(item => $"{(withIds ? item.ElementId : "")} {(item is INode node ? string.Join(",", node.Labels.Order()) : ((IRelationship)item).Type)} "
            + string.Join(",", item.Properties.Where(p => p.Key != "b").OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value} {p.Value.GetType().Name}"))).Order(StringComparer.Ordinal));
    }

    /// <summary>#342: these were refused, because the nodes were deleted and created again. TRANSFORM still does that, and refuses what it would lose.</summary>
    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("MATCH (x:D {a: '7'}), (y:D {a: '8'}) CREATE (x)-[:R {v: 'one'}]->(y)", "REWRITE_LOSES_DATA")]
    [InlineData("MATCH (x:D) SET x:Extra", "REWRITE_LOSES_DATA")]
    [InlineData("MATCH (x:D) SET x.day = date('2026-12-23'), x.at = datetime('2026-12-23T01:02:03.123456789+01:00'), x.span = duration('P1M2D'), x.local = localdatetime('2026-12-23T01:02:03.5'), x.t = time('01:02:03+01:00'), x.lt = localtime('01:02:03.000000001')", null)]
    [InlineData("MATCH (x:D) SET x._id = 'own'", "REWRITE_LOSES_DATA")]
    [InlineData("MATCH (x:D) SET x.place = point({x: 1, y: 2}), x.there = point({longitude: 1.5, latitude: 2, height: 3})", null)]
    public async Task WhatAStatementDoesNotName_StaysAsItIs(string setup, string? rewriteRefusal)
    {
        foreach (var statement in new[]
        {
            "UPDATE db.NODE_D SET b = 'new' WHERE a = '8';",
            "UPDATE db.NODE_D SET B = 'new' WHERE A = '8';", // the script's spelling must not become a new property
            "MERGE INTO db.NODE_D AS t USING scripted AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';"
        })
        {
            await Seed();
            await Query(setup);
            var before = await Everything();
            Assert.Null(await Run(statement, new ScriptedSource(0, fail: false, lastValue: "x", lastKey: "8")));
            Assert.Equal("7:keep,8:new", await Rows());
            Assert.Equal(before, await Everything());
        }

        foreach (var settings in new[] { "", "SET TEMP_TABLE_SPILL_THRESHOLD = 1; SET EXTERNAL_SORT_CHUNK_SIZE = 1; " })
        {
            await Seed();
            await Query(setup);
            var before = await Everything(withIds: false);
            var error = await Run(settings + "TRANSFORM db.NODE_D USING DEDUPLICATE (KEY_COLS = 'a');");
            if (rewriteRefusal != null) Assert.Contains(rewriteRefusal, $"{error}");
            else if (settings.Length == 0) Assert.Null(error);
            else Assert.Contains("SPILL_TYPE_NOT_SUPPORTED", $"{error}"); // a duration, a point or a nanosecond: ETL-SQL has no type for it
            Assert.True(before == await Everything(withIds: false), $"{settings} {error}\n{before}\n{await Everything(withIds: false)}");
        }
    }

    /// <summary>#636: a date was text, so Neo4j's own date functions and comparisons did not work on it.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task DatesAndTimes_AreNeo4jsOwnTypes()
    {
        await Seed();
        Assert.Null(await Run("""
            INSERT INTO db.NODE_D SELECT 'x' AS a, 'y' AS b, CAST('2026-12-23' AS DATE) AS d, CAST('2026-12-23 01:02:03' AS DATETIME) AS dt,
                CAST('2026-12-23T01:02:03-06:00' AS DATETIMEOFFSET) AS dto, CAST('01:02:03' AS TIME) AS t, CAST(1.25 AS DECIMAL(10,2)) AS n;
            """));
        Assert.Equal("True", await Query("MATCH (n:D {a: 'x'}) RETURN n.d = date('2026-12-23') AND n.dt = localdatetime('2026-12-23T01:02:03') AND n.dto = datetime('2026-12-23T01:02:03-06:00') AND n.t = localtime('01:02:03') AND n.n = 1.25"));
        Assert.Null(await Run("UPDATE db.NODE_D SET d = CAST('2027-01-01' AS DATE) WHERE d = CAST('2026-12-23' AS DATE);"));
        Assert.Equal("2027-01-01", await Query("MATCH (n:D {a: 'x'}) RETURN toString(n.d)"));
    }

    /// <summary>#636: these can be read, compared and saved to disk like any date. The first is what datetime() gives with a zone.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task DatesThatNeo4jMade_AreETLSQLsDates()
    {
        await Seed();
        await Query("CREATE (:D {a: 'x', z: datetime({year: 2026, month: 7, day: 1, timezone: 'Europe/Paris'}), days: [date('2026-12-23'), date('2026-12-24')], span: duration('P1M'), place: point({x: 1, y: 2})})");
        await using var ev = Evaluator();
        async Task<DataTable> Read(string sql)
        {
            await ev.Evaluate(new ETL_SQL.Core.Parser.Parser(new ETL_SQL.Core.Parser.Lexer(sql).Tokenize(), sql).Parse());
            return ev.LastResult!;
        }

        var row = (await Read("SELECT z, days, span, place FROM db.NODE_D WHERE a = 'x';")).Rows[0];
        Assert.True(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.FromHours(2)).EqualsExact((DateTimeOffset)row["z"]!));
        Assert.Equal([new DateOnly(2026, 12, 23), new DateOnly(2026, 12, 24)], ((System.Collections.IEnumerable)row["days"]!).Cast<object>());
        Assert.IsType<Duration>(row["span"]); // copied to other nodes as it is
        Assert.IsType<Point>(row["place"]);

        var json = $"{(await Read("EXECUTE db BEGIN MATCH (n:D {a: 'x'}) RETURN n END;")).Rows[0]["n"]}";
        Assert.Contains("\"days\":[\"2026-12-23\",\"2026-12-24\"]", json);
        Assert.True(json.Contains("\"span\":\"P1M\"") && json.Contains("\"x\":1,\"y\":2}"), json);
    }

    /// <summary>#636: the message says where the value is, and never what it is.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task AValueThatNeo4jWouldChange_IsRefused_AndNothingIsWritten()
    {
        foreach (var statement in new[]
        {
            "INSERT INTO db.NODE_D SELECT a, a AS b, n FROM #s;",
            "SELECT a, n INTO db.NODE_D FROM #s;",
            "UPDATE db.NODE_D SET b = 0.1234567890123456789 WHERE a = '7';",
            "MERGE INTO db.NODE_D AS t USING #s AS s ON t.a = s.a WHEN NOT MATCHED THEN INSERT (a, b) VALUES (s.a, s.n);"
        })
        {
            await Seed();
            var error = await Run("CREATE TABLE #s (a VARCHAR(5), n DECIMAL(28,19)); INSERT INTO #s VALUES ('1', 0.5), ('2', 0.1234567890123456789);\n" + statement);
            var place = $"NEO4J [VALUE_NOT_STORABLE]: the column '{(statement[0] is 'U' or 'M' ? "b' has a value in row " + (statement[0] == 'U' ? 1 : 2) : "n' has a value in row 2")} ";
            Assert.True($"{error}".Contains(place), $"{statement}: {error}");
            Assert.DoesNotContain("0.1234", error!.Message);
            Assert.Equal(Kept, await Rows());
        }
        Assert.Null(await Run("INSERT INTO db.NODE_D SELECT '9' AS a, 'x' AS b, CAST(CAST('0.1234567890123456789' AS DECIMAL(28,19)) AS VARCHAR) AS n;"));
        Assert.Equal("0.1234567890123456789", await Query("MATCH (n:D {a: '9'}) RETURN n.n"));
    }

    [Fact]
    public async Task DeletingANodeWithRelationships_IsRefused_AndOtherNodesCanGo()
    {
        await Seed();
        await Query("CREATE (:D {a: '9', b: 'keep'}) WITH 1 AS one MATCH (x:D {a: '7'}), (y:D {a: '8'}) CREATE (x)-[:R]->(y)");
        var error = $"{await Run("DELETE FROM db.NODE_D WHERE a IN ('8', '9');")}";
        Assert.Contains("NODE_HAS_RELATIONSHIPS", error);
        Assert.Equal(Kept + ",9:keep", await Rows());

        Assert.Null(await Run("DELETE FROM db.NODE_D WHERE a = '9';"));
        Assert.Equal(Kept, await Rows());
        Assert.Null(await Run("DELETE FROM db.EDGE_R;\nDELETE FROM db.NODE_D WHERE a = '8';"));
        Assert.Equal("7:keep", await Rows());
    }

    /// <summary>Such a statement was accepted, and the new value was dropped.</summary>
    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("UPDATE db.NODE_D SET _labels = 'X' WHERE a = '8';")]
    [InlineData("UPDATE db.EDGE_R SET _to_id = _from_id;")]
    public async Task AColumnThatEtlSqlAdds_CannotBeSet(string statement)
    {
        await Seed();
        await Query("MATCH (x:D {a: '7'}), (y:D {a: '8'}) CREATE (x)-[:R]->(y)");
        Assert.Contains("COLUMN_NOT_STORED", $"{await Run(statement)}");
        Assert.Equal("7", await Query("MATCH (x)-[:R]->(:D {a: '8'}) RETURN x.a"));
    }

    [Fact]
    public async Task AChangeOutsideTheColumnsThatWereRead_IsNoticed()
    {
        await Seed();
        await using var db = Source("NODE_D", ("SCHEMA_SAMPLE_SIZE", "1"));
        var read = await db.ReadForChangeAsync(await db.GetColumnsForChangeAsync(CancellationToken.None), 10, CancellationToken.None).ToListAsync();
        var key = read.Single().Keys[1];
        await Query($"MATCH (n:D) WHERE elementId(n) = '{key.Id}' SET n.rare = 1");
        await Assert.ThrowsAsync<DestinationChangedException>(() => db.ApplyAsync(
            new[] { new RowChange(RowChangeKind.Update, key, new Dictionary<string, object?> { ["b"] = "new" }) }.ToAsyncEnumerable(), CancellationToken.None));
        Assert.Equal(Kept, await Rows());
    }

    /// <summary>The condition, and the guard for quarantined rows, must see every property, not only those in the schema sample.</summary>
    [Theory]
    [InlineData("DELETE FROM db.NODE_D WHERE rare IS NULL;", "8:keep", false)]
    [InlineData("UPDATE db.NODE_D SET b = 'new' WHERE rare = 'x';", "7:keep,8:new", false)]
    [InlineData("UPDATE db.NODE_D SET RARE = 'y' WHERE a = '8';", Kept, false)]
    [InlineData("MERGE INTO db.NODE_D AS t USING scripted AS s ON t.rare = s.a WHEN NOT MATCHED BY SOURCE AND t.rare IS NULL THEN DELETE;", "8:keep", false)]
    [InlineData("DELETE FROM db.NODE_D;", Kept, true)]
    public async Task AStatementSeesPropertiesOutsideTheSample(string statement, string expected, bool refused)
    {
        await Seed();
        await Query("MATCH (n:D {a: '8'}) SET n.rare = 'x', n.__dq_status = 'quarantined'");
        var ev = ReplaceTestRun.Evaluator(new ScriptedSource(0, fail: false, lastValue: "x", lastKey: "none"));
        ev.Connections["db"] = Source(null, null, ev, ("SCHEMA_SAMPLE_SIZE", "1"));
        Assert.Equal(refused, await ReplaceTestRun.RunAsync(ev, statement) is not null);
        Assert.Equal(expected, await Rows());
        Assert.Equal(statement.Contains("RARE") ? "y" : "x", await Query("MATCH (n:D {a: '8'}) RETURN n.rare"));
    }

    [Fact]
    public async Task PropertiesThatDifferOnlyInCase_AreNotGuessed()
    {
        await Seed();
        await Query("MATCH (n:D {a: '8'}) SET n.B = 'upper'");
        foreach (var statement in new[] { "UPDATE db.NODE_D SET b = 'new' WHERE a = '8';", "DELETE FROM db.NODE_D WHERE b IS NULL;" })
            Assert.Contains("AMBIGUOUS_COLUMN", $"{await Run(statement)}");
        Assert.Equal("keepupper", await Query("MATCH (n:D {a: '8'}) RETURN n.b + n.B"));
    }

    [Fact]
    public async Task ManyChanges_TakeSeveralQueries_AndADateKeepsItsType()
    {
        await Query("MATCH (n) DETACH DELETE n");
        await Query("UNWIND range(1, 2500) AS i CREATE (:D {a: toString(i), b: 'keep', day: date('2026-12-23')})");
        Assert.Null(await Run("UPDATE db.NODE_D SET b = 'new', day = day WHERE a <> '1';"));
        Assert.Equal("2499", await Query("MATCH (n:D {b: 'new'}) WHERE n.day = date('2026-12-23') RETURN count(n)"));
        Assert.Null(await Run("DELETE FROM db.NODE_D WHERE b = 'new';"));
        Assert.Equal("1:keep", await Rows());
    }

    /// <summary>Upsert keys and skipped endpoints are for loading. They must not leave out or merge a relationship here.</summary>
    [Fact]
    public async Task ChangesToRelationships_KeepEveryOne_WhateverTheLoadOptions()
    {
        await Seed();
        await Query("MATCH (x:D {a: '7'}), (y:D {a: '8'}) CREATE (x)-[:R {k: 1, v: 'one', _id: 'own'}]->(y), (x)-[:R {k: 1, v: 'two'}]->(y)");
        async Task<Exception?> Statement(string sql, params (string, string)[] options)
        {
            var ev = ReplaceTestRun.Evaluator(null);
            ev.Connections["db"] = Source(null, null, ev, options);
            return await ReplaceTestRun.RunAsync(ev, sql);
        }

        Assert.Null(await Statement("UPDATE db.EDGE_R SET v = 'new' WHERE v = 'two';", ("KEY_COLUMNS", "k"), ("SKIP_MISSING_ENDPOINTS", "TRUE")));
        Assert.Equal("new,one", await Query("MATCH (:D {a: '7'})-[r:R]->(:D {a: '8'}) RETURN r.v AS v ORDER BY v"));
        // With labels for the endpoints this failed, because the rows have no _from_key.
        Assert.Null(await Statement("UPDATE db.EDGE_R SET v = 'two' WHERE v = 'new';", ("FROM_LABEL", "D"), ("TO_LABEL", "D"), ("SKIP_MISSING_ENDPOINTS", "TRUE")));
        Assert.Equal("one,two", await Query("MATCH ()-[r:R]->() RETURN r.v AS v ORDER BY v"));
        Assert.NotNull(await Statement("""
            SELECT 'x' AS f, 'none' AS t INTO #s;
            MERGE INTO db.EDGE_R AS t USING #s AS s ON t.v = s.f WHEN NOT MATCHED THEN INSERT (_from_id, _to_id, v) VALUES (s.f, s.t, 'lost');
            """, ("SKIP_MISSING_ENDPOINTS", "TRUE")));
        Assert.Null(await Statement("DELETE FROM db.EDGE_R WHERE v = 'one';"));
        Assert.Equal("two", await Query("MATCH ()-[r:R]->() RETURN r.v"));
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

    private Task Seed() => server.SeedAsync();
    private Task<string> Rows() => server.RowsAsync();
    private Task<string> Query(string cypher) => server.QueryAsync(cypher);
}
