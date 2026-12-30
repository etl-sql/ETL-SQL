using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the BULK INSERT statement, providing high-performance data loading from flat files into target tables.
/// Supports FIELDTERMINATOR, ROWTERMINATOR, FIRSTROW, and batching.
/// </summary>
public class BulkInsertStatementHandler(IConnectorRegistry connectorRegistry, ILogger logger, IConfiguration? configuration = null) : IStatementHandler
{
    private readonly IConnectorRegistry _connectorRegistry = connectorRegistry;
    private readonly ILogger _logger = logger;


    public Type SupportedStatementType => typeof(BulkInsertStatement);
    /// <summary>Executes the BULK INSERT statement, resolving the source file and streaming data to the destination.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (BulkInsertStatement)statement;


        // 1. Resolve Target
        InsertTarget.RequireCreated(context, stmt.TargetTable, "BULK INSERT", stmt);
        var destination = await context.ResolveDataSourceAsync(stmt.TargetTable);
        if (destination == null)
            throw new ExecutionException($"Target table {stmt.TargetTable.TableName} not found.");
        await InsertTarget.RequireColumnsAsync(stmt.Columns, destination, $"BULK INSERT {stmt.TargetTable.TableName}", stmt, context);
        await DestinationReplacement.CheckAsync(context, destination, WriteAction.Add, stmt);

        string targetName = stmt.TargetTable.FullyQualifiedName;

        if (stmt.Columns != null && stmt.Columns.Count > 0)
        {
            foreach (var col in stmt.Columns)
            {
                context.LineageTracker.Record(
                    targetName,
                    stmt.GetSourceTables(),
                    "BULK INSERT",
                    targetColumn: col,
                    sourceColumns: new List<string> { col },
                    metadata: stmt.Metadata,
                    line: stmt.Line,
                    column: stmt.Column);
            }
        }
        else
        {
            context.LineageTracker.Record(
                targetName,
                stmt.GetSourceTables(),
                "BULK INSERT",
                metadata: stmt.Metadata,
                line: stmt.Line,
                column: stmt.Column);
        }

        // 2. Evaluate Options
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var opt in stmt.Options)
        {
            var val = (await context.EvaluateConnectionOption(opt.Key, opt.Value, new Row()))?.ToString() ?? "";
            options[opt.Key] = val;
        }

        // 3. Map Bulk Options to FlatFile Options
        var ffOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string Unescape(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t").Replace("\\\\", "\\");
        }

        if (options.TryGetValue("FIELDTERMINATOR", out var ft)) ffOptions["DELIMITER"] = Unescape(ft);
        if (options.TryGetValue("ROWTERMINATOR", out var rt)) ffOptions["ROW_DELIMITER"] = Unescape(rt);

        var connector = _connectorRegistry.GetConnector("FLATFILE");
        if (connector == null)
            throw new ExecutionException("FLATFILE connector not found.");
        RequireKnownOptions(options, connector, stmt);

        int firstRow = WholeNumber(options, "FIRSTROW", 1, 1, stmt);
        int batchSize = WholeNumber(options, "BATCHSIZE", context.EffectiveBatchSize, 1, stmt);
        int maxErrors = WholeNumber(options, "MAXERRORS", 0, 0, stmt);

        // A header is present when the caller skipped a row (the T-SQL idiom, FIRSTROW = 2) or said
        // so outright. Knowing that is what lets the load map by column name below; T-SQL cannot,
        // because it never reads the header, and needs a format file to map by anything but ordinal.
        bool headerPresent = options.TryGetValue("HEADER", out var header)
            ? OneOf(header, "HEADER", stmt, "TRUE", "FALSE", "ON", "OFF", "YES", "NO", "1", "0") is "TRUE" or "ON" or "YES" or "1"
            : firstRow >= 2;
        if (headerPresent && firstRow < 2) firstRow = 2;

        // MAPPING = 'POSITION' forces T-SQL's ordinal pairing for scripts ported from SQL Server,
        // where the header's names are data rather than metadata.
        bool forcePositional = options.TryGetValue("MAPPING", out var mappingMode)
            && OneOf(mappingMode, "MAPPING", stmt, "NAME", "POSITION") == "POSITION";

        foreach (var opt in options)
        {
            if (ffOptions.ContainsKey(opt.Key) || StatementOptions.Contains(opt.Key)) continue;
            ffOptions[opt.Key] = opt.Value;
        }
        PgpCryptoPolicy.ApplyToConnection(connector, ffOptions, context, configuration, _logger, "BULK INSERT");

        // 4. Create the source to avoid circular dependency
        List<ColumnDefinition>? destColumnDefs = null;
        try
        {
            var destCols = await destination.GetColumnsAsync(context.CancellationToken);
            destColumnDefs = destCols.Select(c => new ColumnDefinition(c, "VARCHAR", false)).ToList();
        }
        catch (Exception ex)
        {
            _logger.Debug("[BulkInsertStatementHandler] Could not retrieve destination columns for template schema: {Message}", ex.Message);
        }

        string resolvedPath = context.ResolvePath(stmt.FilePath);
        // Flat-file connectors perform their own file-type validation; the authorizer adds
        // enterprise-root and policy-freshness enforcement at this operation boundary.
        resolvedPath = new FileSystemPolicyAuthorizer(context.SecurityService)
            .Authorize(context, resolvedPath, FileSystemAccessKind.Read, validateFileType: false)
            .CanonicalPath;

        // A missing source is a failed load, not an empty one. The flat-file reader yields no
        // batches when the path does not exist, so without this a typo or an absent daily drop
        // loads zero rows, reports success, and leaves a table that is merely empty rather than
        // wrong — which is the harder kind to notice downstream. T-SQL refuses this too.
        if (!System.IO.File.Exists(resolvedPath))
        {
            throw new ExecutionException(
                $"Bulk insert source file not found: '{stmt.FilePath}' (resolved to '{resolvedPath}'). "
                + "No rows were loaded.");
        }

        // The names stand in the row above the data or, when FIRSTROW skips data rows too, in the first row. The row
        // above the data can hold any values, so it only names the columns when it has the name of every target (#447).
        int? headerRow = null;
        IReadOnlyList<string> headerNames = [];
        if (headerPresent)
        {
            var receivers = destColumnDefs?.Select(column => column.ColumnName).ToList() ?? [];
            foreach (var row in new[] { firstRow - 1, 1 }.Distinct())
            {
                var names = (await FileFrom(row, hasHeader: true).GetColumnsAsync(context.CancellationToken)).ToList();
                if (headerNames.Count == 0) headerNames = names;
                var targets = stmt.Columns ?? OmittedColumns.Receiving(destination, receivers, names.Count);
                if (forcePositional || targets.Count == 0 || !targets.All(target => names.Contains(target, StringComparer.OrdinalIgnoreCase))) continue;
                headerRow = row;
                headerNames = names;
                break;
            }
        }

        var source = headerRow == firstRow - 1
            ? FileFrom(firstRow - 1, hasHeader: true)
            : FileFrom(firstRow, hasHeader: false, headerPresent ? null : destColumnDefs);

        IDataSource FileFrom(int row, bool hasHeader, List<ColumnDefinition>? template = null)
        {
            var readOptions = new Dictionary<string, string>(ffOptions, StringComparer.OrdinalIgnoreCase)
            {
                ["HEADER"] = hasHeader ? "TRUE" : "FALSE",
                ["START_AT"] = (row - 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            return connector.CreateDataSource(context, resolvedPath, readOptions, template);
        }

        try
        {
            _logger.Debug("Bulk loading from {FilePath} into {TableName}", stmt.FilePath, stmt.TargetTable.TableName);

            var batches = context.InterceptProgress(source.ReadBatches(batchSize, context.CancellationToken));


            // Get destination columns for metadata validation
            var destColumns = (await destination.GetColumnsAsync(context.CancellationToken)).ToList();

            // Determine mapping: use explicit columns if provided, otherwise positional mapping to destination columns
            var mapping = stmt.Columns ?? destColumns;

            int count = 0;
            int errorCount = 0;
            int mappingWarningCount = 0;
            int batchIndex = 0;

            async IAsyncEnumerable<DataTable> MappedBatches()
            {
                await foreach (var batch in batches.WithCancellation(context.CancellationToken))
                {
                    batchIndex++;
                    // Map columns by position from source to destination
                    var mappedBatch = new DataTable();
                    mappedBatch.SetColumns(destColumns);

                    // Resolve the pairing once per batch, not per row. When the file carries a header and
                    // every target column matches one of its names, pair by name: positional pairing is
                    // what lets a file whose columns are merely in a different order load transposed,
                    // with no error whenever the types happen to be compatible. Any target left
                    // unmatched means the header does not describe this table, so fall back to ordinal
                    // rather than half-mapping — and say so, because a silent fallback is the same
                    // defect wearing a different hat.
                    var pairing = ResolvePairing(
                        stmt.Columns ?? OmittedColumns.Receiving(destination, destColumns, headerRow != null ? headerNames.Count : batch.ColumnNames.Count),
                        batch.ColumnNames, headerRow != null ? headerNames : null);

                    if (batchIndex == 1)
                    {
                        if (!headerPresent && LooksLikeTargetHeader(batch, mapping))
                        {
                            throw new ExecutionException(
                                $"Bulk insert source appears to begin with a header row matching target "
                                + $"columns [{string.Join(", ", mapping)}]. Specify FIRSTROW = 2 or "
                                + "HEADER = TRUE; the header was not loaded as data.");
                        }

                        if (headerRow != null)
                            _logger.Debug("Bulk insert into '{Target}' paired {Count} columns by header name.",
                                stmt.TargetTable.TableName, pairing.Count);
                        else if (headerPresent && !forcePositional)
                        {
                            mappingWarningCount++;
                            // That line can be data, so the message does not show its values.
                            _logger.Warning(
                                "Bulk insert into '{Target}': the file's header does not name every target column, "
                                + "so columns were paired by position instead. Columns in the file: {FileColumns}; target: [{Target2}]. "
                                + "Positional pairing loads a reordered file transposed without error.",
                                stmt.TargetTable.TableName, headerNames.Count, string.Join(", ", mapping));
                        }

                        if (batch.ColumnNames.Count != mapping.Count)
                        {
                            mappingWarningCount++;
                            _logger.Warning(
                                "Bulk insert into '{Target}' maps {SourceCount} source columns to {TargetCount} target "
                                + "columns. Surplus source columns are ignored; unmatched target columns get their DEFAULT, or NULL.",
                                stmt.TargetTable.TableName, batch.ColumnNames.Count, mapping.Count);
                        }
                    }

                    foreach (var (target, sourceColumn) in pairing)
                        if (mappedBatch.Schema.GetIndex(target) is >= 0 and var index) mappedBatch.Schema.SetType(index, batch.Schema.TypeOf(sourceColumn));

                    var omitted = OmittedColumns.Of(destination, pairing.Select(pair => pair.Target).ToList());
                    foreach (var sourceRow in batch.Rows)
                    {
                        var mappedRow = new Row();
                        foreach (var (target, sourceColumn) in pairing)
                        {
                            mappedRow[target] = NullIfBlank(sourceRow[sourceColumn]);
                        }
                        if (omitted != null && !context.IsWhatIf) await omitted.FillAsync(mappedRow, context);
                        await mappedBatch.AddRowAsync(mappedRow);
                    }
                    yield return mappedBatch;
                }
            }

            if (!context.IsWhatIf && DestinationReplacement.ContractOf(destination).AppendsInOneCall)
            {
                if (!string.IsNullOrEmpty(destination.Path))
                    context.SecurityService.ValidateWriteAccess(destination.Path);

                async IAsyncEnumerable<DataTable> CountedBatches()
                {
                    await foreach (var mapped in MappedBatches())
                    {
                        count += mapped.Rows.Count;
                        yield return mapped;
                    }
                }

                // One connector call owns the route. A failed write cannot safely be bisected.
                using var writeScope = WriteOutcomeTracker.BeginTargetWrite(context, stmt.TargetTable, destination, stmt);
                try
                {
                    await MutationGuard.WriteBatches(destination, CountedBatches(), append: true, cancellationToken: context.CancellationToken);
                    WriteOutcomeTracker.Complete(writeScope, count, destination, context);
                }
                catch (Exception ex)
                {
                    writeScope.Fail(count, ex.Message);
                    throw;
                }
            }
            else await foreach (var mappedBatch in MappedBatches())
            {
                WriteOutcomeScope? batchScope = null;
                try
                {
                    if (context.IsWhatIf)
                    {
                        // Dry run: just count
                    }
                    else
                    {
                        // Security Hardening: Block writing data into script files
                        if (!string.IsNullOrEmpty(destination.Path))
                        {
                            context.SecurityService.ValidateWriteAccess(destination.Path);
                        }

                        batchScope = WriteOutcomeTracker.BeginTargetWrite(context, stmt.TargetTable, destination, stmt);
                        await MutationGuard.WriteBatches(destination, new[] { mappedBatch }.ToAsyncEnumerable(), append: true, cancellationToken: context.CancellationToken);
                        WriteOutcomeTracker.Complete(batchScope, mappedBatch.Rows.Count, destination, context);
                        batchScope.Dispose();
                        batchScope = null;
                    }
                    count += mappedBatch.Rows.Count;
                }
                catch (Exception ex)
                {
                    batchScope?.Fail(mappedBatch.Rows.Count, ex.Message);
                    batchScope?.Dispose();
                    if (context.IsWhatIf) throw;
                    if (errorCount < maxErrors && !MutationGuard.MayBisect)
                    {
                        // the failed batch may have been applied in part,
                        // and no destination declares an atomic-batch contract, so it is not resent in halves.
                        throw new ExecutionException(
                            $"Bulk insert into '{stmt.TargetTable.TableName}' failed on batch #{batchIndex}, which may have been applied " +
                            $"in part; MAXERRORS does not resend it while the run records its effects. Error: {ex.Message}", ex);
                    }
                    if (errorCount < maxErrors)
                    {
                        int rowStart = count + 1;
                        int rowEnd = count + mappedBatch.Rows.Count;
                        _logger.Warning("Batch #{BatchIndex} write failed (rows {RowStart}–{RowEnd}, target '{Target}'): {Message}. Bisecting to isolate bad rows (MAXERRORS={MaxErrors}).",
                            batchIndex, rowStart, rowEnd, stmt.TargetTable.TableName, ex.Message, maxErrors);

                        // Bisect the failing batch: try halves recursively until bad rows are isolated.
                        // The full batch already failed above; start bisection directly into halves
                        // to avoid a redundant full-batch retry. Each half is tried as a unit first,
                        // so clean halves succeed in one write. O(N + M·log N) write calls total
                        // vs. O(N) for the old row-by-row loop (M = number of bad rows).
                        var mid = mappedBatch.Rows.Count / 2;
                        var (w1, e1) = await WriteBisect(
                            mappedBatch.Rows.Take(mid).ToList(), mappedBatch, destination, context, stmt,
                            batchIndex, stmt.TargetTable.TableName, maxErrors, errorCount);
                        var (w2, e2) = await WriteBisect(
                            mappedBatch.Rows.Skip(mid).ToList(), mappedBatch, destination, context, stmt,
                            batchIndex, stmt.TargetTable.TableName, maxErrors, currentErrors: errorCount + e1);
                        count += w1 + w2;
                        errorCount += e1 + e2;
                    }
                    else
                    {
                        throw new ExecutionException($"Bulk insert into '{stmt.TargetTable.TableName}' failed and MAXERRORS is 0. Error: {ex.Message}", ex);
                    }
                }
            }


            // COMPAT_BREAK: 0.24 — every row that was read counted, also a skipped one, so @@ROWCOUNT was too high (#436).
            context.Telemetry.RowsSkipped += errorCount;

            if (context.IsWhatIf)
                WriteOutcomeTracker.RecordDryRun(context, stmt.TargetTable, count, statement: stmt);

            var verb = context.IsWhatIf ? "would load" : "loaded";
            _logger.WriteLine(
                $"Bulk insert completed. {count} rows {verb}. {errorCount} errors skipped. "
                + $"{mappingWarningCount} mapping warnings.");
        }
        finally
        {
            await source.DisposeAsync();
        }
    }

    private static readonly HashSet<string> StatementOptions = new(StringComparer.OrdinalIgnoreCase)
        { "FIELDTERMINATOR", "ROWTERMINATOR", "FIRSTROW", "HEADER", "MAPPING", "BATCHSIZE", "MAXERRORS" };

    // COMPAT_BREAK: 0.24 — these options and values were ignored without a message (#447).
    private static void RequireKnownOptions(Dictionary<string, string> options, IConnector connector, BulkInsertStatement stmt)
    {
        var reader = connector.GetSupportedOptions().Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in options.Keys)
        {
            var reason = name.ToUpperInvariant() switch
            {
                "START_AT" => "Use FIRSTROW.",
                "DELIMITER" when options.ContainsKey("FIELDTERMINATOR") => "FIELDTERMINATOR already sets it.",
                "ROW_DELIMITER" when options.ContainsKey("ROWTERMINATOR") => "ROWTERMINATOR already sets it.",
                "LASTROW" => "Use END_AT to skip rows at the end of the file.",
                _ when StatementOptions.Contains(name) || reader.Contains(name) => null,
                _ => $"The options are {string.Join(", ", StatementOptions)}, and those of a FLATFILE connection."
            };
            if (reason != null)
                throw new ExecutionException($"BULK INSERT does not support the option {name} here. {reason}", null, stmt.Line, stmt.Column);
        }
    }

    private static int WholeNumber(Dictionary<string, string> options, string name, int otherwise, int lowest, BulkInsertStatement stmt)
    {
        if (!options.TryGetValue(name, out var text)) return otherwise;
        if (int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) && number >= lowest) return number;
        throw new ExecutionException($"BULK INSERT option {name} must be an integer ≥ {lowest}. Got: '{text}'.", null, stmt.Line, stmt.Column);
    }

    private static string OneOf(string text, string name, BulkInsertStatement stmt, params string[] values)
    {
        var value = text.Trim().ToUpperInvariant();
        if (values.Contains(value)) return value;
        throw new ExecutionException($"BULK INSERT option {name} must be {string.Join(", ", values[..^1])} or {values[^1]}. Got: '{text}'.", null, stmt.Line, stmt.Column);
    }

    /// <summary>
    /// Pairs each target column with the source column it reads from: by its place in the header, or by its own place
    /// when the header does not name every target. A partial match means that the header describes a different table,
    /// and filling some columns by name and the rest by position would be worse than either.
    /// </summary>
    private static List<(string Target, string Source)> ResolvePairing(
        IReadOnlyList<string> targets, IReadOnlyList<string> sourceColumns, IReadOnlyList<string>? header)
    {
        var pairing = new List<(string, string)>();
        for (int i = 0; i < targets.Count; i++)
        {
            var place = i;
            if (header != null)
                for (place = 0; !header[place].Equals(targets[i], StringComparison.OrdinalIgnoreCase);) place++;
            if (place < sourceColumns.Count) pairing.Add((targets[i], sourceColumns[place]));
        }
        return pairing;
    }

    /// <summary>
    /// An absent value is NULL, not an empty string. This is T-SQL's <c>KEEPNULLS</c> promoted from
    /// opt-in to default: a blank field in an extract means "no value", and leaving it as <c>""</c>
    /// makes it invisible to <c>IS NULL</c> while still failing conversion to any numeric column.
    /// </summary>
    private static object? NullIfBlank(object? value) =>
        value is string s && string.IsNullOrWhiteSpace(s) ? null : value;

    private static bool LooksLikeTargetHeader(DataTable batch, IReadOnlyList<string> targets)
    {
        if (batch.Rows.Count == 0 || batch.ColumnNames.Count != targets.Count) return false;

        var first = batch.Rows[0];
        var values = batch.ColumnNames
            .Select(column => first[column]?.ToString()?.Trim())
            .ToList();
        if (values.Any(string.IsNullOrWhiteSpace)) return false;

        return new HashSet<string>(values.Select(value => value!), StringComparer.OrdinalIgnoreCase)
            .SetEquals(targets);
    }

    private async Task<(int written, int errors)> WriteBisect(
        IReadOnlyList<Row> rows, DataTable shape, IDataSource destination,
        IExecutionContext context, BulkInsertStatement stmt,
        int batchIndex, string targetTable, int maxErrors, int currentErrors)
    {
        var cancellationToken = context.CancellationToken;
        if (rows.Count == 0) return (0, 0);

        var batch = new DataTable();
        batch.SetColumnsOf(shape);
        foreach (var row in rows) await batch.AddRowAsync(row);

        // Each bisection resend is tracked as its own attempt; a failure leaves the target unknown (V-14).
        using var bisectScope = WriteOutcomeTracker.BeginTargetWrite(context, stmt.TargetTable, destination, stmt);
        try
        {
            await MutationGuard.WriteBatches(destination, new[] { batch }.ToAsyncEnumerable(), append: true, cancellationToken: cancellationToken);
            WriteOutcomeTracker.Complete(bisectScope, rows.Count, destination, context);
            return (rows.Count, 0);
        }
        catch (Exception ex) when (rows.Count == 1)
        {
            bisectScope.Fail(rows.Count, ex.Message);
            if (currentErrors + 1 > maxErrors)
                throw new ExecutionException(
                    $"Max errors ({maxErrors}) exceeded during bulk insert into '{targetTable}'. Last error: {ex.Message}", ex);
            _logger.Warning("Row in batch #{BatchIndex} failed (target '{Target}'): {Message}",
                batchIndex, targetTable, ex.Message);
            return (0, 1);
        }
        catch (Exception ex)
        {
            bisectScope.Fail(rows.Count, ex.Message);
            var mid = rows.Count / 2;
            var (w1, e1) = await WriteBisect(
                rows.Take(mid).ToList(), shape, destination, context, stmt,
                batchIndex, targetTable, maxErrors, currentErrors);
            var (w2, e2) = await WriteBisect(
                rows.Skip(mid).ToList(), shape, destination, context, stmt,
                batchIndex, targetTable, maxErrors, currentErrors + e1);
            return (w1 + w2, e1 + e2);
        }
    }
}

