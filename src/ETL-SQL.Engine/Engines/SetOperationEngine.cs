using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Engines;
/// <summary>
/// Handles set operations (UNION, EXCEPT and INTERSECT, each with or without ALL) between query result sets.
/// </summary>
public class SetOperationEngine
{
    private readonly IExecutionContext _context;
    private readonly ILogger _logger;

    public SetOperationEngine(IExecutionContext context, ILogger logger)
    {
        _context = context;
        _logger = logger;
    }

    /// <summary>Executes a set operation by buffering both sides and performing set logic.</summary>
    public async IAsyncEnumerable<DataTable> ApplySetOperation(SetOperationStatement setOp)
    {
        if (setOp.ByName)
        {
            // UNION [ALL] BY NAME: align inputs by column name. Target columns = left's columns then
            // any right-only columns; missing values are NULL. Buffer both sides to discover columns.
            var (lRows, lSchema) = await BufferAllRows(setOp.Left);
            var (rRows, rSchema) = await BufferAllRows(setOp.Right);

            List<string> ColsOf(List<Row> rows) => rows.Count > 0
                ? (rows[0].Schema?.ColumnNames.ToList() ?? rows[0].Columns.Keys.ToList())
                : new List<string>();

            var targetCols = new List<string>(ColsOf(lRows));
            var seenCols = new HashSet<string>(targetCols, StringComparer.OrdinalIgnoreCase);
            foreach (var c in ColsOf(rRows)) if (seenCols.Add(c)) targetCols.Add(c);

            var byNameBatch = new DataTable();
            byNameBatch.SetColumns(targetCols);
            // A column that one side does not have is NULL there, which fits the type of the other side.
            byNameBatch.Schema.SetTypes(targetCols.Select(c =>
                lSchema?.Contains(c) != true ? rSchema?.TypeOf(c)
                : rSchema?.Contains(c) != true ? lSchema.TypeOf(c)
                : DeclaredType.Common(lSchema.TypeOf(c), rSchema.TypeOf(c))).ToList());
            bool distinct = setOp.Operation == SetOpType.UNION; // UNION = distinct; UNION ALL = keep all
            var seenRows = distinct ? new HashSet<CompoundKey>() : null;
            foreach (var r in lRows.Concat(rRows))
            {
                var nr = new Row();
                foreach (var c in targetCols) nr[c] = r.HasColumn(c) ? r[c] : null;
                if (seenRows == null || seenRows.Add(ToKey(nr, targetCols))) await byNameBatch.AddRowAsync(nr);
            }
            yield return byNameBatch;
            yield break;
        }

        if (setOp.Operation == SetOpType.UNION_ALL)
        {
            _logger.Debug("[SET_OP] Executing streaming UNION ALL (no buffering)");
            List<string>? leftColumns = null;
            IReadOnlyList<DeclaredType?>? types = null;
            await foreach (var batch in _context.ExecuteQuery(setOp.Left))
            {
                if (leftColumns == null)
                {
                    leftColumns = batch.ColumnNames.ToList();
                    // The right side has not run yet. If its types can't be known, the result has none.
                    types = ResultTypes.OfSetOperation(setOp.Operation, batch.Schema.CopyColumns(), ResultTypes.BeforeRun(setOp.Right, _context));
                }
                if (types?.Count == batch.Schema.ColumnCount) batch.Schema.SetTypes(types);
                _logger.Debug($"[UNION ALL] Yielding Left batch: {batch.Rows.Count} rows");
                yield return batch;
            }

            var rightBatches = _context.ExecuteQuery(setOp.Right);
            if (leftColumns != null)
            {
                rightBatches = QueryMetadataHelper.AlignByPosition(_context, rightBatches, leftColumns, "UNION ALL", setOp.Right);
            }
            await foreach (var batch in rightBatches)
            {
                if (types?.Count == batch.Schema.ColumnCount) batch.Schema.SetTypes(types);
                _logger.Debug($"[UNION ALL] Yielding Right batch: {batch.Rows.Count} rows");
                yield return batch;
            }
            yield break;
        }

        var (leftRows, leftSchema) = await BufferAllRows(setOp.Left);
        var (rightRows, rightSchema) = await BufferAllRows(setOp.Right);

        if (leftRows.Count == 0 && rightRows.Count == 0) yield break;

        var resultBatch = new DataTable();
        var targetColumns = leftRows.Count > 0
            ? leftRows[0].Schema?.ColumnNames.ToList() ?? leftRows[0].Columns.Keys.ToList()
            : rightRows[0].Schema?.ColumnNames.ToList() ?? rightRows[0].Columns.Keys.ToList();
        resultBatch.SetColumns(targetColumns);
        var resultTypes = ResultTypes.OfSetOperation(setOp.Operation, leftSchema, rightSchema);
        if (resultTypes.Count == targetColumns.Count) resultBatch.Schema.SetTypes(resultTypes);
        if (leftRows.Count > 0 && rightRows.Count > 0)
            QueryMetadataHelper.RequireSameCount(
                rightRows[0].Schema?.ColumnCount ?? rightRows[0].Columns.Count, targetColumns.Count, setOp.Operation.ToString().Replace('_', ' '), setOp.Right);

        // case SetOpType.UNION:
        // case SetOpType.EXCEPT:
        // case SetOpType.INTERSECT:

        var normalizedLeft = leftRows.Select(r => Normalize(r, targetColumns)).ToList();
        var normalizedRight = rightRows.Select(r => Normalize(r, targetColumns)).ToList();

        if (setOp.Operation is SetOpType.EXCEPT_ALL or SetOpType.INTERSECT_ALL)
        {
            // Each right row is equal to one left row: EXCEPT ALL removes that row, INTERSECT ALL keeps only that row.
            var unmatched = new Dictionary<CompoundKey, int>();
            foreach (var r in normalizedRight)
            {
                var key = ToKey(r, targetColumns);
                unmatched[key] = unmatched.GetValueOrDefault(key) + 1;
            }
            foreach (var r in normalizedLeft)
            {
                var key = ToKey(r, targetColumns);
                bool matched = unmatched.GetValueOrDefault(key) > 0;
                if (matched) unmatched[key]--;
                if (matched == (setOp.Operation == SetOpType.INTERSECT_ALL)) await resultBatch.AddRowAsync(r);
            }
            yield return resultBatch;
            yield break;
        }

        var rightKeys = BuildKeySet(normalizedRight, targetColumns);

        if (setOp.Operation == SetOpType.UNION)
        {
            _logger.Debug("[SET_OP] Executing DISTINCT UNION");
            var seen = new HashSet<CompoundKey>();
            foreach (var r in normalizedLeft)
            {
                if (seen.Add(ToKey(r, targetColumns))) await resultBatch.AddRowAsync(r);
            }
            foreach (var r in normalizedRight)
            {
                if (seen.Add(ToKey(r, targetColumns))) await resultBatch.AddRowAsync(r);
            }
        }
        else if (setOp.Operation == SetOpType.EXCEPT)
        {
            _logger.Debug("[SET_OP] Executing EXCEPT");
            foreach (var r in normalizedLeft)
            {
                var key = ToKey(r, targetColumns);
                if (!rightKeys.Contains(key)) await resultBatch.AddRowAsync(r);
            }
        }
        else if (setOp.Operation == SetOpType.INTERSECT)
        {
            _logger.Debug("[SET_OP] Executing INTERSECT");
            foreach (var r in normalizedLeft)
            {
                var key = ToKey(r, targetColumns);
                if (rightKeys.Contains(key)) await resultBatch.AddRowAsync(r);
            }
        }

        // Apply DISTINCT behavior for EXCEPT/INTERSECT results (UNION already handled above)
        if (setOp.Operation != SetOpType.UNION && resultBatch.Rows.Count > 0)
        {
            var finalRows = new List<Row>();
            var seen = new HashSet<CompoundKey>();
            foreach (var r in resultBatch.Rows)
            {
                if (seen.Add(ToKey(r, targetColumns))) finalRows.Add(r);
            }
            resultBatch.Rows.Clear();
            foreach (var r in finalRows) await resultBatch.AddRowAsync(r);
        }

        yield return resultBatch;
    }

    private Row Normalize(Row row, List<string> targetColumns)
    {
        var newRow = new Row();
        // IMPORTANT: SQL Set operations are positional.
        for (int i = 0; i < targetColumns.Count; i++)
        {
            newRow[targetColumns[i]] = row[i];
        }
        return newRow;
    }

    private async Task<(List<Row> Rows, TableSchema? Schema)> BufferAllRows(Statement query)
    {
        var rows = new List<Row>();
        TableSchema? schema = null;
        await foreach (var batch in _context.ExecuteQuery(query))
        {
            if (batch.Schema.ColumnCount > 0) schema ??= batch.Schema.CopyColumns();
            rows.AddRange(batch.Rows);
        }
        return (rows, schema);
    }

    private HashSet<CompoundKey> BuildKeySet(List<Row> rows, List<string> columns)
    {
        var keys = new HashSet<CompoundKey>();
        foreach (var r in rows) keys.Add(ToKey(r, columns));
        return keys;
    }

    private CompoundKey ToKey(Row row, List<string> columns)
    {
        var vals = new object?[columns.Count];
        for (int i = 0; i < columns.Count; i++) vals[i] = row[columns[i]];
        return new CompoundKey(vals);
    }
}

