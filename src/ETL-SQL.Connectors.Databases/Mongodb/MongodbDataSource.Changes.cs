using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Servers;

namespace ETL_SQL.Connectors.Mongodb
{
    /// <summary>
    /// #342: UPDATE, DELETE and MERGE change only the matching documents, in one transaction. A single server has no
    /// transactions, and a failure part way would leave some documents changed, so it keeps the rewrite.
    /// </summary>
    // COMPAT_BREAK: 0.25 - these statements replaced the whole collection on every server
    public partial class MongodbDataSource
    {
        private const int ChangesPerRequest = 1000;

        public async Task<bool> CanChangeByRowAsync(CancellationToken cancellationToken)
        {
            var token = EffectiveCancellationToken(cancellationToken);
            try
            {
                var client = GetClient();
                using var found = await client.GetDatabase(_databaseName).WithReadPreference(ReadPreference.Primary).ListCollectionsAsync(
                    new ListCollectionsOptions { Filter = new BsonDocument("name", _tableName) }, token);
                var collection = await found.FirstOrDefaultAsync(token);
                // The driver knows the kind of server now. A transaction cannot write to a view or a capped collection.
                return client.Cluster.Description.Servers.Any(server => server.Type is ServerType.ReplicaSetPrimary or ServerType.ShardRouter or ServerType.LoadBalanced)
                    && (collection == null
                        || collection.GetValue("type", "collection") == "collection" && !collection["options"].AsBsonDocument.GetValue("capped", false).ToBoolean());
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MongoDB", ex);
            }
        }

        public async Task<IReadOnlyList<string>> GetColumnsForChangeAsync(CancellationToken cancellationToken)
        {
            var first = (await GetColumnsInternalAsync(cancellationToken, fromPrimary: true)).ToList();
            var token = EffectiveCancellationToken(cancellationToken);
            try
            {
                using var names = await GetClient().GetDatabase(_databaseName).GetCollection<BsonDocument>(_tableName).WithReadPreference(ReadPreference.Primary)
                    .AggregateAsync<BsonDocument>(new BsonDocument[]
                    {
                        new("$project", new BsonDocument { ["_id"] = 0, ["field"] = new BsonDocument("$objectToArray", "$$ROOT") }),
                        new("$unwind", "$field"),
                        new("$group", new BsonDocument("_id", "$field.k"))
                    }, cancellationToken: token);
                var all = (await names.ToListAsync(token)).Select(name => name["_id"].AsString);
                return [.. first, .. all.Except(first, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MongoDB", ex);
            }
        }

        /// <summary>Both parts are made from the stored bytes, so they tell a 32-bit from a 64-bit number, and the order of the fields.</summary>
        private static RowKey KeyOf(BsonDocument document) =>
            new(IdOf(document), RowFingerprint.Of([KeyValuePair.Create("document", (object?)document.ToBson())]));

        private static string IdOf(BsonDocument document) => Convert.ToHexString(new BsonDocument("_id", document["_id"]).ToBson());

        public IAsyncEnumerable<KeyedBatch> ReadForChangeAsync(IReadOnlyList<string> columns, int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(ReadForChangeCoreAsync(columns, batchSize, cancellationToken), "MongoDB", ShouldWrapProviderException);

        private async IAsyncEnumerable<KeyedBatch> ReadForChangeCoreAsync(
            IReadOnlyList<string> columns, int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var keys = new List<RowKey>();
            await foreach (var batch in ReadBatchesCore(batchSize, cancellationToken, fromPrimary: true, columns, keys))
            {
                yield return new KeyedBatch(batch, keys.ToList());
                keys.Clear();
            }
        }

        public async Task<WriteResult> ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
        {
            var token = EffectiveCancellationToken(cancellationToken);
            if (_context != null && _context.IsWhatIf) return WriteResult.NotStated;

            try
            {
                var client = GetClient();
                // The transaction asks for confirmation. With w=0 on the connection, the driver would not read the answers.
                var documents = client.GetDatabase(_databaseName).GetCollection<BsonDocument>(_tableName).WithWriteConcern(WriteConcern.Acknowledged);
                using var session = await client.StartSessionAsync(options: null, token);
                // All reads see one moment. If another session changes a document after it, the server refuses to write that one.
                session.StartTransaction(new TransactionOptions(ReadConcern.Snapshot, ReadPreference.Primary, WriteConcern.WMajority));
                long confirmed = 0;
                await foreach (var part in RowChange.InPartsAsync(changes, ChangesPerRequest, token))
                {
                    var writes = part[0].Kind == RowChangeKind.Insert ? part.Select((change, i) => InsertOf(change, confirmed + i + 1)).ToList() : await ChangesOfAsync(session, documents, part, confirmed, token);
                    var done = await MutationGuard.SendAsync(MutationGuard.CallEffect, this, () => documents.BulkWriteAsync(session, writes, options: null, token));
                    confirmed += done.InsertedCount + done.MatchedCount + done.DeletedCount;
                }
                token.ThrowIfCancellationRequested();
                await MutationGuard.SendAsync(MutationGuard.CallEffect, this, () => CommitAsync(session));
                return new WriteResult(confirmed);
                // Without a commit, disposing the session ends the transaction, and nothing is changed.
            }
            catch (MongoException ex) when (IsWriteConflict(ex))
            {
                throw new DestinationChangedException(_tableName!);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MongoDB", ex);
            }
        }

        /// <summary>The driver asks a second time if the connection is lost, which is safe: a transaction commits only once.</summary>
        private static async Task CommitAsync(IClientSessionHandle session)
        {
            try
            {
                await session.CommitTransactionAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is MongoException { } failed && failed.HasErrorLabel("UnknownTransactionCommitResult") || ex is TimeoutException or System.IO.IOException)
            {
                // No transient kind: a retry could make the changes a second time.
                throw new ExecutionException(
                    "MongoDB connector error: the connection was lost while the changes were being committed, so the outcome is unknown. "
                    + "Either all of them were made or none. Check the collection before you run the statement again.");
            }
        }

        private static bool IsWriteConflict(MongoException ex) => ex switch
        {
            MongoCommandException command => command.Code == 112,
            MongoBulkWriteException<BsonDocument> bulk => bulk.WriteErrors.Any(error => error.Code == 112),
            _ => false
        };

        private WriteModel<BsonDocument> InsertOf(RowChange change, long number)
        {
            var document = new BsonDocument();
            foreach (var (name, value) in change.Values) SetField(document, name, value, number);
            return new InsertOneModel<BsonDocument>(document);
        }

        /// <summary>A null _id is left out, so that MongoDB generates one.</summary>
        private void SetField(BsonDocument document, string name, object? value, long number)
        {
            var stored = ConvertToBsonValue(value, name, number);
            if (name != "_id" || !stored.IsBsonNull) document[name] = stored;
        }

        private async Task<List<WriteModel<BsonDocument>>> ChangesOfAsync(
            IClientSessionHandle session, IMongoCollection<BsonDocument> documents, List<RowChange> part, long before, CancellationToken cancellationToken)
        {
            var expected = part.Select((change, i) => (Change: change, Number: before + i + 1)).ToDictionary(row => (string)row.Change.Key!.Id, StringComparer.Ordinal);
            var ids = new BsonArray(expected.Keys.Select(id => MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonDocument>(Convert.FromHexString(id))["_id"]));
            var writes = new List<WriteModel<BsonDocument>>(part.Count);
            using var current = await documents.FindAsync(session, new BsonDocument("_id", new BsonDocument("$in", ids)), options: null, cancellationToken);
            while (await current.MoveNextAsync(cancellationToken))
            {
                foreach (var document in current.Current)
                {
                    if (!expected.TryGetValue(IdOf(document), out var row) || KeyOf(document).Version != row.Change.Key!.Version)
                        throw new DestinationChangedException(_tableName!);
                    var filter = new BsonDocument("_id", document["_id"]);
                    if (row.Change.Kind == RowChangeKind.Delete)
                    {
                        writes.Add(new DeleteOneModel<BsonDocument>(filter));
                        continue;
                    }
                    // The document that was just read, with the new values in it. $set would take a dot in a name for a path.
                    foreach (var (name, value) in row.Change.Values) SetField(document, name, value, row.Number);
                    writes.Add(new ReplaceOneModel<BsonDocument>(filter, document));
                }
            }
            return writes.Count == part.Count ? writes : throw new DestinationChangedException(_tableName!);
        }
    }
}
