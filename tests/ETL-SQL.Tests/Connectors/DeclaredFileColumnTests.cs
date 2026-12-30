using ETL_SQL.Connectors.Avro;
using ETL_SQL.Connectors.Parquet;
using ETL_SQL.Core.Common;
using ETL_SQL.Data;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>GitHub #634: a file format that stores the type of each column gives it to the engine.</summary>
public sealed class DeclaredFileColumnTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("etl-declared-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly (string Name, object Value)[] Values =
    [
        ("whole", 5), ("big", 5L), ("yes", true), ("wide", 1.5d), ("text", "abc"), ("day", new DateTime(2026, 1, 2, 3, 4, 5)), ("amount", 12.34m)
    ];

    [Fact]
    public async Task Parquet_GivesTheStoredTypes() =>
        await Check(new ParquetDataSource(SystemExecutionContext.Instance, Path.Combine(_folder, "a.parquet")),
            ["INT", "BIGINT", "BIT", "FLOAT", "VARCHAR", "DATETIME", "DECIMAL"]);

    [Fact]
    public async Task Avro_GivesTheStoredTypes() =>
        await Check(new AvroDataSource(SystemExecutionContext.Instance, Path.Combine(_folder, "a.avro")),
            ["BIGINT", "BIGINT", "BIT", "FLOAT", "VARCHAR", null, null]); // The writer stores a whole number as a long.

    /// <param name="expected">The types without their sizes. Null for a column whose type depends on the writer.</param>
    private static async Task Check(IDataSource file, string?[] expected)
    {
        await using var _ = file;
        var batch = new DataTable();
        batch.SetColumns(Values.Select(v => v.Name).ToArray());
        var row = batch.NewRow();
        for (var i = 0; i < Values.Length; i++) row[i] = Values[i].Value;
        await batch.AddRowAsync(row);
        await file.WriteBatches(new[] { batch }.ToAsyncEnumerable());

        var read = Assert.Single(await file.ReadBatches().ToListAsync());
        for (var i = 0; i < expected.Length; i++)
        {
            var type = read.Schema.TypeAt(i);
            if (expected[i] != null) Assert.Equal((Values[i].Name, expected[i]), (Values[i].Name, type?.Type.Name));
            Assert.True(type?.Holds(read.Rows[0][i]) != false, $"{Values[i].Name}: {type} holds {read.Rows[0][i]?.GetType()}");
        }
    }
}
