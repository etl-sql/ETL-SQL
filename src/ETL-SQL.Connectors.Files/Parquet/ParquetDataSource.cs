using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace ETL_SQL.Connectors.Parquet
{
    /// <summary>
    /// Data source implementation for Apache Parquet files.
    /// Supports high-performance columnar reading and writing.
    /// </summary>
    public class ParquetDataSource : IDatabaseSource, IFileBackedDataSource
    {
        private readonly string _filePath;
        private readonly string _givenPath;
        private readonly CompressionMethod _compression;
        private readonly EncryptionOptions _encryption;

        /// <summary>The file to read: <see cref="_filePath"/>, or an encrypted file under an older name (#539).</summary>
        private string ReadPath => _encryption.ReadPath(_filePath, _givenPath, false);
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;

        public string Path => _filePath;
        public Dictionary<string, string>? Options => _options;

        public IDataSource WithTable(string tableName) => this;
        public string ConnectorType => "PARQUET";
        public WriteContract Writes => ParquetConnector.Contract;

        public ParquetDataSource(IExecutionContext context, string filePath, Dictionary<string, string>? options = null)
        {
            _context = context;
            _logger = context.Logger;

            _options = options;
            var compression = options != null && options.TryGetValue("COMPRESSION", out var c) ? c.Trim() : "SNAPPY";
            _compression = compression.Equals("UNCOMPRESSED", StringComparison.OrdinalIgnoreCase) ? CompressionMethod.None
                : !int.TryParse(compression, out _) && Enum.TryParse<CompressionMethod>(compression, true, out var method) ? method
                : throw FileOptionValues.Refused("COMPRESSION", compression, "SNAPPY, GZIP, LZO, BROTLI, LZ4, ZSTD or UNCOMPRESSED");
            _encryption = new EncryptionOptions(options, context);

            var resolvedPath = context.ResolvePath(filePath.Trim('\'', '\"', ' ', '\t', '\r', '\n'));
            _givenPath = resolvedPath;
            _filePath = _encryption.NameFor(resolvedPath, false);

            // Security Hardening: Defense in depth
            context.SecurityService.ValidatePath(_filePath);
            context.SecurityService.ValidateFileType(_filePath, context.AllowUnknownFileTypes);
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(ReadBatchesCore(batchSize, cancellationToken), "Parquet", ex => ex is not ExecutionException);

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, ReadPath);
            FileSourceAcquisition.EnsureExists(ReadPath); // #181: missing or directory is an error, not zero rows

            string effectivePath = ReadPath;
            string? tempFile = null;

            if (_encryption.Enabled)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                tempFile = ETL_SQL.Core.Common.FileConnectorPathHelper.CreatePrivateWorkPath();
                try
                {
                    await _encryption.DecryptFileAsync(ReadPath, tempFile, effectiveCancellationToken);
                    effectivePath = tempFile;
                }
                catch
                {
                    TempFileHelper.SafeDelete(tempFile, _logger);
                    throw;
                }
            }

            try
            {
                using var stream = System.IO.File.OpenRead(effectivePath);
                var readOptions = new ParquetOptions { UseBigDecimal = true };
                await using var reader = await ParquetReader.CreateAsync(stream, readOptions, cancellationToken: effectiveCancellationToken);
                var dataFields = ValidateSupportedReadSchema(reader.Schema);
                var colNames = dataFields.Select(f => f.Name).ToList();
                var types = dataFields.Select(DeclaredTypeOf).ToList();
                long targetBytes = _context?.EffectiveBatchTargetBytes ?? ETL_SQL.Core.Spill.SpillFanOut.DefaultTargetBatchBytes;
                var yieldedAny = false;

                for (int i = 0; i < reader.RowGroupCount; i++)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    using var rgReader = reader.OpenRowGroupReader(i);
                    int rowCount = (int)rgReader.RowCount;

                    var columns = new object?[dataFields.Length][];
                    for (int j = 0; j < dataFields.Length; j++)
                    {
                        columns[j] = await ReadColumnAsObjectsAsync(rgReader, dataFields[j], rowCount, effectiveCancellationToken);
                    }

                    DataTable? currentBatch = null;
                    long currentBatchBytes = 0;

                    for (int r = 0; r < rowCount; r++)
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        if (currentBatch == null)
                        {
                            currentBatch = new DataTable();
                            currentBatch.SetColumns(colNames);
                            currentBatch.Schema.SetTypes(types);
                        }

                        var etlRow = currentBatch.NewRow();
                        for (int c = 0; c < dataFields.Length; c++)
                        {
                            etlRow[colNames[c]] = columns[c][r];
                        }
                        await currentBatch.AddRowAsync(etlRow);
                        currentBatchBytes += etlRow.EstimateHeapBytes();

                        if (currentBatch.Rows.Count >= batchSize || (targetBytes > 0 && currentBatchBytes >= targetBytes))
                        {
                            yieldedAny = true;
                            yield return currentBatch;
                            currentBatch = null;
                            currentBatchBytes = 0;
                        }
                    }

                    if (currentBatch != null && currentBatch.Rows.Count > 0)
                    {
                        yieldedAny = true;
                        yield return currentBatch;
                    }
                }

                // #181: a file with no rows still has the schema in its metadata. One empty batch carries it.
                if (!yieldedAny)
                {
                    var empty = new DataTable();
                    empty.SetColumns(colNames);
                    empty.Schema.SetTypes(types);
                    yield return empty;
                }
            }
            finally
            {
                TempFileHelper.SafeDelete(tempFile, _logger);
            }
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, cancellationToken);

        public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeWrite(_context, _filePath);
            try
            {
                return await WriteBatchesCore(batches, append, EffectiveCancellationToken(cancellationToken));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ParquetException or InvalidDataException)
            {
                throw ConnectorExceptionWrapper.Wrap("Parquet", ex);
            }
        }

        private async Task<WriteResult> WriteBatchesCore(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken effectiveCancellationToken)
        {
            await using var enumerator = batches.GetAsyncEnumerator(effectiveCancellationToken);
            if (!await enumerator.MoveNextAsync())
            {
                _logger.Debug("[ParquetDataSource.WriteBatches] Received empty batch stream for '{FilePath}'. No file will be created.", _filePath);
                // Nothing names the new columns, so a replaced file keeps its own and loses its rows.
                if (!append && System.IO.File.Exists(ReadPath))
                    await TruncateToEmptyFileAsync(effectiveCancellationToken);
                return new WriteResult(0);
            }
            _logger.Debug("[ParquetDataSource.WriteBatches] Starting write to '{FilePath}'...", _filePath);

            var firstBatch = enumerator.Current;
            var colNames = firstBatch.ColumnNames;
            if (!colNames.Any() && firstBatch.Rows.Count > 0)
            {
                colNames = firstBatch.Rows[0].Columns.Keys.ToList();
            }

            string targetPath = ETL_SQL.Core.Common.FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
            string? publicationFile = null;
            long written = 0;

            var dir = System.IO.Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

            try
            {
                // INSERT INTO a Parquet file arrives here with append: true. The existing file is
                // staged as plain Parquet and the new rows are added as row groups, in its schema.
                bool appendToExisting = append && System.IO.File.Exists(ReadPath);
                ParquetSchema schema;
                // DOUBLE columns whose type comes from the replaced file: a value they can't hold exactly is refused.
                var inheritedDoubles = new HashSet<string>(StringComparer.Ordinal);
                if (appendToExisting)
                {
                    if (_encryption.Enabled)
                        await _encryption.DecryptFileAsync(ReadPath, targetPath, effectiveCancellationToken);
                    else
                        System.IO.File.Copy(ReadPath, targetPath, overwrite: true);
                    schema = await ReadAppendableSchemaAsync(targetPath, colNames, effectiveCancellationToken);
                }
                else
                {
                    var previous = append ? [] : await ReadReplacedColumnTypesAsync(effectiveCancellationToken);
                    schema = new ParquetSchema(colNames.Select(col =>
                    {
                        var inferred = InferValueType(firstBatch.Rows, col);
                        var settled = SettleColumnType(inferred, previous.GetValueOrDefault(col), DeclaredTypeOf(firstBatch, col));
                        if (settled == typeof(double) && inferred != typeof(double))
                        {
                            if (firstBatch.Rows.All(row => FitsDouble(row[col]))) inheritedDoubles.Add(col);
                            else settled = inferred!;
                        }
                        return (Field)(settled == typeof(decimal)
                            ? new DecimalDataField(col, DecimalColumn.Precision, DecimalColumn.ScaleFor(DeclaredTypeOf(firstBatch, col), firstBatch.Rows.Select(row => row[col])), isNullable: true)
                            : CreateField(col, settled));
                    }).ToList());
                }

                var options = new ParquetOptions();
                options.CompressionMethod = _compression;

                using (var stream = appendToExisting
                    ? new FileStream(targetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    : System.IO.File.Create(targetPath))
                await using (var writer = await ParquetWriter.CreateAsync(schema, stream, options, appendToExisting, effectiveCancellationToken))
                {
                    bool hasMore = true;
                    DataTable batch = firstBatch;

                    while (hasMore)
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        using (var rgWriter = writer.CreateRowGroup())
                        {
                            var dataFields = schema.GetDataFields();
                            for (int i = 0; i < dataFields.Length; i++)
                            {
                                if (inheritedDoubles.Contains(dataFields[i].Name) && !batch.Rows.All(row => FitsDouble(row[dataFields[i].Name])))
                                    throw new ExecutionException(
                                        $"Parquet column '{dataFields[i].Name}' is DOUBLE in the file being replaced, and a new value can't be stored in it exactly. "
                                        + "The previous file was kept. CAST the column to DOUBLE to accept rounding, or delete the file first.");
                                await WriteColumnToGroupAsync(rgWriter, dataFields[i], batch.Rows, written + 1, effectiveCancellationToken);
                            }
                        }
                        written += batch.Rows.Count;
                        hasMore = await enumerator.MoveNextAsync();
                        if (hasMore) batch = enumerator.Current;
                    }
                }

                string fileToPublish = targetPath;
                if (_encryption.Enabled)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    publicationFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetStagingFilePath(_context, _filePath);
                    await _encryption.EncryptFileAsync(targetPath, publicationFile, effectiveCancellationToken, _filePath);
                    fileToPublish = publicationFile;
                }

                effectiveCancellationToken.ThrowIfCancellationRequested();
                ETL_SQL.Core.Common.FileConnectorPathHelper.PublishStagedFile(fileToPublish, _filePath);
                return new WriteResult(written);
            }
            finally
            {
                TempFileHelper.SafeDelete(publicationFile, _logger);
                TempFileHelper.SafeDelete(targetPath, _logger);
            }
        }

        public async Task TruncateAsync()
        {
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeWrite(_context, _filePath);
            if (!System.IO.File.Exists(ReadPath)) return;
            // COMPAT_BREAK: 0.24 — TRUNCATE used to delete the file.
            try
            {
                await TruncateToEmptyFileAsync(EffectiveCancellationToken(CancellationToken.None));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ParquetException or InvalidDataException)
            {
                throw ConnectorExceptionWrapper.Wrap("Parquet", ex);
            }
        }

        /// <summary>
        /// #181: a truncated Parquet file is an empty table, not a missing one, because reading a
        /// missing file is an error. The file is rewritten with its own schema and no rows, through
        /// the same staging, encryption and publication as a write. DELETE FILE still removes it.
        /// </summary>
        private async Task TruncateToEmptyFileAsync(CancellationToken cancellationToken)
        {
            string? plainCopy = null;
            string? publicationFile = null;
            string stagedFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
            try
            {
                string schemaSource = ReadPath;
                if (_encryption.Enabled)
                {
                    plainCopy = ETL_SQL.Core.Common.FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
                    await _encryption.DecryptFileAsync(ReadPath, plainCopy, cancellationToken);
                    schemaSource = plainCopy;
                }

                ParquetSchema schema;
                await using (var existing = System.IO.File.OpenRead(schemaSource))
                await using (var reader = await ParquetReader.CreateAsync(existing, cancellationToken: cancellationToken))
                {
                    schema = reader.Schema;
                }

                var options = new ParquetOptions();
                options.CompressionMethod = _compression;
                using (var stream = System.IO.File.Create(stagedFile))
                await using (await ParquetWriter.CreateAsync(schema, stream, options, append: false, cancellationToken))
                {
                    // No row groups: the footer alone carries the schema.
                }

                string fileToPublish = stagedFile;
                if (_encryption.Enabled)
                {
                    publicationFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetStagingFilePath(_context, _filePath);
                    await _encryption.EncryptFileAsync(stagedFile, publicationFile, cancellationToken, _filePath);
                    fileToPublish = publicationFile;
                }

                cancellationToken.ThrowIfCancellationRequested();
                ETL_SQL.Core.Common.FileConnectorPathHelper.PublishStagedFile(fileToPublish, _filePath);
            }
            finally
            {
                TempFileHelper.SafeDelete(plainCopy, _logger);
                TempFileHelper.SafeDelete(publicationFile, _logger);
                TempFileHelper.SafeDelete(stagedFile, _logger);
            }
        }

        private static DataField[] ValidateSupportedReadSchema(ParquetSchema schema)
        {
            foreach (var topField in schema.Fields)
            {
                if (topField is not DataField)
                {
                    throw new ExecutionException(
                        $"Parquet column '{topField.Name}' is a nested or complex column, which is not supported by the Parquet connector.");
                }
            }

            var dataFields = schema.GetDataFields();
            if (dataFields.Length != schema.Fields.Count)
            {
                throw new ExecutionException(
                    "Parquet file contains nested or complex columns, which are not supported by the Parquet connector.");
            }

            foreach (var field in dataFields)
            {
                if (field.IsArray || field.MaxRepetitionLevel > 0)
                {
                    throw new ExecutionException(
                        $"Parquet column '{field.Name}' is a nested or repeated column, which is not supported by the Parquet connector.");
                }

                var clrType = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;
                if (!IsSupportedReadClrType(clrType))
                {
                    throw new ExecutionException(
                        $"Parquet column '{field.Name}' uses unsupported type '{clrType.Name}'.");
                }
            }

            return dataFields;
        }

        private static bool IsSupportedReadClrType(Type clrType) =>
            clrType == typeof(string)
            || clrType == typeof(byte[])
            || clrType == typeof(bool)
            || clrType == typeof(sbyte)
            || clrType == typeof(byte)
            || clrType == typeof(short)
            || clrType == typeof(ushort)
            || clrType == typeof(int)
            || clrType == typeof(uint)
            || clrType == typeof(long)
            || clrType == typeof(ulong)
            || clrType == typeof(Half)
            || clrType == typeof(float)
            || clrType == typeof(double)
            || clrType == typeof(decimal)
            || clrType == typeof(BigDecimal)
            || clrType == typeof(DateOnly)
            || clrType == typeof(DateTime)
            || clrType == typeof(DateTimeOffset)
            || clrType == typeof(TimeSpan)
            || clrType == typeof(TimeOnly)
            || clrType == typeof(Guid);

        private static async Task<object?[]> ReadColumnAsObjectsAsync(
            ParquetRowGroupReader rgReader,
            DataField field,
            int rowCount,
            CancellationToken cancellationToken)
        {
            using var rawData = await rgReader.ReadRawColumnDataBaseAsync(field, cancellationToken);
            var prop = rawData.GetType().GetProperty("NullableValues");
            if (prop != null)
            {
                try
                {
                    var seq = (System.Collections.IEnumerable)prop.GetValue(rawData)!;
                    var result = new object?[rowCount];
                    int idx = 0;
                    foreach (var v in seq)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (idx >= rowCount) break;
                        result[idx++] = NormalizeParquetValue(v, field);
                    }
                    return result;
                }
                catch (InvalidOperationException)
                {
                    // Column has no definition levels (non-nullable); fall through to typed read
                }
            }

            var nonNullable = await ReadNonNullableColumnAsync(rgReader, field, rowCount, cancellationToken);
            for (int i = 0; i < nonNullable.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                nonNullable[i] = NormalizeParquetValue(nonNullable[i], field);
            }
            return nonNullable;
        }

        private static DeclaredType? DeclaredTypeOf(DataTable batch, string column) => batch.Schema.TypeAt(batch.Schema.GetIndex(column));

        /// <summary>The type of the values that <see cref="NormalizeParquetValue"/> returns for a column.</summary>
        private static DeclaredType? DeclaredTypeOf(DataField field)
        {
            if (field is DecimalDataField { Precision: <= 38 } number && number.Scale <= number.Precision)
                return DeclaredType.Of($"DECIMAL({number.Precision},{number.Scale})");
            var stored = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;
            // COMPAT_BREAK: 0.25 — a DATE column was read as a DATETIME (#636)
            var returned = IsDate(field) ? typeof(DateOnly)
                : stored == typeof(sbyte) ? typeof(short)
                : stored == typeof(ushort) ? typeof(int)
                : stored == typeof(uint) ? typeof(long)
                : stored == typeof(ulong) || stored == typeof(BigDecimal) ? typeof(decimal)
                : stored == typeof(Half) ? typeof(double)
                : stored == typeof(TimeOnly) ? typeof(TimeSpan)
                : stored;
            return DeclaredType.Of(TypeCatalog.OfClass(returned)?.Name);
        }

        /// <summary>
        /// Normalizes connector-native Parquet.Net representations into engine-supported CLR values
        /// without silent coercion or precision loss.
        /// </summary>
        internal static object? NormalizeParquetValue(object? value, DataField field)
        {
            if (value is null || value is DBNull)
                return null;

            return value switch
            {
                string s => s,
                ReadOnlyMemory<char> chars => chars.ToString(),
                Memory<char> chars => new string(chars.Span),
                char[] chars => new string(chars),
                char ch => ch.ToString(),
                byte[] bytes => bytes,
                ReadOnlyMemory<byte> bytes => bytes.ToArray(),
                Memory<byte> bytes => bytes.ToArray(),
                bool b => b,
                byte u8 => u8,
                sbyte i8 => (short)i8,
                short i16 => i16,
                ushort u16 => (int)u16,
                int i32 => i32,
                uint u32 => (long)u32,
                long i64 => i64,
                ulong u64 => (decimal)u64,
                Half f16 => (double)f16,
                float f32 => f32,
                double f64 => f64,
                decimal dec => dec,
                BigDecimal bigDec => ConvertBigDecimalExact(bigDec, field.Name),
                DateOnly dateOnly => dateOnly,
                DateTime day when IsDate(field) => DateOnly.FromDateTime(day),
                DateTime dateTime => dateTime,
                DateTimeOffset dateTimeOffset => dateTimeOffset,
                TimeSpan timeSpan => timeSpan,
                TimeOnly timeOnly => timeOnly.ToTimeSpan(),
                Guid guid => guid,
                _ => throw new ExecutionException(
                    $"Parquet column '{field.Name}' contains unsupported value type '{value.GetType().Name}'.")
            };
        }

        private static decimal ConvertBigDecimalExact(BigDecimal value, string columnName)
        {
            var number = DecimalColumn.ToDecimal(value.UnscaledValue, value.Scale, out var problem);
            return problem is null
                ? number
                : throw new ExecutionException($"Parquet decimal column '{columnName}' (DECIMAL({value.Precision},{value.Scale})) {problem}");
        }

        private static bool IsDate(DataField field) => field.ClrType == typeof(DateOnly) || field is DateTimeDataField { DateTimeFormat: DateTimeFormat.Date };

        /// <summary>
        /// The column type for a new file: every non-null value in the first batch is considered,
        /// not just row 0, so a leading null no longer makes a numeric column a string. Integers keep
        /// their width (#233: CAST(x AS INT) is an INT32 column, BIGINT an INT64, SMALLINT an INT16
        /// and TINYINT an unsigned INT8); mixed widths widen to the widest, and unsigned or signed-byte
        /// values to INT64. Mixed integer and decimal values widen to decimal; integer or decimal with
        /// double widen to double; anything else mixed is written as text.
        /// </summary>
        internal static Type InferColumnType(IEnumerable<Row> rows, string column) =>
            InferValueType(rows, column) ?? typeof(string);

        /// <summary>The type that holds every value in <paramref name="rows"/>, or null when the column has none.</summary>
        private static Type? InferValueType(IEnumerable<Row> rows, string column)
        {
            Type? inferred = null;
            foreach (var row in rows)
            {
                var value = row[column];
                if (value is null || value is DBNull) continue;
                Type kind = value switch
                {
                    byte => typeof(byte),
                    short => typeof(short),
                    int => typeof(int),
                    long or sbyte or uint or ushort => typeof(long),
                    decimal => typeof(decimal),
                    double or float => typeof(double),
                    bool => typeof(bool),
                    DateOnly => typeof(DateOnly),
                    DateTime => typeof(DateTime),
                    byte[] => typeof(byte[]),
                    _ => typeof(string)
                };
                if (inferred is null || inferred == kind) { inferred = kind; continue; }
                if (CommonType(inferred, kind) is not { } common) return typeof(string);
                inferred = common;
            }
            return inferred;
        }

        /// <summary>
        /// The type of a column in a file being replaced (#260). Later batches are not known yet, so the replaced
        /// file's type is used when the first batch has no value, and widens a related one: a column that held
        /// decimals still does when the load now starts with a whole number. Without either, the declared type is used.
        /// </summary>
        private static Type SettleColumnType(Type? inferred, Type? previous, DeclaredType? declared) =>
            inferred is null ? previous ?? (declared?.Type.ValueType is { } type && AppendableTypes.Contains(type) ? type : typeof(string))
            : previous is null ? inferred
            : CommonType(inferred, previous) ?? inferred;

        /// <summary>Whether a DOUBLE holds the value exactly, or as the same decimal digits (0.1). Text and other kinds are not its concern.</summary>
        private static bool FitsDouble(object? value) => value switch
        {
            long n => (Int128)(double)n == n,
            decimal m => Math.Abs(m) < 1e28m && new decimal((double)m) == m,
            _ => true
        };

        /// <summary>The narrowest type that holds both, or null when only text would.</summary>
        private static Type? CommonType(Type a, Type b)
        {
            if (a == b) return a;
            if (IntegerRank(a) > 0 && IntegerRank(b) > 0) return IntegerRank(a) >= IntegerRank(b) ? a : b;
            if (IsNumeric(a) && IsNumeric(b)) return a == typeof(double) || b == typeof(double) ? typeof(double) : typeof(decimal);
            return IsDateOrDateTime(a) && IsDateOrDateTime(b) ? typeof(DateTime) : null;

            static bool IsNumeric(Type t) => IntegerRank(t) > 0 || t == typeof(decimal) || t == typeof(double);
            static int IntegerRank(Type t) =>
                t == typeof(byte) ? 1 : t == typeof(short) ? 2 : t == typeof(int) ? 3 : t == typeof(long) ? 4 : 0;
            static bool IsDateOrDateTime(Type t) => t == typeof(DateOnly) || t == typeof(DateTime);
        }

        /// <summary>The column types of the file about to be replaced; none when there is no file or it cannot be read.</summary>
        private async Task<Dictionary<string, Type>> ReadReplacedColumnTypesAsync(CancellationToken cancellationToken)
        {
            var types = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            if (!System.IO.File.Exists(ReadPath)) return types;
            string? plainCopy = null;
            try
            {
                if (_encryption.Enabled)
                {
                    plainCopy = ETL_SQL.Core.Common.FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
                    await _encryption.DecryptFileAsync(ReadPath, plainCopy, cancellationToken);
                }
                await using var existing = System.IO.File.OpenRead(plainCopy ?? ReadPath);
                await using var reader = await ParquetReader.CreateAsync(existing, cancellationToken: cancellationToken);
                foreach (var field in reader.Schema.Fields.OfType<DataField>().Where(f => !f.IsArray && AppendableTypes.Contains(f.ClrType)))
                    types.TryAdd(field.Name, IsDate(field) ? typeof(DateOnly) : field.ClrType);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The file is being replaced, so one that cannot be read must not stop the write.
                _logger.Warning("[ParquetDataSource.WriteBatches] Column types of the file being replaced could not be read; using the new rows only. '{FilePath}': {Message}", _filePath, ex.Message);
                types.Clear();
            }
            finally
            {
                TempFileHelper.SafeDelete(plainCopy, _logger);
            }
            return types;
        }

        private static DataField CreateField(string name, Type type) =>
            type == typeof(long) ? new DataField<long>(name, nullable: true)
            : type == typeof(int) ? new DataField<int>(name, nullable: true)
            : type == typeof(short) ? new DataField<short>(name, nullable: true)
            : type == typeof(byte) ? new DataField<byte>(name, nullable: true)
            : type == typeof(double) ? new DataField<double>(name, nullable: true)
            : type == typeof(bool) ? new DataField<bool>(name, nullable: true)
            : type == typeof(DateOnly) ? new DataField<DateOnly>(name, nullable: true)
            : type == typeof(DateTime) ? new DataField<DateTime>(name, nullable: true)
            : type == typeof(byte[]) ? new DataField<byte[]>(name, nullable: true)
            : new DataField<string>(name, nullable: true);

        private static readonly HashSet<Type> AppendableTypes =
            [typeof(long), typeof(int), typeof(short), typeof(byte), typeof(decimal), typeof(double), typeof(bool), typeof(DateOnly), typeof(DateTime), typeof(string), typeof(byte[])];

        /// <summary>
        /// The existing file's schema, when this connector can add row groups to it: flat nullable
        /// columns of the types it writes, holding every incoming column. Anything else is refused,
        /// because writing the rows another way would change or drop data.
        /// </summary>
        private static async Task<ParquetSchema> ReadAppendableSchemaAsync(
            string path, IReadOnlyCollection<string> incomingColumns, CancellationToken cancellationToken)
        {
            ParquetSchema schema;
            await using (var stream = System.IO.File.OpenRead(path))
            await using (var reader = await ParquetReader.CreateAsync(stream, cancellationToken: cancellationToken))
            {
                schema = reader.Schema;
            }

            var dataFields = schema.GetDataFields();
            if (dataFields.Length != schema.Fields.Count)
                throw new ExecutionException("Cannot append to this Parquet file: it has nested columns. Write to a new file instead.");
            foreach (var field in dataFields)
            {
                if ((field.ClrType != typeof(string) && !field.IsNullable) || field.IsArray || !AppendableTypes.Contains(field.ClrType))
                    throw new ExecutionException(
                        $"Cannot append to this Parquet file: column '{field.Name}' has a type or nullability this connector does not write. Write to a new file instead.");
            }
            var missing = incomingColumns.Where(c => !dataFields.Any(f => string.Equals(f.Name, c, StringComparison.Ordinal))).ToList();
            if (missing.Count > 0)
                throw new ExecutionException(
                    $"Cannot append to this Parquet file: it has no column {string.Join(", ", missing.Select(m => $"'{m}'"))}.");
            return schema;
        }

        private static long ToInt64Exact(object value, string column)
        {
            if (value is decimal d && d != decimal.Truncate(d)
                || value is double dbl && dbl != Math.Truncate(dbl)
                || value is float flt && flt != MathF.Truncate(flt))
                throw new ExecutionException(
                    $"Parquet column '{column}' is an integer column; a value has a fractional part and would be rounded.");
            return Convert.ToInt64(value);
        }

        // #233: a narrower integer column (an INT32, INT16 or INT8 column of a file being appended to,
        // or of a new file) refuses a value outside its range instead of wrapping it.
        private static long ToIntegerExact(object value, string column, long min, long max)
        {
            var number = ToInt64Exact(value, column);
            if (number < min || number > max)
                throw new ExecutionException(
                    $"Parquet column '{column}' holds integers from {min} to {max}, and a value is outside that range.");
            return number;
        }

        private static Task<object?[]> ReadNonNullableColumnAsync(
            ParquetRowGroupReader rgReader,
            DataField field,
            int rowCount,
            CancellationToken cancellationToken)
        {
            var clrType = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;
            // Non-nullable INT32/INT16/FLOAT and friends are common in files other tools write.
            // Every value type gets a typed buffer; only text and binary fall through.
            if (clrType == typeof(int)) return ReadValuesAsync<int>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(short)) return ReadValuesAsync<short>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(byte)) return ReadValuesAsync<byte>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(sbyte)) return ReadValuesAsync<sbyte>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(ushort)) return ReadValuesAsync<ushort>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(uint)) return ReadValuesAsync<uint>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(ulong)) return ReadValuesAsync<ulong>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(Half)) return ReadValuesAsync<Half>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(float)) return ReadValuesAsync<float>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(BigDecimal)) return ReadValuesAsync<BigDecimal>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(Guid)) return ReadValuesAsync<Guid>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(DateTimeOffset)) return ReadValuesAsync<DateTimeOffset>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(TimeSpan)) return ReadValuesAsync<TimeSpan>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(DateOnly)) return ReadValuesAsync<DateOnly>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(TimeOnly)) return ReadValuesAsync<TimeOnly>(rgReader, field, rowCount, cancellationToken);
            if (clrType == typeof(byte[])) return ReadBinaryAsync(rgReader, field, rowCount, cancellationToken);
            return ReadKnownNonNullableColumnAsync(rgReader, field, rowCount, cancellationToken);
        }

        private static async Task<object?[]> ReadValuesAsync<T>(
            ParquetRowGroupReader rgReader, DataField field, int rowCount, CancellationToken cancellationToken)
            where T : struct
        {
            var buf = new T[rowCount];
            await rgReader.ReadAsync(field, buf.AsMemory(), null, cancellationToken);
            return Array.ConvertAll(buf, v => (object?)v);
        }

        private static async Task<object?[]> ReadBinaryAsync(
            ParquetRowGroupReader rgReader, DataField field, int rowCount, CancellationToken cancellationToken)
        {
            var buf = new byte[]?[rowCount];
            await rgReader.ReadAsync(field, buf.AsMemory(), null, cancellationToken);
            return Array.ConvertAll(buf, v => (object?)v);
        }

        private static async Task<object?[]> ReadKnownNonNullableColumnAsync(
            ParquetRowGroupReader rgReader,
            DataField field,
            int rowCount,
            CancellationToken cancellationToken)
        {
            var clrType = field.ClrType;
            if (clrType == typeof(long) || clrType == typeof(long?))
            {
                var buf = new long[rowCount];
                await rgReader.ReadAsync(field, buf.AsMemory(), null, cancellationToken);
                return Array.ConvertAll(buf, v => (object?)v);
            }
            if (clrType == typeof(decimal) || clrType == typeof(decimal?))
            {
                var buf = new decimal[rowCount];
                await rgReader.ReadAsync(field, buf.AsMemory(), null, cancellationToken);
                return Array.ConvertAll(buf, v => (object?)v);
            }
            if (clrType == typeof(double) || clrType == typeof(double?))
            {
                var buf = new double[rowCount];
                await rgReader.ReadAsync(field, buf.AsMemory(), null, cancellationToken);
                return Array.ConvertAll(buf, v => (object?)v);
            }
            if (clrType == typeof(bool) || clrType == typeof(bool?))
            {
                var buf = new bool[rowCount];
                await rgReader.ReadAsync(field, buf.AsMemory(), null, cancellationToken);
                return Array.ConvertAll(buf, v => (object?)v);
            }
            if (clrType == typeof(DateOnly) || clrType == typeof(DateOnly?))
            {
                var buf = new DateOnly[rowCount];
                await rgReader.ReadAsync(field, buf.AsMemory(), null, cancellationToken);
                return Array.ConvertAll(buf, v => (object?)v);
            }
            if (clrType == typeof(DateTime) || clrType == typeof(DateTime?))
            {
                var buf = new DateTime[rowCount];
                await rgReader.ReadAsync(field, buf.AsMemory(), null, cancellationToken);
                return Array.ConvertAll(buf, v => (object?)v);
            }
            if (clrType == typeof(string))
            {
                var sBuf = new string?[rowCount];
                await rgReader.ReadAsync(field, sBuf.AsMemory(), null, cancellationToken);
                return Array.ConvertAll(sBuf, v => (object?)v);
            }
            throw new ExecutionException($"Parquet column '{field.Name}' uses unsupported type '{clrType.Name}'.");
        }

        private static async Task WriteColumnToGroupAsync(
            ParquetRowGroupWriter rgWriter,
            DataField field,
            List<Row> rows,
            long firstRow,
            CancellationToken cancellationToken)
        {
            int count = rows.Count;
            var clrType = field.ClrType;
            if (clrType == typeof(long))
            {
                var buf = new long?[count];
                for (int r = 0; r < count; r++) { cancellationToken.ThrowIfCancellationRequested(); var v = rows[r][field.Name]; buf[r] = v != null && v is not DBNull ? ToInt64Exact(v, field.Name) : (long?)null; }
                await rgWriter.WriteAsync(field, new ReadOnlyMemory<long?>(buf), null, null, cancellationToken);
            }
            else if (clrType == typeof(int))
            {
                var buf = new int?[count];
                for (int r = 0; r < count; r++) { cancellationToken.ThrowIfCancellationRequested(); var v = rows[r][field.Name]; buf[r] = v != null && v is not DBNull ? (int)ToIntegerExact(v, field.Name, int.MinValue, int.MaxValue) : (int?)null; }
                await rgWriter.WriteAsync(field, new ReadOnlyMemory<int?>(buf), null, null, cancellationToken);
            }
            else if (clrType == typeof(short))
            {
                var buf = new short?[count];
                for (int r = 0; r < count; r++) { cancellationToken.ThrowIfCancellationRequested(); var v = rows[r][field.Name]; buf[r] = v != null && v is not DBNull ? (short)ToIntegerExact(v, field.Name, short.MinValue, short.MaxValue) : (short?)null; }
                await rgWriter.WriteAsync(field, new ReadOnlyMemory<short?>(buf), null, null, cancellationToken);
            }
            else if (clrType == typeof(byte))
            {
                var buf = new byte?[count];
                for (int r = 0; r < count; r++) { cancellationToken.ThrowIfCancellationRequested(); var v = rows[r][field.Name]; buf[r] = v != null && v is not DBNull ? (byte)ToIntegerExact(v, field.Name, byte.MinValue, byte.MaxValue) : (byte?)null; }
                await rgWriter.WriteAsync(field, new ReadOnlyMemory<byte?>(buf), null, null, cancellationToken);
            }
            else if (clrType == typeof(decimal))
            {
                var buf = new decimal?[count];
                for (int r = 0; r < count; r++) { cancellationToken.ThrowIfCancellationRequested(); var v = rows[r][field.Name]; buf[r] = v != null ? ToStoredDecimal(v, field, firstRow + r) : null; }
                await rgWriter.WriteAsync(field, new ReadOnlyMemory<decimal?>(buf), null, null, cancellationToken);
            }
            else if (clrType == typeof(double))
            {
                var buf = new double?[count];
                for (int r = 0; r < count; r++) { cancellationToken.ThrowIfCancellationRequested(); var v = rows[r][field.Name]; buf[r] = v != null ? NumberText.ToDouble(v) : (double?)null; }
                await rgWriter.WriteAsync(field, new ReadOnlyMemory<double?>(buf), null, null, cancellationToken);
            }
            else if (clrType == typeof(bool))
            {
                var buf = new bool?[count];
                for (int r = 0; r < count; r++) { cancellationToken.ThrowIfCancellationRequested(); var v = rows[r][field.Name]; buf[r] = v != null ? Convert.ToBoolean(v) : (bool?)null; }
                await rgWriter.WriteAsync(field, new ReadOnlyMemory<bool?>(buf), null, null, cancellationToken);
            }
            else if (clrType == typeof(DateOnly))
            {
                var buf = new DateOnly?[count];
                for (int r = 0; r < count; r++) { cancellationToken.ThrowIfCancellationRequested(); var v = rows[r][field.Name]; buf[r] = v != null ? (v is DateOnly d ? d : DateOnly.FromDateTime(CoerceDateTime(v, field, firstRow + r))) : (DateOnly?)null; }
                await rgWriter.WriteAsync(field, new ReadOnlyMemory<DateOnly?>(buf), null, null, cancellationToken);
            }
            else if (clrType == typeof(DateTime))
            {
                var buf = new DateTime?[count];
                for (int r = 0; r < count; r++) { cancellationToken.ThrowIfCancellationRequested(); var v = rows[r][field.Name]; buf[r] = v != null ? CoerceDateTime(v, field, firstRow + r) : null; }
                await rgWriter.WriteAsync(field, new ReadOnlyMemory<DateTime?>(buf), null, null, cancellationToken);
            }
            else if (clrType == typeof(byte[]))
            {
                var buf = rows.Select((r, i) => r[field.Name] switch
                {
                    null or DBNull => null,
                    byte[] bytes => bytes,
                    var other => throw TypeAnswers.NotStorable("PARQUET", field.Name, firstRow + i, other, "VARBINARY")
                }).ToList();
                await rgWriter.WriteAsync(field, buf, null);
            }
            else
            {
                var buf = rows.Select(r => ETL_SQL.Core.Data.TypeConverter.ToInvariantText(r[field.Name])).ToList();
                await rgWriter.WriteAsync(field, buf, null);
            }
        }

        // COMPAT_BREAK: 0.25 — digits that a decimal column has no room for were cut (#636)
        private static decimal ToStoredDecimal(object value, DataField field, long row)
        {
            var number = NumberText.ToDecimal(value);
            return field is not DecimalDataField column || DecimalColumn.Holds(column.Precision, column.Scale, number)
                ? number
                : throw TypeAnswers.NotStorable("PARQUET", field.Name, row, number, DecimalColumn.Instead(column.Precision, column.Scale, number));
        }

        private static DateTime CoerceDateTime(object value, DataField field, long row) => value switch
        {
            DateTime moment when IsDate(field) && moment.TimeOfDay != TimeSpan.Zero => throw TypeAnswers.NotStorable("PARQUET", field.Name, row, value, "DATE"),
            DateTime dt => dt,
            DateOnly d => d.ToDateTime(TimeOnly.MinValue),
            DateTimeOffset dto => dto.DateTime,
            _ => Convert.ToDateTime(value, System.Globalization.CultureInfo.InvariantCulture)
        };

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) =>
            GetColumnsAsync(tableName, CancellationToken.None);

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken)
        {
            if (!string.Equals(tableName, "FILE", StringComparison.OrdinalIgnoreCase))
            {
                _logger.Debug("[PARQUET] GetColumnsAsync requested for unknown table '{TableName}'. Only 'FILE' is supported.", tableName);
                return Task.FromResult(Enumerable.Empty<string>());
            }
            return GetColumnsAsync(cancellationToken);
        }

        public Task<IEnumerable<string>> GetColumnsAsync() => GetColumnsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            effectiveCancellationToken.ThrowIfCancellationRequested();
            _logger.Debug("[PARQUET] GetColumnsAsync requested for {FilePath}", _filePath);
            if (!System.IO.File.Exists(ReadPath))
            {
                _logger.Debug("[PARQUET] GetColumnsAsync failed: File does not exist at {FilePath}", _filePath);
                return Enumerable.Empty<string>();
            }

            string effectivePath = ReadPath;
            string? tempFile = null;

            if (_encryption.Enabled)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                tempFile = ETL_SQL.Core.Common.FileConnectorPathHelper.CreatePrivateWorkPath();
                try
                {
                    await _encryption.DecryptFileAsync(ReadPath, tempFile, effectiveCancellationToken);
                    effectivePath = tempFile;
                    _logger.Debug("[PARQUET] Decrypted to {TempFile} for schema discovery.", tempFile);
                }
                catch (OperationCanceledException)
                {
                    TempFileHelper.SafeDelete(tempFile, _logger);
                    throw;
                }
                catch (Exception ex)
                {
                    TempFileHelper.SafeDelete(tempFile, _logger);
                    _logger.Debug("[PARQUET] Failed to decrypt '{FilePath}': {Message}", _filePath, ex.Message);
                    return Enumerable.Empty<string>();
                }
            }

            try
            {
                await using var stream = new FileStream(effectivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var reader = await ParquetReader.CreateAsync(stream, cancellationToken: effectiveCancellationToken);
                var cols = reader.Schema.Fields.Select(f => f.Name).ToList();
                _logger.Debug("[PARQUET] Found {Count} columns: {Cols}", cols.Count, string.Join(", ", cols));
                return cols;
            }
            catch (Exception ex)
            {
                _logger.Debug("[PARQUET] Failed to read schema from '{FilePath}': {Message}", _filePath, ex.Message);
                return Enumerable.Empty<string>();
            }
            finally { TempFileHelper.SafeDelete(tempFile, _logger); }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        void IFileBackedDataSource.EnsureReadable()
        {
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, ReadPath);
            FileSourceAcquisition.EnsureOpenable(ReadPath);
        }

        // COMPAT_BREAK: 0.24 — a replaced file used to be emptied first and keep its old columns.

        Task<IReadOnlyList<string>?> IFileBackedDataSource.GetReadSchemaAsync(CancellationToken cancellationToken) =>
            FileSourceAcquisition.EmptyFileReadSchemaAsync(this, ReadPath, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await Task.CompletedTask;
        }

        public async Task<string> GetVersionAsync() => await Task.FromResult("Parquet.Net 4.0");
        public HashSet<string> GetSupportedFunctions() => new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
            ExecuteRawSql(sql, parameters, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            FileNativeSql.EnsureWholeRead(sql, parameters, "PARQUET");
            await foreach (var batch in ReadBatches(10000, cancellationToken).WithCancellation(cancellationToken))
                yield return batch;
        }

        public string ConnectionString => _filePath;
        public string Dialect => "PARQUET";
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

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);
    }
}
