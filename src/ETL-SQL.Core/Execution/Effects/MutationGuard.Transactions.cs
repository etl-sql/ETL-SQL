using System;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>
/// Transaction association (the design contract and D-2). A send through a transactional source
/// is begun with the provider's open transaction, so the register can clear it when that transaction
/// is confirmed rolled back, and make it uncertain when the commit fails. The engine's transaction
/// manager reports enlistment, commit and rollback through these methods.
/// </summary>
public static partial class MutationGuard
{
    /// <summary>The provider transaction a send through <paramref name="source"/> takes part in, if any.</summary>
    public static object? TransactionOf(object source) => (source as ITransactionalDataSource)?.ActiveTransaction;

    /// <summary>
    /// Records that <paramref name="source"/> joined a transaction. Call after its transaction began.
    /// The connection is named by its type, never its alias or connection string.
    /// </summary>
    public static void Enlisted(ITransactionalDataSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (s_register.Value is { } register && source.ActiveTransaction is { } transaction)
            register.Enlist(TargetOf(source), transaction);
    }

    /// <summary>Commits <paramref name="source"/>; a failed commit makes its transaction's sends uncertain.</summary>
    public static async Task CommitAsync(ITransactionalDataSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var transaction = source.ActiveTransaction;
        try
        {
            await source.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (transaction is not null)
                s_register.Value?.ReportCommitUncertain(transaction);
            throw;
        }
    }

    /// <summary>
    /// Rolls back <paramref name="source"/>. Only a rollback that returned while the provider had an open
    /// transaction confirms that the transaction's sends were undone; a provider with none open clears
    /// nothing, and a rollback that fails makes the transaction's sends uncertain.
    /// </summary>
    public static async Task RollbackAsync(ITransactionalDataSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var transaction = source.ActiveTransaction;
        try
        {
            await source.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (transaction is not null)
                s_register.Value?.ReportCommitUncertain(transaction);
            throw;
        }
        if (transaction is not null)
            s_register.Value?.ReportRollback(transaction, rolledBackActiveTransaction: true);
    }
}
