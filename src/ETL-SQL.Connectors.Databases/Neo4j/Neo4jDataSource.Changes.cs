using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Neo4j.Driver;

namespace ETL_SQL.Connectors.Neo4j
{
    // COMPAT_BREAK: 0.25 - these statements deleted all nodes with the label and created them again
    /// <summary>#342: UPDATE, DELETE and MERGE change only the matching nodes or relationships. Each one is found again by its element id.</summary>
    public partial class Neo4jDataSource
    {
        private const int ChangesPerQuery = 1000;

        /// <summary>A write to an item locks it until the transaction ends.</summary>
        private const string Lock = "SET n.__etlsql_lock = true REMOVE n.__etlsql_lock";

        private static string Links(GraphTable table) => table.IsNode ? "size([(n)--() | 1])" : "0";

        private static string[] AddedColumns(GraphTable table) => table.IsNode ? NodeColumns : [.. EdgeColumns, .. EdgeKeyColumns];

        /// <summary>Covers all labels and properties, also those that the schema sample misses.</summary>
        private static RowKey KeyOf(IEntity item)
        {
            var values = item.Properties.Select(property => KeyValuePair.Create("p" + property.Key, (object?)property.Value));
            if (item is INode node) values = values.Append(KeyValuePair.Create("labels", (object?)node.Labels.Order(StringComparer.Ordinal).ToList()));
            return new RowKey(item.ElementId, RowFingerprint.Of(values));
        }

        public IAsyncEnumerable<KeyedBatch> ReadForChangeAsync(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(ReadForChangeCoreAsync(batchSize, cancellationToken), "Neo4j", ShouldWrapProviderException);

        private async IAsyncEnumerable<KeyedBatch> ReadForChangeCoreAsync(int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var keys = new List<RowKey>();
            await foreach (var batch in ReadRowsAsync(batchSize, item => keys.Add(KeyOf(item)), within: null, cancellationToken))
            {
                yield return new KeyedBatch(batch, keys);
                keys = [];
            }
        }

        public async Task<WriteResult> ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
        {
            var token = EffectiveCancellationToken(cancellationToken);
            if (_context != null && _context.IsWhatIf) return WriteResult.NotStated;

            var table = await ResolveTableAsync(token);
            long confirmed = 0;
            try
            {
                await WriteInOneTransactionAsync(GetDriver(), DatabaseName, async tx =>
                {
                    await foreach (var part in InPartsAsync(changes, token))
                    {
                        confirmed += part[0].Kind switch
                        {
                            RowChangeKind.Insert => (await AddRowsAsync(tx, table, RowsOf(part), exact: true, token)).Confirmed!.Value,
                            var kind => await ChangeAsync(tx, table, kind, part, token)
                        };
                    }
                }, replacing: true, token);
                return new WriteResult(confirmed);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
            }
        }

        private async Task<long> ChangeAsync(IAsyncQueryRunner tx, GraphTable table, RowChangeKind kind, List<RowChange> part, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var names = part[0].Values.Keys.ToList(); // the same in the whole part
            if (names.FirstOrDefault(name => AddedColumns(table).Contains(name, StringComparer.OrdinalIgnoreCase)) is { } added)
                throw new ExecutionException(
                    $"NEO4J [COLUMN_NOT_STORED]: ETL-SQL adds the column '{added}' when it reads {_tableName}, so a statement cannot change it. Nothing was changed."
                    + (table.IsNode ? " Use Cypher in EXECUTE to change labels." : " To connect other nodes, delete the relationship and insert a new one."));

            var find = $"UNWIND $rows AS row {table.Match} WHERE elementId(n) = row.id";
            var expected = part.ToDictionary(change => (string)change.Key!.Id, change => change.Key!.Version, StringComparer.Ordinal);
            var locked = await tx.RunAsync($"{find} {Lock} RETURN n, {Links(table)} AS links", new { rows = part.Select(change => new { id = change.Key!.Id }) });
            var found = 0;
            while (await locked.FetchAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                found++;
                var item = locked.Current["n"].As<IEntity>();
                if (KeyOf(item).Version != expected[item.ElementId]) throw new DestinationChangedException(_tableName!);
                if (kind == RowChangeKind.Delete && locked.Current["links"].As<long>() > 0)
                    throw new ExecutionException(
                        $"NEO4J [NODE_HAS_RELATIONSHIPS]: a node that this statement deletes from {_tableName} has relationships, and they would be deleted with it. Nothing was changed. "
                        + "Delete those relationships first, or use DETACH DELETE in EXECUTE.");
                if (names.Any(name => item.Properties.Keys.Any(key => key != name && key.Equals(name, StringComparison.OrdinalIgnoreCase))))
                    throw new ExecutionException(
                        $"NEO4J [AMBIGUOUS_PROPERTY]: {_tableName} has properties whose names differ only in upper and lower case, so it is not clear which one to change. Nothing was changed. "
                        + "Use Cypher in EXECUTE.");
            }
            if (found != part.Count) throw new DestinationChangedException(_tableName!);

            if (kind == RowChangeKind.Delete)
            {
                var deleted = (await RunToEndAsync(tx, $"{find} DELETE n", new { rows = part.Select(change => new { id = change.Key!.Id }) })).Counters;
                return table.IsNode ? deleted.NodesDeleted : deleted.RelationshipsDeleted;
            }

            // Setting a property to null removes it, as it does in Cypher.
            var changed = await tx.RunAsync($"{find} SET n += row.properties RETURN count(n) AS changed", new
            {
                rows = part.Select(change => new
                {
                    id = change.Key!.Id,
                    properties = change.Values.ToDictionary(value => value.Key, value => NormalizePropertyValue(value.Value, value.Key))
                })
            });
            return (await changed.SingleAsync())["changed"].As<long>();
        }

        /// <summary>Changes of the same kind to the same columns, as many as fit in one query.</summary>
        private static async IAsyncEnumerable<List<RowChange>> InPartsAsync(IAsyncEnumerable<RowChange> changes, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var part = new List<RowChange>();
            await foreach (var change in changes.WithCancellation(cancellationToken))
            {
                if (part.Count > 0 && (part.Count == ChangesPerQuery || part[0].Kind != change.Kind || !part[0].Values.Keys.SequenceEqual(change.Values.Keys)))
                {
                    yield return part;
                    part = [];
                }
                part.Add(change);
            }
            if (part.Count > 0) yield return part;
        }

        private static async IAsyncEnumerable<DataTable> RowsOf(List<RowChange> inserts)
        {
            var batch = new DataTable();
            batch.SetColumns(inserts[0].Values.Keys);
            foreach (var insert in inserts) await batch.AddRowAsync(new Row(batch.Schema, [.. insert.Values.Values]));
            yield return batch;
        }
    }
}
