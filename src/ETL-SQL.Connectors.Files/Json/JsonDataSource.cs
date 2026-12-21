using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Json
{
    /// <summary>
    /// Data source implementation for reading and writing JSON files.
    /// Supports JSONPath root selection, file compression (ZIP), and encryption.
    /// </summary>
    public class JsonDataSource : IDatabaseSource, IFileBackedDataSource
    {
        private readonly string _filePath;
        private readonly string? _rootPath;
        private readonly bool _compress;
        private readonly Encoding? _encoding;
        private readonly bool _trim = true;
        private readonly EncryptionOptions _encryption;
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext _context;
        private readonly bool _transactional = false;

        public string Path => _filePath;
        public Dictionary<string, string>? Options => _options;

        public IDataSource WithTable(string tableName) => this;
        public string ConnectorType => "JSON";
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public JsonDataSource(IExecutionContext context, string filePath, Dictionary<string, string>? options = null)
        {
            _context = context;
            _logger = context.Logger;

            _options = options;
            if (options != null)
            {
                if (options.TryGetValue("ROOT_PATH", out var rp)) _rootPath = rp;
                if (options.TryGetValue("COMPRESS", out var comp)) _compress = comp.ToUpperInvariant() == "ON";
                if (options.TryGetValue("ENCODING", out var enc))
                {
                    _encoding = enc.ToUpperInvariant() switch
                    {
                        "ANSI" or "LATIN1" => Encoding.GetEncoding("ISO-8859-1"),
                        "UTF8" => Encoding.UTF8,
                        "UTF16" or "UNICODE" => Encoding.Unicode,
                        _ => Encoding.GetEncoding(enc)
                    };
                }
                if (options.TryGetValue("TRIM", out var tr)) _trim = tr.ToUpperInvariant() == "ON" || tr.ToUpperInvariant() == "TRUE";
                if (options.TryGetValue("TRANSACTIONAL", out var tx)) _transactional = tx.ToUpperInvariant() == "ON" || tx.ToUpperInvariant() == "TRUE";
            }

            _encryption = new EncryptionOptions(options);

            var resolvedPath = context.ResolvePath(filePath.Trim('\'', '\"', ' ', '\t', '\r', '\n'));
            _filePath = FileConnectorPathHelper.CoerceFilePathExtension(resolvedPath, _encryption.Enabled, _compress);

            // Security Hardening: Defense in depth
            context.SecurityService.ValidatePath(_filePath);
            context.SecurityService.ValidateFileType(_filePath, context.AllowUnknownFileTypes);
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ReadBatches(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, _filePath);
            FileSourceAcquisition.EnsureExists(_filePath); // #181: missing or directory is an error, not zero rows

            using var stream = OpenDecodedReadStream();
            await foreach (var batch in JsonExtractor.ExtractBatchesAsync(stream, _rootPath, batchSize, _trim)
                .WithCancellation(effectiveCancellationToken))
            {
                yield return batch;
            }
        }

        /// <summary>
        /// The file as UTF-8, whatever ENCODING says it is stored in. The JSON reader only reads
        /// UTF-8, so a Latin-1 or UTF-16 file was decoded as the wrong characters.
        /// </summary>
        private Stream OpenDecodedReadStream()
        {
            var stream = FileConnectorPathHelper.OpenReadStream(_filePath, _encryption, _compress, ".json");
            return _encoding == null || _encoding.CodePage == Encoding.UTF8.CodePage
                ? stream
                : Encoding.CreateTranscodingStream(stream, _encoding, Encoding.UTF8, leaveOpen: false);
        }

        private bool IsNonUtf8Encoding => _encoding != null && _encoding.CodePage != Encoding.UTF8.CodePage;

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            // The writer only writes a top-level array, so rows written through ROOT_PATH could not be
            // read back through the same connection, and the rest of the document would be lost.
            if (!string.IsNullOrEmpty(_rootPath))
                throw new ExecutionException("Cannot write to a JSON connection with ROOT_PATH: rows are written as a top-level array, so they could not be read back through it. Write through a connection without ROOT_PATH.");
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeWrite(_context, _filePath);
            string tempFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetStagingFilePath(_context, _filePath, _transactional);
            string? publicationFile = null;
            string? zippedTemp = null;
            try
            {
                // Rows go to the staging file a batch at a time, so the file's size is not held in memory.
                string? singleJson = null;
                bool alreadyJson = false;
                var options = new JsonSerializerOptions { WriteIndented = true };

                // INSERT INTO a JSON file arrives with append: true. The existing top-level array's
                // elements are copied through unchanged ahead of the new rows; the file used to be
                // overwritten with only the new rows.
                JsonDocument? existing = null;
                if (append && System.IO.File.Exists(_filePath) && new System.IO.FileInfo(_filePath).Length > 0)
                {
                    await using var existingStream = OpenDecodedReadStream();
                    existing = await JsonDocument.ParseAsync(existingStream, cancellationToken: effectiveCancellationToken);
                    if (existing.RootElement.ValueKind != JsonValueKind.Array)
                    {
                        existing.Dispose();
                        throw new ExecutionException("Cannot append to this JSON file: its top level is not an array of rows.");
                    }
                }

                await using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await using (var stream = IsNonUtf8Encoding
                    ? Encoding.CreateTranscodingStream(fileStream, _encoding!, Encoding.UTF8, leaveOpen: true)
                    : fileStream)
                using (existing)
                {
                    await using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = options.Encoder });
                    writer.WriteStartArray();
                    if (existing != null)
                    {
                        foreach (var element in existing.RootElement.EnumerateArray())
                            element.WriteTo(writer);
                    }
                    var dict = new Dictionary<string, object?>();
                    await foreach (var b in batches.WithCancellation(effectiveCancellationToken))
                    {
                        if (b.ColumnNames.Count == 1 && b.ColumnNames[0] == "JSON_F52E2B61")
                        {
                            alreadyJson = true;
                            singleJson = b.Rows.FirstOrDefault()?.Columns.Values.FirstOrDefault()?.ToString();
                            break;
                        }

                        foreach (var r in b.Rows)
                        {
                            dict.Clear();
                            foreach (var col in b.ColumnNames) dict[col] = r[col];
                            JsonSerializer.Serialize(writer, dict, options);
                        }
                        await writer.FlushAsync(effectiveCancellationToken);
                    }
                    writer.WriteEndArray();
                }

                if (alreadyJson && singleJson != null)
                {
                    await System.IO.File.WriteAllTextAsync(tempFile, singleJson, _encoding ?? new UTF8Encoding(false), effectiveCancellationToken);
                }

                string fileToEncrypt = tempFile;
                if (_compress)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    zippedTemp = ETL_SQL.Core.Common.FileConnectorPathHelper.GetStagingFilePath(_context, _filePath, _transactional);
                    using (var zip = System.IO.Compression.ZipFile.Open(zippedTemp, System.IO.Compression.ZipArchiveMode.Create))
                    {
                        string entryName = System.IO.Path.GetFileName(_filePath);
                        if (entryName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            entryName = entryName.Substring(0, entryName.Length - 4);
                        else if (entryName.EndsWith(".pgp", StringComparison.OrdinalIgnoreCase))
                            entryName = entryName.Substring(0, entryName.Length - 4);

                        zip.CreateEntryFromFile(tempFile, entryName);
                    }
                    fileToEncrypt = zippedTemp;
                }

                if (_encryption.Enabled)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    publicationFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetStagingFilePath(_context, _filePath, _transactional);
                    await _encryption.EncryptFileAsync(fileToEncrypt, publicationFile, effectiveCancellationToken);
                    fileToEncrypt = publicationFile;
                }

                effectiveCancellationToken.ThrowIfCancellationRequested();
                ETL_SQL.Core.Common.FileConnectorPathHelper.PublishStagedFile(fileToEncrypt, _filePath, _transactional);

                if (zippedTemp != null && System.IO.File.Exists(zippedTemp))
                {
                    TempFileHelper.SafeDelete(zippedTemp, _logger);
                }
            }
            finally
            {
                TempFileHelper.SafeDelete(publicationFile, _logger);
                TempFileHelper.SafeDelete(zippedTemp, _logger);
                TempFileHelper.SafeDelete(tempFile, _logger);
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync() => GetColumnsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            effectiveCancellationToken.ThrowIfCancellationRequested();
            if (!System.IO.File.Exists(_filePath)) return Enumerable.Empty<string>();

            try
            {
                using var stream = FileConnectorPathHelper.OpenReadStream(_filePath, _encryption, _compress, ".json");
                return await JsonExtractor.GetColumnsAsync(stream, _rootPath, effectiveCancellationToken);
            }
            catch (Exception ex) { _logger.Debug("[JsonDataSource.GetColumnsAsync] Failed to read columns from '{FilePath}': {Message}", _filePath, ex.Message); return Enumerable.Empty<string>(); }
        }

        public async Task TruncateAsync()
        {
            await WriteBatches(AsyncEnumerable.Empty<DataTable>());
        }

        void IFileBackedDataSource.EnsureReadable()
        {
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, _filePath);
            FileSourceAcquisition.EnsureOpenable(_filePath);
        }

        // JSON replaces by writing a staging file; TruncateAsync is WriteBatches of no rows.
        bool IFileBackedDataSource.ReplacesByStaging => true;

        // Only a bare top-level `[]` is predicted: a valid empty source with no columns.
        async Task<IReadOnlyList<string>?> IFileBackedDataSource.GetReadSchemaAsync(CancellationToken cancellationToken)
        {
            // The reader decides: a ROOT_PATH, encryption or compression changes what an empty file looks like.
            return await FileSourceAcquisition.EmptyFileReadSchemaAsync(this, _filePath, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            await Task.CompletedTask;
        }

        public async Task<string> GetVersionAsync() => await Task.FromResult("1.0.0");
        public HashSet<string> GetSupportedFunctions() => new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
            ExecuteRawSql(sql, parameters, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (sql.Trim().ToUpperInvariant().StartsWith("SELECT * FROM FILE"))
            {
                await foreach (var batch in ReadBatches(10000, cancellationToken).WithCancellation(cancellationToken))
                    yield return batch;
            }
            else
            {
                _logger.Debug("[JSON] ExecuteRawSql received unknown SQL: {Sql}. Returning empty result as native pushdown is not supported.", sql);
                yield return new DataTable { ColumnNames = { "Status" }, Rows = { new Row { ["Status"] = "NOT_SUPPORTED" } } };
            }
        }

        public string ConnectionString => _filePath;
        public string Dialect => "JSON";
        public bool SupportsSqlPushdown => false;
        public Task<IEnumerable<string>> GetTablesAsync() => Task.FromResult<IEnumerable<string>>(new[] { "FILE" });
        public Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
        {
            EffectiveCancellationToken(cancellationToken).ThrowIfCancellationRequested();
            return GetTablesAsync();
        }
        public Task<IEnumerable<string>> GetViewsAsync() => Task.FromResult<IEnumerable<string>>(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            EffectiveCancellationToken(cancellationToken).ThrowIfCancellationRequested();
            return GetViewsAsync();
        }
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => GetColumnsAsync(tableName, CancellationToken.None);
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken) =>
            string.Equals(tableName, "FILE", StringComparison.OrdinalIgnoreCase)
                ? GetColumnsAsync(cancellationToken)
                : Task.FromResult(Enumerable.Empty<string>());

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : _context.CancellationToken;
    }
}
