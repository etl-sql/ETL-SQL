using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Data;

/// <summary>
/// A connector that changes single rows (#342). It declares <see cref="ChangeMethod.ByRow"/>. The engine decides which rows
/// change and to what; the connector knows how to find them again and how to write them.
/// </summary>
public interface IRowChanges : IDataSource
{
    /// <summary>
    /// Whether this table can be changed by row. If not, the statement writes the whole table back, as it does for
    /// <see cref="ChangeMethod.CheckedRewrite"/>.
    /// </summary>
    Task<bool> CanChangeByRowAsync(CancellationToken cancellationToken) => Task.FromResult(true);

    /// <summary>Every column that any row has, not a sample. A statement decides from them which rows to change or delete.</summary>
    Task<IReadOnlyList<string>> GetColumnsForChangeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads all rows with these columns, each with the key that <see cref="ApplyAsync"/> gets back. Fails if a row has
    /// something else, which another session must have added meanwhile.
    /// </summary>
    IAsyncEnumerable<KeyedBatch> ReadForChangeAsync(IReadOnlyList<string> columns, int batchSize, CancellationToken cancellationToken);

    /// <summary>
    /// Makes all of the changes, or none. Before it changes a row, it locks it and compares <see cref="RowKey.Version"/>;
    /// if the row differs or is gone, it throws <see cref="ETL_SQL.Core.Common.Exceptions.DestinationChangedException"/>.
    /// Deletes come first, then updates, then inserts. The result counts the changes that the system confirmed.
    /// </summary>
    Task<WriteResult> ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken);
}

/// <summary>Rows with one key for each.</summary>
public sealed record KeyedBatch(DataTable Rows, IReadOnlyList<RowKey> Keys);

/// <summary>Belongs to the connector. The engine only hands it back.</summary>
/// <param name="Id">Finds the row again. A text, a number or bytes, because the engine may save it to disk.</param>
/// <param name="Version">Differs if anything in the row has changed, also something that no column shows. See <see cref="RowFingerprint"/>.</param>
public sealed record RowKey(object Id, string Version);

public enum RowChangeKind { Delete, Update, Insert }

/// <param name="Key">The row to change. Null for an insert.</param>
/// <param name="Values">Only what the statement sets. Everything else in the row must stay as it is. Empty for a delete.</param>
public sealed record RowChange(RowChangeKind Kind, RowKey? Key, IReadOnlyDictionary<string, object?> Values)
{
    /// <summary>Puts changes of the same kind to the same columns together, at most <paramref name="size"/>, for one request.</summary>
    public static async IAsyncEnumerable<List<RowChange>> InPartsAsync(
        IAsyncEnumerable<RowChange> changes, int size, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var part = new List<RowChange>();
        await foreach (var change in changes.WithCancellation(cancellationToken))
        {
            if (part.Count > 0 && (part.Count == size || part[0].Kind != change.Kind || !part[0].Values.Keys.SequenceEqual(change.Values.Keys)))
            {
                yield return part;
                part = [];
            }
            part.Add(change);
        }
        if (part.Count > 0) yield return part;
    }

    /// <summary>The new rows of one part, for a connector that writes them as it writes an INSERT.</summary>
    public static async IAsyncEnumerable<DataTable> AsRowsAsync(IReadOnlyList<RowChange> inserts)
    {
        var batch = new DataTable();
        batch.SetColumns(inserts[0].Values.Keys);
        foreach (var insert in inserts) await batch.AddRowAsync(new Row(batch.Schema, [.. insert.Values.Values]));
        yield return batch;
    }
}
