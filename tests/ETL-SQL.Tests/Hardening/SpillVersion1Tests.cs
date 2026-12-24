using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Spill;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Hardening;

/// <summary>A session that an older version saved must still open (#344).</summary>
public class SpillVersion1Tests
{
    [Fact]
    public async Task A_file_of_format_version_1_can_still_be_read()
    {
        var instant = new DateTime(2026, 12, 23, 1, 2, 3, DateTimeKind.Utc);
        string?[] mixed = ["00123", "\x1Ejson:4.5", "\x1Edateonly:2026-12-23", null];
        var text = new StringArray.Builder();
        foreach (var value in mixed) text.Append(value);
        var when = new TimestampArray.Builder(TimeUnit.Microsecond, "UTC");
        for (var i = 0; i < 4; i++) when.Append(new DateTimeOffset(instant));

        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        using var store = NewStore(services);
        await WriteAsync(store, "1",
            [("whole", "Integer", new Int64Array.Builder().AppendRange([1, 2, 3, 3000000000]).Build()),
             ("number", "Double", new DoubleArray.Builder().AppendRange([0.1, 0.2, 0.3, 0.4]).Build()),
             ("flag", "Boolean", new BooleanArray.Builder().AppendRange([true, false, true, false]).Build()),
             ("moment", "Timestamp", when.Build()),
             ("mixed", "Dynamic", text.Build())]);

        await using var reader = await store.CreateReaderAsync("old.tmp");
        var rows = await reader.AsEnumerableAsync().ToListAsync();

        Assert.Equal([1, 2, 3, 3000000000L], rows.Select(row => row["whole"]));
        Assert.Equal([0.1, 0.2, 0.3, 0.4], rows.Select(row => row["number"]));
        Assert.Equal([true, false, true, false], rows.Select(row => row["flag"]));
        Assert.All(rows, row => Assert.Equal(instant, row["moment"]));
        Assert.Equal(["00123", 4.5m, new DateOnly(2026, 12, 23), null], rows.Select(row => row["mixed"]));
    }

    [Fact]
    public async Task A_file_of_an_unknown_format_version_is_refused()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        using var store = NewStore(services);
        await WriteAsync(store, "99", [("whole", "INT", new Int64Array.Builder().Append(1).Build())]);

        await using var reader = await store.CreateReaderAsync("old.tmp");
        await Assert.ThrowsAsync<ExecutionException>(() => reader.ReadRowAsync());
    }

    private static SpillStore NewStore(ServiceProvider services)
    {
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.SpillFormat = "Arrow";
        evaluator.SpillEncryptionEnabled = false;
        evaluator.SpillCompressionEnabled = false;
        return new SpillStore(evaluator);
    }

    private static async Task WriteAsync(SpillStore store, string version, (string Name, string Type, IArrowArray Values)[] columns)
    {
        // Creating a chunk makes the folder.
        await using (await store.CreateWriterAsync("old.tmp")) { }
        var metadata = new Dictionary<string, string> { ["etlsql.spill.schema_version"] = version };
        for (var i = 0; i < columns.Length; i++) metadata[$"etlsql.spill.column.{i}.logical_type"] = columns[i].Type;
        var schema = new Schema(columns.Select(column => new Field(column.Name, column.Values.Data.DataType, true)), metadata);

        await using var file = File.Create(Path.Combine(store.RootPath, "old.tmp"));
        using var writer = new ArrowStreamWriter(file, schema, leaveOpen: true);
        await writer.WriteRecordBatchAsync(new RecordBatch(schema, columns.Select(column => column.Values), columns[0].Values.Length));
        await writer.WriteEndAsync();
    }
}
