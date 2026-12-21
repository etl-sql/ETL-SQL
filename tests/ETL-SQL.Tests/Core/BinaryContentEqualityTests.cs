using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;
using Microsoft.Extensions.DependencyInjection;
using Parquet;
using Parquet.Schema;
using Xunit;

namespace ETL_SQL.Tests.Core;

/// <summary>
/// Regression and contract tests for Package 1 (Binary Content Equality):
/// verifies content-based equality, hashing, and lexicographic comparison for independently
/// allocated <see cref="byte"/>[] values across <see cref="CompoundKey"/>, <see cref="JoinKey"/>,
/// <see cref="AggregateEngine"/> DISTINCT states, and end-to-end SQL operators (GROUP BY, DISTINCT,
/// JOIN, UNION/INTERSECT/EXCEPT, WHERE, WINDOW PARTITION BY) using both Parquet BINARY and
/// non-Parquet VARBINARY sources across in-memory, Arrow spill, and JSON spill modes.
/// </summary>
public sealed class BinaryContentEqualityTests : IDisposable
{
    private readonly string _dir;

    public BinaryContentEqualityTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ETLSQL-BinEq-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string PathOf(string name) => Path.Combine(_dir, name);

    private static async Task<DataTable> RunSqlAsync(Evaluator evaluator, string sql)
    {
        var lexer = new Lexer(sql);
        var parser = new Parser(lexer.Tokenize(), sql);
        await evaluator.Evaluate(parser.Parse());
        return Assert.IsType<DataTable>(evaluator.LastResult);
    }

    private static void ConfigureMode(Evaluator evaluator, bool forceSpill, string spillFormat, bool encrypt)
    {
        evaluator.SpillFormat = spillFormat;
        evaluator.SpillEncryptionEnabled = encrypt;
        evaluator.SpillCompressionEnabled = encrypt;
        evaluator.TelemetryEnabled = true;

        if (forceSpill)
        {
            evaluator.TempTableSpillThresholdRows = 1;
            evaluator.JoinSpillThreshold = 1;
            evaluator.ExternalSortChunkSize = 1;
            evaluator.WindowSpillThreshold = 1;
        }
        else
        {
            evaluator.TempTableSpillThresholdRows = 100_000;
            evaluator.JoinSpillThreshold = 100_000;
            evaluator.ExternalSortChunkSize = 100_000;
            evaluator.WindowSpillThreshold = 100_000;
        }
    }

    private static async Task WriteBinaryParquetAsync(string path)
    {
        var schema = new ParquetSchema(
            new DataField<int>("id", nullable: false),
            new DataField<byte[]>("bin_key", nullable: true),
            new DataField<string>("grp", nullable: true),
            new DataField<byte[]>("payload", nullable: true));

        await using var stream = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, stream);
        using var rg = writer.CreateRowGroup();
        var f = schema.GetDataFields();
        await rg.WriteAsync(f[0], new ReadOnlyMemory<int>([1, 2, 3, 4, 5, 6, 7, 8]), null, null, CancellationToken.None);
        await rg.WriteAsync(f[1], new List<byte[]?>
        {
            new byte[] { 0x01, 0x02 },
            new byte[] { 0x01, 0x02 },
            new byte[] { 0x01, 0x02, 0x00 },
            new byte[] { 0xFF },
            Array.Empty<byte>(),
            Array.Empty<byte>(),
            null,
            null
        }, null);
        await rg.WriteAsync(f[2], new List<string?> { "A", "A", "A", "B", "E", "E", "N", "N" }, null);
        await rg.WriteAsync(f[3], new List<byte[]?>
        {
            new byte[] { 0xAA, 0xBB },
            new byte[] { 0xAA, 0xBB },
            new byte[] { 0xCC },
            new byte[] { 0xDD },
            Array.Empty<byte>(),
            Array.Empty<byte>(),
            null,
            new byte[] { 0xEE }
        }, null);
    }

    private static async Task RegisterInMemoryBinaryTempAsync(Evaluator evaluator, string tableName, params (int id, byte[]? binKey, string grp, byte[]? payload)[] rows)
    {
        var table = new DataTable();
        table.SetColumns(["id", "bin_key", "grp", "payload"]);
        foreach (var (id, binKey, grp, payload) in rows)
        {
            var r = table.NewRow();
            r["id"] = (decimal)id;
            r["bin_key"] = binKey;
            r["grp"] = grp;
            r["payload"] = payload;
            await table.AddRowAsync(r);
        }
        var ds = new InMemoryDataSource();
        await ds.WriteBatches(SingleBatchAsync(table));
        evaluator.Connections[tableName] = ds;
    }

    private static async IAsyncEnumerable<DataTable> SingleBatchAsync(DataTable table)
    {
        yield return table;
        await Task.CompletedTask;
    }

    // ---- 1. Direct CompoundKey & JoinKey unit tests ----

    [Fact]
    public void CompoundKey_BinaryEqualityAndHashing_ConsistentAcrossConstructorsAndNormalizedHash()
    {
        byte[] a1 = [0x01, 0x02, 0x03];
        byte[] a2 = [0x01, 0x02, 0x03];
        byte[] prefix = [0x01, 0x02];
        byte[] diff = [0x01, 0x02, 0x04];
        byte[] empty1 = Array.Empty<byte>();
        byte[] empty2 = new byte[0];

        Assert.False(ReferenceEquals(a1, a2));

        // 1-arg constructor
        var k1 = new CompoundKey((object?)a1);
        var k2 = new CompoundKey((object?)a2);
        Assert.Equal(k1, k2);
        Assert.Equal(k1.GetHashCode(), k2.GetHashCode());
        Assert.Equal(k1.GetHashCode(), CompoundKey.GetNormalizedHashCode(0, a2));

        // 2-arg and 3-arg and params constructors
        var c2a = new CompoundKey((object?)a1, "X");
        var c2b = new CompoundKey((object?)a2, "X");
        Assert.Equal(c2a, c2b);
        Assert.Equal(c2a.GetHashCode(), c2b.GetHashCode());

        var c3a = new CompoundKey(1m, (object?)a1, "X");
        var c3b = new CompoundKey(1m, (object?)a2, "X");
        Assert.Equal(c3a, c3b);
        Assert.Equal(c3a.GetHashCode(), c3b.GetHashCode());

        var fgA = CompoundKey.ForGroup([a1, "X"]);
        var fgB = CompoundKey.ForGroup([a2, "X"]);
        Assert.Equal(fgA, fgB);
        Assert.Equal(fgA.GetHashCode(), fgB.GetHashCode());

        var jkA = CompoundKey.CreateJoinKey(caseSensitive: false, [a1, "abc"]);
        var jkB = CompoundKey.CreateJoinKey(caseSensitive: false, [a2, "ABC"]);
        Assert.Equal(jkA, jkB);
        Assert.Equal(jkA.GetHashCode(), jkB.GetHashCode());

        // Empty vs empty, empty vs null
        var ke1 = new CompoundKey((object?)empty1);
        var ke2 = new CompoundKey((object?)empty2);
        var knull = new CompoundKey((object?)null);
        Assert.Equal(ke1, ke2);
        Assert.Equal(ke1.GetHashCode(), ke2.GetHashCode());
        Assert.NotEqual(ke1, knull);

        // Prefix & differing bytes
        Assert.NotEqual(k1, new CompoundKey((object?)prefix));
        Assert.NotEqual(k1, new CompoundKey((object?)diff));
        // Binary vs string containing hex or text
        Assert.NotEqual(new CompoundKey((object?)new byte[] { 0x41 }), new CompoundKey("A"));
    }

    [Fact]
    public void CompoundKey_BinaryComparison_LexicographicAndDistinctFromNullAndOtherTypes()
    {
        var kNull = new CompoundKey((object?)null);
        var kEmpty = new CompoundKey((object?)Array.Empty<byte>());
        var k00 = new CompoundKey((object?)new byte[] { 0x00 });
        var k01 = new CompoundKey((object?)new byte[] { 0x01 });
        var k01_00 = new CompoundKey((object?)new byte[] { 0x01, 0x00 });
        var k01_02a = new CompoundKey((object?)new byte[] { 0x01, 0x02 });
        var k01_02b = new CompoundKey((object?)new byte[] { 0x01, 0x02 });
        var k02 = new CompoundKey((object?)new byte[] { 0x02 });

        Assert.Equal(0, k01_02a.CompareTo(k01_02b));
        Assert.True(kNull.CompareTo(kEmpty) < 0);
        Assert.True(kEmpty.CompareTo(k00) < 0);
        Assert.True(k00.CompareTo(k01) < 0);
        Assert.True(k01.CompareTo(k01_00) < 0);
        Assert.True(k01_00.CompareTo(k01_02a) < 0);
        Assert.True(k01_02a.CompareTo(k02) < 0);

        // Antisymmetry
        Assert.True(k02.CompareTo(k01_02a) > 0);
        Assert.True(k01_00.CompareTo(k01) > 0);

        // Binary vs non-binary has strict non-zero antisymmetric ordering
        var kText = new CompoundKey("hello");
        var cmp = k01.CompareTo(kText);
        Assert.NotEqual(0, cmp);
        Assert.Equal(-Math.Sign(cmp), Math.Sign(kText.CompareTo(k01)));
    }

    [Fact]
    public void JoinKey_BinaryEqualityAndHashing_ConsistentAcrossFromValueFromBatchColumnAndCompoundKey()
    {
        byte[] a1 = [0x10, 0x20, 0x30];
        byte[] a2 = [0x10, 0x20, 0x30];
        byte[] empty1 = Array.Empty<byte>();
        byte[] empty2 = new byte[0];
        byte[] diff = [0x10, 0x20, 0x31];

        var jk1 = JoinKey.FromValue(a1);
        var jk2 = JoinKey.FromValue(a2);
        Assert.True(JoinKey.Equals(in jk1, in jk2, caseSensitive: true));
        Assert.True(JoinKey.Equals(in jk1, in jk2, caseSensitive: false));

        var h1 = JoinKey.ComputeHashCode(0, in jk1, ReadOnlySpan<JoinKey>.Empty, caseSensitive: true);
        var h2 = JoinKey.ComputeHashCode(0, in jk2, ReadOnlySpan<JoinKey>.Empty, caseSensitive: true);
        Assert.Equal(h1, h2);

        // Hash compatibility with CompoundKey (critical for partition routing consistency)
        var ck = new CompoundKey((object?)a1);
        Assert.Equal(ck.GetHashCode(), h1);
        Assert.Equal(CompoundKey.GetNormalizedHashCode(0, a1), h1);

        // FromBatchColumn over BinaryColumnBuffer
        var dt = new DataTable();
        dt.SetColumns(["b"]);
        var r0 = dt.NewRow(); r0["b"] = a1; dt.Rows.Add(r0);
        var r1 = dt.NewRow(); r1["b"] = empty1; dt.Rows.Add(r1);
        var r2 = dt.NewRow(); r2["b"] = null; dt.Rows.Add(r2);
        using var batch = ColumnBatchAdapter.FromDataTable(dt);

        var jkFromBatch = JoinKey.FromBatchColumn(batch, 0, 0);
        Assert.True(JoinKey.Equals(in jkFromBatch, in jk2, caseSensitive: true));
        Assert.Equal(h1, JoinKey.ComputeHashCode(0, in jkFromBatch, ReadOnlySpan<JoinKey>.Empty, caseSensitive: true));

        var jkEmptyBatch = JoinKey.FromBatchColumn(batch, 0, 1);
        var jkEmptyVal = JoinKey.FromValue(empty2);
        var jkNullBatch = JoinKey.FromBatchColumn(batch, 0, 2);
        Assert.True(JoinKey.Equals(in jkEmptyBatch, in jkEmptyVal, caseSensitive: true));
        Assert.False(JoinKey.Equals(in jkEmptyBatch, in jkNullBatch, caseSensitive: true));
        Assert.False(JoinKey.Equals(in jk1, JoinKey.FromValue(diff), caseSensitive: true));

        // Compound JoinKey (byte[], string) matches CompoundKey.CreateJoinKey hash
        var extra1 = new[] { JoinKey.FromValue("north") };
        var extra2 = new[] { JoinKey.FromValue("NORTH") };
        var hc1 = JoinKey.ComputeHashCode(1, in jk1, extra1, caseSensitive: false);
        var hc2 = JoinKey.ComputeHashCode(1, in jk2, extra2, caseSensitive: false);
        Assert.Equal(hc1, hc2);
        Assert.Equal(CompoundKey.CreateJoinKey(false, [a1, "north"], setIndex: 1).GetHashCode(), hc1);
    }

    // ---- 2. End-to-end GROUP BY, COUNT(DISTINCT), DISTINCT, JOIN, Set Operations ----

    [Theory]
    [InlineData(false, "Arrow", false)]
    [InlineData(true, "Arrow", false)]
    [InlineData(true, "Arrow", true)]
    [InlineData(true, "Json", false)]
    [InlineData(true, "Json", true)]
    public async Task GroupBy_BinaryKey_ParquetAndNonParquet_CoalescesEqualContentAcrossMemoryAndSpill(
        bool forceSpill,
        string spillFormat,
        bool encrypt)
    {
        var pqPath = PathOf($"bin_gb_{forceSpill}_{spillFormat}_{encrypt}.parquet");
        await WriteBinaryParquetAsync(pqPath);
        var escaped = pqPath.Replace("'", "''");

        await using var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();
        ConfigureMode(evaluator, forceSpill, spillFormat, encrypt);

        // Single-column GROUP BY over Parquet BINARY
        var res = await RunSqlAsync(evaluator, $"""
            CREATE CONNECTION pq AS PARQUET(PATH='{escaped}');
            SELECT bin_key, COUNT(*) AS cnt FROM pq.FILE GROUP BY bin_key;
            """);

        Assert.Equal(5, res.Rows.Count);
        var counts = res.Rows.ToDictionary(
            r => r["bin_key"] is null ? "<NULL>" : Convert.ToHexString(Assert.IsType<byte[]>(r["bin_key"])),
            r => Convert.ToDecimal(r["cnt"]));
        Assert.Equal(2m, counts["0102"]);
        Assert.Equal(1m, counts["010200"]);
        Assert.Equal(1m, counts["FF"]);
        Assert.Equal(2m, counts[""]);
        Assert.Equal(2m, counts["<NULL>"]);

        // Compound GROUP BY (bin_key, grp) over non-Parquet #temp table with independently allocated arrays
        await RegisterInMemoryBinaryTempAsync(evaluator, "#bin_mem",
            (1, [0x01, 0x02], "A", [0xAA]),
            (2, [0x01, 0x02], "A", [0xAA]),
            (3, [0x01, 0x02], "B", [0xBB]),
            (4, Array.Empty<byte>(), "E", Array.Empty<byte>()),
            (5, new byte[0], "E", new byte[0]),
            (6, null, "N", null),
            (7, null, "N", null));

        var compRes = await RunSqlAsync(evaluator, """
            SELECT bin_key, grp, COUNT(*) AS cnt FROM #bin_mem GROUP BY bin_key, grp;
            """);
        Assert.Equal(4, compRes.Rows.Count);
        var compCounts = compRes.Rows.ToDictionary(
            r => (r["bin_key"] is null ? "<NULL>" : Convert.ToHexString(Assert.IsType<byte[]>(r["bin_key"]))) + "|" + r["grp"],
            r => Convert.ToDecimal(r["cnt"]));
        Assert.Equal(2m, compCounts["0102|A"]);
        Assert.Equal(1m, compCounts["0102|B"]);
        Assert.Equal(2m, compCounts["|E"]);
        Assert.Equal(2m, compCounts["<NULL>|N"]);

        if (forceSpill)
            Assert.True(evaluator.Telemetry.TotalSpilledBytes > 0, "Expected forced spill to write bytes to disk.");
    }

    [Fact]
    public async Task CountDistinct_BinaryColumn_DeduplicatesEqualContentAndPreservesNonBinaryDistinct()
    {
        var pqPath = PathOf("bin_cnt_distinct.parquet");
        await WriteBinaryParquetAsync(pqPath);
        var escaped = pqPath.Replace("'", "''");

        await using var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();

        // Parquet BINARY: distinct non-null values are {0102}, {010200}, {FF}, {} => 4
        var pqRes = await RunSqlAsync(evaluator, $"""
            CREATE CONNECTION pq AS PARQUET(PATH='{escaped}');
            SELECT COUNT(DISTINCT bin_key) AS bin_cnt, COUNT(DISTINCT grp) AS grp_cnt FROM pq.FILE;
            """);
        var pqRow = Assert.Single(pqRes.Rows);
        Assert.Equal(4m, Convert.ToDecimal(pqRow["bin_cnt"]));
        Assert.Equal(4m, Convert.ToDecimal(pqRow["grp_cnt"]));

        // Non-Parquet #temp VARBINARY + non-binary preservation (strings, decimals, NULL)
        await RegisterInMemoryBinaryTempAsync(evaluator, "#bin_cd",
            (1, [0x0A, 0x0B], "x", null),
            (2, [0x0A, 0x0B], "x", null),
            (3, Array.Empty<byte>(), "y", null),
            (4, new byte[0], "y", null),
            (5, null, "z", null));
        var memRes = await RunSqlAsync(evaluator, """
            SELECT COUNT(DISTINCT bin_key) AS bin_cnt, COUNT(DISTINCT grp) AS str_cnt FROM #bin_cd;
            """);
        var memRow = Assert.Single(memRes.Rows);
        Assert.Equal(2m, Convert.ToDecimal(memRow["bin_cnt"]));
        Assert.Equal(3m, Convert.ToDecimal(memRow["str_cnt"]));
    }

    [Theory]
    [InlineData(false, "Arrow", false)]
    [InlineData(true, "Arrow", true)]
    [InlineData(true, "Json", true)]
    public async Task SelectDistinct_BinaryColumn_DeduplicatesEqualContentAcrossMemoryAndSpill(
        bool forceSpill,
        string spillFormat,
        bool encrypt)
    {
        var pqPath = PathOf($"bin_dist_{forceSpill}_{spillFormat}_{encrypt}.parquet");
        await WriteBinaryParquetAsync(pqPath);
        var escaped = pqPath.Replace("'", "''");

        await using var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();
        ConfigureMode(evaluator, forceSpill, spillFormat, encrypt);

        var res = await RunSqlAsync(evaluator, $"""
            CREATE CONNECTION pq AS PARQUET(PATH='{escaped}');
            SELECT DISTINCT bin_key FROM pq.FILE;
            """);

        Assert.Equal(5, res.Rows.Count);
        var keys = res.Rows.Select(r => r["bin_key"] is null ? "<NULL>" : Convert.ToHexString(Assert.IsType<byte[]>(r["bin_key"]))).ToHashSet();
        Assert.Equal(new HashSet<string> { "0102", "010200", "FF", "", "<NULL>" }, keys);
    }

    [Theory]
    [InlineData(false, "Arrow", false)]
    [InlineData(true, "Arrow", false)]
    [InlineData(true, "Arrow", true)]
    [InlineData(true, "Json", false)]
    [InlineData(true, "Json", true)]
    public async Task Join_BinaryKey_InMemoryAndExternalSpill_MatchesEqualContentAcrossArrowAndJson(
        bool forceSpill,
        string spillFormat,
        bool encrypt)
    {
        var pqPath = PathOf($"bin_join_{forceSpill}_{spillFormat}_{encrypt}.parquet");
        await WriteBinaryParquetAsync(pqPath);
        var escaped = pqPath.Replace("'", "''");

        await using var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();
        ConfigureMode(evaluator, forceSpill, spillFormat, encrypt);

        // Independently allocated right-side lookup table (#lookup)
        await RegisterInMemoryBinaryTempAsync(evaluator, "#lookup",
            (10, [0x01, 0x02], "MATCH_0102", [0x99]),
            (20, Array.Empty<byte>(), "MATCH_EMPTY", [0x88]),
            (30, null, "NULL_MUST_NOT_MATCH", null));

        // INNER JOIN: rows 1,2 match 0102; rows 5,6 match empty; NULL rows 7,8 must NOT match NULL
        var innerRes = await RunSqlAsync(evaluator, $"""
            CREATE CONNECTION pq AS PARQUET(PATH='{escaped}');
            SELECT p.id, p.bin_key, p.payload, l.grp AS match_label
            FROM pq.FILE p
            INNER JOIN #lookup l ON p.bin_key = l.bin_key
            ORDER BY p.id ASC;
            """);

        Assert.Equal(4, innerRes.Rows.Count);
        Assert.Equal(new[] { 1m, 2m, 5m, 6m }, innerRes.Rows.Select(r => Convert.ToDecimal(r["id"])).ToArray());
        Assert.All(innerRes.Rows, r => Assert.IsType<byte[]>(r["bin_key"]));
        Assert.All(innerRes.Rows, r => Assert.IsType<byte[]>(r["payload"]));

        // LEFT JOIN: preserves all 8 rows with NULL match_label on unmatched / NULL keys
        var leftRes = await RunSqlAsync(evaluator, """
            SELECT p.id, l.grp AS match_label
            FROM pq.FILE p
            LEFT JOIN #lookup l ON p.bin_key = l.bin_key
            ORDER BY p.id ASC;
            """);
        Assert.Equal(8, leftRes.Rows.Count);
        Assert.Equal("MATCH_0102", leftRes.Rows[0]["match_label"]);
        Assert.Null(leftRes.Rows[2]["match_label"]); // {010200} unmatched
        Assert.Equal("MATCH_EMPTY", leftRes.Rows[4]["match_label"]);
        Assert.Null(leftRes.Rows[6]["match_label"]); // NULL key must not match NULL

        if (forceSpill)
            Assert.True(evaluator.Telemetry.TotalSpilledBytes > 0, "Expected forced-spill ExternalJoinEngine to spill bytes to disk.");
    }

    [Fact]
    public async Task SetOperations_UnionIntersectExcept_BinaryRows_CompareByContent()
    {
        await using var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();

        await RegisterInMemoryBinaryTempAsync(evaluator, "#left_b",
            (1, [0x01, 0x02], "L", null),
            (2, [0x03], "L", null),
            (3, Array.Empty<byte>(), "L", null),
            (4, null, "L", null));

        await RegisterInMemoryBinaryTempAsync(evaluator, "#right_b",
            (1, [0x01, 0x02], "R", null),
            (2, [0x04], "R", null),
            (3, new byte[0], "R", null),
            (4, null, "R", null));

        var unionRes = await RunSqlAsync(evaluator, """
            SELECT bin_key FROM #left_b
            UNION
            SELECT bin_key FROM #right_b;
            """);
        var unionKeys = unionRes.Rows.Select(r => r["bin_key"] is null ? "<NULL>" : Convert.ToHexString(Assert.IsType<byte[]>(r["bin_key"]))).ToHashSet();
        Assert.Equal(5, unionRes.Rows.Count);
        Assert.Equal(new HashSet<string> { "0102", "03", "04", "", "<NULL>" }, unionKeys);

        var intersectRes = await RunSqlAsync(evaluator, """
            SELECT bin_key FROM #left_b
            INTERSECT
            SELECT bin_key FROM #right_b;
            """);
        var intersectKeys = intersectRes.Rows.Select(r => r["bin_key"] is null ? "<NULL>" : Convert.ToHexString(Assert.IsType<byte[]>(r["bin_key"]))).ToHashSet();
        Assert.Equal(3, intersectRes.Rows.Count);
        Assert.Equal(new HashSet<string> { "0102", "", "<NULL>" }, intersectKeys);

        var exceptRes = await RunSqlAsync(evaluator, """
            SELECT bin_key FROM #left_b
            EXCEPT
            SELECT bin_key FROM #right_b;
            """);
        var exceptRow = Assert.Single(exceptRes.Rows);
        Assert.Equal(new byte[] { 0x03 }, Assert.IsType<byte[]>(exceptRow["bin_key"]));
    }

    // ---- 3. Preservation controls (expected to pass even before fix) ----

    [Fact]
    public async Task PreservationControl_WherePredicatesAndWindowPartitionBy_BinaryColumns_PreserveContentSemantics()
    {
        var pqPath = PathOf("bin_preserve.parquet");
        await WriteBinaryParquetAsync(pqPath);
        var escaped = pqPath.Replace("'", "''");

        await using var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();

        // WHERE equality & NULL checks
        var eqRes = await RunSqlAsync(evaluator, $"""
            CREATE CONNECTION pq AS PARQUET(PATH='{escaped}');
            SELECT id FROM pq.FILE WHERE bin_key = CAST('0x0102' AS VARBINARY) ORDER BY id ASC;
            """);
        Assert.Equal(new[] { 1m, 2m }, eqRes.Rows.Select(r => Convert.ToDecimal(r["id"])).ToArray());

        var nullRes = await RunSqlAsync(evaluator, """
            SELECT id FROM pq.FILE WHERE bin_key IS NULL ORDER BY id ASC;
            """);
        Assert.Equal(new[] { 7m, 8m }, nullRes.Rows.Select(r => Convert.ToDecimal(r["id"])).ToArray());

        // WINDOW PARTITION BY binary column
        var winRes = await RunSqlAsync(evaluator, """
            SELECT id, COUNT(*) OVER (PARTITION BY bin_key) AS part_cnt
            FROM pq.FILE
            ORDER BY id ASC;
            """);
        Assert.Equal(8, winRes.Rows.Count);
        Assert.Equal(2m, Convert.ToDecimal(winRes.Rows[0]["part_cnt"])); // id 1: {0102}
        Assert.Equal(2m, Convert.ToDecimal(winRes.Rows[1]["part_cnt"])); // id 2: {0102}
        Assert.Equal(1m, Convert.ToDecimal(winRes.Rows[2]["part_cnt"])); // id 3: {010200}
        Assert.Equal(2m, Convert.ToDecimal(winRes.Rows[4]["part_cnt"])); // id 5: empty
        Assert.Equal(2m, Convert.ToDecimal(winRes.Rows[6]["part_cnt"])); // id 7: NULL
    }
}
