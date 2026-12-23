using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Xml
{
    /// <summary>
    /// Data source implementation for reading and writing XML files.
    /// Supports XPath-style root selection, file compression (ZIP), and encryption.
    /// </summary>
    public class XmlDataSource : IDatabaseSource, IFileBackedDataSource
    {
        private readonly string _filePath;
        private readonly string? _rootPath;
        private readonly bool _compress;
        private readonly Encoding _encoding = Encoding.UTF8;
        private readonly bool _trim = true;
        private readonly EncryptionOptions _encryption;
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;
        private readonly bool _transactional = false;

        public string Path => _filePath;
        public Dictionary<string, string>? Options => _options;

        public IDataSource WithTable(string tableName) => this;
        public string ConnectorType => "XML";

        public XmlDataSource(IExecutionContext context, string filePath, Dictionary<string, string>? options = null)
        {
            _context = context;
            _logger = context.Logger;

            _options = options;
            if (options != null)
            {
                _rootPath = options.TryGetValue("ROOT_PATH", out var rp) ? rp : null;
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

            Func<Stream> opener = () => FileConnectorPathHelper.OpenReadStream(_filePath, _encryption, _compress, ".xml");

            try
            {
                // Pass 1 — stream through once to discover column names (no data retained)
                var columnNames = await DiscoverColumnsAsync(opener, effectiveCancellationToken);
                if (columnNames.Count == 0) yield break;

                var schema = new TableSchema();
                foreach (var col in columnNames) schema.AddColumn(col);

                // Pass 2 — stream through again, yielding one batch at a time
                var currentBatch = new DataTable();
                currentBatch.SetColumns(schema.ColumnNames);
                var activeSchema = currentBatch.Schema;

                await foreach (var record in StreamRecordsAsync(opener, effectiveCancellationToken)
                    .WithCancellation(effectiveCancellationToken))
                {
                    var row = currentBatch.NewRow();
                    foreach (var (name, value) in record.Attributes)
                    {
                        int idx = activeSchema.GetIndex(name);
                        if (idx >= 0) row[idx] = value;
                    }
                    foreach (var (name, value) in record.Children)
                    {
                        int idx = activeSchema.GetIndex(name);
                        if (idx >= 0) row[idx] = _trim ? value.Trim() : value;
                    }

                    await currentBatch.AddRowAsync(row);
                    if (currentBatch.Rows.Count >= batchSize)
                    {
                        yield return currentBatch;
                        currentBatch = new DataTable();
                        currentBatch.SetColumns(schema.ColumnNames);
                    }
                }

                if (currentBatch.Rows.Count > 0)
                    yield return currentBatch;
            }
            finally
            {
            }
        }

        // ── Streaming helpers ─────────────────────────────────────────────────

        private readonly record struct XmlRecord(
            List<(string Name, string Value)> Attributes,
            List<(string Name, string Value)> Children);

        private async Task<List<string>> DiscoverColumnsAsync(
            Func<Stream> streamOpener,
            CancellationToken cancellationToken = default)
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await foreach (var record in StreamRecordsAsync(streamOpener, cancellationToken)
                .WithCancellation(cancellationToken))
            {
                foreach (var (name, _) in record.Attributes) columns.Add(name);
                foreach (var (name, _) in record.Children) columns.Add(name);
            }
            return columns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Streams one <see cref="XmlRecord"/> per repeating element without loading
        /// the full document into memory. Both attribute values and direct leaf-child
        /// text values are captured; nested elements are skipped (same behaviour as
        /// the previous XDocument implementation).
        /// </summary>
        private async IAsyncEnumerable<XmlRecord> StreamRecordsAsync(
            Func<Stream> streamOpener,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var settings = new XmlReaderSettings { Async = true };
            using var fileStream = streamOpener();
            using var textReader = new StreamReader(fileStream, _encoding);
            using var reader = XmlReader.Create(textReader, settings);

            int containerDepth = await NavigateToContainerAsync(reader, cancellationToken);
            if (containerDepth < 0) yield break;

            while (await reader.ReadAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Back past the container — done
                if (reader.Depth <= containerDepth) break;

                if (reader.NodeType != XmlNodeType.Element || reader.Depth != containerDepth + 1)
                    continue;

                var attrs = new List<(string, string)>();
                for (int i = 0; i < reader.AttributeCount; i++)
                {
                    reader.MoveToAttribute(i);
                    attrs.Add((reader.LocalName, reader.Value));
                }
                reader.MoveToElement();

                var children = new List<(string, string)>();
                if (!reader.IsEmptyElement)
                {
                    // XmlSubtreeReader resets Depth to 0 at the record element, so direct child
                    // elements are at sub-depth 1 and their text content is at sub-depth 2.
                    using var sub = reader.ReadSubtree();
                    await sub.ReadAsync(); // consume the record element itself (sub-depth 0)

                    string? childName = null;
                    bool childHasElements = false;
                    var childText = new System.Text.StringBuilder();

                    while (await sub.ReadAsync())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        switch (sub.NodeType)
                        {
                            case XmlNodeType.Element when sub.Depth == 1:
                                FlushChild(children, childName, childHasElements, childText);
                                childName = sub.LocalName;
                                childHasElements = false;
                                childText.Clear();
                                break;
                            case XmlNodeType.Element when sub.Depth > 1:
                                childHasElements = true;
                                break;
                            case XmlNodeType.Text or XmlNodeType.CDATA when sub.Depth == 2:
                                childText.Append(sub.Value);
                                break;
                            case XmlNodeType.EndElement when sub.Depth == 1:
                                FlushChild(children, childName, childHasElements, childText);
                                childName = null;
                                childHasElements = false;
                                childText.Clear();
                                break;
                        }
                    }
                }

                yield return new XmlRecord(attrs, children);
            }
        }

        private static void FlushChild(
            List<(string, string)> children, string? name, bool hasElements, System.Text.StringBuilder text)
        {
            if (name != null && !hasElements)
                children.Add((name, text.ToString()));
        }

        /// <summary>
        /// Advances <paramref name="reader"/> to the container element whose direct
        /// children are the repeating record elements, honoring <see cref="_rootPath"/>.
        /// Returns the depth of that container, or -1 if navigation fails.
        /// </summary>
        private async Task<int> NavigateToContainerAsync(XmlReader reader, CancellationToken cancellationToken = default)
        {
            // Advance to the document root element
            while (await reader.ReadAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.Element) break;
            }
            if (reader.EOF) return -1;

            if (string.IsNullOrEmpty(_rootPath))
                return reader.Depth; // records are direct children of the document root

            var parts = _rootPath.Split(new[] { '.', '/' }, StringSplitOptions.RemoveEmptyEntries);
            int startIdx = 0;

            // If the first segment names the root element, skip it — we're already there
            if (parts.Length > 0 && reader.LocalName.Equals(parts[0], StringComparison.OrdinalIgnoreCase))
                startIdx = 1;

            for (int i = startIdx; i < parts.Length; i++)
            {
                var target = parts[i];
                bool found = false;
                while (await reader.ReadAsync())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (reader.NodeType == XmlNodeType.Element &&
                        reader.LocalName.Equals(target, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) return -1;
            }

            return reader.Depth;
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeWrite(_context, _filePath);
            // One enumeration: the first batch says whether this is a ready-made document, and the
            // same enumerator then supplies the rows. Asking the source twice ran its query twice.
            await using var enumerator = batches.GetAsyncEnumerator(effectiveCancellationToken);
            bool hasBatch = await enumerator.MoveNextAsync();
            string? singleXml = null;
            if (hasBatch && enumerator.Current.ColumnNames.Count == 1 && enumerator.Current.ColumnNames[0] == "XML_F52E2B61")
            {
                singleXml = enumerator.Current.Rows.FirstOrDefault()?[0]?.ToString();
            }

            string tempFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetStagingFilePath(_context, _filePath, _transactional);
            string? publicationFile = null;
            string? zippedTemp = null;
            try
            {
                if (singleXml != null)
                {
                    await System.IO.File.WriteAllTextAsync(tempFile, singleXml, WriteEncoding, effectiveCancellationToken);
                }
                else
                {
                    var pathParts = string.IsNullOrEmpty(_rootPath)
                        ? new[] { "root" }
                        : _rootPath.Split(new[] { '.', '/' }, StringSplitOptions.RemoveEmptyEntries);

                    // Rows are written as they arrive, so the document is never held as one tree. The
                    // settings match XElement.ToString(), which is how this file used to be produced.
                    var settings = new System.Xml.XmlWriterSettings
                    {
                        Async = true,
                        Indent = true,
                        OmitXmlDeclaration = true,
                        // The reader decodes with ENCODING; the writer has to encode with it too, or a
                        // Latin-1 or UTF-16 round trip comes back as different characters.
                        Encoding = WriteEncoding
                    };

                    // INSERT INTO an XML file arrives with append: true. The existing row elements
                    // under ROOT_PATH are copied through ahead of the new rows; the file used to be
                    // overwritten with only the new rows.
                    var existingRows = append ? await ReadExistingRowElementsAsync(pathParts, effectiveCancellationToken) : null;
                    await using (var stream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    await using (var writer = System.Xml.XmlWriter.Create(stream, settings))
                    {
                        foreach (var part in pathParts) writer.WriteStartElement(part);
                        if (existingRows != null)
                        {
                            foreach (var existingRow in existingRows) existingRow.WriteTo(writer);
                        }

                        while (hasBatch)
                        {
                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            var b = enumerator.Current;
                            var columnNames = b.ColumnNames;
                            foreach (var r in b.Rows)
                            {
                                var rowElem = new XElement("row");
                                for (int i = 0; i < columnNames.Count; i++)
                                {
                                    var col = columnNames[i];
                                    var val = r[i];
                                    if (val == null) continue;

                                    var parts = col.Split('.');
                                    XElement current = rowElem;
                                    for (int j = 0; j < parts.Length - 1; j++)
                                    {
                                        var sub = current.Element(parts[j]);
                                        if (sub == null)
                                        {
                                            sub = new XElement(parts[j]);
                                            current.Add(sub);
                                        }
                                        current = sub;
                                    }
                                    current.Add(new XElement(parts.Last(), val));
                                }
                                rowElem.WriteTo(writer);
                            }
                            await writer.FlushAsync();
                            hasBatch = await enumerator.MoveNextAsync();
                        }

                        foreach (var _ in pathParts) writer.WriteEndElement();
                    }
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

        private Encoding WriteEncoding =>
            _encoding.CodePage == Encoding.UTF8.CodePage ? new UTF8Encoding(false) : _encoding;

        /// <summary>
        /// The row elements of the existing file under ROOT_PATH, or null when there is no file.
        /// A file whose element path does not match ROOT_PATH is refused rather than overwritten.
        /// </summary>
        private async Task<List<XElement>?> ReadExistingRowElementsAsync(string[] pathParts, CancellationToken cancellationToken)
        {
            if (!System.IO.File.Exists(_filePath) || new System.IO.FileInfo(_filePath).Length == 0) return null;

            XDocument document;
            await using (var stream = FileConnectorPathHelper.OpenReadStream(_filePath, _encryption, _compress, ".xml"))
            using (var textReader = new StreamReader(stream, _encoding))
            {
                document = await XDocument.LoadAsync(textReader, LoadOptions.None, cancellationToken);
            }

            XElement? container = document.Root;
            if (container == null || container.Name.LocalName != pathParts[0])
                throw new ExecutionException("Cannot append to this XML file: its root element does not match ROOT_PATH. Write to a new file instead.");
            foreach (var part in pathParts.Skip(1))
            {
                container = container.Element(part)
                    ?? throw new ExecutionException("Cannot append to this XML file: its element path does not match ROOT_PATH. Write to a new file instead.");
            }
            return container.Elements().ToList();
        }

        public Task<IEnumerable<string>> GetColumnsAsync() => GetColumnsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            effectiveCancellationToken.ThrowIfCancellationRequested();
            if (!System.IO.File.Exists(_filePath)) return Enumerable.Empty<string>();
            try
            {
                await using var enumerator = ReadBatches(1, effectiveCancellationToken).GetAsyncEnumerator(effectiveCancellationToken);
                if (await enumerator.MoveNextAsync())
                {
                    return enumerator.Current.ColumnNames;
                }
                return Enumerable.Empty<string>();
            }
            catch (Exception ex) { _logger.Debug("[XmlDataSource.GetColumnsAsync] Failed to read columns from '{FilePath}': {Message}", _filePath, ex.Message); return Enumerable.Empty<string>(); }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public async Task TruncateAsync()
        {
            await WriteBatches(AsyncEnumerable.Empty<DataTable>());
        }

        void IFileBackedDataSource.EnsureReadable()
        {
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, _filePath);
            FileSourceAcquisition.EnsureOpenable(_filePath);
        }

        // COMPAT_BREAK: 0.24 — a replaced file used to be emptied before the new rows were read.
        bool IFileBackedDataSource.ReplacesByStaging => true; // #260: a non-append write is staged and published after the last row

        Task<IReadOnlyList<string>?> IFileBackedDataSource.GetReadSchemaAsync(CancellationToken cancellationToken) =>
            FileSourceAcquisition.EmptyFileReadSchemaAsync(this, _filePath, cancellationToken);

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
            if (sql.Trim().ToUpperInvariant().StartsWith("SELECT * FROM ROOT"))
            {
                await foreach (var batch in ReadBatches(10000, cancellationToken).WithCancellation(cancellationToken))
                    yield return batch;
            }
            else
            {
                throw new ExecutionException("Xml connector only supports 'SELECT * FROM ROOT' as native SQL.");
            }
        }

        public string ConnectionString => _filePath;
        public string Dialect => "XML";
        public bool SupportsSqlPushdown => false;
        public Task<IEnumerable<string>> GetTablesAsync() => Task.FromResult<IEnumerable<string>>(new[] { "ROOT" });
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
            string.Equals(tableName, "ROOT", StringComparison.OrdinalIgnoreCase)
                ? GetColumnsAsync(cancellationToken)
                : Task.FromResult(Enumerable.Empty<string>());

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);
    }
}
