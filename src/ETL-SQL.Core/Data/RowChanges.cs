using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Data;

/// <summary>
/// A connector that changes single rows (#342). It declares <see cref="ChangeMethod.ByRow"/>. The engine decides which rows
/// change and to what; the connector knows how to find them again and how to write them.
/// </summary>
public interface IRowChanges : IDataSource
{
    /// <summary>Reads all rows, each with the key that <see cref="ApplyAsync"/> gets back.</summary>
    IAsyncEnumerable<KeyedBatch> ReadForChangeAsync(int batchSize, CancellationToken cancellationToken);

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
public sealed record RowChange(RowChangeKind Kind, RowKey? Key, IReadOnlyDictionary<string, object?> Values);
