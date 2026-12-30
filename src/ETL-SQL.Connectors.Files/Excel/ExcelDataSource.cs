using System;
using System.Collections.Generic;
using System.Data; // For DataSet
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Xml.Linq;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ExcelDataReader;
using MiniExcelLibs;

namespace ETL_SQL.Connectors.Excel
{
    public class ExcelDataSource : IDataSource, IFileBackedDataSource
    {
        private readonly string _filePath;
        private readonly string _givenPath;
        private readonly string? _sheetName;
        private readonly int? _sheetIndex;
        private readonly int? _startRow;
        private readonly bool _hasHeader;
        private readonly bool _compress;
        private readonly EncryptionOptions _encryption;

        /// <summary>The file to read: <see cref="_filePath"/>, or an encrypted file under an older name (#539).</summary>
        private string ReadPath => _encryption.ReadPath(_filePath, _givenPath, _compress);
        private readonly string? _range;
        private readonly Dictionary<string, string>? _options;
        private readonly IEnumerable<ColumnDefinition>? _templateSchema;
        private readonly bool _ignoreExtraColumns;
        private readonly bool _nullMissingColumns;
        private readonly bool _mapByHeaderName;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;
        private readonly bool _overwriteWorkbook = false;

        public string Path => _filePath;
        public Dictionary<string, string>? Options => _options;
        public IDataSource WithTable(string tableName)
        {
            if (string.IsNullOrWhiteSpace(tableName)
                || tableName.Equals("FILE", StringComparison.OrdinalIgnoreCase))
            {
                return this;
            }

            if (tableName.Equals("_sheets", StringComparison.OrdinalIgnoreCase))
            {
                return new ExcelSheetsMetadataDataSource(this);
            }

            var derived = _options != null
                ? new Dictionary<string, string>(_options, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            derived["SHEET"] = tableName;
            derived.Remove("SHEET_INDEX");
            return new ExcelDataSource(_context!, _givenPath, derived, _templateSchema);
        }
        public string ConnectorType => "EXCEL";
        public WriteContract Writes => ExcelConnector.Contract;
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public ExcelDataSource(IExecutionContext context, string filePath, Dictionary<string, string>? options = null, IEnumerable<ColumnDefinition>? templateSchema = null)
        {
            _context = context;
            _logger = context.Logger;
            _templateSchema = templateSchema;

            _options = options;
            _hasHeader = true; // Default

            if (options != null)
            {
                if (options.TryGetValue("SHEET", out var s)) _sheetName = s;
                if (options.TryGetValue("SHEET_INDEX", out var si) && !string.IsNullOrWhiteSpace(si))
                {
                    if (!int.TryParse(si.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedSheetIndex) || parsedSheetIndex < 1)
                        throw new ExecutionException($"EXCEL option SHEET_INDEX must be a positive 1-based integer, not '{si}'.");
                    _sheetIndex = parsedSheetIndex;
                }
                if (!string.IsNullOrEmpty(_sheetName) && _sheetIndex.HasValue)
                    throw new ExecutionException("EXCEL options SHEET and SHEET_INDEX are mutually exclusive.");

                if (options.TryGetValue("START_ROW", out var sr) && !string.IsNullOrWhiteSpace(sr))
                {
                    if (!int.TryParse(sr.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedStartRow) || parsedStartRow < 1)
                        throw new ExecutionException($"EXCEL option START_ROW must be a positive 1-based integer, not '{sr}'.");
                    _startRow = parsedStartRow;
                }
                _hasHeader = FileOptionValues.IsOn(options, "HEADER", _hasHeader);
                if (options.TryGetValue("RANGE", out var r)) _range = r;
                _compress = FileOptionValues.IsOn(options, "COMPRESS", _compress);
                _ignoreExtraColumns = FileOptionValues.IsOn(options, "IGNORE_EXTRA_COLUMNS", _ignoreExtraColumns);
                _nullMissingColumns = FileOptionValues.IsOn(options, "NULL_MISSING_COLUMNS", _nullMissingColumns);
                _mapByHeaderName = FileOptionValues.IsOn(options, "MAP_BY_HEADER_NAME", _mapByHeaderName);
                _overwriteWorkbook = FileOptionValues.IsOn(options, "OVERWRITE_WORKBOOK", _overwriteWorkbook);
            }

            _encryption = new EncryptionOptions(options, context);

            var resolvedPath = context.ResolvePath(filePath.Trim('\'', '\"', ' ', '\t', '\r', '\n'));
            _givenPath = resolvedPath;
            _filePath = _encryption.NameFor(resolvedPath, _compress);

            // Security Hardening: Defense in depth
            context.SecurityService.ValidatePath(_filePath);
            context.SecurityService.ValidateFileType(_filePath, context.AllowUnknownFileTypes);

            // Register encoding provider for ExcelDataReader (needed for .net core)
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }

        public IAsyncEnumerable<ETL_SQL.Data.DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<ETL_SQL.Data.DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(ReadBatchesCore(batchSize, cancellationToken), "Excel", ex => ex is not ExecutionException and not OperationCanceledException, cancellationToken);

        private async IAsyncEnumerable<ETL_SQL.Data.DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize));
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, ReadPath);
            FileSourceAcquisition.EnsureExists(ReadPath); // #181: missing or directory is an error, not zero rows

            var baseStream = FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath);
            using var stream = await GetSeekableStreamAsync(baseStream, effectiveCancellationToken);
            effectiveCancellationToken.ThrowIfCancellationRequested();
            using var reader = ExcelReaderFactory.CreateReader(stream);

            // COMPAT_BREAK: 0.20.0 — read the selected sheet into bounded batches, not a workbook DataSet.
            // ExcelDataReader has only synchronous Read/NextResult APIs; cancellation is checked between calls.
            if (!PrepareSelectedSheet(reader, effectiveCancellationToken, out var rowCount)) yield break;
            var range = ExcelRange.Parse(_range, rowCount, reader.FieldCount);

            int requestedStartRow = _startRow.HasValue
                ? Math.Max(range.StartRow, _startRow.Value - 1)
                : range.StartRow;
            int endRow = Math.Min(range.EndRow, rowCount - 1);
            int startRow = _startRow.HasValue ? requestedStartRow : Math.Min(requestedStartRow, rowCount - 1);
            int startCol = Math.Min(range.StartCol, reader.FieldCount - 1);
            int endCol = Math.Min(range.EndCol, reader.FieldCount - 1);

            if (startRow < 0 || startRow > endRow || startRow >= rowCount || startCol < 0 || startCol > endCol) yield break;

            var excelCols = new List<string>();
            int dataStartRow = startRow;
            for (int r = 0; r <= startRow; r++)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                if (!reader.Read()) yield break;
            }

            if (_hasHeader)
            {
                for (int c = startCol; c <= endCol; c++)
                {
                    excelCols.Add(reader.GetValue(c)?.ToString()?.Trim() ?? "");
                }
                dataStartRow++;
            }
            else
            {
                for (int c = startCol; c <= endCol; c++)
                {
                    excelCols.Add(GeneratedColumns.Name(c - startCol + 1));
                }
            }

            var inputSchema = _hasHeader ? GeneratedColumns.FillBlanks(excelCols, "Column")
                : GeneratedColumns.Headerless(excelCols, "Column");
            var actualHeaders = new List<string>();
            var sourceMapping = new List<int>();
            var sourceColumnCount = excelCols.Count;

            bool strictSchema = FileOptionValues.IsOn(_options, "STRICT_SCHEMA", false);

            if (_templateSchema != null && (_mapByHeaderName || _ignoreExtraColumns || _nullMissingColumns || strictSchema))
            {
                var expectedCols = _templateSchema.Select(c => c.ColumnName).ToList();

                if (_mapByHeaderName && _hasHeader)
                {
                    EnsureUniqueHeaders(excelCols, "Excel sheet");

                    var usedIndices = new HashSet<int>();
                    for (int i = 0; i < expectedCols.Count; i++)
                    {
                        var expectedName = expectedCols[i];
                        int idx = excelCols.FindIndex(h => h.Equals(expectedName, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0)
                        {
                            actualHeaders.Add(expectedCols[i]);
                            sourceMapping.Add(idx);
                            usedIndices.Add(idx);
                        }
                        else
                        {
                            if (_nullMissingColumns)
                            {
                                actualHeaders.Add(expectedCols[i]);
                                sourceMapping.Add(-1);
                            }
                            else if (strictSchema)
                            {
                                throw new ExecutionException($"Required column '{expectedName}' is missing from the Excel sheet header.");
                            }
                        }
                    }

                    for (int j = 0; j < excelCols.Count; j++)
                    {
                        if (!usedIndices.Contains(j))
                        {
                            if (!_ignoreExtraColumns)
                            {
                                if (strictSchema)
                                {
                                    throw new ExecutionException($"Excel sheet contains extra column '{excelCols[j]}' that is not in the expected template schema.");
                                }
                                else
                                {
                                    actualHeaders.Add(excelCols[j]);
                                    sourceMapping.Add(j);
                                }
                            }
                        }
                    }
                }
                else
                {
                    int maxCols = Math.Max(expectedCols.Count, excelCols.Count);
                    for (int i = 0; i < maxCols; i++)
                    {
                        if (i < expectedCols.Count && i < excelCols.Count)
                        {
                            actualHeaders.Add(expectedCols[i]);
                            sourceMapping.Add(i);
                        }
                        else if (i < expectedCols.Count)
                        {
                            if (_nullMissingColumns)
                            {
                                actualHeaders.Add(expectedCols[i]);
                                sourceMapping.Add(-1);
                            }
                            else if (strictSchema)
                            {
                                throw new ExecutionException($"Excel sheet contains fewer columns ({excelCols.Count}) than expected ({expectedCols.Count}).");
                            }
                        }
                        else
                        {
                            if (!_ignoreExtraColumns)
                            {
                                if (strictSchema)
                                {
                                    throw new ExecutionException($"Excel sheet contains more columns ({excelCols.Count}) than expected ({expectedCols.Count}).");
                                }
                                else
                                {
                                    actualHeaders.Add(excelCols[i]);
                                    sourceMapping.Add(i);
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                actualHeaders = excelCols;
                sourceMapping = Enumerable.Range(0, excelCols.Count).ToList();
            }

            var etlBatch = new ETL_SQL.Data.DataTable();
            var schema = _templateSchema == null
                ? inputSchema : new TableSchema(actualHeaders);
            etlBatch.Schema = schema.CopyColumns();
            var ignoredExtraColumnCount = Math.Max(0, sourceColumnCount - sourceMapping.Where(i => i >= 0).Distinct().Count());
            var nullFilledMissingColumnCount = sourceMapping.Count(i => i < 0);
            var emitResilienceDiagnostics = ignoredExtraColumnCount > 0 || nullFilledMissingColumnCount > 0;
            var affectedRowCount = 0;
            var yielded = false;

            for (int r = dataStartRow; r <= endRow; r++)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                if ((r > dataStartRow || _hasHeader) && !reader.Read()) break;
                var etlRow = etlBatch.NewRow();
                for (int i = 0; i < actualHeaders.Count; i++)
                {
                    string colName = actualHeaders[i];
                    int excelColIndex = i < sourceMapping.Count ? sourceMapping[i] : -1;
                    if (excelColIndex >= 0 && (startCol + excelColIndex) < reader.FieldCount)
                    {
                        int sheetColIdx = startCol + excelColIndex;
                        var value = reader.GetValue(sheetColIdx);
                        etlRow[colName] = value == DBNull.Value ? null : value;
                    }
                    else
                    {
                        etlRow[colName] = null;
                    }
                }
                await etlBatch.AddRowAsync(etlRow);
                affectedRowCount++;

                if (etlBatch.Rows.Count >= batchSize)
                {
                    yield return etlBatch;
                    yielded = true;
                    etlBatch = new ETL_SQL.Data.DataTable();
                    etlBatch.Schema = schema.CopyColumns();
                }
            }

            // #181: a sheet with a header and no data rows is an empty table with known columns. Yield
            // the header as an empty batch so the columns survive and unknown names fail.
            if (etlBatch.Rows.Count > 0 || !yielded)
                yield return etlBatch;

            if (emitResilienceDiagnostics)
            {
                _logger.Info(
                    "EXCEL schema resilience applied: ignored extra columns={IgnoredExtraColumns}; null-filled missing columns={NullFilledMissingColumns}; affected rows={AffectedRows}.",
                    ignoredExtraColumnCount,
                    nullFilledMissingColumnCount,
                    affectedRowCount);
            }
        }

        private bool MoveToSelectedSheet(IExcelDataReader reader, CancellationToken cancellationToken)
        {
            if (_sheetIndex.HasValue)
            {
                int current = 1;
                while (current < _sheetIndex.Value)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!reader.NextResult()) return false;
                    current++;
                }
                return true;
            }

            if (string.IsNullOrEmpty(_sheetName)) return true;
            var sanitizedName = SanitizeSheetName(_sheetName);
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(reader.Name, _sheetName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(reader.Name, sanitizedName, StringComparison.OrdinalIgnoreCase))
                    return true;
            } while (reader.NextResult());
            return false;
        }

        private bool PrepareSelectedSheet(IExcelDataReader reader, CancellationToken cancellationToken, out int rowCount)
        {
            rowCount = 0;
            if (!MoveToSelectedSheet(reader, cancellationToken)) return false;
            // AsDataSet omitted trailing empty rows. Count the populated extent without retaining
            // cell objects, then reset so range clamping and HEADER retain those existing semantics.
            var rowIndex = 0;
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                rowIndex++;
                for (var column = 0; column < reader.FieldCount; column++)
                {
                    if (reader.GetValue(column) is { } value && value != DBNull.Value)
                    {
                        rowCount = rowIndex;
                        break;
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            reader.Reset();
            return MoveToSelectedSheet(reader, cancellationToken);
        }

        private static void EnsureUniqueHeaders(IReadOnlyList<string> headers, string sourceDescription)
        {
            var duplicate = headers
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .GroupBy(h => h, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1);

            if (duplicate != null)
            {
                throw new ExecutionException($"{sourceDescription} header contains duplicate column '{duplicate.Key}'. MAP_BY_HEADER_NAME requires unique source headers.");
            }
        }

        /// <summary>The new rows that the workbook writer took.</summary>
        private sealed class WrittenRows { public long Rows; }

        private async Task<object> BuildSheetValueAsync(
            List<Dictionary<string, object?>> existingRows,
            List<string> existingColumns,
            IAsyncEnumerable<ETL_SQL.Data.DataTable> batches,
            WrittenRows written,
            CancellationToken cancellationToken)
        {
            // Peek the first row so a zero-row write with known columns can hand MiniExcel an empty
            // DataTable, preserving the header row (#252). Non-empty writes still stream row-by-row.
            var columns = existingColumns;
            var enumerator = SheetRows(existingRows, columns, batches, written, cancellationToken).GetAsyncEnumerator(cancellationToken);
            if (await enumerator.MoveNextAsync())
            {
                return PrependAndContinue(enumerator.Current, enumerator);
            }

            await enumerator.DisposeAsync();
            if (_hasHeader && columns.Count > 0)
            {
                var empty = new System.Data.DataTable();
                foreach (var col in columns)
                    empty.Columns.Add(col, typeof(object));
                return empty;
            }
            return Array.Empty<Dictionary<string, object?>>();
        }

        private static async IAsyncEnumerable<Dictionary<string, object?>> PrependAndContinue(
            Dictionary<string, object?> first,
            IAsyncEnumerator<Dictionary<string, object?>> rest)
        {
            await using (rest)
            {
                yield return first;
                while (await rest.MoveNextAsync())
                    yield return rest.Current;
            }
        }

        private async IAsyncEnumerable<Dictionary<string, object?>> SheetRows(
            List<Dictionary<string, object?>> existingRows,
            List<string> existingColumns,
            IAsyncEnumerable<ETL_SQL.Data.DataTable> batches,
            WrittenRows written,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // An appended sheet keeps its own columns; a new one takes them from the first batch that has any.
            var columns = existingColumns;
            foreach (var row in existingRows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mapped = new Dictionary<string, object?>(columns.Count);
                foreach (var col in columns)
                {
                    row.TryGetValue(col, out var raw);
                    mapped[col] = CoerceValue(raw);
                }
                yield return mapped;
            }

            await foreach (var batch in batches.WithCancellation(cancellationToken))
            {
                if (columns.Count == 0 && batch.ColumnNames.Count > 0)
                    columns.AddRange(batch.ColumnNames);
                var inBatch = new HashSet<string>(batch.ColumnNames, StringComparer.OrdinalIgnoreCase);

                foreach (var row in batch.Rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var mapped = new Dictionary<string, object?>(columns.Count);
                    foreach (var col in columns)
                    {
                        mapped[col] = inBatch.Contains(col) ? ToCell(row[col], col, written.Rows + 1) : null;
                    }
                    written.Rows++;
                    yield return mapped;
                }
            }
        }
        public Task WriteBatches(IAsyncEnumerable<ETL_SQL.Data.DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<ETL_SQL.Data.DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, cancellationToken);

        public async Task<WriteResult> WriteAsync(
            IAsyncEnumerable<ETL_SQL.Data.DataTable> batches,
            bool append,
            CancellationToken cancellationToken)
        {
            // SHEET_INDEX and START_ROW select what to read. The writer names its sheet from SHEET
            // and always writes from row 1, so honoring them on write would rename or misread a sheet.
            if (_sheetIndex.HasValue)
                throw new ExecutionException("EXCEL option SHEET_INDEX applies to reads only; use SHEET to name the sheet to write.");
            if (_startRow.HasValue)
                throw new ExecutionException("EXCEL option START_ROW applies to reads only; writes start at row 1.");

            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeWrite(_context, _filePath);
            try
            {
                return await WriteBatchesCore(batches, append, EffectiveCancellationToken(cancellationToken));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw ConnectorExceptionWrapper.Wrap("Excel", ex);
            }
        }

        private async Task<WriteResult> WriteBatchesCore(
            IAsyncEnumerable<ETL_SQL.Data.DataTable> batches,
            bool append,
            CancellationToken effectiveCancellationToken)
        {
            string sheetName = string.IsNullOrWhiteSpace(_sheetName) ? "Sheet1" : _sheetName;
            sheetName = SanitizeSheetName(sheetName);

            var existingRows = new List<Dictionary<string, object?>>();
            var existingColumns = new List<string>();
            var written = new WrittenRows();
            var book = new Dictionary<string, object>();
            bool targetInserted = false;
            bool patchedExistingXlsx = false;

            string tempFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
            string? publicationFile = null;
            string? zippedTemp = null;
            try
            {
                var existingInfo = new System.IO.FileInfo(ReadPath);
                if ((append || !_overwriteWorkbook) && existingInfo.Exists && existingInfo.Length > 0)
                {
                    if (!_overwriteWorkbook && await TryCopyExistingWorkbookToTempAsync(tempFile, effectiveCancellationToken))
                    {
                        if (append)
                        {
                            LoadTargetSheetForAppend(tempFile, existingColumns, existingRows, ref sheetName, effectiveCancellationToken);
                        }

                        var singleSheetBook = new Dictionary<string, object>
                        {
                            [sheetName] = await BuildSheetValueAsync(existingRows, existingColumns, batches, written, effectiveCancellationToken)
                        };
                        using var generatedStream = new MemoryStream();
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        await MiniExcel.SaveAsAsync(generatedStream, singleSheetBook, printHeader: _hasHeader, excelType: ExcelType.XLSX);
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        generatedStream.Position = 0;

                        PatchSingleSheetInXlsxArchive(tempFile, generatedStream, sheetName, effectiveCancellationToken);
                        patchedExistingXlsx = true;
                    }
                    else
                    {
                        // Legacy non-ZIP .xls fallback (or append with OVERWRITE_WORKBOOK = ON).
                        var sheets = new List<(string Name, bool Loaded)>();
                        int targetIndex = -1;
                        System.Data.DataSet result;
                        try
                        {
                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            var baseStream = FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath);
                            using (var stream = GetSeekableStream(baseStream))
                            using (var reader = ExcelReaderFactory.CreateReader(stream))
                            {
                                result = reader.AsDataSet(new ExcelDataSetConfiguration()
                                {
                                    ConfigureDataTable = (_) => new ExcelDataTableConfiguration() { UseHeaderRow = false },
                                    FilterSheet = (sheetReader, index) =>
                                    {
                                        effectiveCancellationToken.ThrowIfCancellationRequested();
                                        bool load;
                                        if (targetIndex < 0 && IsTargetSheet(sheetReader.Name, index))
                                        {
                                            targetIndex = index;
                                            load = append;
                                        }
                                        else
                                        {
                                            load = !_overwriteWorkbook;
                                        }
                                        sheets.Add((sheetReader.Name, load));
                                        return load;
                                    }
                                });
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Writing anyway would drop the rows being appended to, or every other worksheet.
                            throw new ExecutionException(
                                $"EXCEL could not read the existing workbook '{System.IO.Path.GetFileName(_filePath)}' to " +
                                (append ? "append to it" : "preserve its other worksheets") +
                                "; nothing was written. Fix or remove the file" +
                                (append ? "." : ", or set OVERWRITE_WORKBOOK = ON to replace the whole workbook.") +
                                $" ({ex.Message})", ex);
                        }

                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        int loadedIndex = 0;
                        for (int i = 0; i < sheets.Count; i++)
                        {
                            var (name, loaded) = sheets[i];
                            System.Data.DataTable? table = loaded ? result.Tables[loadedIndex++] : null;
                            if (i == targetIndex)
                            {
                                // Keep the existing sheet's own name (and position), so a write without SHEET does
                                // not rename the first sheet and a case difference does not create a duplicate.
                                sheetName = name;
                                if (table != null)
                                {
                                    ExtractSheetRows(table, existingColumns, existingRows, effectiveCancellationToken);
                                }
                                book[sheetName] = await BuildSheetValueAsync(existingRows, existingColumns, batches, written, effectiveCancellationToken);
                                targetInserted = true;
                            }
                            else if (table != null)
                            {
                                book[name] = BuildPreservedSheetTable(table, _hasHeader, effectiveCancellationToken);
                            }
                        }
                    }
                }

                if (!patchedExistingXlsx)
                {
                    if (!targetInserted)
                    {
                        // New rows go to the workbook as they arrive. Only an append holds rows in memory, and
                        // only the sheet it has to rewrite.
                        book[sheetName] = await BuildSheetValueAsync(existingRows, existingColumns, batches, written, effectiveCancellationToken);
                    }

                    using (var stream = new FileStream(tempFile, FileMode.Create, FileAccess.Write))
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        await MiniExcel.SaveAsAsync(stream, book, printHeader: _hasHeader, excelType: ExcelType.XLSX);
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                    }
                }

                string fileToEncrypt = tempFile;
                if (_compress)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    zippedTemp = ETL_SQL.Core.Common.FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
                    FileConnectorPathHelper.WriteZip(zippedTemp, tempFile, _filePath, _givenPath, ".xlsx", _encryption);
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
                return new WriteResult(written.Rows);
            }
            finally
            {
                TempFileHelper.SafeDelete(publicationFile, _logger);
                TempFileHelper.SafeDelete(zippedTemp, _logger);
                TempFileHelper.SafeDelete(tempFile, _logger);
            }
        }

        private async Task<bool> TryCopyExistingWorkbookToTempAsync(string tempFile, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                using var sourceStream = FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath);
                using (var dest = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await sourceStream.CopyToAsync(dest, ct);
                }

                // Verify it is an OpenXML .xlsx package with workbook.xml and workbook.xml.rels.
                using var checkStream = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var archive = new ZipArchive(checkStream, ZipArchiveMode.Read);
                return archive.GetEntry("xl/workbook.xml") != null
                    && archive.GetEntry("xl/_rels/workbook.xml.rels") != null
                    && archive.GetEntry("[Content_Types].xml") != null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        private void LoadTargetSheetForAppend(
            string workbookPath,
            List<string> existingColumns,
            List<Dictionary<string, object?>> existingRows,
            ref string sheetName,
            CancellationToken ct)
        {
            int targetIndex = -1;
            string? matchedName = null;
            System.Data.DataSet result;
            try
            {
                using var stream = new FileStream(workbookPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var reader = ExcelReaderFactory.CreateReader(stream);
                result = reader.AsDataSet(new ExcelDataSetConfiguration
                {
                    ConfigureDataTable = (_) => new ExcelDataTableConfiguration { UseHeaderRow = false },
                    FilterSheet = (sheetReader, index) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        if (targetIndex < 0 && IsTargetSheet(sheetReader.Name, index))
                        {
                            targetIndex = index;
                            matchedName = sheetReader.Name;
                            return true;
                        }
                        return false;
                    }
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ExecutionException(
                    $"EXCEL could not read the existing workbook '{System.IO.Path.GetFileName(_filePath)}' to append to it; nothing was written. Fix or remove the file. ({ex.Message})",
                    ex);
            }

            if (matchedName != null)
            {
                sheetName = matchedName;
                if (result.Tables.Count > 0)
                {
                    ExtractSheetRows(result.Tables[0], existingColumns, existingRows, ct);
                }
            }
        }

        private void PatchSingleSheetInXlsxArchive(
            string targetWorkbookPath,
            MemoryStream generatedSingleSheetXlsx,
            string sheetName,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            XDocument generatedSheetDoc;
            XDocument generatedStyles;
            using (var genArchive = new ZipArchive(generatedSingleSheetXlsx, ZipArchiveMode.Read, leaveOpen: true))
            {
                var genSheetEntry = genArchive.GetEntry("xl/worksheets/sheet1.xml")
                    ?? genArchive.Entries.FirstOrDefault(e =>
                        e.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)
                        && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    ?? throw new ExecutionException("EXCEL writer could not locate generated worksheet XML.");
                using var genSheetStream = genSheetEntry.Open();
                generatedSheetDoc = XDocument.Load(genSheetStream, LoadOptions.PreserveWhitespace);
                using var styleStream = genArchive.GetEntry("xl/styles.xml")!.Open();
                generatedStyles = XDocument.Load(styleStream);
            }

            XNamespace ssNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            XNamespace relDocNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            XNamespace pkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
            XNamespace ctNs = "http://schemas.openxmlformats.org/package/2006/content-types";

            using var archiveStream = new FileStream(targetWorkbookPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Update);

            var workbookEntry = archive.GetEntry("xl/workbook.xml")
                ?? throw new ExecutionException("EXCEL workbook is missing xl/workbook.xml.");
            var relsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels")
                ?? throw new ExecutionException("EXCEL workbook is missing xl/_rels/workbook.xml.rels.");
            var contentTypesEntry = archive.GetEntry("[Content_Types].xml")
                ?? throw new ExecutionException("EXCEL workbook is missing [Content_Types].xml.");

            XDocument workbookDoc;
            using (var s = workbookEntry.Open()) workbookDoc = XDocument.Load(s);
            XDocument relsDoc;
            using (var s = relsEntry.Open()) relsDoc = XDocument.Load(s);
            XDocument contentTypesDoc;
            using (var s = contentTypesEntry.Open()) contentTypesDoc = XDocument.Load(s);

            var sheetsEl = workbookDoc.Root?.Element(ssNs + "sheets")
                ?? throw new ExecutionException("EXCEL workbook.xml is missing <sheets>.");
            var sheetElements = sheetsEl.Elements(ssNs + "sheet").ToList();
            var relationships = relsDoc.Root?.Elements(pkgRelNs + "Relationship").ToList() ?? new List<XElement>();

            int matchedIndex = -1;
            for (int i = 0; i < sheetElements.Count; i++)
            {
                var name = sheetElements[i].Attribute("name")?.Value ?? string.Empty;
                if (IsTargetSheet(name, i))
                {
                    matchedIndex = i;
                    break;
                }
            }

            bool workbookModified = false;
            bool relsModified = false;
            bool contentTypesModified = false;

            // The generated drawing element refers to a part in the temporary package.
            // ETL-SQL writes cell values, so there is no drawing to import.
            generatedSheetDoc.Descendants(ssNs + "drawing").Remove();
            const string stylesRelationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles";
            var stylesRel = relationships.FirstOrDefault(r => (string?)r.Attribute("Type") == stylesRelationship);
            var stylesPath = stylesRel is null
                ? "xl/styles.xml"
                : NormalizeWorkbookPartPath((string?)stylesRel.Attribute("Target")
                    ?? throw new ExecutionException("EXCEL styles relationship is missing Target."));
            var date1904 = (string?)workbookDoc.Root?.Element(ssNs + "workbookPr")?.Attribute("date1904") is "1" or "true";
            CopyWorksheetNumberFormats(archive, stylesPath, generatedSheetDoc, generatedStyles, ssNs, date1904);
            if (stylesRel is null)
            {
                var styleRelationship = new XElement(pkgRelNs + "Relationship",
                    new XAttribute("Id", NextWorkbookRelationshipId(relationships)),
                    new XAttribute("Type", stylesRelationship),
                    new XAttribute("Target", "styles.xml"));
                relsDoc.Root!.Add(styleRelationship);
                relationships.Add(styleRelationship);
                relsModified = true;
                if (!contentTypesDoc.Root!.Elements(ctNs + "Override")
                    .Any(el => (string?)el.Attribute("PartName") == "/xl/styles.xml"))
                {
                    contentTypesDoc.Root.Add(new XElement(ctNs + "Override",
                        new XAttribute("PartName", "/xl/styles.xml"),
                        new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml")));
                    contentTypesModified = true;
                }
            }

            if (matchedIndex >= 0)
            {
                var sheetEl = sheetElements[matchedIndex];
                var relId = sheetEl.Attribute(relDocNs + "id")?.Value
                    ?? throw new ExecutionException("EXCEL target worksheet is missing its relationship id.");
                var relEl = relationships.FirstOrDefault(r => string.Equals(r.Attribute("Id")?.Value, relId, StringComparison.Ordinal))
                    ?? throw new ExecutionException($"EXCEL workbook relationship '{relId}' was not found.");
                var target = relEl.Attribute("Target")?.Value
                    ?? throw new ExecutionException($"EXCEL workbook relationship '{relId}' is missing Target.");

                var entryPath = NormalizeWorkbookPartPath(target);
                ReplaceZipEntryWithXml(archive, entryPath, generatedSheetDoc);
            }
            else
            {
                uint maxSheetId = 0;
                foreach (var el in sheetElements)
                {
                    if (uint.TryParse(el.Attribute("sheetId")?.Value, out var sid) && sid > maxSheetId)
                        maxSheetId = sid;
                }

                var newRelId = NextWorkbookRelationshipId(relationships);

                var existingEntries = new HashSet<string>(archive.Entries.Select(e => e.FullName), StringComparer.OrdinalIgnoreCase);
                int nextSheetNum = sheetElements.Count + 1;
                string newSheetRelTarget;
                string newSheetEntryPath;
                do
                {
                    newSheetRelTarget = $"worksheets/sheet{nextSheetNum}.xml";
                    newSheetEntryPath = $"xl/{newSheetRelTarget}";
                    nextSheetNum++;
                } while (existingEntries.Contains(newSheetEntryPath));

                ReplaceZipEntryWithXml(archive, newSheetEntryPath, generatedSheetDoc);

                sheetsEl.Add(new XElement(ssNs + "sheet",
                    new XAttribute("name", sheetName),
                    new XAttribute("sheetId", (maxSheetId + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new XAttribute(relDocNs + "id", newRelId)));
                workbookModified = true;

                relsDoc.Root!.Add(new XElement(pkgRelNs + "Relationship",
                    new XAttribute("Id", newRelId),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                    new XAttribute("Target", newSheetRelTarget)));
                relsModified = true;

                string partName = "/" + newSheetEntryPath;
                bool hasOverride = contentTypesDoc.Root!.Elements(ctNs + "Override")
                    .Any(o => string.Equals(o.Attribute("PartName")?.Value, partName, StringComparison.OrdinalIgnoreCase));
                if (!hasOverride)
                {
                    contentTypesDoc.Root.Add(new XElement(ctNs + "Override",
                        new XAttribute("PartName", partName),
                        new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")));
                    contentTypesModified = true;
                }
            }

            // Drop stale calculation chain so Excel recalculates formulas cleanly on open.
            var calcChainEntry = archive.GetEntry("xl/calcChain.xml");
            if (calcChainEntry != null)
            {
                calcChainEntry.Delete();
                var calcRels = relsDoc.Root!.Elements(pkgRelNs + "Relationship")
                    .Where(r => (r.Attribute("Target")?.Value ?? string.Empty).EndsWith("calcChain.xml", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var r in calcRels) { r.Remove(); relsModified = true; }

                var calcOverrides = contentTypesDoc.Root!.Elements(ctNs + "Override")
                    .Where(o => string.Equals(o.Attribute("PartName")?.Value, "/xl/calcChain.xml", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var o in calcOverrides) { o.Remove(); contentTypesModified = true; }
            }

            if (workbookModified) ReplaceZipEntryWithXml(archive, "xl/workbook.xml", workbookDoc);
            if (relsModified) ReplaceZipEntryWithXml(archive, "xl/_rels/workbook.xml.rels", relsDoc);
            if (contentTypesModified) ReplaceZipEntryWithXml(archive, "[Content_Types].xml", contentTypesDoc);
        }

        private static string NextWorkbookRelationshipId(List<XElement> relationships)
        {
            var used = relationships.Select(r => (string?)r.Attribute("Id")).ToHashSet(StringComparer.Ordinal);
            var next = relationships.Count + 1;
            while (used.Contains($"rId{next}")) next++;
            return $"rId{next}";
        }

        private static void CopyWorksheetNumberFormats(
            ZipArchive archive, string stylesPath, XDocument sheet, XDocument generatedStyles, XNamespace ssNs, bool date1904)
        {
            var sourceFormats = generatedStyles.Root!.Element(ssNs + "cellXfs")!.Elements(ssNs + "xf")
                .Select(el => (int?)el.Attribute("numFmtId") ?? 0).ToArray();
            var originalEntry = archive.GetEntry(stylesPath);
            XDocument targetStyles;
            if (originalEntry is null)
            {
                targetStyles = generatedStyles;
            }
            else
            {
                using var stream = originalEntry.Open();
                targetStyles = XDocument.Load(stream);
            }

            var sameStyles = XNode.DeepEquals(targetStyles, generatedStyles);
            var targetFormats = targetStyles.Root!.Element(ssNs + "cellXfs")
                ?? throw new ExecutionException("EXCEL workbook styles are missing cell formats.");
            var formats = targetFormats.Elements(ssNs + "xf").Select(el => (int?)el.Attribute("numFmtId") ?? 0).ToList();
            var oldFormatCount = formats.Count;
            foreach (var cell in sheet.Descendants(ssNs + "c"))
            {
                var style = cell.Attribute("s");
                if (style is null) continue;
                var id = (int)style;
                var numberFormat = sourceFormats[id];
                if (!sameStyles)
                {
                    var targetId = formats.IndexOf(numberFormat);
                    if (targetId < 0)
                    {
                        targetId = formats.Count;
                        targetFormats.Add(new XElement(ssNs + "xf", new XAttribute("numFmtId", numberFormat),
                            new XAttribute("fontId", 0), new XAttribute("fillId", 0), new XAttribute("borderId", 0),
                            new XAttribute("xfId", 0), new XAttribute("applyNumberFormat", 1)));
                        formats.Add(numberFormat);
                    }
                    style.SetValue(targetId);
                }

                // MiniExcel emits dates using the 1900 workbook's built-in date format (14).
                if (date1904 && numberFormat == 14 && cell.Element(ssNs + "v") is { } dateValue)
                {
                    var serial = decimal.Parse(dateValue.Value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    dateValue.SetValue(serial - 1462m);
                }
            }

            if (formats.Count != oldFormatCount)
                targetFormats.SetAttributeValue("count", formats.Count);
            if (originalEntry is null || formats.Count != oldFormatCount)
                ReplaceZipEntryWithXml(archive, stylesPath, targetStyles);
        }

        private static string NormalizeWorkbookPartPath(string target)
        {
            var normalized = target.Replace('\\', '/').TrimStart('/');
            if (normalized.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))
                return normalized;
            return "xl/" + normalized;
        }

        private static void ReplaceZipEntryWithXml(ZipArchive archive, string entryPath, XDocument doc)
        {
            archive.GetEntry(entryPath)?.Delete();
            var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
            using var entryStream = entry.Open();
            doc.Save(entryStream);
        }

        private bool IsTargetSheet(string name, int index)
        {
            if (_sheetIndex.HasValue) return index == _sheetIndex.Value - 1;
            if (string.IsNullOrEmpty(_sheetName)) return index == 0;
            // Excel sheet names are unique case-insensitively; the writer sanitizes the requested name.
            return name.Equals(_sheetName, StringComparison.OrdinalIgnoreCase)
                || name.Equals(SanitizeSheetName(_sheetName), StringComparison.OrdinalIgnoreCase);
        }

        private void ExtractSheetRows(
            System.Data.DataTable sheet,
            List<string> existingColumns,
            List<Dictionary<string, object?>> existingRows,
            CancellationToken effectiveCancellationToken)
        {
            var range = ExcelRange.Parse(_range, sheet.Rows.Count, sheet.Columns.Count);
            int startRow = Math.Min(range.StartRow, sheet.Rows.Count - 1);
            int endRow = Math.Min(range.EndRow, sheet.Rows.Count - 1);
            int startCol = Math.Min(range.StartCol, sheet.Columns.Count - 1);
            int endCol = Math.Min(range.EndCol, sheet.Columns.Count - 1);

            if (startCol < 0 || startCol > endCol || startRow < 0) return;

            int dataStartRow = startRow;
            if (_hasHeader && startRow < sheet.Rows.Count)
            {
                var headerRow = sheet.Rows[startRow];
                for (int c = startCol; c <= endCol; c++)
                {
                    existingColumns.Add(headerRow[c]?.ToString()?.Trim() ?? "");
                }
                dataStartRow++;
            }
            else
            {
                for (int c = startCol; c <= endCol; c++)
                {
                    existingColumns.Add(GeneratedColumns.Name(c - startCol + 1));
                }
            }

            if (_hasHeader) GeneratedColumns.FillBlanks(existingColumns, "Column");
            for (int r = dataStartRow; r <= endRow; r++)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                var row = sheet.Rows[r];
                var rowDict = new Dictionary<string, object?>();
                for (int c = startCol; c <= endCol; c++)
                {
                    string colName = existingColumns[c - startCol];
                    rowDict[colName] = row[c] == DBNull.Value ? null : row[c];
                }
                existingRows.Add(rowDict);
            }
        }

        private static System.Data.DataTable BuildPreservedSheetTable(
            System.Data.DataTable source,
            bool hasHeader,
            CancellationToken effectiveCancellationToken)
        {
            var preserved = new System.Data.DataTable(source.TableName);
            int colCount = source.Columns.Count;
            int dataStartRow = 0;
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (hasHeader && source.Rows.Count > 0)
            {
                var headerRow = source.Rows[0];
                for (int c = 0; c < colCount; c++)
                {
                    var baseName = headerRow[c]?.ToString()?.Trim();
                    if (string.IsNullOrEmpty(baseName)) baseName = $"Column{c + 1}";
                    var name = baseName;
                    int suffix = 2;
                    while (!usedNames.Add(name))
                    {
                        name = $"{baseName}_{suffix++}";
                    }
                    preserved.Columns.Add(name, typeof(object));
                }
                dataStartRow = 1;
            }
            else
            {
                for (int c = 0; c < colCount; c++)
                {
                    preserved.Columns.Add($"Column{c + 1}", typeof(object));
                }
            }

            for (int r = dataStartRow; r < source.Rows.Count; r++)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                var srcRow = source.Rows[r];
                var destRow = preserved.NewRow();
                for (int c = 0; c < colCount; c++)
                {
                    destRow[c] = srcRow[c] == DBNull.Value ? DBNull.Value : CoerceValue(srcRow[c]) ?? DBNull.Value;
                }
                preserved.Rows.Add(destRow);
            }

            return preserved;
        }

        private static object? CoerceValue(object? raw)
        {
            if (raw is null || raw == DBNull.Value) return null;
            if (raw is bool or sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal or DateTime or DateOnly)
                return raw;
            return NeutralizeFormula(ETL_SQL.Core.Data.TypeConverter.ToInvariantText(raw));
        }

        // Excel counts in 64-bit floating point, days from 1900, and has a longest text.
        private const long LargestExactNumber = 1L << 53;
        private const int LongestText = 32767;

        /// <param name="row">The place of the row in this write, from 1.</param>
        // COMPAT_BREAK: 0.25 — a large whole number lost its last digits, an offset was dropped, and bytes became "System.Byte[]" (#636)
        private static object? ToCell(object? value, string column, long row)
        {
            var instead = value switch
            {
                long number when !IsExact(number) => "VARCHAR",
                ulong number when !IsExact(number) => "VARCHAR",
                decimal number when !IsExact(number) => "VARCHAR",
                double number when !double.IsFinite(number) => "VARCHAR",
                float number when !float.IsFinite(number) => "VARCHAR",
                DateTime { Year: < 1900 } or DateOnly { Year: < 1900 } => "VARCHAR",
                string { Length: > LongestText } => $"VARCHAR({LongestText})",
                byte[] { Length: > LongestText / 2 - 1 } => null,
                _ => ""
            };
            if (instead == null) throw new ExecutionException($"EXCEL [VALUE_NOT_STORABLE]: the column '{column}' has bytes in row {row} that are too long for a cell, which holds {LongestText} characters.");
            return instead == "" ? CoerceValue(value) : throw TypeAnswers.NotStorable("EXCEL", column, row, value!, instead);
        }

        /// <summary>A fraction keeps the 15 digits that Excel has. A whole number, such as an id, keeps all or is refused.</summary>
        private static bool IsExact(decimal number) => Math.Abs(number) <= LargestExactNumber;

        private static string? NeutralizeFormula(string? s) =>
            !string.IsNullOrEmpty(s) && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
                ? "'" + s
                : s;

        private static string SanitizeSheetName(string? name)
        {
            var s = string.IsNullOrWhiteSpace(name) ? "Sheet" : name!;
            foreach (var c in new[] { '[', ']', ':', '*', '?', '/', '\\' })
                s = s.Replace(c, ' ');
            s = s.Trim();
            if (s.Length == 0) s = "Sheet";
            return s.Length > 31 ? s.Substring(0, 31) : s;
        }

        public Task<IEnumerable<string>> GetColumnsAsync() => GetColumnsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            effectiveCancellationToken.ThrowIfCancellationRequested();
            if (!System.IO.File.Exists(ReadPath)) return Enumerable.Empty<string>();

            try
            {
                var baseStream = FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath);
                await using var stream = await GetSeekableStreamAsync(baseStream, effectiveCancellationToken);
                effectiveCancellationToken.ThrowIfCancellationRequested();
                using var reader = ExcelReaderFactory.CreateReader(stream);
                if (PrepareSelectedSheet(reader, effectiveCancellationToken, out var rowCount))
                {
                    var range = ExcelRange.Parse(_range, rowCount, reader.FieldCount);
                    int startCol = Math.Min(range.StartCol, reader.FieldCount - 1);
                    int endCol = Math.Min(range.EndCol, reader.FieldCount - 1);
                    int requestedStartRow = _startRow.HasValue
                        ? Math.Max(range.StartRow, _startRow.Value - 1)
                        : range.StartRow;
                    int endRow = Math.Min(range.EndRow, rowCount - 1);
                    int startRow = _startRow.HasValue ? requestedStartRow : Math.Min(requestedStartRow, rowCount - 1);

                    if (startCol < 0 || startCol > endCol || startRow < 0 || startRow > endRow || startRow >= rowCount) return Enumerable.Empty<string>();

                    if (!_hasHeader)
                    {
                        return Enumerable.Range(1, Math.Max(0, endCol - startCol + 1)).Select(GeneratedColumns.Name);
                    }

                    for (int row = 0; row <= startRow; row++)
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        if (!reader.Read()) return Enumerable.Empty<string>();
                    }
                    var names = new List<string>();
                    for (int c = startCol; c <= endCol; c++)
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        names.Add(reader.GetValue(c)?.ToString()?.Trim() ?? "");
                    }
                    return GeneratedColumns.FillBlanks(names, "Column").ColumnNames;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Debug("[ExcelDataSource.GetColumnsAsync] Failed to read columns from '{FilePath}': {Message}",
                    _filePath, ConnectorExceptionWrapper.Wrap("Excel", ex).Message);
            }
            return Enumerable.Empty<string>();
        }

        public Task<IEnumerable<string>> GetTablesAsync() => GetTablesAsync(CancellationToken.None);

        public Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken) =>
            ListSheetNamesAsync(cancellationToken, throwOnError: false);

        /// <summary>
        /// Worksheet names in workbook order. Catalog callers get an empty list for an unreadable
        /// workbook; <c>_sheets</c> and <c>EXCEL_SHEET_LIST</c> pass <paramref name="throwOnError"/> so a
        /// script never mistakes a bad file for a workbook with no sheets.
        /// </summary>
        internal async Task<IEnumerable<string>> ListSheetNamesAsync(CancellationToken cancellationToken, bool throwOnError)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            effectiveCancellationToken.ThrowIfCancellationRequested();
            if (!System.IO.File.Exists(ReadPath))
            {
                if (throwOnError)
                    throw new ExecutionException($"EXCEL workbook not found: {System.IO.Path.GetFileName(_filePath)}");
                return Enumerable.Empty<string>();
            }

            try
            {
                var baseStream = FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath);
                await using var stream = await GetSeekableStreamAsync(baseStream, effectiveCancellationToken);
                effectiveCancellationToken.ThrowIfCancellationRequested();
                using var reader = ExcelReaderFactory.CreateReader(stream);
                var names = new List<string>();
                do
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    names.Add(reader.Name);
                } while (reader.NextResult());
                return names;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var wrapped = ConnectorExceptionWrapper.Wrap("Excel", ex);
                if (throwOnError) throw wrapped;
                _logger.Debug("[ExcelDataSource.GetTablesAsync] Failed to read sheets: {Message}", wrapped.Message);
                return Enumerable.Empty<string>();
            }
        }

        public Task<IEnumerable<string>> GetViewsAsync() => Task.FromResult<IEnumerable<string>>(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            EffectiveCancellationToken(cancellationToken).ThrowIfCancellationRequested();
            return GetViewsAsync();
        }
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => GetColumnsAsync(tableName, CancellationToken.None);
        /// <summary>
        /// Columns of the named sheet. Both branches used to return the configured sheet's columns,
        /// so asking about another sheet in the workbook answered for the wrong one. A name that is
        /// not a sheet of this workbook keeps the configured sheet, as before.
        /// </summary>
        public async Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(tableName) || string.Equals(tableName, _sheetName, StringComparison.OrdinalIgnoreCase) || _context == null)
                return await GetColumnsAsync(cancellationToken);

            var sheets = await GetTablesAsync(cancellationToken);
            var sheet = sheets.FirstOrDefault(s => string.Equals(s, tableName, StringComparison.OrdinalIgnoreCase));
            if (sheet == null) return await GetColumnsAsync(cancellationToken);

            var options = _options == null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(_options, StringComparer.OrdinalIgnoreCase);
            options["SHEET"] = sheet;
            options.Remove("SHEET_INDEX");
            options.Remove("RANGE");
            return await new ExcelDataSource(_context, _givenPath, options, _templateSchema).GetColumnsAsync(cancellationToken);
        }

        void IFileBackedDataSource.EnsureReadable()
        {
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, ReadPath);
            FileSourceAcquisition.EnsureOpenable(ReadPath);
        }


        Task<IReadOnlyList<string>?> IFileBackedDataSource.GetReadSchemaAsync(CancellationToken cancellationToken) =>
            FileSourceAcquisition.EmptyFileReadSchemaAsync(this, ReadPath, cancellationToken);

        public async ValueTask DisposeAsync() => await Task.CompletedTask;

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);

        private class ExcelRange
        {
            public int StartRow { get; set; }
            public int StartCol { get; set; }
            public int EndRow { get; set; }
            public int EndCol { get; set; }

            public static ExcelRange Parse(string? rangeStr, int maxRows, int maxCols)
            {
                var result = new ExcelRange { StartRow = 0, StartCol = 0, EndRow = maxRows - 1, EndCol = maxCols - 1 };
                if (string.IsNullOrWhiteSpace(rangeStr)) return result;

                var parts = rangeStr.Split(':');
                var start = ParseCell(parts[0]);

                result.StartRow = start.row ?? 0;
                result.StartCol = start.col ?? 0;

                if (parts.Length > 1)
                {
                    var end = ParseCell(parts[1]);
                    result.EndRow = end.row ?? maxRows - 1;
                    result.EndCol = end.col ?? maxCols - 1;
                }

                return result;
            }

            private static (int? row, int? col) ParseCell(string cell)
            {
                int? row = null;
                int? col = null;

                string colStr = "";
                string rowStr = "";

                foreach (char c in cell.ToUpperInvariant())
                {
                    if (char.IsLetter(c)) colStr += c;
                    else if (char.IsDigit(c)) rowStr += c;
                }

                if (!string.IsNullOrEmpty(colStr))
                {
                    int cVal = 0;
                    for (int i = 0; i < colStr.Length; i++)
                    {
                        cVal = cVal * 26 + (colStr[i] - 'A' + 1);
                    }
                    col = cVal - 1;
                }

                if (!string.IsNullOrEmpty(rowStr))
                {
                    row = int.Parse(rowStr) - 1;
                }

                return (row, col);
            }
        }

        // Takes ownership of the stream: on failure or cancellation while buffering, the source
        // (an open file handle, possibly a zip or decrypt chain) is disposed instead of leaked.
        private static async Task<Stream> GetSeekableStreamAsync(Stream stream, CancellationToken cancellationToken = default)
        {
            if (stream.CanSeek) return stream;
            var ms = new MemoryStream();
            try
            {
                await stream.CopyToAsync(ms, cancellationToken);
            }
            catch
            {
                await ms.DisposeAsync();
                await stream.DisposeAsync();
                throw;
            }
            ms.Position = 0;
            return new ChainedStream(ms, stream);
        }

        private static Stream GetSeekableStream(Stream stream)
        {
            if (stream.CanSeek) return stream;
            var ms = new MemoryStream();
            try
            {
                stream.CopyTo(ms);
            }
            catch
            {
                ms.Dispose();
                stream.Dispose();
                throw;
            }
            ms.Position = 0;
            return new ChainedStream(ms, stream);
        }

        private sealed class ExcelSheetsMetadataDataSource(ExcelDataSource parent) : IDataSource
        {
            public string ConnectorType => "EXCEL";
            public WriteContract Writes => WriteContract.ReadOnly;
            public string Path => parent.Path;
            public Dictionary<string, string>? Options => parent.Options;
            public IDataSource WithTable(string tableName) => parent.WithTable(tableName);
            public object? Snapshot() => null;
            public void Restore(object? snapshot) { }

            public IAsyncEnumerable<ETL_SQL.Data.DataTable> ReadBatches(int batchSize = 10000) =>
                ReadBatches(batchSize, CancellationToken.None);

            public async IAsyncEnumerable<ETL_SQL.Data.DataTable> ReadBatches(
                int batchSize,
                [EnumeratorCancellation] CancellationToken cancellationToken)
            {
                var sheets = (await parent.ListSheetNamesAsync(cancellationToken, throwOnError: true)).ToList();
                var table = new ETL_SQL.Data.DataTable();
                table.Schema = ETL_SQL.Data.ListingSchema.Worksheets();
                for (int i = 0; i < sheets.Count; i++)
                {
                    var row = table.NewRow();
                    row["sheet_index"] = (decimal)(i + 1);
                    row["sheet_name"] = sheets[i];
                    await table.AddRowAsync(row);
                }
                yield return table;
            }

            public Task WriteBatches(IAsyncEnumerable<ETL_SQL.Data.DataTable> batches, bool append = false) =>
                WriteBatches(batches, append, CancellationToken.None);

            public Task WriteBatches(IAsyncEnumerable<ETL_SQL.Data.DataTable> batches, bool append, CancellationToken cancellationToken) =>
                throw new ExecutionException("EXCEL metadata view '_sheets' is read-only.");

            public Task<IEnumerable<string>> GetColumnsAsync() =>
                Task.FromResult<IEnumerable<string>>(ETL_SQL.Data.ListingSchema.Sheets);

            public Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken) =>
                GetColumnsAsync();

            public Task<IEnumerable<string>> GetTablesAsync() => parent.GetTablesAsync();
            public Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken) => parent.GetTablesAsync(cancellationToken);
            public Task<IEnumerable<string>> GetViewsAsync() => Task.FromResult<IEnumerable<string>>(Enumerable.Empty<string>());
            public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => parent.GetColumnsAsync(tableName);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
