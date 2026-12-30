using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// The rows that one UPDATE, DELETE or MERGE changes (#342). The whole list is saved first, in the encrypted store when it is
/// large. So the statement sees no change of its own while it reads, and rows are locked only for the write.
/// </summary>
internal sealed class RowChangeList(IExecutionContext context, IRowChanges destination, IReadOnlyList<string> columns) : IAsyncDisposable
{
    // No column of a table can have such a name.
    private const string Id = "\u0001id";
    private const string Version = "\u0001version";

    private sealed record Group(RowChangeKind Kind, IReadOnlyList<string> Columns, InMemoryDataSource Saved)
    {
        public DataTable? Waiting { get; set; }
    }

    private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _storedNames = StoredNames(destination, columns);

    /// <summary>Every column of the table, spelled as it is stored.</summary>
    public IReadOnlyCollection<string> Columns => _storedNames.Keys;

    private static Dictionary<string, string> StoredNames(IRowChanges destination, IReadOnlyList<string> columns)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in columns)
        {
            // A row has one value for both, so a condition could pick the wrong rows.
            if (!names.TryAdd(name, name))
                throw new ExecutionException(
                    $"{destination.ConnectorType} [AMBIGUOUS_COLUMN]: '{names[name]}' and '{name}' differ only in upper and lower case, so it is not clear which one the statement means. "
                    + "Nothing was changed. Rename one of them.");
        }
        return names;
    }

    /// <summary>The rows to choose from.</summary>
    public IAsyncEnumerable<KeyedBatch> ReadAsync() =>
        destination.ReadForChangeAsync(columns, context.EffectiveBatchSize, context.CancellationToken);

    public Task DeleteAsync(RowKey key) => AddAsync(RowChangeKind.Delete, key, [], _ => null);

    /// <param name="columns">The columns that the statement sets. Their new values are in <paramref name="row"/>.</param>
    public Task UpdateAsync(RowKey key, IEnumerable<string> columns, Row row) =>
        AddAsync(RowChangeKind.Update, key, columns, column => row[column]);

    public Task InsertAsync(Row row) => AddAsync(RowChangeKind.Insert, null, row.GetColumnNames(), column => row[column]);

    private async Task AddAsync(RowChangeKind kind, RowKey? key, IEnumerable<string> columns, Func<string, object?> valueOf)
    {
        // A script may write a column in another case. The system can take that for a new one, so it gets its own spelling.
        var names = columns.Select(name => _storedNames.GetValueOrDefault(name, name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var signature = $"{(int)kind}\u0001{string.Join('\u0001', names)}";
        if (!_groups.TryGetValue(signature, out var group))
        {
            _groups[signature] = group = new Group(kind, names, new InMemoryDataSource
            {
                ExecutionContext = context,
                MaxInMemoryBatches = context.MaxInMemoryBatches
            });
        }
        if (group.Waiting == null)
        {
            group.Waiting = new DataTable();
            group.Waiting.SetColumns([Id, Version, .. names]);
        }
        group.Waiting.Rows.Add(new Row(group.Waiting.Schema, [key?.Id, key?.Version, .. names.Select(valueOf)]));
        if (group.Waiting.Rows.Count >= context.EffectiveBatchSize) await SaveAsync(group);
    }

    private async Task SaveAsync(Group group)
    {
        if (group.Waiting is not { } batch) return;
        group.Waiting = null;
        await MutationGuard.WriteWorkTable(group.Saved, new[] { batch }.ToAsyncEnumerable(), append: true, context.CancellationToken);
    }

    /// <summary>Hands the list to the connector. Without any change, it is not asked for anything.</summary>
    public async Task ApplyAsync()
    {
        foreach (var group in _groups.Values) await SaveAsync(group);
        context.CancellationToken.ThrowIfCancellationRequested();
        if (_groups.Count > 0) await MutationGuard.ApplyChanges(destination, Changes(context.CancellationToken), context.CancellationToken);
    }

    private async IAsyncEnumerable<RowChange> Changes([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Deletes first: a MERGE may delete a row and insert another with the same key.
        foreach (var group in _groups.Values.OrderBy(group => group.Kind))
        {
            await foreach (var batch in group.Saved.ReadBatches(context.EffectiveBatchSize).WithCancellation(cancellationToken))
            {
                foreach (var row in batch.Rows)
                {
                    var values = new Dictionary<string, object?>(group.Columns.Count, StringComparer.Ordinal);
                    foreach (var column in group.Columns) values[column] = row[column];
                    yield return new RowChange(group.Kind, group.Kind == RowChangeKind.Insert ? null : new RowKey(row[Id]!, (string)row[Version]!), values);
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var group in _groups.Values) await group.Saved.DisposeAsync();
    }
}
