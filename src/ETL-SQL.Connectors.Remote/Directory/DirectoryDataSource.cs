using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Directory
{
    public class DirectoryDataSource : IDataSource
    {
        private readonly string _directoryPath;
        private readonly IExecutionContext _context;
        private readonly bool _subfolders;
        private readonly bool _create = true;
        public string Path => _directoryPath;
        public IDataSource WithTable(string tableName) => this;
        public Dictionary<string, string>? Options { get; }
        public string ConnectorType => "DIRECTORY";
        public WriteContract Writes => WriteContract.ReadOnly;

        public DirectoryDataSource(IExecutionContext context, string path, Dictionary<string, string>? options = null)
        {
            _context = context;
            _directoryPath = context.ResolvePath(path.Trim('\'', '\"', ' ', '\t', '\r', '\n'));

            // Security Hardening: Defense in depth
            context.SecurityService.ValidatePath(_directoryPath);

            Options = options;
            if (options != null && options.TryGetValue("SUBFOLDERS", out var value))
            {
                _subfolders = value.ToUpperInvariant() switch
                {
                    "ON" => true,
                    "OFF" => false,
                    _ => throw new ExecutionException("DIRECTORY SUBFOLDERS requires ON or OFF.")
                };
            }

            if (options != null && options.TryGetValue("CREATE", out var createStr))
            {
                _create = createStr.Equals("ON", StringComparison.OrdinalIgnoreCase) ||
                         createStr.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
            }

            if (_create && !System.IO.Directory.Exists(_directoryPath) && context != null && !context.IsWhatIf)
            {
                System.IO.Directory.CreateDirectory(_directoryPath);
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(DirectoryListing.Columns);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ReadBatches(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (!System.IO.Directory.Exists(Path))
            {
                if (_create && _context is { IsWhatIf: true }) yield break; // a real run would have made it, with no files
                // COMPAT_BREAK: 0.25 — a missing folder looked like an empty one (#737)
                throw new ExecutionException($"The folder '{Path}' of the DIRECTORY connection does not exist.");
            }

            int count = 0;
            var currentBatch = DirectoryListing.CreateTable();
            var files = _subfolders
                ? DirectoryListing.Enumerate(Path, true, 0, _context, effectiveCancellationToken)
                : new DirectoryInfo(Path).EnumerateFiles();

            foreach (var info in files)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                await currentBatch.AddRowAsync(DirectoryListing.CreateRow(currentBatch, info, Path));
                count++;

                if (count >= batchSize)
                {
                    yield return currentBatch;
                    currentBatch = DirectoryListing.CreateTable();
                    count = 0;
                }
            }

            if (currentBatch.Rows.Count > 0)
            {
                yield return currentBatch;
            }
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Writing to a DIRECTORY connection is not supported. Use file operations instead.");
        public object? Snapshot() => Path;
        public void Restore(object? snapshot) { }
        public async ValueTask DisposeAsync()
        {
            await Task.CompletedTask;
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);
    }
}
