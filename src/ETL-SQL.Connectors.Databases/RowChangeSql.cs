using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Spill;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors;

/// <summary>A table whose rows can be found again by their primary key (#635).</summary>
/// <param name="Key">The key's columns, or empty if the table has no key that ETL-SQL can use.</param>
internal sealed record KeyedTable(IReadOnlyList<string> Columns, IReadOnlyList<string> Key)
{
    /// <param name="noRows">Selects every column of the table and no row.</param>
    /// <param name="key">The columns of the primary key.</param>
    /// <param name="usable">Further conditions of this database for a key column.</param>
    public static async Task<KeyedTable> DescribeAsync(
        DbCommand noRows, IReadOnlyList<string> key, CancellationToken cancellationToken, Func<DbDataReader, int, bool>? usable = null)
    {
        await using var reader = await noRows.ExecuteReaderAsync(cancellationToken);
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var isUsable = key.All(name => columns.IndexOf(name) is >= 0 and var at && FindsItsRow(DeclaredColumns.FieldTypeOf(reader, at)) && usable?.Invoke(reader, at) != false);
        return new KeyedTable(columns, isUsable ? key : []);
    }

    /// <summary>The first column of each row.</summary>
    public static async Task<IReadOnlyList<string>> NamesAsync(DbCommand command, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) names.Add(reader.GetString(0));
        return names;
    }

    /// <summary>
    /// A value that is read and sent back must still equal the stored one. That isn't sure for a rounded number, or for a
    /// type that only the database knows.
    /// </summary>
    private static bool FindsItsRow(Type? type) =>
        type == typeof(string) || type == typeof(Guid) || type == typeof(decimal) || type == typeof(byte[])
        || type == typeof(DateTime) || type == typeof(DateOnly) || type == typeof(DateTimeOffset)
        || type is not null && Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.UInt64 && !type.IsEnum;

    /// <summary>Adds the key to each row that <paramref name="rows"/> reads.</summary>
    public async IAsyncEnumerable<KeyedBatch> WithKeysAsync(
        IAsyncEnumerable<DataTable> rows, string tableName, IReadOnlyList<string> expected, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var batch in rows.WithCancellation(cancellationToken))
        {
            // Another session added or removed a column after the statement was checked.
            if (!batch.ColumnNames.SequenceEqual(expected)) throw new DestinationChangedException(tableName);
            yield return new KeyedBatch(batch, [.. batch.Rows.Select(row => KeyOf(name => row[name]))]);
        }
    }

    public RowKey KeyOf(Func<string, object?> valueOf) => new(
        SpillCell.RowToJson(Key.ToDictionary(name => name, valueOf)),
        RowFingerprint.Of(Columns.Select(name => KeyValuePair.Create(name, valueOf(name)))));
}

/// <summary>
/// Changes single rows of a table inside a transaction that the connector opened (#635). It locks each row, compares it with
/// the one that the statement read, and then writes only the columns that the statement sets.
/// </summary>
internal sealed class RowChangeSql(string connector, string tableName, KeyedTable table)
{
    private const int RowsPerPart = 1000;
    private const int KeysPerQuery = 1000;      // Oracle takes no more in a list, and SQL Server 2100 parameters
    private const int CompositeKeysPerQuery = 100;
    private const long BytesPerRequest = 1024 * 1024;

    /// <summary>The table's name as the statements need it.</summary>
    public required string Table { get; init; }
    public required Func<string, string> Quote { get; init; }

    /// <summary>A command on the transaction's connection.</summary>
    public required Func<string, DbCommand> Command { get; init; }

    /// <summary>A parameter for a column, with the value converted as an INSERT converts it. Its name is set here.</summary>
    public required Func<string, object?, DbParameter> Parameter { get; init; }

    /// <summary>A value as ReadBatches returns it.</summary>
    public required Func<DbDataReader, int, object?> Read { get; init; }

    /// <summary>Adds rows in the same transaction, and fails if the database takes fewer.</summary>
    public required Func<IAsyncEnumerable<DataTable>, Task<WriteResult>> Insert { get; init; }

    public Func<int, string> Marker { get; init; } = place => $"@p{place}";

    /// <summary>What a key column is compared with, if the marker alone would keep the database from using the index.</summary>
    public Func<string, string, string>? KeyMarker { get; init; }

    /// <summary>Follows the table's name, or the whole query.</summary>
    public string LockHint { get; init; } = "";
    public string LockSuffix { get; init; } = " FOR UPDATE";

    /// <summary>Runs before the rows are read again, if the connector reads a table that way too. Both must give the same values.</summary>
    public Func<DbCommand, CancellationToken, Task>? Prepare { get; init; }

    /// <summary>False if the database reports 0 for a row that already had the new values.</summary>
    public bool CountsEveryUpdatedRow { get; init; } = true;

    /// <summary>False if the driver gives only one count for a whole batch.</summary>
    public bool CountsEachStatement { get; init; } = true;

    /// <summary>Runs one statement for many rows at once, for a driver without batches. Gets the statement, the column of each parameter, and the values.</summary>
    public Func<string, IReadOnlyList<string>, IReadOnlyList<object?[]>, CancellationToken, Task<long>>? RunForRows { get; init; }

    /// <summary>Whether a statement that changes something was sent.</summary>
    public bool Started { get; private set; }

    public async Task<WriteResult> ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
    {
        long? confirmed = 0;
        await foreach (var part in RowChange.InPartsAsync(changes, RowsPerPart, cancellationToken))
        {
            if (part[0].Kind == RowChangeKind.Insert)
            {
                Started = true;
                confirmed += (await Insert(RowChange.AsRowsAsync(part))).Confirmed;
                continue;
            }

            var keys = part.Select(change => SpillCell.RowFromJson((string)change.Key!.Id)).ToList();
            var groups = keys.Chunk(table.Key.Count == 1 ? KeysPerQuery : CompositeKeysPerQuery).ToList();
            var expected = part.ToDictionary(change => (string)change.Key!.Id, change => change.Key!.Version, StringComparer.Ordinal);
            foreach (var group in groups) await LockAsync(group, expected, cancellationToken);
            if (expected.Count > 0) throw new DestinationChangedException(tableName); // these rows are gone

            Started = true;
            var changed = new RowByRowCount(connector);
            if (part[0].Kind == RowChangeKind.Update) await UpdateAsync(part, keys, changed, cancellationToken);
            else foreach (var group in groups) await DeleteAsync(group, changed, cancellationToken);
            confirmed += changed.Result().Confirmed;
        }
        return new WriteResult(confirmed);
    }

    /// <param name="expected">The version of each row that is still to be found.</param>
    private async Task LockAsync(IReadOnlyList<Dictionary<string, object?>> keys, Dictionary<string, string> expected, CancellationToken cancellationToken)
    {
        await using var command = ForKeys($"SELECT * FROM {Table}{LockHint}", keys, LockSuffix);
        if (Prepare != null) await Prepare(command, cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).SequenceEqual(table.Columns)) throw new DestinationChangedException(tableName);
        while (await reader.ReadAsync(cancellationToken))
        {
            var values = new Dictionary<string, object?>(reader.FieldCount, StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++) values[table.Columns[i]] = Read(reader, i);
            var found = table.KeyOf(name => values[name]);
            if (!expected.Remove((string)found.Id, out var version) || version != found.Version) throw new DestinationChangedException(tableName);
        }
    }

    private async Task DeleteAsync(IReadOnlyList<Dictionary<string, object?>> keys, RowByRowCount changed, CancellationToken cancellationToken)
    {
        await using var command = ForKeys($"DELETE FROM {Table}", keys, "");
        changed.Add(await command.ExecuteNonQueryAsync(cancellationToken), keys.Count);
    }

    private async Task UpdateAsync(List<RowChange> changes, List<Dictionary<string, object?>> keys, RowByRowCount changed, CancellationToken cancellationToken)
    {
        var set = changes[0].Values.Keys.ToList(); // the same in the whole part
        var sql = $"UPDATE {Table} SET {string.Join(", ", set.Select((name, i) => $"{Quote(name)} = {Marker(i)}"))} WHERE "
            + string.Join(" AND ", table.Key.Select((name, i) => IsKey(name, set.Count + i)));
        IReadOnlyList<string> columns = [.. set, .. table.Key];
        var rows = changes.Select((change, i) => (object?[])[.. set.Select(name => change.Values[name]), .. table.Key.Select(name => keys[i][name])]).ToList();
        if (!CountsEveryUpdatedRow) changed.NotStated = true;

        if (RunForRows != null)
        {
            changed.Add(await RunForRows(sql, columns, rows, cancellationToken), rows.Count);
            return;
        }

        await using var command = Command(sql);
        if (!command.Connection!.CanCreateBatch)
        {
            foreach (var row in rows)
            {
                command.Parameters.Clear();
                Fill(command.Parameters, columns, row);
                changed.Add(await command.ExecuteNonQueryAsync(cancellationToken));
            }
            return;
        }

        for (var next = 0; next < rows.Count;)
        {
            await using var batch = command.Connection.CreateBatch();
            batch.Transaction = command.Transaction;
            batch.Timeout = command.CommandTimeout;
            for (long bytes = 0; next < rows.Count && (bytes == 0 || bytes + SizeOf(rows[next]) <= BytesPerRequest); next++)
            {
                bytes += SizeOf(rows[next]);
                var one = batch.CreateBatchCommand();
                one.CommandText = sql;
                Fill(one.Parameters, columns, rows[next]);
                batch.BatchCommands.Add(one);
            }
            var all = await batch.ExecuteNonQueryAsync(cancellationToken);
            if (!CountsEachStatement) changed.Add(all, batch.BatchCommands.Count);
            // The rows that a trigger changes may be in the count, so each row needs its own.
            else foreach (var one in batch.BatchCommands) changed.Add(one.RecordsAffected);
        }
    }

    /// <summary>About what the values take in a request. A driver may write a byte array as text.</summary>
    private static long SizeOf(object?[] values) => 64 + values.Sum(value => value switch
    {
        string text => 32 + 3L * text.Length,
        byte[] bytes => 32 + 2L * bytes.Length,
        _ => 64
    });

    private string IsKey(string column, int place) => $"{Quote(column)} = {MarkerFor(column, place)}";

    private string MarkerFor(string column, int place) => KeyMarker?.Invoke(column, Marker(place)) ?? Marker(place);

    private DbCommand ForKeys(string start, IReadOnlyList<Dictionary<string, object?>> keys, string end)
    {
        var place = 0;
        var where = table.Key.Count == 1
            ? $"{Quote(table.Key[0])} IN ({string.Join(", ", keys.Select(_ => MarkerFor(table.Key[0], place++)))})"
            : string.Join(" OR ", keys.Select(_ => $"({string.Join(" AND ", table.Key.Select(name => IsKey(name, place++)))})"));
        var command = Command($"{start} WHERE {where}{end}");
        var columns = keys.SelectMany(_ => table.Key).ToList();
        Fill(command.Parameters, columns, [.. keys.SelectMany(key => table.Key.Select(name => key[name]))]);
        return command;
    }

    private void Fill(DbParameterCollection parameters, IReadOnlyList<string> columns, object?[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            var parameter = Parameter(columns[i], values[i]);
            parameter.ParameterName = $"p{i}";
            parameters.Add(parameter);
        }
    }

    /// <summary>The error for a connection that was lost during COMMIT. It has no transient kind, because a retry could write a second time.</summary>
    public static ExecutionException UnknownOutcome(string connector) => new(
        $"{connector} connector error: the connection was lost while the changed rows were being committed, so the outcome is unknown. "
        + "Either all of the statement's changes were saved, or none. Check the table before you run the statement again.");
}
