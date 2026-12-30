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
using ETL_SQL.Connectors.Files;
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
        private readonly string _givenPath;
        private readonly string? _rootPath;
        private readonly bool _compress;
        private readonly Encoding _encoding = Encoding.UTF8;
        private readonly bool _trim = true;
        private readonly EncryptionOptions _encryption;

        /// <summary>The file to read: <see cref="_filePath"/>, or an encrypted file under an older name (#539).</summary>
        private string ReadPath => _encryption.ReadPath(_filePath, _givenPath, _compress);
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;

        public string Path => _filePath;
        public Dictionary<string, string>? Options => _options;

        public IDataSource WithTable(string tableName) => this;
        public string ConnectorType => "XML";
        public WriteContract Writes => XmlConnector.Contract;

        public XmlDataSource(IExecutionContext context, string filePath, Dictionary<string, string>? options = null)
        {
            _context = context;
            _logger = context.Logger;

            _options = options;
            if (options != null)
            {
                _rootPath = options.TryGetValue("ROOT_PATH", out var rp) ? rp : null;
                _compress = FileOptionValues.IsOn(options, "COMPRESS", _compress);
                _encoding = FileOptionValues.Encoding(options, _encoding);
                _trim = FileOptionValues.IsOn(options, "TRIM", _trim);
            }

            _encryption = new EncryptionOptions(options, context);

            var resolvedPath = context.ResolvePath(filePath.Trim('\'', '\"', ' ', '\t', '\r', '\n'));
            _givenPath = resolvedPath;
            _filePath = _encryption.NameFor(resolvedPath, _compress);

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
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, ReadPath);
            FileSourceAcquisition.EnsureExists(ReadPath); // #181: missing or directory is an error, not zero rows

            Func<Stream> opener = () => FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath);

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
            var hasRows = false;
            await foreach (var record in StreamRecordsAsync(streamOpener, cancellationToken)
                .WithCancellation(cancellationToken))
            {
                hasRows = true;
                foreach (var (name, _) in record.Attributes) columns.Add(name);
                foreach (var (name, _) in record.Children) columns.Add(name);
            }
            if (hasRows && columns.Count == 0 && !string.IsNullOrEmpty(_rootPath)) throw NotTheContainer("has no rows with columns");
            return columns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // COMPAT_BREAK: 0.25 — a ROOT_PATH that names the rows, or nothing at all, gave no rows or a part of them (#736)
        private ExecutionException NotTheContainer(string problem)
        {
            var parts = _rootPath!.Split(['.', '/'], StringSplitOptions.RemoveEmptyEntries);
            var advice = parts.Length > 1 ? $"If {parts[^1]} is a row, use ROOT_PATH = '/{string.Join('/', parts[..^1])}'." : "Use the path from the root of the file.";
            return new ExecutionException($"ROOT_PATH '{_rootPath}' {problem}. It must name the element that contains the rows. {advice}");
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
            if (containerDepth < 0)
            {
                if (string.IsNullOrEmpty(_rootPath)) yield break;
                throw NotTheContainer("is not in the file");
            }
            var container = reader.LocalName;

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
                            case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace when sub.Depth == 2:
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

            // A second element with this name has rows too, and they were not read.
            for (; !string.IsNullOrEmpty(_rootPath) && !reader.EOF && reader.Depth >= containerDepth; await reader.ReadAsync())
                if (reader.NodeType == XmlNodeType.Element && reader.Depth == containerDepth && reader.LocalName == container)
                    throw NotTheContainer("is in the file more than once");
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

        // COMPAT_BREAK: 0.25 — bytes became a row of digits, a time a duration, and a DATE had the format of the computer (#636)
        /// <summary>Numbers, BIT and moments have the form of XML Schema, and so do bytes, as base64.</summary>
        private static object? ToContent(object value) => value switch
        {
            byte[] bytes => Convert.ToBase64String(bytes),
            DateOnly or TimeOnly or TimeSpan => ETL_SQL.Core.Data.TypeConverter.ToInvariantText(value),
            _ => ETL_SQL.Core.Data.ListValue.Of(value)?.ToString() ?? value
        };

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, cancellationToken);

        public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeWrite(_context, _filePath);
            // One enumeration: the first batch says whether this is a ready-made document, and the
            // same enumerator then supplies the rows. Asking the source twice ran its query twice.
            await using var enumerator = batches.GetAsyncEnumerator(effectiveCancellationToken);
            bool hasBatch = await enumerator.MoveNextAsync();
            string? singleXml = null;
            long written = 0;
            if (hasBatch && enumerator.Current.ColumnNames.Count == 1 && enumerator.Current.ColumnNames[0] == "XML_F52E2B61")
            {
                singleXml = enumerator.Current.Rows.FirstOrDefault()?[0]?.ToString();
            }

            string tempFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
            string? publicationFile = null;
            string? zippedTemp = null;
            try
            {
                if (singleXml != null)
                {
                    await System.IO.File.WriteAllTextAsync(tempFile, singleXml, WriteEncoding, effectiveCancellationToken);
                    written = enumerator.Current.Rows.Count; // one ready-made document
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
                        Encoding = WriteEncoding,
                        // A reader turns a carriage return into a line feed, unless it is written as a character reference.
                        NewLineHandling = NewLineHandling.Entitize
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
                                    current.Add(new XElement(parts.Last(), ToContent(val)));
                                }
                                rowElem.WriteTo(writer);
                                written++;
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
                    zippedTemp = ETL_SQL.Core.Common.FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
                    FileConnectorPathHelper.WriteZip(zippedTemp, tempFile, _filePath, _givenPath, ".xml", _encryption);
                    fileToEncrypt = zippedTemp;
                }

                if (_encryption.Enabled)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    publicationFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetStagingFilePath(_context, _filePath);
                    await _encryption.EncryptFileAsync(fileToEncrypt, publicationFile, effectiveCancellationToken, _filePath);
                    fileToEncrypt = publicationFile;
                }

                effectiveCancellationToken.ThrowIfCancellationRequested();
                ETL_SQL.Core.Common.FileConnectorPathHelper.PublishStagedFile(fileToEncrypt, _filePath);

                if (zippedTemp != null && System.IO.File.Exists(zippedTemp))
                {
                    TempFileHelper.SafeDelete(zippedTemp, _logger);
                }
                return new WriteResult(written);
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
            if (!System.IO.File.Exists(ReadPath) || new System.IO.FileInfo(ReadPath).Length == 0) return null;

            XDocument document;
            await using (var stream = FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath))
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
            if (!System.IO.File.Exists(ReadPath)) return Enumerable.Empty<string>();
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
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, ReadPath);
            FileSourceAcquisition.EnsureOpenable(ReadPath);
        }

        // COMPAT_BREAK: 0.24 — a replaced file used to be emptied before the new rows were read.

        Task<IReadOnlyList<string>?> IFileBackedDataSource.GetReadSchemaAsync(CancellationToken cancellationToken) =>
            FileSourceAcquisition.EmptyFileReadSchemaAsync(this, ReadPath, cancellationToken);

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
            FileNativeSql.EnsureWholeRead(sql, parameters, "XML", "SELECT * FROM ROOT");
            await foreach (var batch in ReadBatches(10000, cancellationToken).WithCancellation(cancellationToken))
                yield return batch;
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
