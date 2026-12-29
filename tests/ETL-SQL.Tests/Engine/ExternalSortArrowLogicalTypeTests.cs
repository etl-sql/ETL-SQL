using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;
using ETL_SQL.Engine.Spill;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// Regression and logical-type fidelity tests for Package 2 (UUID/Guid External Arrow Sort):
/// verifies <see cref="Guid"/> logical-type preservation across row-based Arrow spill chunks
/// (both plain <see cref="StringArray"/> and dictionary-encoded <see cref="DictionaryArray"/>),
/// <see cref="ExternalSortEngine"/> sort keys, compound sort keys, and non-key payload columns,
/// encryption ON/OFF, in-memory &amp; JSON parity, and runtime checks for <see cref="DateTimeOffset"/>,
/// <see cref="TimeSpan"/>, and <see cref="DateOnly"/>.
/// </summary>
public sealed class ExternalSortArrowLogicalTypeTests : IDisposable
{
    private readonly string _dir;

    public ExternalSortArrowLogicalTypeTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ETLSQL-Pkg2Uuid-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static async Task<DataTable> RunSqlAsync(Evaluator evaluator, string sql)
    {
        var lexer = new Lexer(sql);
        var parser = new Parser(lexer.Tokenize(), sql);
        await evaluator.Evaluate(parser.Parse());
        return Assert.IsType<DataTable>(evaluator.LastResult);
    }

    private static async IAsyncEnumerable<DataTable> SingleBatchAsync(DataTable table)
    {
        yield return table;
        await Task.CompletedTask;
    }

    private static async Task RegisterTempAsync(Evaluator evaluator, string name, DataTable table)
    {
        var ds = new InMemoryDataSource();
        await ds.WriteBatches(SingleBatchAsync(table));
        evaluator.Connections[name] = ds;
    }

    private static void ConfigureSortMode(Evaluator evaluator, bool forceSpill, string spillFormat, bool encrypt)
    {
        evaluator.SpillFormat = spillFormat;
        evaluator.SpillEncryptionEnabled = encrypt;
        evaluator.SpillCompressionEnabled = encrypt;
        evaluator.TelemetryEnabled = true;
        evaluator.ExternalSortChunkSize = forceSpill ? 2 : 100_000;
        evaluator.TempTableSpillThresholdRows = 100_000;
    }

    private static async Task<DataTable> CreateUuidDatasetAsync()
    {
        var g1 = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var g2 = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var g3 = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var g4 = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

        var table = new DataTable();
        table.SetColumns(["seq", "grp", "id_guid", "payload_guid"]);
        (decimal seq, string grp, Guid? id, Guid? payload)[] rows =
        [
            (1m, "B", g3, g4),
            (2m, "A", g2, g1),
            (3m, "A", g2, g3), // repeated UUID
            (4m, "B", null, null),
            (5m, "A", g4, g2),
            (6m, "B", g1, g1),
            (7m, "A", null, g4)
        ];

        foreach (var (seq, grp, id, payload) in rows)
        {
            var r = table.NewRow();
            r["seq"] = seq;
            r["grp"] = grp;
            r["id_guid"] = id;
            r["payload_guid"] = payload;
            await table.AddRowAsync(r);
        }
        return table;
    }

    private Mock<IExecutionContext> CreateSpillContext(bool encrypt)
    {
        var context = new Mock<IExecutionContext>();
        context.SetupGet(c => c.AdaptiveMetrics).Returns(new global::ETL_SQL.Core.Adaptive.AdaptiveRuntimeMetrics());
        context.SetupProperty(c => c.SpillFormat, "Arrow");
        context.SetupProperty(c => c.SpillEncryptionEnabled, encrypt);
        context.SetupProperty(c => c.SpillCompressionEnabled, encrypt);
        context.SetupGet(c => c.SessionStateManager).Returns(new NullSessionStateManager());
        context.SetupGet(c => c.IsPersistentSession).Returns(false);
        context.SetupGet(c => c.SessionRoot).Returns(_dir);
        context.SetupGet(c => c.SessionId).Returns("pkg2-uuid");
        context.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
        return context;
    }

    // ---- 1. ExternalSortEngine UUID as primary sort key, compound key, and payload ----

    [Theory]
    [InlineData(false, "Arrow", false)]
    [InlineData(true, "Arrow", false)]
    [InlineData(true, "Arrow", true)]
    [InlineData(true, "Json", false)]
    [InlineData(true, "Json", true)]
    public async Task ExternalSort_UuidPrimarySortKeyAndPayload_PreservesGuidTypeAndOrderAcrossMemoryAndSpill(
        bool forceSpill,
        string spillFormat,
        bool encrypt)
    {
        await using var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();
        ConfigureSortMode(evaluator, forceSpill, spillFormat, encrypt);
        await RegisterTempAsync(evaluator, "#u", await CreateUuidDatasetAsync());

        // 1. Primary sort key ASC + non-key payload_guid
        var asc = await RunSqlAsync(evaluator, """
            SELECT seq, id_guid, payload_guid FROM #u ORDER BY id_guid ASC, seq ASC;
            """);
        Assert.Equal(7, asc.Rows.Count);
        Assert.Null(asc.Rows[0]["id_guid"]);
        Assert.Null(asc.Rows[1]["id_guid"]);
        var nonNullAsc = asc.Rows.Skip(2).Select(r => Assert.IsType<Guid>(r["id_guid"])).ToArray();
        Assert.Equal(
            [
                Guid.Parse("00000000-0000-0000-0000-000000000001"),
                Guid.Parse("11111111-2222-3333-4444-555555555555"),
                Guid.Parse("11111111-2222-3333-4444-555555555555"),
                Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
                Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")
            ],
            nonNullAsc);
        // Verify payload_guid retained Guid runtime type (not string)
        foreach (var r in asc.Rows.Where(r => r["payload_guid"] != null))
            Assert.IsType<Guid>(r["payload_guid"]);

        // 2. Primary sort key DESC
        var desc = await RunSqlAsync(evaluator, """
            SELECT seq, id_guid FROM #u WHERE id_guid IS NOT NULL ORDER BY id_guid DESC, seq ASC;
            """);
        Assert.Equal(5, desc.Rows.Count);
        Assert.Equal(
            [
                Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"),
                Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
                Guid.Parse("11111111-2222-3333-4444-555555555555"),
                Guid.Parse("11111111-2222-3333-4444-555555555555"),
                Guid.Parse("00000000-0000-0000-0000-000000000001")
            ],
            desc.Rows.Select(r => Assert.IsType<Guid>(r["id_guid"])).ToArray());

        // 3. Compound sort key (grp ASC, id_guid DESC)
        var compound = await RunSqlAsync(evaluator, """
            SELECT seq, grp, id_guid FROM #u WHERE id_guid IS NOT NULL ORDER BY grp ASC, id_guid DESC, seq ASC;
            """);
        Assert.Equal(5, compound.Rows.Count);
        Assert.Equal(new[] { "A", "A", "A", "B", "B" }, compound.Rows.Select(r => Assert.IsType<string>(r["grp"])).ToArray());
        Assert.Equal(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), Assert.IsType<Guid>(compound.Rows[0]["id_guid"]));
        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), Assert.IsType<Guid>(compound.Rows[1]["id_guid"]));
        Assert.Equal(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), Assert.IsType<Guid>(compound.Rows[3]["id_guid"]));
        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-000000000001"), Assert.IsType<Guid>(compound.Rows[4]["id_guid"]));

        // 4. UUID solely as non-key payload column (sorting by seq DESC)
        var payloadOnly = await RunSqlAsync(evaluator, """
            SELECT seq, id_guid, payload_guid FROM #u ORDER BY seq DESC;
            """);
        Assert.Equal(7, payloadOnly.Rows.Count);
        Assert.Equal(7m, Convert.ToDecimal(payloadOnly.Rows[0]["seq"]));
        Assert.Null(payloadOnly.Rows[0]["id_guid"]);
        Assert.Equal(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), Assert.IsType<Guid>(payloadOnly.Rows[0]["payload_guid"]));
        Assert.Equal(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), Assert.IsType<Guid>(payloadOnly.Rows[6]["id_guid"]));

        if (forceSpill)
            Assert.True(evaluator.Telemetry.TotalSpilledBytes > 0, "Expected forced ExternalSortEngine execution to spill bytes to disk.");
    }

    // ---- 2. Direct Arrow StringArray & actual DictionaryArray verification ----

    [Fact]
    public async Task ArrowSpill_RowWriter_PlainStringArray_GuidRoundTripsViaRowsSortKeysAndColumnBatch()
    {
        var g1 = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var g2 = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var context = CreateSpillContext(encrypt: false);

        using var store = new SpillStore(context.Object);
        const string chunk = "uuid_plain.tmp";
        await using (var writer = await store.CreateWriterAsync(chunk))
        {
            await writer.WriteRowAsync(new Row { ["__sk_0"] = g1, ["payload"] = g2 });
            await writer.WriteRowAsync(new Row { ["__sk_0"] = null, ["payload"] = null });
            await writer.WriteRowAsync(new Row { ["__sk_0"] = g2, ["payload"] = g1 });
        }

        // Verify actual physical Arrow representation is StringType
        var chunkPath = Path.Combine(store.RootPath, chunk);
        await using (var fs = File.OpenRead(chunkPath))
        using (var ipc = new ArrowStreamReader(fs))
        {
            var rawBatch = await ipc.ReadNextRecordBatchAsync();
            Assert.NotNull(rawBatch);
            Assert.IsType<StringType>(rawBatch!.Schema.FieldsList[0].DataType);
            Assert.IsType<StringType>(rawBatch.Schema.FieldsList[1].DataType);
        }

        // 1. Row read path (ExtractValue)
        await using (var reader = await store.CreateReaderAsync(chunk))
        {
            var rows = await reader.AsEnumerableAsync().ToListAsync();
            Assert.Equal(3, rows.Count);
            Assert.Equal(g1, Assert.IsType<Guid>(rows[0]["__sk_0"]));
            Assert.Equal(g2, Assert.IsType<Guid>(rows[0]["payload"]));
            Assert.Null(rows[1]["__sk_0"]);
            Assert.Null(rows[1]["payload"]);
            Assert.Equal(g2, Assert.IsType<Guid>(rows[2]["__sk_0"]));
        }

        // 2. Sort-key read path (ISortSpillReader -> ExtractSortKey)
        await using (var reader = await store.CreateReaderAsync(chunk))
        {
            var sortReader = Assert.IsAssignableFrom<ISortSpillReader>(reader);
            Assert.True(sortReader.SupportsSortFastPath);
            Assert.True(await sortReader.MoveToNextBatchAsync());
            Assert.True(sortReader.TryReadBufferedSortRow(
                ["__sk_0"],
                ["__sk_0"],
                stripSentinelColumns: true,
                out var r0,
                out var k0,
                Span<SortKey>.Empty));
            Assert.Equal(SortKeyKind.Other, k0.Kind);
            Assert.Equal(g1, Assert.IsType<Guid>(k0.RawObject));
            Assert.Equal(g2, Assert.IsType<Guid>(r0!["payload"]));
        }

        // 3. ColumnBatch read path (ConvertArray)
        await using (var reader = await store.CreateReaderAsync(chunk))
        {
            var colReader = Assert.IsAssignableFrom<ETL_SQL.Core.Spill.IColumnarSpillReader>(reader);
            var batches = new List<ColumnBatch>();
            await foreach (var cb in colReader.AsColumnBatchesAsync())
                batches.Add(cb);
            try
            {
                Assert.NotEmpty(batches);
                var col0Values = new List<object?>();
                foreach (var cb in batches)
                {
                    Assert.IsType<ColumnBuffer<Guid>>(cb.Columns[0]);
                    Assert.IsType<ColumnBuffer<Guid>>(cb.Columns[1]);
                    for (int rowIdx = 0; rowIdx < cb.RowCount; rowIdx++)
                        col0Values.Add(cb.Columns[0].GetBoxedValue(rowIdx));
                }
                Assert.Equal(3, col0Values.Count);
                Assert.Equal(g1, Assert.IsType<Guid>(col0Values[0]));
                Assert.Null(col0Values[1]);
                Assert.Equal(g2, Assert.IsType<Guid>(col0Values[2]));
            }
            finally
            {
                foreach (var cb in batches) cb.Dispose();
            }
        }
    }

    [Fact]
    public async Task ArrowSpill_ActualDictionaryArray_UuidRestoresGuidViaRowsSortKeysAndColumnBatch()
    {
        var g1 = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var g2 = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var context = CreateSpillContext(encrypt: false);

        using var store = new SpillStore(context.Object);
        const string chunk = "uuid_dict.tmp";
        var chunkPath = Path.Combine(store.RootPath, chunk);

        // Explicitly construct an Arrow IPC chunk whose UUID columns use DictionaryType
        var dictType = new DictionaryType(Int32Type.Default, StringType.Default, ordered: false);
        var schema = new Schema(
            new[]
            {
                new Field("__sk_0", dictType, nullable: true),
                new Field("payload", dictType, nullable: true)
            },
            new Dictionary<string, string>
            {
                ["etlsql.spill.schema_version"] = "1",
                ["etlsql.spill.column.0.logical_type"] = "UUID",
                ["etlsql.spill.column.1.logical_type"] = "UUID"
            });

        var dictBuilder0 = new StringArray.Builder();
        dictBuilder0.Append(g1.ToString("D"));
        dictBuilder0.Append(g2.ToString("D"));
        var idxBuilder0 = new Int32Array.Builder();
        idxBuilder0.Append(0);
        idxBuilder0.AppendNull();
        idxBuilder0.Append(1);
        idxBuilder0.Append(0);
        var dictArray0 = new DictionaryArray(dictType, idxBuilder0.Build(), dictBuilder0.Build());

        var dictBuilder1 = new StringArray.Builder();
        dictBuilder1.Append(g2.ToString("D"));
        dictBuilder1.Append(g1.ToString("D"));
        var idxBuilder1 = new Int32Array.Builder();
        idxBuilder1.Append(0);
        idxBuilder1.Append(1);
        idxBuilder1.AppendNull();
        idxBuilder1.Append(0);
        var dictArray1 = new DictionaryArray(dictType, idxBuilder1.Build(), dictBuilder1.Build());

        await using (var fs = File.Create(chunkPath))
        using (var ipcWriter = new ArrowStreamWriter(fs, schema, leaveOpen: false))
        {
            await ipcWriter.WriteStartAsync();
            await ipcWriter.WriteRecordBatchAsync(new RecordBatch(schema, [dictArray0, dictArray1], 4));
            await ipcWriter.WriteEndAsync();
        }

        // Verify actual on-disk Arrow column type is DictionaryType
        await using (var fs = File.OpenRead(chunkPath))
        using (var ipc = new ArrowStreamReader(fs))
        {
            var rawBatch = await ipc.ReadNextRecordBatchAsync();
            Assert.NotNull(rawBatch);
            Assert.IsType<DictionaryType>(rawBatch!.Schema.FieldsList[0].DataType);
            Assert.IsType<DictionaryType>(rawBatch.Schema.FieldsList[1].DataType);
        }

        // 1. Row read path (ExtractValue)
        await using (var reader = await store.CreateReaderAsync(chunk))
        {
            var rows = await reader.AsEnumerableAsync().ToListAsync();
            Assert.Equal(4, rows.Count);
            Assert.Equal(g1, Assert.IsType<Guid>(rows[0]["__sk_0"]));
            Assert.Equal(g2, Assert.IsType<Guid>(rows[0]["payload"]));
            Assert.Null(rows[1]["__sk_0"]);
            Assert.Equal(g1, Assert.IsType<Guid>(rows[1]["payload"]));
            Assert.Equal(g2, Assert.IsType<Guid>(rows[2]["__sk_0"]));
            Assert.Null(rows[2]["payload"]);
            Assert.Equal(g1, Assert.IsType<Guid>(rows[3]["__sk_0"]));
        }

        // 2. Sort-key read path (ExtractSortKey)
        await using (var reader = await store.CreateReaderAsync(chunk))
        {
            var sortReader = Assert.IsAssignableFrom<ISortSpillReader>(reader);
            Assert.True(sortReader.SupportsSortFastPath);
            Assert.True(await sortReader.MoveToNextBatchAsync());
            Assert.True(sortReader.TryReadBufferedSortRow(
                ["__sk_0"],
                ["__sk_0"],
                stripSentinelColumns: true,
                out var r0,
                out var k0,
                Span<SortKey>.Empty));
            Assert.Equal(SortKeyKind.Other, k0.Kind);
            Assert.Equal(g1, Assert.IsType<Guid>(k0.RawObject));
            Assert.Equal(g2, Assert.IsType<Guid>(r0!["payload"]));
        }

        // 3. ColumnBatch read path (ConvertArray)
        await using (var reader = await store.CreateReaderAsync(chunk))
        {
            var colReader = Assert.IsAssignableFrom<ETL_SQL.Core.Spill.IColumnarSpillReader>(reader);
            var batches = new List<ColumnBatch>();
            await foreach (var cb in colReader.AsColumnBatchesAsync())
                batches.Add(cb);
            try
            {
                Assert.NotEmpty(batches);
                var col0Values = new List<object?>();
                foreach (var cb in batches)
                {
                    Assert.IsType<ColumnBuffer<Guid>>(cb.Columns[0]);
                    Assert.IsType<ColumnBuffer<Guid>>(cb.Columns[1]);
                    for (int rowIdx = 0; rowIdx < cb.RowCount; rowIdx++)
                        col0Values.Add(cb.Columns[0].GetBoxedValue(rowIdx));
                }
                Assert.Equal(4, col0Values.Count);
                Assert.Equal(g1, Assert.IsType<Guid>(col0Values[0]));
                Assert.Null(col0Values[1]);
                Assert.Equal(g2, Assert.IsType<Guid>(col0Values[2]));
                Assert.Equal(g1, Assert.IsType<Guid>(col0Values[3]));
            }
            finally
            {
                foreach (var cb in batches) cb.Dispose();
            }
        }
    }

    // ---- 3. Runtime investigation of DateTimeOffset, TimeSpan, and DateOnly in ExternalSortEngine Arrow spill ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalSort_ArrowSpill_DateTimeOffsetTimeSpanAndDateOnly_PreserveExactLogicalTypesAndValues(bool encrypt)
    {
        var dto1 = new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.FromMinutes(330)).AddTicks(1234567); // +05:30
        var dto2 = new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.FromHours(-4)).AddTicks(7654321);   // -04:00
        var dto3 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var ts1 = TimeSpan.FromTicks(-123456789); // negative
        var ts2 = new TimeSpan(2, 3, 4, 5, 678);  // > 24 hours
        var ts3 = TimeSpan.Zero;

        var d1 = new DateOnly(2026, 1, 15);
        var d2 = new DateOnly(2025, 12, 31);
        var d3 = new DateOnly(2026, 12, 9);

        var table = new DataTable();
        table.SetColumns(["seq", "dto", "ts", "dt_only"]);
        (decimal seq, DateTimeOffset? dto, TimeSpan? ts, DateOnly? d)[] data =
        [
            (1m, dto1, ts1, d1),
            (2m, dto2, ts2, d2),
            (3m, null, null, null),
            (4m, dto3, ts3, d3),
            (5m, dto1, ts2, d1)
        ];
        foreach (var (seq, dto, ts, d) in data)
        {
            var r = table.NewRow();
            r["seq"] = seq;
            r["dto"] = dto;
            r["ts"] = ts;
            r["dt_only"] = d;
            await table.AddRowAsync(r);
        }

        await using var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();
        ConfigureSortMode(evaluator, forceSpill: true, spillFormat: "Arrow", encrypt: encrypt);
        await RegisterTempAsync(evaluator, "#temporal", table);

        // Sort by seq ASC while carrying DateTimeOffset, TimeSpan, and DateOnly through Arrow spill
        var bySeq = await RunSqlAsync(evaluator, """
            SELECT seq, dto, ts, dt_only FROM #temporal ORDER BY seq ASC;
            """);
        Assert.Equal(5, bySeq.Rows.Count);
        Assert.Equal(ts1, Assert.IsType<TimeSpan>(bySeq.Rows[0]["ts"]));
        Assert.Equal(ts2, Assert.IsType<TimeSpan>(bySeq.Rows[1]["ts"]));
        Assert.Null(bySeq.Rows[2]["ts"]);
        Assert.Equal(ts3, Assert.IsType<TimeSpan>(bySeq.Rows[3]["ts"]));

        // Verify DateTimeOffset exact offset preservation (not collapsed to UTC/DateTime)
        var rowSeq1 = bySeq.Rows[0];
        var actualDto1 = Assert.IsType<DateTimeOffset>(rowSeq1["dto"]);
        Assert.Equal(dto1.UtcTicks, actualDto1.UtcTicks);
        Assert.Equal(dto1.Offset, actualDto1.Offset);

        var rowSeq2 = bySeq.Rows[1];
        var actualDto2 = Assert.IsType<DateTimeOffset>(rowSeq2["dto"]);
        Assert.Equal(dto2.UtcTicks, actualDto2.UtcTicks);
        Assert.Equal(dto2.Offset, actualDto2.Offset);

        // Verify DateOnly preservation
        Assert.Equal(d1, Assert.IsType<DateOnly>(rowSeq1["dt_only"]));
        Assert.Equal(d2, Assert.IsType<DateOnly>(rowSeq2["dt_only"]));

        // Sort by DateTimeOffset DESC
        var byDto = await RunSqlAsync(evaluator, """
            SELECT seq, dto FROM #temporal WHERE dto IS NOT NULL ORDER BY dto DESC, seq ASC;
            """);
        Assert.Equal(4, byDto.Rows.Count);
        Assert.All(byDto.Rows, r => Assert.IsType<DateTimeOffset>(r["dto"]));
        Assert.True(evaluator.Telemetry.TotalSpilledBytes > 0);
    }
}
