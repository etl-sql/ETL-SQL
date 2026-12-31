using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Replaces a destination's contents for the statements that overwrite their target (#234 containment C-1, #259).
/// </summary>
/// <remarks>
/// A destination that replaces by staging (FLATFILE, JSON) is never emptied first: the whole result goes to it in one
/// <c>WriteBatches(append: false)</c> call, which publishes the staging file only when the stream completes. A failure
/// or cancellation at any point leaves the previous file in place. Engine-owned temporary tables (#259) are populated
/// in an unregistered empty copy and swapped in only when the write completes, leaving the previous rows untouched on
/// failure or cancellation. Connector-managed replacements receive one stream to preflight before clearing.
/// Transactional replacements (#260) receive one stream too, after the engine has saved the whole result.
/// Other destinations are emptied and then appended to batch by batch.
/// </remarks>
internal static class DestinationReplacement
{
    public static Task<IDataSource> ResolveTargetAsync(IExecutionContext context, TableReference table)
    {
        var name = table.ConnectionName ?? table.TableName;
        if (context is Evaluator { IsWhatIf: true } ev && ev.PreviewConnections.TryGetValue(name, out var preview))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (table.ConnectionName != null && SqliteExecutionProfile.Applies(preview))
                SqliteExecutionProfile.EnsurePlainTableName(table, context);
            return Task.FromResult(preview);
        }
        return ResolveAllowedAsync(context, table);
    }

    private static async Task<IDataSource> ResolveAllowedAsync(IExecutionContext context, TableReference table)
    {
        var destination = await context.ResolveDataSourceAsync(table);
        if (destination != null) await CheckAsync(context, destination, WriteAction.Replace, table);
        return destination!;
    }

    /// <summary>
    /// Asks the connector whether it can do this to the real table, before the statement reads or changes anything (#633).
    /// A refusal stops the statement. A notice is shown once for each <paramref name="statement"/>, however often it runs.
    /// </summary>
    /// <param name="statement">The statement, or the part of it that names the destination.</param>
    public static async Task CheckAsync(IExecutionContext context, IDataSource destination, WriteAction action, AstNode statement)
    {
        if (action != WriteAction.Add) EnsureAllowed(destination, action);
        if (destination is IEngineLocalDataSource) return;

        var (shown, asked) = ShownFor(context, statement);
        // An INSERT in a loop asks once. It never empties a table, and the connector still checks each write.
        if (asked && action == WriteAction.Add) return;

        var notices = await destination.CheckAsync(new WritePlan(action), context.CancellationToken);
        foreach (var notice in destination.Writes.Notices.Concat(notices).Where(notice => notice.Action.HasFlag(action)))
        {
            if (notice.Level == NoticeLevel.Refused) throw new ExecutionException(notice.ErrorFor(destination.ConnectorType));
            if (shown.Add(notice.Code))
                context.Logger.Warning($"{destination.ConnectorType} [{notice.Code}]: {notice.Text} {notice.Instead}".TrimEnd());
        }
    }

    /// <summary>
    /// Compares the declared types of the rows with what the connector says it can hold (#636), before the first row is
    /// written. A type that it refuses stops the statement. A type of which it holds only some values gives a notice once.
    /// </summary>
    public static IAsyncEnumerable<DataTable> CheckTypesAsync(
        IExecutionContext context, IDataSource destination, IAsyncEnumerable<DataTable> batches, AstNode statement) =>
        destination is IEngineLocalDataSource || destination.Writes.Types is not { Count: > 0 } answers
            ? batches : CheckTypesAsync(context, destination, answers, batches, statement);

    private static async IAsyncEnumerable<DataTable> CheckTypesAsync(
        IExecutionContext context, IDataSource destination, IReadOnlyDictionary<string, TypeAnswer> answers, IAsyncEnumerable<DataTable> batches,
        AstNode statement, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var first = true;
        await foreach (var batch in batches.WithCancellation(cancellationToken))
        {
            for (var i = 0; first && i < batch.Schema.ColumnCount; i++)
            {
                if (batch.Schema.TypeAt(i) is not { } type || !answers.TryGetValue(type.Type.Name, out var answer)) continue;
                var column = batch.ColumnNames[i];
                var instead = answer.Instead is { } other ? $" Use CAST({column} AS {other}) to choose another form." : "";
                if (answer.Fit == TypeFit.Refused)
                    throw new ExecutionException($"{destination.ConnectorType} [TYPE_NOT_STORABLE]: the column '{column}' has the type {type}, which can't be stored there without changing values. Nothing was changed.{instead}");
                if (answer.Fit == TypeFit.Checked && ShownFor(context, statement).Shown.Add("VALUES_CHECKED " + column))
                    context.Logger.Warning($"{destination.ConnectorType} [VALUES_CHECKED]: the column '{column}' has the type {type} and is stored as {answer.StoredAs}. A value that would change stops the statement.{instead}");
            }
            first = false;
            yield return batch;
        }
    }

    /// <summary>The notices that were already shown for a statement, and whether it ran before.</summary>
    private static (HashSet<string> Shown, bool Before) ShownFor(IExecutionContext context, AstNode statement)
    {
        if (context is not Evaluator evaluator) return ([], false);
        return evaluator.ShownWriteNotices.TryGetValue(statement, out var shown)
            ? (shown, true)
            : (evaluator.ShownWriteNotices[statement] = [], false);
    }

    /// <summary>
    /// Stops a statement that the connector declares it refuses (#260), before the statement reads or changes anything.
    /// </summary>
    public static void EnsureAllowed(IDataSource destination, WriteAction action)
    {
        if (ContractOf(destination).RefusalOf(destination.ConnectorType, action) is { } refusal) throw new ExecutionException(refusal);
    }

    /// <summary>The same for a target of <c>INTO</c> that is loaded only after other work, such as a remote statement, has run.</summary>
    public static async Task CheckIntoAsync(TableReference? into, IExecutionContext context)
    {
        if (into == null || !context.Connections.TryGetValue(into.ConnectionName ?? into.TableName, out var destination)) return;
        await CheckAsync(context, into.ConnectionName == null ? destination : destination.WithTable(into.TableName), WriteAction.Replace, into);
    }

    /// <summary>
    /// Checks the target of EXEC ... INTO and EXECUTE ... INTO. Afterwards is too late: the database has then run the
    /// statement, with all that it changes (#734).
    /// </summary>
    public static async Task CheckCaptureAsync(string statement, TableReference? into, IExecutionContext context)
    {
        if (into == null || into.TableName.StartsWith('@')) return;
        SqliteExecutionProfile.EnsureIntoAllowed(statement, into, context); // PD-9 (#188)
        await CheckIntoAsync(into, context);
        if (into.ConnectionName != null || !into.TableName.StartsWith('#') && !context.Connections.ContainsKey(into.TableName))
            throw new ExecutionException($"{statement} can't load its result into {into.FullyQualifiedName}. Nothing was sent. "
                + $"Load it INTO a temporary #table, then use INSERT INTO {into.FullyQualifiedName} SELECT ... from it.", null, into.Line, into.Column);
    }

    private static readonly WriteContract EngineStore = new(ReplaceMethod.EmptyThenFill, ChangeMethod.Rewrite);

    /// <summary>What the destination says about its writes (#343). The engine asks nothing else about a connector.</summary>
    public static WriteContract ContractOf(IDataSource destination)
    {
        if (destination is IEngineLocalDataSource) return EngineStore;
        var contract = destination.Writes;
        if (contract.Replace == ReplaceMethod.Undeclared || contract.Change == ChangeMethod.Undeclared)
            throw new ExecutionException($"[WRITES_UNDECLARED] The connector {destination.ConnectorType} does not declare how it replaces and changes data. Nothing was changed.");
        return contract;
    }

    public static bool RequiresSingleWrite(IDataSource destination) =>
        ContractOf(destination).Replace is ReplaceMethod.Transaction or ReplaceMethod.Staged;

    /// <summary>
    /// Whether a rewrite is checked against the rows that the statement read, so that it must remember them. A TRANSFORM of
    /// its own target rewrites the table even if the connector can change single rows.
    /// </summary>
    public static bool ChecksRewrites(IDataSource destination) =>
        ContractOf(destination).Change is var change && (change == ChangeMethod.CheckedRewrite || change == ChangeMethod.ByRow && destination is ICheckedReplacement);

    /// <summary>A list for the changes, if UPDATE, DELETE and MERGE change only the matching rows there (#342). Null if they rewrite the table.</summary>
    public static async Task<RowChangeList?> ByRowAsync(IExecutionContext context, IDataSource destination) =>
        ContractOf(destination).Change == ChangeMethod.ByRow && destination is IRowChanges table && await table.CanChangeByRowAsync(context.CancellationToken)
            ? new RowChangeList(context, table, await table.GetColumnsForChangeAsync(context.CancellationToken))
            : null;

    /// <summary>
    /// Writes the whole new result in one <c>append: false</c> call, for a destination that
    /// <see cref="RequiresSingleWrite"/>. For a transactional replacement the result is saved first, in a work table
    /// that spills to the encrypted store: a source that fails or is cancelled never reaches the destination, a query
    /// can read the table it replaces, and the table is locked only for the write.
    /// </summary>
    /// <param name="check">Given when the result was computed from the destination's own rows: accepts or refuses the rows it holds now.</param>
    public static async Task WriteWholeAsync(
        IExecutionContext context,
        IDataSource destination,
        IAsyncEnumerable<DataTable> batches,
        CancellationToken cancellationToken,
        CurrentRowsCheck? check = null)
    {
        EnsureAllowed(destination, WriteAction.Replace);
        if (check == null && ContractOf(destination).Replace != ReplaceMethod.Transaction)
        {
            await MutationGuard.WriteBatches(destination, batches, append: false, cancellationToken);
            return;
        }

        await using var saved = new InMemoryDataSource
        {
            ExecutionContext = context,
            MaxInMemoryBatches = context.MaxInMemoryBatches
        };
        await MutationGuard.WriteWorkTable(saved, batches, append: true, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (check != null)
        {
            await MutationGuard.ReplaceChecked((ICheckedReplacement)destination, saved.ReadBatches(context.EffectiveBatchSize), check, cancellationToken);
            return;
        }
        await MutationGuard.WriteBatches(
            destination, saved.ReadBatches(context.EffectiveBatchSize), append: false, cancellationToken);
    }

    /// <summary>
    /// Appends rows from a query that reads the destination. The whole result is saved first, so the query sees the rows
    /// from before the statement. A table stored by column is locked during the write, and the query would wait forever.
    /// </summary>
    public static async Task AppendFromItselfAsync(
        IExecutionContext context,
        IDataSource destination,
        IAsyncEnumerable<DataTable> batches,
        CancellationToken cancellationToken)
    {
        await using var saved = new InMemoryDataSource
        {
            ExecutionContext = context,
            MaxInMemoryBatches = context.MaxInMemoryBatches
        };
        await MutationGuard.WriteWorkTable(saved, batches, append: true, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await MutationGuard.WriteBatches(
            destination, saved.ReadBatches(context.EffectiveBatchSize), append: true, cancellationToken);
    }

    /// <summary>Whether <paramref name="destination"/> keeps its old contents until a replacement completes.</summary>
    public static bool IsStaged(IDataSource destination) =>
        ContractOf(destination).Replace == ReplaceMethod.Staged;

    /// <summary>Whether <paramref name="destination"/> is an engine-owned temporary table store (#259).</summary>
    public static bool IsTempTable(IDataSource destination) =>
        destination is InMemoryDataSource or AppendOnlyColumnDataSource;

    /// <summary>Creates an unregistered empty copy of a temp table preserving schema, constraints, and settings.</summary>
    public static IDataSource CreateEmptyCopy(IDataSource destination) => destination switch
    {
        InMemoryDataSource row => row.CreateEmptyCopy(),
        AppendOnlyColumnDataSource col => col.CreateEmptyCopy(),
        _ => throw new InvalidOperationException($"Cannot create an empty temp-table copy of {destination.GetType().Name}.")
    };

    /// <summary>
    /// Atomically publishes <paramref name="replacement"/> under <paramref name="destinationName"/>.
    /// Inside a transaction, registers the swap with <see cref="TransactionManager"/> so ROLLBACK restores the original.
    /// </summary>
    public static async Task SwapTempTableAsync(
        IExecutionContext context,
        string destinationName,
        IDataSource original,
        IDataSource replacement)
    {
        if (!context.Connections.TryGetValue(destinationName, out var current) || !ReferenceEquals(current, original))
        {
            await replacement.DisposeAsync();
            throw new ExecutionException($"Temporary table {destinationName} changed before its replacement completed.");
        }

        if (context.TranCount > 0)
        {
            if (context is not Evaluator evaluator)
            {
                await replacement.DisposeAsync();
                throw new ExecutionException(
                    $"Cannot transactionally replace temporary table {destinationName} in this execution context.");
            }
            evaluator.ReplaceDataSourceForTransaction(destinationName, original, replacement);
        }
        else
        {
            context.Connections[destinationName] = replacement;
            await original.DisposeAsync();
        }
    }

    /// <summary>Removes a temporary table that the current statement created before failing or cancelling.</summary>
    public static async Task RemoveCreatedTempTableAsync(IExecutionContext context, string destinationName, bool createdHere)
    {
        if (createdHere && context.Connections.Remove(destinationName, out var created))
            await created.DisposeAsync();
    }

    /// <summary>
    /// Empties <paramref name="destination"/> unless it replaces by staging. For routes whose result is fully built
    /// before the write and that then write it in one <c>append: false</c> call.
    /// </summary>
    public static Task PrepareAsync(IDataSource destination) =>
        RequiresSingleWrite(destination) ? Task.CompletedTask : MutationGuard.TruncateAsync(destination);

    /// <summary>
    /// Replaces <paramref name="destination"/> with <paramref name="batches"/>. Each batch must be a new table: the
    /// staged path may still hold one when the producer resumes.
    /// </summary>
    private static async Task ReplaceAsync(
        IExecutionContext context,
        IDataSource destination,
        IAsyncEnumerable<DataTable> batches,
        CancellationToken cancellationToken)
    {
        if (RequiresSingleWrite(destination))
        {
            await WriteWholeAsync(context, destination, batches, cancellationToken);
            return;
        }

        await MutationGuard.TruncateAsync(destination);
        await foreach (var batch in batches.WithCancellation(cancellationToken))
            await MutationGuard.WriteBatches(destination, One(batch), append: true, cancellationToken);
    }

    /// <summary>
    /// Replaces <paramref name="destination"/> with <paramref name="batches"/>, protecting existing engine-owned
    /// temporary tables (#259) by building into an unregistered empty copy and swapping on success.
    /// </summary>
    public static async Task ReplaceAsync(
        IExecutionContext context,
        string destinationName,
        IDataSource destination,
        bool createdHere,
        IAsyncEnumerable<DataTable> batches,
        CancellationToken cancellationToken, TableSchema? sourceAliases = null)
    {
        EnsureAllowed(destination, WriteAction.Replace);
        if (!IsTempTable(destination))
        {
            await ReplaceAsync(context, destination, batches, cancellationToken);
            return;
        }

        var copy = CreateEmptyCopy(destination);
        var swapped = false;
        try
        {
            if (copy is InMemoryDataSource memory) memory.SourceAliases = sourceAliases;
            await foreach (var batch in batches.WithCancellation(cancellationToken))
                await MutationGuard.WriteBatches(copy, One(batch), append: true, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            await SwapTempTableAsync(context, destinationName, destination, copy);
            swapped = true;
        }
        catch
        {
            if (!swapped)
                await copy.DisposeAsync();
            await RemoveCreatedTempTableAsync(context, destinationName, createdHere);
            throw;
        }
    }

    /// <summary>
    /// Replaces the named destination with a result that is already built, for <c>SHOW … INTO</c> and similar statements.
    /// A name that is not known yet becomes a temporary table.
    /// </summary>
    public static async Task StoreResultAsync(IExecutionContext context, string destinationName, DataTable result, AstNode? statement = null)
    {
        var createdHere = !context.Connections.ContainsKey(destinationName);
        if (createdHere) context.Connections[destinationName] = new InMemoryDataSource();
        var targetRef = new TableReference(destinationName);
        var destination = await context.ResolveDataSourceAsync(targetRef);
        await CheckAsync(context, destination, WriteAction.Replace, statement ?? targetRef);
        using var writeScope = WriteOutcomeTracker.BeginTargetWrite(context, targetRef, destination, statement);
        try
        {
            await StoreResultAsync(context, destinationName, destination, One(result), createdHere);
            WriteOutcomeTracker.Complete(writeScope, result.Rows.Count, destination, context);
        }
        catch (Exception ex)
        {
            writeScope.Fail(result.Rows.Count, ex.Message);
            throw;
        }
    }

    /// <summary>Replaces an already resolved destination with a result that is already built.</summary>
    public static Task StoreResultAsync(
        IExecutionContext context, string destinationName, IDataSource destination, IAsyncEnumerable<DataTable> result, bool createdHere = false) =>
        IsTempTable(destination)
            ? ReplaceAsync(context, destinationName, destination, createdHere, result, context.CancellationToken)
            : WriteWholeAsync(context, destination, result, context.CancellationToken);

    /// <summary>
    /// Writes back a table that UPDATE, DELETE or MERGE read as a whole and changed in memory (#260). A database first
    /// proves that its rows are still those in <paramref name="baseline"/>, or changes nothing. A temp table is
    /// built again next to the old one, so a row that breaks a constraint leaves the old rows in place (#373).
    /// </summary>
    public static async Task RewriteAsync(
        IExecutionContext context, string destinationName, IDataSource destination, TableReference table,
        RewriteBaseline baseline, IAsyncEnumerable<DataTable> batches)
    {
        var cancellationToken = context.CancellationToken;
        if (ChecksRewrites(destination))
        {
            await MutationGuard.ReplaceChecked((ICheckedReplacement)destination, batches, baseline.CheckFor(table.FullyQualifiedName), cancellationToken);
            return;
        }
        if (!IsTempTable(destination) || !context.Connections.TryGetValue(destinationName, out var current) || !ReferenceEquals(current, destination))
        {
            await MutationGuard.WriteBatches(destination, batches, append: false, cancellationToken);
            return;
        }

        var copy = CreateEmptyCopy(destination);
        try
        {
            if (copy is InMemoryDataSource rows)
            {
                rows.RefusesInvalidRows = true;
                rows.ReplaceOnConflict = false;
            }
            await MutationGuard.WriteBatches(copy, batches, append: true, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (copy is InMemoryDataSource written) written.RefusesInvalidRows = false;
        }
        catch
        {
            await copy.DisposeAsync();
            throw;
        }
        await SwapTempTableAsync(context, destinationName, destination, copy);
    }

    /// <summary>
    /// #234 C-5: under WHAT_IF a replacing statement stops after its checks, before the destination is emptied or
    /// written. A temp table the statement created only to resolve its destination is removed again, so the preview
    /// leaves the session as it found it. Returns whether the caller must stop.
    /// </summary>
    public static async Task<bool> StopForWhatIfAsync(IExecutionContext context, string destinationName, bool createdHere)
    {
        if (!context.IsWhatIf) return false;
        await RemoveCreatedTempTableAsync(context, destinationName, createdHere);
        return true;
    }

    private static async IAsyncEnumerable<DataTable> One(DataTable batch)
    {
        yield return batch;
        await Task.CompletedTask;
    }
}
