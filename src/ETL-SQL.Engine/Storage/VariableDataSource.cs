using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Storage
{
    /// <summary>
    /// A data source that wraps a session variable, allowing data to be written to
    /// and read from @Variables using SELECT INTO and standard SELECT FROM syntax.
    /// </summary>
    public class VariableDataSource : IDataSource, IEngineLocalDataSource
    {
        private readonly string _variableName;
        private readonly IExecutionContext _context;
        private readonly InMemoryDataSource _inner;

        public string Path => _variableName;
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "VARIABLE";

        public VariableDataSource(string variableName, IExecutionContext context)
        {
            _variableName = variableName;
            _context = context;
            _inner = new InMemoryDataSource
            {
                Validator = context as IDataValidator,
                ExecutionContext = context,
                MaxInMemoryBatches = context.MaxInMemoryBatches
            };
        }

        private bool _loaded = false;
        private async Task EnsureLoaded(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_loaded) return;
            if (_context.VarContext.ContainsVariable(_variableName))
            {
                var val = _context.VarContext.GetVariable(_variableName);
                if (val is DataTable dt)
                {
                    await MutationGuard.WriteWorkTable(_inner, new[] { dt }.ToAsyncEnumerable(), append: false, cancellationToken);
                }
            }
            _loaded = true;
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ReadBatches(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            await EnsureLoaded(effectiveCancellationToken);
            await foreach (var batch in _inner.ReadBatches(batchSize, effectiveCancellationToken).WithCancellation(effectiveCancellationToken))
            {
                yield return batch;
            }
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            await MutationGuard.WriteWorkTable(_inner, batches, append, effectiveCancellationToken);

            // Consolidate into a single DataTable for the variable.
            // This ensures that @Variables behave like standard DataTables for all other engine operations.
            var result = new DataTable();
            bool columnSet = false;

            await foreach (var batch in _inner.ReadBatches(10000, effectiveCancellationToken).WithCancellation(effectiveCancellationToken))
            {
                if (!columnSet)
                {
                    result.SetColumns(batch.ColumnNames);
                    columnSet = true;
                }
                foreach (var row in batch.Rows)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    await result.AddRowAsync(row);
                }
            }

            if (!_context.VarContext.ContainsVariable(_variableName))
            {
                _context.VarContext.DeclareVariable(_variableName, result);
            }
            else
            {
                _context.VarContext.SetVariable(_variableName, result);
            }

        }

        public Task TruncateAsync() => MutationGuard.TruncateAsync(_inner);
        public async Task<IEnumerable<string>> GetColumnsAsync()
        {
            await EnsureLoaded();
            return await _inner.GetColumnsAsync();
        }
        public object? Snapshot() => _inner.Snapshot();
        public void Restore(object? snapshot) => _inner.Restore(snapshot);
        public IDataSource WithTable(string tableName) => this;

        public async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync();
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : _context.CancellationToken;
    }
}

