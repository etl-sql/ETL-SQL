using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Avro;
using Avro.File;
using Avro.Generic;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Avro
{
    /// <summary>
    /// Data source implementation for reading and writing Apache Avro files.
    /// </summary>
    public class AvroDataSource : IDatabaseSource, IFileBackedDataSource
    {
        private readonly string _filePath;
        private readonly string _givenPath;
        private readonly string? _schemaFile;
        private readonly EncryptionOptions _encryption;

        /// <summary>The file to read: <see cref="_filePath"/>, or an encrypted file under an older name (#539).</summary>
        private string ReadPath => _encryption.ReadPath(_filePath, _givenPath, false);
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;

        public string Path => _filePath;
        public Dictionary<string, string>? Options => _options;
        public IDataSource WithTable(string tableName) => this;
        public string ConnectorType => "AVRO";
        public WriteContract Writes => AvroConnector.Contract;
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public AvroDataSource(IExecutionContext context, string filePath, Dictionary<string, string>? options = null)
        {
            _context = context;
            _logger = context.Logger;

            _options = options;
            if (options != null && options.TryGetValue("SCHEMA_FILE", out var sf))
            {
                _schemaFile = context.ResolvePath(sf);
                context.SecurityService.ValidatePath(_schemaFile);
            }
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
            ConnectorExceptionWrapper.WrapAsync(ReadBatchesCore(batchSize, cancellationToken), "Avro", ex => ex is not ExecutionException);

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
                using var reader = await Task.Run(() => DataFileReader<GenericRecord>.OpenReader(stream), effectiveCancellationToken);

                var schema = (RecordSchema)reader.GetSchema();
                var colNames = schema.Fields.Select(f => f.Name).ToList();
                var types = schema.Fields.Select(f => DeclaredTypeOf(f.Schema)).ToList();

                var currentBatch = new DataTable();
                currentBatch.SetColumns(colNames);
                currentBatch.Schema.SetTypes(types);

                // The Avro reader is synchronous. One background task decodes a whole batch; a task per
                // row cost more in scheduling than the decode itself.
                var records = new List<GenericRecord>(Math.Max(1, batchSize));
                var yielded = false;
                while (true)
                {
                    records.Clear();
                    await Task.Run(() =>
                    {
                        while (records.Count < batchSize && reader.HasNext())
                        {
                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            records.Add(reader.Next());
                        }
                    }, effectiveCancellationToken);
                    if (records.Count == 0) break;

                    foreach (var record in records)
                    {
                        var row = currentBatch.NewRow();
                        foreach (var field in schema.Fields)
                        {
                            row[field.Name] = FromField(record[field.Name], field);
                        }
                        await currentBatch.AddRowAsync(row);
                    }

                    yield return currentBatch;
                    yielded = true;
                    currentBatch = new DataTable();
                    currentBatch.SetColumns(colNames);
                    currentBatch.Schema.SetTypes(types);
                }

                // #181: a file with no records still has the schema in its header. Yield it as an
                // empty batch so the columns survive and unknown names fail, as with a header-only CSV.
                if (!yielded) yield return currentBatch;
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AvroException or InvalidDataException)
            {
                throw ConnectorExceptionWrapper.Wrap("Avro", ex);
            }
        }

        private async Task<WriteResult> WriteBatchesCore(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken effectiveCancellationToken)
        {
            await using var enumerator = batches.GetAsyncEnumerator(effectiveCancellationToken);
            var firstBatch = await enumerator.MoveNextAsync() ? enumerator.Current : null;
            // Nothing names the new columns, so a replaced file keeps its own and loses its rows.
            bool emptied = firstBatch == null && !append && System.IO.File.Exists(ReadPath);
            long written = 0;
            if (firstBatch == null && !emptied) return new WriteResult(written);

            var dir = System.IO.Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

            // Rows are written to a plain staging file, then published (encrypted when asked).
            // INSERT INTO an Avro file arrives with append: true; the existing file is staged first
            // and the new records are appended to it in its own schema. It used to be overwritten.
            bool appendToExisting = append && System.IO.File.Exists(ReadPath);
            string stagingFile = FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
            string? publicationFile = null;
            try
            {
                RecordSchema schema;
                if (appendToExisting || emptied)
                {
                    if (_encryption.Enabled)
                        await _encryption.DecryptFileAsync(ReadPath, stagingFile, effectiveCancellationToken);
                    else
                        System.IO.File.Copy(ReadPath, stagingFile, overwrite: true);
                    schema = ReadAppendableSchema(stagingFile, firstBatch?.ColumnNames ?? []);
                }
                else if (!string.IsNullOrEmpty(_schemaFile) && System.IO.File.Exists(_schemaFile))
                {
                    schema = (RecordSchema)Schema.Parse(await System.IO.File.ReadAllTextAsync(_schemaFile, effectiveCancellationToken));
                }
                else
                {
                    schema = (RecordSchema)Schema.Parse(GenerateSchemaJson(firstBatch!));
                }

                var datumWriter = new GenericWriter<GenericRecord>(schema);
                using (var writer = appendToExisting
                    ? await Task.Run(() => DataFileWriter<GenericRecord>.OpenAppendWriter(datumWriter, stagingFile), effectiveCancellationToken)
                    : await Task.Run(() => DataFileWriter<GenericRecord>.OpenWriter(datumWriter, stagingFile), effectiveCancellationToken))
                {
                    var more = firstBatch != null;
                    while (more)
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        var batch = enumerator.Current;
                        await Task.Run(() =>
                        {
                            foreach (var r in batch.Rows)
                            {
                                effectiveCancellationToken.ThrowIfCancellationRequested();
                                var record = new GenericRecord(schema);
                                foreach (var field in schema.Fields)
                                {
                                    var val = r[field.Name];
                                    record.Add(field.Name, CastValue(val, field.Schema, field.Name, written + 1));
                                }
                                writer.Append(record);
                                written++;
                            }
                        }, effectiveCancellationToken);
                        more = await enumerator.MoveNextAsync();
                    }
                }

                effectiveCancellationToken.ThrowIfCancellationRequested();
                if (_encryption.Enabled)
                {
                    publicationFile = FileConnectorPathHelper.GetStagingFilePath(_context, _filePath);
                    await _encryption.EncryptFileAsync(stagingFile, publicationFile, effectiveCancellationToken, _filePath);
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                }
                FileConnectorPathHelper.PublishStagedFile(publicationFile ?? stagingFile, _filePath);
                return new WriteResult(written);
            }
            finally
            {
                TempFileHelper.SafeDelete(publicationFile, _logger);
                TempFileHelper.SafeDelete(stagingFile, _logger);
            }
        }

        /// <summary>
        /// The existing file's record schema, when every incoming column is one of its fields.
        /// A column the file does not have is refused rather than silently dropped.
        /// </summary>
        /// <summary>The type of the values that the Avro reader returns for a field. A field of several types has none.</summary>
        private static DeclaredType? DeclaredTypeOf(Schema schema)
        {
            if (schema is UnionSchema union)
            {
                var kinds = union.Schemas.Where(s => s.Tag != Schema.Type.Null).ToList();
                return kinds.Count == 1 ? DeclaredTypeOf(kinds[0]) : null;
            }
            return DeclaredType.Of(schema.Tag switch
            {
                Schema.Type.Boolean => "BIT",
                Schema.Type.Int => "INT",
                Schema.Type.Long => "BIGINT",
                Schema.Type.Float => "REAL",
                Schema.Type.Double => "FLOAT",
                Schema.Type.String => "VARCHAR",
                Schema.Type.Bytes => "VARBINARY",
                Schema.Type.Logical when schema is LogicalSchema { LogicalType: var logical } =>
                    logical.Name switch
                    {
                        "date" => "DATE",
                        "decimal" => $"DECIMAL({schema.GetProperty("precision")},{schema.GetProperty("scale") ?? "0"})",
                        _ => TypeCatalog.OfClass(logical.GetCSharpType(false))?.Name
                    },
                _ => null
            });
        }

        private static RecordSchema ReadAppendableSchema(string path, IReadOnlyCollection<string> incomingColumns)
        {
            using var reader = DataFileReader<GenericRecord>.OpenReader(path);
            if (reader.GetSchema() is not RecordSchema schema)
                throw new ExecutionException("Cannot append to this Avro file: its schema is not a record.");
            var missing = incomingColumns.Where(c => !schema.Fields.Any(f => string.Equals(f.Name, c, StringComparison.Ordinal))).ToList();
            if (missing.Count > 0)
                throw new ExecutionException(
                    $"Cannot append to this Avro file: it has no field {string.Join(", ", missing.Select(m => $"'{m}'"))}.");
            return schema;
        }

        /// <summary>
        /// Builds the record schema for a new file. Every non-null value in the first batch decides the type, so a leading
        /// null doesn't make a numeric column a string. A computed number is decimal at runtime, so a column of whole ones
        /// is an Avro long, unless the column is declared as DECIMAL. Names are JSON-escaped.
        /// </summary>
        // COMPAT_BREAK: 0.25 — a decimal was stored as a double, which has fewer digits, and a date or bytes as text (#636)
        internal static string GenerateSchemaJson(DataTable batch)
        {
            var fields = new List<string>();
            foreach (var col in batch.ColumnNames)
            {
                var declared = batch.Schema.TypeAt(batch.Schema.GetIndex(col));
                string? type = null;
                foreach (var row in batch.Rows)
                {
                    var kind = KindOf(row[col], declared);
                    if (kind == null || kind == type) continue;
                    type = (type, kind) switch
                    {
                        (null, _) => kind,
                        ("long", "decimal") or ("decimal", "long") => "decimal",
                        ("double", "long" or "decimal") or ("long" or "decimal", "double") => "double",
                        _ => "string"
                    };
                    if (type == "string") break;
                }
                type ??= declared?.Type.ValueType is { } empty && empty.IsValueType && KindOf(Activator.CreateInstance(empty), declared) is { } usual ? usual
                    : declared?.Type.ValueType == typeof(byte[]) ? "bytes"
                    : "string";
                var json = type switch
                {
                    "decimal" => $"{{\"type\": \"bytes\", \"logicalType\": \"decimal\", \"precision\": {DecimalColumn.Precision}, \"scale\": {DecimalColumn.ScaleFor(declared, batch.Rows.Select(row => row[col]))}}}",
                    "date" => "{\"type\": \"int\", \"logicalType\": \"date\"}",
                    _ => $"\"{type}\""
                };
                var name = System.Text.Json.JsonSerializer.Serialize(col);
                fields.Add($"{{\"name\": {name}, \"type\": [\"null\", {json}], \"default\": null}}");
            }
            return $@"{{""type"": ""record"", ""name"": ""ETLRow"", ""namespace"": ""etl.sql"", ""fields"": [{string.Join(",", fields)}]}}";
        }

        private static string? KindOf(object? value, DeclaredType? declared) => value switch
        {
            null or DBNull => null,
            int or long or short or byte or sbyte or uint or ushort => "long",
            decimal number => declared?.Type.ValueType != typeof(decimal) && number == decimal.Truncate(number) && number is >= long.MinValue and <= long.MaxValue
                ? "long" : "decimal",
            double or float => "double",
            bool => "boolean",
            DateOnly => "date",
            byte[] => "bytes",
            _ => "string"
        };

        /// <summary>A value of a file as ETL-SQL has it.</summary>
        // COMPAT_BREAK: 0.25 — a decimal was the Avro library's own class, and a date had a time (#636)
        internal static object? FromField(object? value, global::Avro.Field field) => value switch
        {
            AvroDecimal number => DecimalColumn.ToDecimal(number.UnscaledValue, number.Scale, out var problem) is var exact && problem is null
                ? exact
                : throw new ExecutionException($"Avro decimal field '{field.Name}' {problem}"),
            DateTime day when LogicalNameOf(field.Schema) == "date" => DateOnly.FromDateTime(day),
            _ => value
        };

        private static string? LogicalNameOf(Schema schema) => (MainSchema(schema) as LogicalSchema)?.LogicalTypeName;

        private static Schema MainSchema(Schema schema) =>
            schema is UnionSchema union ? union.Schemas.FirstOrDefault(s => s.Tag != Schema.Type.Null) ?? union.Schemas[0] : schema;

        /// <param name="row">The place of the row in this write, from 1.</param>
        private static object? CastValue(object? val, Schema schema, string fieldName, long row)
        {
            if (val == null || val is DBNull) return null;
            var actualSchema = MainSchema(schema);

            // Integer targets never round: a fractional value in a later batch is an error, not a
            // silently different number.
            if (actualSchema.Tag is Schema.Type.Int or Schema.Type.Long
                && (val is decimal d && d != decimal.Truncate(d) || val is double dbl && dbl != Math.Truncate(dbl)))
            {
                throw TypeAnswers.NotStorable("AVRO", fieldName, row, val, $"DECIMAL({DecimalColumn.Precision},18)");
            }

            try
            {
                return actualSchema.Tag switch
                {
                    Schema.Type.Int => Convert.ToInt32(val),
                    Schema.Type.Long => Convert.ToInt64(val),
                    Schema.Type.Double => NumberText.ToDouble(val),
                    Schema.Type.Float => NumberText.ToSingle(val),
                    Schema.Type.Boolean => Convert.ToBoolean(val),
                    Schema.Type.String => TypeConverter.ToInvariantText(val),
                    Schema.Type.Logical => ToLogicalValue(val, (LogicalSchema)actualSchema, fieldName, row),
                    _ => val
                };
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                return val;
            }
        }

        private static object ToLogicalValue(object value, LogicalSchema schema, string fieldName, long row)
        {
            switch (schema.LogicalTypeName)
            {
                case "decimal":
                    var number = NumberText.ToDecimal(value);
                    var precision = int.Parse(schema.GetProperty("precision"), CultureInfo.InvariantCulture);
                    var scale = int.Parse(schema.GetProperty("scale") ?? "0", CultureInfo.InvariantCulture);
                    DecimalColumn.CheckSize(precision, scale, $"Avro decimal field '{fieldName}'");
                    return DecimalColumn.Holds(precision, scale, number)
                        ? new AvroDecimal(DecimalColumn.Unscaled(number, scale), scale)
                        : throw TypeAnswers.NotStorable("AVRO", fieldName, row, number, DecimalColumn.Instead(precision, scale, number));
                case "date" when value is DateTime moment && moment.TimeOfDay != TimeSpan.Zero:
                    throw TypeAnswers.NotStorable("AVRO", fieldName, row, value, "DATE");
            }
            // The Avro library moves a time that isn't marked as UTC by the offset of this computer.
            return value switch
            {
                DateOnly date => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                DateTime moment => DateTime.SpecifyKind(moment, DateTimeKind.Utc),
                DateTimeOffset moment => moment.UtcDateTime,
                _ => value
            };
        }

        public Task<IEnumerable<string>> GetColumnsAsync() => GetColumnsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            effectiveCancellationToken.ThrowIfCancellationRequested();
            if (!System.IO.File.Exists(ReadPath)) return Enumerable.Empty<string>();

            string effectivePath = ReadPath;
            string? tempFile = null;

            if (_encryption.Enabled)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                tempFile = ETL_SQL.Core.Common.FileConnectorPathHelper.CreatePrivateWorkPath();
                try { await _encryption.DecryptFileAsync(ReadPath, tempFile, effectiveCancellationToken); effectivePath = tempFile; }
                catch (OperationCanceledException) { TempFileHelper.SafeDelete(tempFile, _logger); throw; }
                catch (Exception ex) { TempFileHelper.SafeDelete(tempFile, _logger); _logger.Debug("[AvroDataSource.GetColumnsAsync] Failed to decrypt '{FilePath}': {Message}", _filePath, ex.Message); return Enumerable.Empty<string>(); }
            }

            try
            {
                using var stream = System.IO.File.OpenRead(effectivePath);
                using var reader = await Task.Run(() => DataFileReader<GenericRecord>.OpenReader(stream), effectiveCancellationToken);
                effectiveCancellationToken.ThrowIfCancellationRequested();
                return ((RecordSchema)reader.GetSchema()).Fields.Select(f => f.Name).ToList();
            }
            catch { return Enumerable.Empty<string>(); }
            finally { TempFileHelper.SafeDelete(tempFile, _logger); }
        }

        void IFileBackedDataSource.EnsureReadable()
        {
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, ReadPath);
            FileSourceAcquisition.EnsureOpenable(ReadPath);
        }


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
            FileNativeSql.EnsureWholeRead(sql, parameters, "AVRO");
            await foreach (var batch in ReadBatches(10000, cancellationToken).WithCancellation(cancellationToken))
                yield return batch;
        }

        public string ConnectionString => _filePath;
        public string Dialect => "AVRO";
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
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);
    }
}
