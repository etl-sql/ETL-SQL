using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors
{
    /// <summary>
    /// Turns an object-store listing into <c>file_name, full_path, size, last_modified, is_directory</c>
    /// batches of at most <c>batchSize</c> rows. <c>Size</c> is stored as <see cref="decimal"/>, the
    /// engine's runtime integer type.
    /// </summary>
    internal static class FileListingBatches
    {
        internal static readonly string[] Columns = FileMetaData.StandardColumns;

        internal static async IAsyncEnumerable<DataTable> ReadAsync(
            IAsyncEnumerable<FileMetaData> files,
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (batchSize <= 0) batchSize = 10000;
            var table = NewTable();
            var yielded = false;
            await foreach (var f in files.WithCancellation(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await table.AddRowAsync(new Row
                {
                    ["file_name"] = f.Name,
                    ["full_path"] = f.FullPath,
                    // COMPAT_BREAK: 0.22.0 — Size was long; listings also arrived as one batch.
                    ["size"] = (decimal)f.Size,
                    ["last_modified"] = f.LastModified,
                    ["is_directory"] = f.IsDirectory,
                    ["creation_time"] = f.CreationTime,
                    ["permissions"] = f.Permissions,
                    ["owner"] = f.Owner,
                    ["is_symlink"] = f.IsSymlink
                });
                if (table.Rows.Count >= batchSize)
                {
                    yield return table;
                    yielded = true;
                    table = NewTable();
                }
            }

            // An empty listing still yields one empty batch so the schema reaches the caller.
            if (table.Rows.Count > 0 || !yielded)
                yield return table;
        }

        private static DataTable NewTable()
        {
            var table = new DataTable();
            table.Schema = ListingSchema.Remote();
            return table;
        }
    }
}
