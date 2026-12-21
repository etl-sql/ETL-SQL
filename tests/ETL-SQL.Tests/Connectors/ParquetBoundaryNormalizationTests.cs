using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Parquet;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using ETL_SQL.Infrastructure.Sqlite;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Parquet;
using Parquet.Data;
using Parquet.File.Values.Primitives;
using Parquet.Schema;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// Regression and boundary-normalization tests for GitHub #176 (FND-011):
/// verifies Parquet connector values are normalized to engine-supported CLR types at the connector
/// boundary, preserving string/binary/null/numeric/date-time semantics, rejecting unsupported types
/// and lossy decimal precision explicitly, and matching across in-memory, Arrow spill, JSON spill,
/// and encrypted session persistence.
/// </summary>
[Trait("Connector", "PARQUET")]
[Trait("CertificationClass", "LocalRealIntegration")]
public sealed class ParquetBoundaryNormalizationTests : IDisposable
{
    private readonly string _dir;

    public ParquetBoundaryNormalizationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ETLSQL-PQ176-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string PathOf(string name) => Path.Combine(_dir, name);

    private static async Task<List<Row>> ReadAllAsync(string path)
    {
        var ds = new ParquetDataSource(SystemExecutionContext.Instance, path);
        var rows = new List<Row>();
        await foreach (var batch in ds.ReadBatches())
            rows.AddRange(batch.Rows);
        return rows;
    }

    private static async Task<DataTable> ReadSingleTableAsync(string path)
    {
        var ds = new ParquetDataSource(SystemExecutionContext.Instance, path);
        var table = new DataTable();
        bool schemaSet = false;
        await foreach (var batch in ds.ReadBatches())
        {
            if (!schemaSet)
            {
                table.SetColumns(batch.ColumnNames);
                schemaSet = true;
            }
            foreach (var row in batch.Rows)
                await table.AddRowAsync(row);
        }
        return table;
    }

    private static async Task WriteMiniParquetAsync(string path)
    {
        var schema = new ParquetSchema(
            new DataField<long>("id", nullable: false),
            new DataField<string>("grp", nullable: true),
            new DataField<double>("val", nullable: false));

        await using var stream = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, stream);
        using var rg = writer.CreateRowGroup();
        var fields = schema.GetDataFields();
        await rg.WriteAsync(fields[0], new ReadOnlyMemory<long>([1L, 2L, 3L, 4L]), null, null, CancellationToken.None);
        await rg.WriteAsync(fields[1], new List<string?> { "NORTH", "NORTH", "SOUTH", "SOUTH" }, null);
        await rg.WriteAsync(fields[2], new ReadOnlyMemory<double>([1.5, 2.5, 3.5, 4.5]), null, null, CancellationToken.None);
    }

    private static async Task WriteMiniWithNullsParquetAsync(string path)
    {
        var schema = new ParquetSchema(
            new DataField<long>("id", nullable: false),
            new DataField<string>("grp", nullable: true),
            new DataField<double?>("val"));

        await using var stream = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, stream);
        using var rg = writer.CreateRowGroup();
        var fields = schema.GetDataFields();
        await rg.WriteAsync(fields[0], new ReadOnlyMemory<long>([1L, 2L, 3L, 4L, 5L, 6L]), null, null, CancellationToken.None);
        await rg.WriteAsync(fields[1], new List<string?> { "NORTH", "NORTH", "SOUTH", "SOUTH", null, "" }, null);
        await rg.WriteAsync(fields[2], new ReadOnlyMemory<double?>([1.5, 2.5, 3.5, 4.5, null, 0.0]), null, null, CancellationToken.None);
    }

    private static async Task<ServiceProvider> BuildServicesAsync()
    {
        var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        await Task.CompletedTask;
        return sp;
    }

    private static async Task<DataTable> RunSqlAsync(
        Evaluator evaluator,
        string sql)
    {
        var lexer = new Lexer(sql);
        var parser = new Parser(lexer.Tokenize(), sql);
        await evaluator.Evaluate(parser.Parse());
        return Assert.IsType<DataTable>(evaluator.LastResult);
    }

    private static void ConfigureExecutionMode(
        Evaluator evaluator,
        bool forceSpill,
        string spillFormat,
        bool spillEncryption)
    {
        evaluator.SpillFormat = spillFormat;
        evaluator.SpillEncryptionEnabled = spillEncryption;
        evaluator.SpillCompressionEnabled = spillEncryption;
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

    // ---- 1. Connector boundary normalization across supported logical types ----

    [Fact]
    public async Task ReadBatches_StringAndBinaryColumns_NormalizeToStringAndByteArray()
    {
        var path = PathOf("str_bin.parquet");
        var schema = new ParquetSchema(
            new DataField<string>("s_null", nullable: true),
            new DataField<string>("s_req", nullable: false),
            new DataField<byte[]>("b_null", nullable: true),
            new DataField<byte[]>("b_req", nullable: false));

        await using (var stream = File.Create(path))
        await using (var writer = await ParquetWriter.CreateAsync(schema, stream))
        using (var rg = writer.CreateRowGroup())
        {
            var fields = schema.GetDataFields();
            await rg.WriteAsync(fields[0], new List<string?> { "NORTH", "", "café", null }, null);
            await rg.WriteAsync(fields[1], new List<string> { "A", "B", "C", "D" }, null);
            await rg.WriteAsync(fields[2], new List<byte[]?> { new byte[] { 0x01, 0x02, 0xFF }, Array.Empty<byte>(), new byte[] { 0x00 }, null }, null);
            await rg.WriteAsync(fields[3], new List<byte[]> { new byte[] { 0xAA }, new byte[] { 0xBB }, new byte[] { 0xCC }, new byte[] { 0xDD } }, null);
        }

        var table = await ReadSingleTableAsync(path);
        Assert.Equal(4, table.Rows.Count);

        Assert.Equal("NORTH", Assert.IsType<string>(table.Rows[0]["s_null"]));
        Assert.Equal("", Assert.IsType<string>(table.Rows[1]["s_null"]));
        Assert.Equal("café", Assert.IsType<string>(table.Rows[2]["s_null"]));
        Assert.Null(table.Rows[3]["s_null"]);

        Assert.Equal("A", Assert.IsType<string>(table.Rows[0]["s_req"]));
        Assert.Equal("D", Assert.IsType<string>(table.Rows[3]["s_req"]));

        Assert.Equal(new byte[] { 0x01, 0x02, 0xFF }, Assert.IsType<byte[]>(table.Rows[0]["b_null"]));
        Assert.Equal(Array.Empty<byte>(), Assert.IsType<byte[]>(table.Rows[1]["b_null"]));
        Assert.Equal(new byte[] { 0x00 }, Assert.IsType<byte[]>(table.Rows[2]["b_null"]));
        Assert.Null(table.Rows[3]["b_null"]);

        Assert.Equal(new byte[] { 0xAA }, Assert.IsType<byte[]>(table.Rows[0]["b_req"]));
        Assert.Equal(new byte[] { 0xDD }, Assert.IsType<byte[]>(table.Rows[3]["b_req"]));

        // Must convert cleanly to native ColumnBatch (Arrow spill boundary) without NotSupportedException.
        using var batch = ColumnBatchAdapter.FromDataTable(table);
        Assert.Equal(4, batch.RowCount);
    }

    [Fact]
    public async Task ReadBatches_SupportedNumericLogicalAndDateTimeTypes_NormalizeCleanlyForEngineAndArrow()
    {
        var path = PathOf("all_supported.parquet");
        var dtUtc = new DateTime(2026, 6, 15, 14, 30, 45, DateTimeKind.Utc);
        var dateOnly = new DateOnly(2026, 6, 15);
        var timeSpan = new TimeSpan(0, 14, 30, 45, 123);
        var guid = Guid.Parse("11111111-2222-3333-4444-555555555555");

        var schema = new ParquetSchema(
            new DataField<sbyte?>("i8"),
            new DataField<short?>("i16"),
            new DataField<int?>("i32"),
            new DataField<long?>("i64"),
            new DataField<byte?>("u8"),
            new DataField<ushort?>("u16"),
            new DataField<uint?>("u32"),
            new DataField<ulong?>("u64"),
            new DataField<float?>("f32"),
            new DataField<double?>("f64"),
            new DataField<bool?>("b"),
            new DecimalDataField("dec18", 18, 4, isNullable: true),
            new DataField<DateOnly?>("d_only"),
            new DataField<DateTime?>("ts"),
            new DataField<TimeSpan?>("tm_span"),
            new DataField<TimeOnly?>("tm_only"),
            new DataField<Guid?>("uuid"));

        await using (var stream = File.Create(path))
        await using (var writer = await ParquetWriter.CreateAsync(schema, stream))
        using (var rg = writer.CreateRowGroup())
        {
            var f = schema.GetDataFields();
            await rg.WriteAsync(f[0], new ReadOnlyMemory<sbyte?>([sbyte.MinValue, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[1], new ReadOnlyMemory<short?>([short.MinValue, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[2], new ReadOnlyMemory<int?>([int.MinValue, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[3], new ReadOnlyMemory<long?>([long.MaxValue, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[4], new ReadOnlyMemory<byte?>([byte.MaxValue, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[5], new ReadOnlyMemory<ushort?>([ushort.MaxValue, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[6], new ReadOnlyMemory<uint?>([uint.MaxValue, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[7], new ReadOnlyMemory<ulong?>([ulong.MaxValue, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[8], new ReadOnlyMemory<float?>([1.25f, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[9], new ReadOnlyMemory<double?>([3.141592653589793, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[10], new ReadOnlyMemory<bool?>([true, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[11], new ReadOnlyMemory<decimal?>([12345678901234.5678m, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[12], new ReadOnlyMemory<DateOnly?>([dateOnly, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[13], new ReadOnlyMemory<DateTime?>([dtUtc, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[14], new ReadOnlyMemory<TimeSpan?>([timeSpan, null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[15], new ReadOnlyMemory<TimeOnly?>([new TimeOnly(14, 30, 45), null]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[16], new ReadOnlyMemory<Guid?>([guid, null]), null, null, CancellationToken.None);
        }

        var table = await ReadSingleTableAsync(path);
        Assert.Equal(2, table.Rows.Count);

        var r0 = table.Rows[0];
        var r1 = table.Rows[1];

        Assert.Equal((decimal)sbyte.MinValue, Convert.ToDecimal(r0["i8"]));
        Assert.Equal((decimal)short.MinValue, Convert.ToDecimal(r0["i16"]));
        Assert.Equal((decimal)int.MinValue, Convert.ToDecimal(r0["i32"]));
        Assert.Equal((decimal)long.MaxValue, Convert.ToDecimal(r0["i64"]));
        Assert.Equal((decimal)byte.MaxValue, Convert.ToDecimal(r0["u8"]));
        Assert.Equal((decimal)ushort.MaxValue, Convert.ToDecimal(r0["u16"]));
        Assert.Equal((decimal)uint.MaxValue, Convert.ToDecimal(r0["u32"]));
        Assert.Equal((decimal)ulong.MaxValue, Convert.ToDecimal(r0["u64"]));
        Assert.Equal(1.25, Convert.ToDouble(r0["f32"]));
        Assert.Equal(3.141592653589793, Convert.ToDouble(r0["f64"]));
        Assert.True(Assert.IsType<bool>(r0["b"]));
        Assert.Equal(12345678901234.5678m, Assert.IsType<decimal>(r0["dec18"]));
        Assert.Equal(dtUtc, Assert.IsType<DateTime>(r0["ts"]));
        Assert.Equal(timeSpan, Assert.IsType<TimeSpan>(r0["tm_span"]));
        Assert.Equal(new TimeSpan(14, 30, 45), Assert.IsType<TimeSpan>(r0["tm_only"]));
        Assert.Equal(guid, Assert.IsType<Guid>(r0["uuid"]));

        // Date column preserves logical date value
        if (r0["d_only"] is DateOnly dVal)
            Assert.Equal(dateOnly, dVal);
        else
            Assert.Equal(dateOnly.ToDateTime(TimeOnly.MinValue), Assert.IsType<DateTime>(r0["d_only"]));

        // All row 1 values must be null
        foreach (var col in table.ColumnNames)
            Assert.Null(r1[col]);

        // Every normalized column must convert cleanly to native Arrow ColumnBatch!
        using var batch = ColumnBatchAdapter.FromDataTable(table);
        Assert.Equal(2, batch.RowCount);
    }

    [Fact]
    public async Task ReadBatches_NonNullableNumericTimeOnlyAndBigDecimal_NormalizeCleanlyForEngineAndArrow()
    {
        var path = PathOf("nonnull_all.parquet");
        var decField = new BigDecimalDataField("dec_req", precision: 38, scale: 10, isNullable: false);
        var schema = new ParquetSchema(
            new DataField<sbyte>("i8_req", nullable: false),
            new DataField<ushort>("u16_req", nullable: false),
            new DataField<uint>("u32_req", nullable: false),
            new DataField<ulong>("u64_req", nullable: false),
            new DataField<TimeOnly>("tm_req", nullable: false),
            decField);

        // 1234567890123456789012345678.0000000000 has >96-bit unscaled mantissa due to 10 trailing zeros,
        // but mathematically fits losslessly in .NET decimal!
        var paddedExact = new BigDecimal(BigInteger.Parse("12345678901234567890123456780000000000"), 38, 10);

        await using (var stream = File.Create(path))
        await using (var writer = await ParquetWriter.CreateAsync(schema, stream, new ParquetOptions { UseBigDecimal = true }))
        using (var rg = writer.CreateRowGroup())
        {
            var f = schema.GetDataFields();
            await rg.WriteAsync(f[0], new ReadOnlyMemory<sbyte>([sbyte.MinValue, sbyte.MaxValue]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[1], new ReadOnlyMemory<ushort>([0, ushort.MaxValue]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[2], new ReadOnlyMemory<uint>([0u, uint.MaxValue]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[3], new ReadOnlyMemory<ulong>([0UL, ulong.MaxValue]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[4], new ReadOnlyMemory<TimeOnly>([new TimeOnly(0, 0, 0), new TimeOnly(23, 59, 59)]), null, null, CancellationToken.None);
            await rg.WriteAsync(f[5], new ReadOnlyMemory<BigDecimal>([paddedExact, BigDecimal.FromDecimal(-42.5m, 38, 10)]), null, null, CancellationToken.None);
        }

        var table = await ReadSingleTableAsync(path);
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal((short)sbyte.MinValue, Assert.IsType<short>(table.Rows[0]["i8_req"]));
        Assert.Equal((int)ushort.MaxValue, Assert.IsType<int>(table.Rows[1]["u16_req"]));
        Assert.Equal((long)uint.MaxValue, Assert.IsType<long>(table.Rows[1]["u32_req"]));
        Assert.Equal((decimal)ulong.MaxValue, Assert.IsType<decimal>(table.Rows[1]["u64_req"]));
        Assert.Equal(new TimeSpan(23, 59, 59), Assert.IsType<TimeSpan>(table.Rows[1]["tm_req"]));
        Assert.Equal(1234567890123456789012345678m, Assert.IsType<decimal>(table.Rows[0]["dec_req"]));
        Assert.Equal(-42.5m, Assert.IsType<decimal>(table.Rows[1]["dec_req"]));

        using var batch = ColumnBatchAdapter.FromDataTable(table);
        Assert.Equal(2, batch.RowCount);
    }

    // ---- 2. High-precision decimal & unsupported type behavior ----

    [Fact]
    public async Task ReadBatches_HighPrecisionDecimal38_WithinClrDecimalRange_PreservesExactValue()
    {
        var path = PathOf("dec38_fit.parquet");
        var field = new BigDecimalDataField("amount", precision: 38, scale: 18, isNullable: true);
        var schema = new ParquetSchema(field);

        var v1 = BigDecimal.FromDecimal(1234567890.123456789012345678m, 38, 18);
        var v2 = BigDecimal.FromDecimal(-0.000000000000000001m, 38, 18);
        var v3 = BigDecimal.FromDecimal(0m, 38, 18);

        await using (var stream = File.Create(path))
        await using (var writer = await ParquetWriter.CreateAsync(schema, stream, new ParquetOptions { UseBigDecimal = true }))
        using (var rg = writer.CreateRowGroup())
        {
            await rg.WriteAsync(field, new ReadOnlyMemory<BigDecimal?>([v1, v2, v3, null]), null, null, CancellationToken.None);
        }

        var rows = await ReadAllAsync(path);
        Assert.Equal(4, rows.Count);
        Assert.Equal(1234567890.123456789012345678m, Assert.IsType<decimal>(rows[0]["amount"]));
        Assert.Equal(-0.000000000000000001m, Assert.IsType<decimal>(rows[1]["amount"]));
        Assert.Equal(0m, Assert.IsType<decimal>(rows[2]["amount"]));
        Assert.Null(rows[3]["amount"]);
    }

    [Fact]
    public async Task ReadBatches_HighPrecisionDecimal_ExceedingClrDecimalRange_ThrowsExplicitExecutionException()
    {
        var path = PathOf("dec38_overflow.parquet");
        var field = new BigDecimalDataField("huge", precision: 38, scale: 6, isNullable: true);
        var schema = new ParquetSchema(field);

        // 10^30 (unscaled = 10^36) exceeds .NET decimal.MaxValue (~7.92e28)
        var tooLarge = new BigDecimal(BigInteger.Parse("123456789012345678901234567890123456"), 38, 6);

        await using (var stream = File.Create(path))
        await using (var writer = await ParquetWriter.CreateAsync(schema, stream, new ParquetOptions { UseBigDecimal = true }))
        using (var rg = writer.CreateRowGroup())
        {
            await rg.WriteAsync(field, new ReadOnlyMemory<BigDecimal?>([tooLarge]), null, null, CancellationToken.None);
        }

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ReadAllAsync(path));
        Assert.Contains("huge", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadBatches_HighPrecisionDecimal_ScaleExceeding28WithNonZeroFraction_ThrowsExplicitExecutionException()
    {
        var path = PathOf("dec38_scale30.parquet");
        var field = new BigDecimalDataField("tiny", precision: 38, scale: 30, isNullable: true);
        var schema = new ParquetSchema(field);

        // 1e-30 cannot be represented in .NET decimal (max scale 28) without silent truncation to 0
        var tooFine = new BigDecimal(BigInteger.One, 38, 30);

        await using (var stream = File.Create(path))
        await using (var writer = await ParquetWriter.CreateAsync(schema, stream, new ParquetOptions { UseBigDecimal = true }))
        using (var rg = writer.CreateRowGroup())
        {
            await rg.WriteAsync(field, new ReadOnlyMemory<BigDecimal?>([tooFine]), null, null, CancellationToken.None);
        }

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ReadAllAsync(path));
        Assert.Contains("tiny", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadBatches_HighPrecisionDecimal_ScaleExceeding28WithExactTrailingZeros_PreservesValue()
    {
        var path = PathOf("dec38_scale30_exact.parquet");
        var field = new BigDecimalDataField("exact_trailing", precision: 38, scale: 30, isNullable: true);
        var schema = new ParquetSchema(field);

        // 1.500000000000000000000000000000 and 0.000000000000000000000000000000 have scale 30,
        // but only trailing zeros past scale 28, so exact lossless representation is possible.
        var onePointFive = new BigDecimal(BigInteger.Parse("1500000000000000000000000000000"), 38, 30);
        var zero = new BigDecimal(BigInteger.Zero, 38, 30);

        await using (var stream = File.Create(path))
        await using (var writer = await ParquetWriter.CreateAsync(schema, stream, new ParquetOptions { UseBigDecimal = true }))
        using (var rg = writer.CreateRowGroup())
        {
            await rg.WriteAsync(field, new ReadOnlyMemory<BigDecimal?>([onePointFive, zero, null]), null, null, CancellationToken.None);
        }

        var rows = await ReadAllAsync(path);
        Assert.Equal(3, rows.Count);
        Assert.Equal(1.5m, Assert.IsType<decimal>(rows[0]["exact_trailing"]));
        Assert.Equal(0m, Assert.IsType<decimal>(rows[1]["exact_trailing"]));
        Assert.Null(rows[2]["exact_trailing"]);
    }

    [Fact]
    public async Task ReadBatches_UnsupportedIntervalType_ThrowsExplicitExecutionException()
    {
        var path = PathOf("interval.parquet");
        var field = new DataField<Interval?>("iv");
        var schema = new ParquetSchema(field);

        await using (var stream = File.Create(path))
        await using (var writer = await ParquetWriter.CreateAsync(schema, stream))
        using (var rg = writer.CreateRowGroup())
        {
            await rg.WriteAsync(field, new ReadOnlyMemory<Interval?>([new Interval(1, 2, 3)]), null, null, CancellationToken.None);
        }

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ReadAllAsync(path));
        Assert.Contains("iv", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadBatches_NestedOrRepeatedColumn_ThrowsExplicitExecutionException()
    {
        var path = PathOf("nested_list.parquet");
        var schema = new ParquetSchema(
            new DataField<int>("id"),
            new ListField("tags", new DataField<string>("item")));

        await using (var stream = File.Create(path))
        await using (var writer = await ParquetWriter.CreateAsync(schema, stream))
        using (var rg = writer.CreateRowGroup())
        {
            var dataFields = schema.GetDataFields();
            await rg.WriteAsync(dataFields[0], new ReadOnlyMemory<int>([1, 2]), null, null, CancellationToken.None);
            await rg.WriteAsync(dataFields[1], new List<string?> { "a", "b", "c" }, new[] { 0, 1, 0 });
        }

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ReadAllAsync(path));
        Assert.Contains("nested", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- 3. End-to-end SQL execution: in-memory, Arrow spill, JSON spill, encryption ----

    [Theory]
    [InlineData(false, "Arrow", false)]
    [InlineData(true, "Arrow", false)]
    [InlineData(true, "Arrow", true)]
    [InlineData(true, "Json", false)]
    [InlineData(true, "Json", true)]
    public async Task EndToEnd_UncastParquet_GroupByJoinOrderByWhereIntoTemp_ConsistentAcrossMemoryAndSpill(
        bool forceSpill,
        string spillFormat,
        bool spillEncryption)
    {
        var pqPath = PathOf($"mini_{forceSpill}_{spillFormat}_{spillEncryption}.parquet");
        await WriteMiniWithNullsParquetAsync(pqPath);
        var escapedPath = pqPath.Replace("'", "''");

        await using var sp = await BuildServicesAsync();
        var evaluator = sp.GetRequiredService<Evaluator>();
        ConfigureExecutionMode(evaluator, forceSpill, spillFormat, spillEncryption);

        // 1. Setup connection & stage into #p_temp (Manifestation 4: Arrow spill crash)
        await RunSqlAsync(evaluator, $"""
            CREATE CONNECTION pq AS PARQUET(PATH='{escapedPath}');
            SELECT id, grp, val INTO #p_temp FROM pq.FILE;
            SELECT id, grp, val FROM #p_temp ORDER BY id ASC;
            """);

        // 2. GROUP BY on uncast Parquet string column (Manifestation 1)
        var groupDirect = await RunSqlAsync(evaluator, """
            SELECT grp, COUNT(*) AS cnt FROM pq.FILE GROUP BY grp ORDER BY grp ASC;
            """);
        Assert.Equal(4, groupDirect.Rows.Count);
        var groupMap = groupDirect.Rows.ToDictionary(
            r => r["grp"] is null ? "<NULL>" : Assert.IsType<string>(r["grp"]),
            r => Convert.ToDecimal(r["cnt"]));
        Assert.Equal(2m, groupMap["NORTH"]);
        Assert.Equal(2m, groupMap["SOUTH"]);
        Assert.Equal(1m, groupMap[""]);
        Assert.Equal(1m, groupMap["<NULL>"]);

        // 3. WHERE equality, inequality, comparison, NULL checks
        var whereRes = await RunSqlAsync(evaluator, """
            SELECT id, grp, val FROM pq.FILE WHERE grp = 'NORTH' AND val > 2.0;
            """);
        var whereRow = Assert.Single(whereRes.Rows);
        Assert.Equal(2m, Convert.ToDecimal(whereRow["id"]));
        Assert.Equal("NORTH", Assert.IsType<string>(whereRow["grp"]));

        var nullRes = await RunSqlAsync(evaluator, """
            SELECT id FROM pq.FILE WHERE grp IS NULL;
            """);
        var nullRow = Assert.Single(nullRes.Rows);
        Assert.Equal(5m, Convert.ToDecimal(nullRow["id"]));

        // 4. JOIN with Parquet on LEFT and Parquet on RIGHT against #temp VARCHAR (Manifestation 2)
        var joinLeft = await RunSqlAsync(evaluator, """
            SELECT 'NORTH' AS grp, 100 AS weight INTO #v_right;
            SELECT l.id, l.grp, r.weight
            FROM #p_temp l
            INNER JOIN #v_right r ON l.grp = r.grp
            ORDER BY l.id ASC;
            """);
        Assert.Equal(2, joinLeft.Rows.Count);
        Assert.Equal(new[] { 1m, 2m }, joinLeft.Rows.Select(r => Convert.ToDecimal(r["id"])).ToArray());
        Assert.All(joinLeft.Rows, r => Assert.Equal("NORTH", Assert.IsType<string>(r["grp"])));

        var joinRight = await RunSqlAsync(evaluator, """
            SELECT r.id, r.grp, l.weight
            FROM #v_right l
            INNER JOIN #p_temp r ON l.grp = r.grp
            ORDER BY r.id ASC;
            """);
        Assert.Equal(2, joinRight.Rows.Count);
        Assert.Equal(new[] { 1m, 2m }, joinRight.Rows.Select(r => Convert.ToDecimal(r["id"])).ToArray());
        Assert.All(joinRight.Rows, r => Assert.Equal("NORTH", Assert.IsType<string>(r["grp"])));

        // 5. ORDER BY DESC on uncast Parquet string column (Manifestation 3: no ["S","O","U","T","H"])
        var orderRes = await RunSqlAsync(evaluator, """
            SELECT id, grp, val FROM pq.FILE WHERE grp IS NOT NULL AND grp <> '' ORDER BY grp DESC, id DESC;
            """);
        Assert.Equal(4, orderRes.Rows.Count);
        Assert.Equal(new[] { "SOUTH", "SOUTH", "NORTH", "NORTH" },
            orderRes.Rows.Select(r => Assert.IsType<string>(r["grp"])).ToArray());
        Assert.Equal(new[] { 4m, 3m, 2m, 1m },
            orderRes.Rows.Select(r => Convert.ToDecimal(r["id"])).ToArray());

        if (forceSpill)
            Assert.True(evaluator.Telemetry.TotalSpilledBytes > 0, "Expected forced-spill execution to spill bytes to disk.");
    }

    [Fact]
    public async Task EndToEnd_EtlSqlWrittenParquet_RoundTripsUncastThroughGroupByJoinAndOrderBy()
    {
        var pqPath = PathOf("etlsql_out.parquet");
        var escapedPath = pqPath.Replace("'", "''");

        await using var sp = await BuildServicesAsync();
        var evaluator = sp.GetRequiredService<Evaluator>();
        ConfigureExecutionMode(evaluator, forceSpill: true, spillFormat: "Arrow", spillEncryption: true);

        var result = await RunSqlAsync(evaluator, $"""
            CREATE TABLE #src (id INT, grp VARCHAR(20), val FLOAT);
            INSERT INTO #src VALUES (1, 'NORTH', 1.5), (2, 'NORTH', 2.5), (3, 'SOUTH', 3.5), (4, 'SOUTH', 4.5);
            CREATE CONNECTION pq_out AS PARQUET(PATH='{escapedPath}');
            INSERT INTO pq_out.FILE SELECT id, grp, val FROM #src;
            SELECT grp, COUNT(*) AS cnt FROM pq_out.FILE GROUP BY grp ORDER BY grp ASC;
            """);

        Assert.Equal(2, result.Rows.Count);
        Assert.Equal("NORTH", Assert.IsType<string>(result.Rows[0]["grp"]));
        Assert.Equal(2m, Convert.ToDecimal(result.Rows[0]["cnt"]));
        Assert.Equal("SOUTH", Assert.IsType<string>(result.Rows[1]["grp"]));
        Assert.Equal(2m, Convert.ToDecimal(result.Rows[1]["cnt"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndToEnd_PersistentSession_UncastParquetTempTable_SavesAndReloadsCleanly(bool spillEncryption)
    {
        var pqPath = PathOf($"session_{spillEncryption}.parquet");
        await WriteMiniParquetAsync(pqPath);
        var escapedPath = pqPath.Replace("'", "''");

        var sessionDir = PathOf($"sess_store_{spillEncryption}");
        Directory.CreateDirectory(sessionDir);
        var sessionId = $"pq176_{Guid.NewGuid():N}";

        var config = new ConfigurationBuilder().Build();
        var security = new SecurityService(NullLogger.Instance);
        var sessionManager = new SessionStateManager(NullLogger.Instance, security, config, new SqliteSessionMetadataStoreFactory(), sessionDir);

        // Step 1: Load uncast Parquet into #p_sess and save session (Manifestation 5)
        await using (var sp1 = await BuildServicesAsync())
        {
            var eval1 = sp1.GetRequiredService<Evaluator>();
            eval1.IsPersistentSession = true;
            eval1.SessionId = sessionId;
            eval1.SessionRoot = sessionDir;
            eval1.SpillEncryptionEnabled = spillEncryption;
            eval1.SpillCompressionEnabled = spillEncryption;

            var sql1 = $"""
                CREATE CONNECTION pq AS PARQUET(PATH='{escapedPath}');
                SELECT id, grp, val INTO #p_sess FROM pq.FILE;
                """;
            await RunSqlAsync(eval1, sql1);
            await sessionManager.SaveSession(sessionId, eval1, sql1);
        }

        // Step 2: Reload session in a fresh Evaluator and run GROUP BY + ORDER BY
        await using (var sp2 = await BuildServicesAsync())
        {
            var eval2 = sp2.GetRequiredService<Evaluator>();
            eval2.IsPersistentSession = true;
            eval2.SessionId = sessionId;
            eval2.SessionRoot = sessionDir;
            eval2.SpillEncryptionEnabled = spillEncryption;
            eval2.SpillCompressionEnabled = spillEncryption;

            var state = await sessionManager.LoadSession(sessionId);
            Assert.NotNull(state);
            await eval2.LoadSessionState(state);

            var res = await RunSqlAsync(eval2, """
                SELECT grp, COUNT(*) AS cnt FROM #p_sess GROUP BY grp ORDER BY grp ASC;
                """);
            Assert.Equal(2, res.Rows.Count);
            Assert.Equal("NORTH", Assert.IsType<string>(res.Rows[0]["grp"]));
            Assert.Equal(2m, Convert.ToDecimal(res.Rows[0]["cnt"]));
            Assert.Equal("SOUTH", Assert.IsType<string>(res.Rows[1]["grp"]));
            Assert.Equal(2m, Convert.ToDecimal(res.Rows[1]["cnt"]));
        }
    }
}
