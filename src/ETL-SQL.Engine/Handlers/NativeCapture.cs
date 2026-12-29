using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;

internal static class NativeCapture
{
    internal static void Validate(IReadOnlyList<NativeCaptureSlot> slots, IDataSource source, IExecutionContext context)
    {
        if (slots.Count == 0) return;
        if (slots.Count > 1 && source.ConnectorType is "BIGQUERY" or "EXCEL")
            throw new ExecutionException($"{source.ConnectorType} supports only one INTO target.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var variables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in slots)
        {
            foreach (var variable in slot.Variables)
            {
                if (SystemVariableProvider.IsSystemVariable(variable) || !context.VarContext.ContainsVariable(variable))
                    throw new ExecutionException($"Capture requires a declared, writable variable: {variable}.");
                if (!variables.Add(variable))
                    throw new ExecutionException($"Duplicate capture variable {variable}.");
            }
            if (slot.Table is not { } target) continue;
            var name = target.TableName;
            if (!name.StartsWith('#') || target.FullyQualifiedName != name || !names.Add(name) ||
                (context.Connections.TryGetValue(name, out var existing) && !DestinationReplacement.IsTempTable(existing)))
                throw new ExecutionException("Each INTO destination must be a distinct engine-owned #temp table or _.");
        }
        if (names.Count == 0 && variables.Count == 0 && slots.Count > 1)
            throw new ExecutionException("An INTO list must retain at least one result.");
        if (context.IsWhatIf)
            context.Log("WHAT IF: capture INTO " + Format(slots), ConsoleColor.Yellow);
    }

    private static string Format(IReadOnlyList<NativeCaptureSlot> slots) =>
        string.Join(", ", slots.Select(t => t.ToSql()));

    internal static async Task LoadAsync(IReadOnlyList<NativeCaptureSlot> slots, IReadOnlyList<DataTable> results,
        IExecutionContext context, Statement statement)
    {
        if (slots.Count == 0 || context.IsWhatIf || (slots.Count == 1 && slots[0] is { Table: null, Variables.Count: 0 })) return;
        var rows = ResultCapture.Map(results, slots.Count, Format(slots), m => context.Log(m, ConsoleColor.Yellow));
        var assignments = ResultCapture.PrepareAssignments(slots, rows, context);
        var sources = statement.GetSourceTables().ToList();
        if (context.TranCount > 0 && context is not Evaluator)
            throw new ExecutionException("This context cannot transactionally capture a target list.");
        var pending = new List<(string Name, IDataSource? Original, IDataSource Copy, DataTable Rows)>();
        try
        {
            for (int i = 0; i < slots.Count; i++)
            {
                if (slots[i].Table is not { } table) continue;
                var name = table.TableName;
                QueryMetadataHelper.RequireUnique(rows[i].ColumnNames, name, statement);
                context.Connections.TryGetValue(name, out var original);
                var copy = original == null ? CreateTable(context, rows[i]) : DestinationReplacement.CreateEmptyCopy(original);
                pending.Add((name, original, copy, rows[i]));
                await MutationGuard.WriteBatches(copy, One(rows[i]), append: true, context.CancellationToken);
            }

            // No target is published until every replacement has accepted its rows.
            foreach (var item in pending)
                if (!ReferenceEquals(context.Connections.TryGetValue(item.Name, out var found) ? found : null, item.Original))
                    throw new ExecutionException($"Temporary table {item.Name} changed during capture.");
            context.CancellationToken.ThrowIfCancellationRequested();
            foreach (var item in pending)
            {
                if (item.Original != null && context.TranCount > 0)
                    ((Evaluator)context).ReplaceDataSourceForTransaction(item.Name, item.Original, item.Copy);
                else
                {
                    if (context.TranCount > 0) ((Evaluator)context).RegisterNewCapture(item.Name, item.Copy);
                    context.Connections[item.Name] = item.Copy;
                }
            }
            foreach (var (variable, value) in assignments)
                context.VarContext.SetVariable(variable, value);
        }
        finally
        {
            foreach (var item in pending)
                if (!context.Connections.TryGetValue(item.Name, out var current) || !ReferenceEquals(current, item.Copy))
                    await item.Copy.DisposeAsync();
        }

        foreach (var item in pending)
        {
            if (item.Original != null && context.TranCount == 0) await item.Original.DisposeAsync();
            var targetRef = slots.First(s => s.Table != null && string.Equals(s.Table.TableName, item.Name, StringComparison.OrdinalIgnoreCase)).Table!;
            WriteOutcomeTracker.RecordCompleted(context, targetRef, item.Copy, item.Rows.Rows.Count, statement);
            context.Telemetry.RowsProcessed += item.Rows.Rows.Count;
            context.LineageTracker.Record(item.Name, sources, "NATIVE CAPTURE", line: statement.Line, column: statement.Column);
            foreach (var column in item.Rows.ColumnNames)
                context.LineageTracker.Record(item.Name, sources, "NATIVE CAPTURE COLUMN", targetColumn: column,
                    line: statement.Line, column: statement.Column);
        }
    }

    private static InMemoryDataSource CreateTable(IExecutionContext context, DataTable rows)
    {
        var table = new InMemoryDataSource
        {
            Validator = context as IDataValidator,
            ExecutionContext = context,
            MaxInMemoryBatches = context.MaxInMemoryBatches
        };
        table.SetSchema(rows.ColumnNames.Select(c => new ColumnDefinition(c, "ANY", false)));
        return table;
    }

    private static async IAsyncEnumerable<DataTable> One(DataTable table)
    {
        yield return table;
        await Task.CompletedTask;
    }
}
