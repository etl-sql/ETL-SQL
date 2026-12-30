using System.Globalization;
using System.Runtime.CompilerServices;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Tests.Integration;

/// <summary>The largest, smallest and most awkward values of each type in <see cref="TypeCatalog"/> (#636).</summary>
internal static class TypeLimits
{
    private static readonly Dictionary<string, object?[]> Values = new()
    {
        ["BIT"] = [true, false],
        ["TINYINT"] = [(byte)0, (byte)255],
        ["SMALLINT"] = [short.MinValue, short.MaxValue],
        ["INT"] = [int.MinValue, int.MaxValue],
        ["BIGINT"] = [long.MinValue, long.MaxValue, 9007199254740993L, 9007199254740991L],
        ["DECIMAL"] = [0m, 5m, 0.1m, -12345678901.25m, 0.12345678901234567m, 12345678901234567890.123m, 0.0000000000000000000000000001m, decimal.MaxValue, decimal.MinValue],
        ["REAL"] = [0.1f, 16777215f, 1f / 3, float.MaxValue, float.MinValue, float.Epsilon],
        ["FLOAT"] = [0.1, 1d / 3, 5d, double.MaxValue, double.MinValue, double.Epsilon],
        ["DATE"] = [DateOnly.MinValue, new DateOnly(1582, 10, 10), new DateOnly(2026, 12, 23), DateOnly.MaxValue],
        ["TIME"] = [TimeSpan.Zero, new TimeSpan(1, 2, 3), TimeSpan.FromDays(1) - TimeSpan.FromTicks(1)],
        ["DATETIME"] = [DateTime.MinValue, new DateTime(2026, 12, 23, 1, 2, 3), new DateTime(2026, 12, 23, 1, 2, 3).AddTicks(1234567), DateTime.MaxValue],
        ["DATETIMEOFFSET"] = [DateTimeOffset.MinValue, new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.FromHours(-6)).AddTicks(1234567),
            new DateTimeOffset(2026, 7, 1, 0, 0, 0, new TimeSpan(5, 45, 0)), new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.FromHours(14)), DateTimeOffset.MaxValue],
        ["UNIQUEIDENTIFIER"] = [Guid.Empty, Guid.Parse("0e984725-c51c-4bf4-9960-e1c80e27aba0")],
        ["VARCHAR"] = ["", " ", " a ", "NULL", "é😀", "a\r\nb\tc", "\"quoted\", 'too'", @"\N back\slash", "0012", "2026-12-23", "[1,2]", "{\"a\": 1}", "<a>&amp;</a>", new string('x', 9000)],
        ["VARBINARY"] = [Array.Empty<byte>(), new byte[] { 0, 9, 10, 255 }, Enumerable.Range(0, 9000).Select(i => (byte)i).ToArray()]
    };

    /// <summary>With NULL, which every type has.</summary>
    public static object?[] Of(string type) => [.. Values[type], null];

    /// <summary>The same value of the same class. A date with an offset must also keep the offset.</summary>
    public static bool Same(object? sent, object? found) => (sent, found) switch
    {
        (null, null) => true,
        (byte[] one, byte[] other) => one.AsSpan().SequenceEqual(other),
        (DateTimeOffset one, DateTimeOffset other) => one.EqualsExact(other),
        (null, _) or (_, null) => false,
        _ => sent.GetType() == found.GetType() && sent.Equals(found)
    };

    public static string Text(object? value) => value switch
    {
        null => "NULL",
        byte[] bytes => $"{bytes.Length} bytes",
        string { Length: > 100 } text => $"{text.Length} characters",
        DateTime or DateTimeOffset => $"{((IFormattable)value).ToString("O", CultureInfo.InvariantCulture)} ({value.GetType().Name})",
        _ => $"'{Convert.ToString(value, CultureInfo.InvariantCulture)}' ({value.GetType().Name})"
    };
}

/// <summary>One batch with a text column a, and a column v that is declared as <paramref name="type"/>.</summary>
internal sealed class TypedSource(string type, IReadOnlyList<(string A, object? V)> rows) : IDataSource
{
    public string Path => "";
    public Dictionary<string, string>? Options => null;
    public string ConnectorType => "SCRIPTED";
    public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => ReadBatches(batchSize, CancellationToken.None);

    public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        var table = new DataTable();
        table.SetColumns(["a", "v"]);
        table.Schema.SetType(0, DeclaredType.Of("VARCHAR"));
        table.Schema.SetType(1, DeclaredType.Of(type));
        foreach (var (a, v) in rows) table.Rows.Add(new Row(table.Schema, [a, v]));
        yield return table;
    }

    public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => throw new NotSupportedException();
    public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["a", "v"]);
    public object? Snapshot() => null;
    public void Restore(object? snapshot) { }
    public IDataSource WithTable(string tableName) => this;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
