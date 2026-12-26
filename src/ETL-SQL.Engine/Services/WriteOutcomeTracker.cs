using System;
using ETL_SQL.Core;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Shared sink-boundary helper for recording per-target write outcomes (issue #166).
/// Never call at <c>yield</c> / <c>InterceptProgress</c>; always call immediately around the
/// actual sink write and complete only after the writer returns.
/// </summary>
internal static class WriteOutcomeTracker
{
    public static WriteOutcomeScope BeginTargetWrite(
        IExecutionContext context,
        TableReference targetTable,
        IDataSource destination,
        AstNode? statement = null,
        WriteMetricKind kind = WriteMetricKind.Written)
    {
        var identity = TargetIdentityResolver.ResolveWithDestination(targetTable, destination, context);
        var tx = TransactionTokenFor(context, destination);
        var position = statement is { Line: > 0 } ? new StatementPosition(statement.Line, statement.Column) : (StatementPosition?)null;
        var isStreaming = TargetIdentityResolver.IsStreamingSink(destination);
        return context.TargetWriteOutcomes.BeginWrite(identity, kind, tx, position, isStreaming);
    }

    public static void Complete(
        WriteOutcomeScope scope,
        long rows,
        IDataSource destination,
        IExecutionContext context,
        bool isConfirmed = true,
        string? unknownReason = null)
    {
        var tx = TransactionTokenFor(context, destination);
        scope.Complete(rows, isEnlistedInOpenTransaction: tx != null, isConfirmed, unknownReason);
    }

    public static void RecordCompleted(
        IExecutionContext context,
        TableReference targetTable,
        IDataSource destination,
        long rows,
        AstNode? statement = null,
        WriteMetricKind kind = WriteMetricKind.Written)
    {
        var identity = TargetIdentityResolver.ResolveWithDestination(targetTable, destination, context);
        var tx = TransactionTokenFor(context, destination);
        var position = statement is { Line: > 0 } ? new StatementPosition(statement.Line, statement.Column) : (StatementPosition?)null;
        context.TargetWriteOutcomes.RecordCompleted(identity, kind, rows, tx, isEnlistedInOpenTransaction: tx != null, position);
    }

    public static void RecordUnknown(
        IExecutionContext context,
        TableReference targetTable,
        IDataSource destination,
        long rows,
        string reason,
        AstNode? statement = null,
        WriteMetricKind kind = WriteMetricKind.Written)
    {
        var identity = TargetIdentityResolver.ResolveWithDestination(targetTable, destination, context);
        var position = statement is { Line: > 0 } ? new StatementPosition(statement.Line, statement.Column) : (StatementPosition?)null;
        var isStreaming = TargetIdentityResolver.IsStreamingSink(destination);
        context.TargetWriteOutcomes.RecordUnknown(identity, kind, rows, reason, position, isStreaming);
    }

    public static void RecordDryRun(
        IExecutionContext context,
        TableReference targetTable,
        long? wouldWriteRows,
        string? unsupportedReason = null,
        AstNode? statement = null,
        WriteMetricKind kind = WriteMetricKind.Written)
    {
        var identity = TargetIdentityResolver.Resolve(targetTable, context, out _);
        var position = statement is { Line: > 0 } ? new StatementPosition(statement.Line, statement.Column) : (StatementPosition?)null;
        context.TargetWriteOutcomes.RecordDryRun(identity, kind, wouldWriteRows, unsupportedReason, position);
    }

    internal static object? TransactionTokenFor(IExecutionContext context, IDataSource destination)
    {
        if (MutationGuard.TransactionOf(destination) is { } providerTx)
            return providerTx;
        if (DestinationReplacement.IsTempTable(destination)
            && context is Evaluator evaluator
            && evaluator.EffectiveInMemoryTransactionToken is { } inMemoryTx)
            return inMemoryTx;
        return null;
    }
}
