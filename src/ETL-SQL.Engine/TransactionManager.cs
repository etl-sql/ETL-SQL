using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;

namespace ETL_SQL.Engine;
/// <summary>
/// Manages nested transactions, variable snapshots, and data source enlistment for ACID-like behavior in scripts.
/// </summary>
public class TransactionManager
{
    private int _trancount = 0;
    private readonly Stack<TransactionSnapshot> _snapshots = new();

    public int TranCount => _trancount;

    /// <summary>Starts a new transaction by creating a snapshot of current variables and in-memory data.</summary>
    public Task BeginTransaction(IDictionary<string, object?> variables, IDictionary<string, IDataSource> connections) =>
        BeginTransaction(variables, connections, CancellationToken.None);

    public async Task BeginTransaction(
        IDictionary<string, object?> variables,
        IDictionary<string, IDataSource> connections,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // COMPAT_BREAK: 0.20.0 — nested BEGIN retains the root transaction and its enlistments.
        if (_trancount > 0)
        {
            _trancount++;
            return;
        }
        var snapshot = new TransactionSnapshot
        {
            Variables = new Dictionary<string, object?>(variables),
            DataSnapshots = new Dictionary<string, object?>()
        };

        try
        {
            foreach (var kvp in connections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (kvp.Value is InMemoryDataSource imds)
                {
                    snapshot.DataSnapshots[kvp.Key] = imds.Snapshot();
                    snapshot.SavedTables[kvp.Key] = imds;
                }
                else if (kvp.Value is AppendOnlyColumnDataSource columnar)
                {
                    await columnar.BeginTransactionAsync(cancellationToken);
                    MutationGuard.Enlisted(columnar);
                    snapshot.EnlistedDataSources.Add(columnar);
                }
            }
        }
        catch
        {
            foreach (var table in snapshot.SavedTables.Values) table.ReleaseSnapshot();
            for (var index = snapshot.EnlistedDataSources.Count - 1; index >= 0; index--)
                await MutationGuard.RollbackAsync(snapshot.EnlistedDataSources[index], cancellationToken);
            throw;
        }

        _snapshots.Push(snapshot);
        _trancount++;
        await Task.CompletedTask;
    }

    /// <summary>Enlists a data source into the root transaction if it supports transactions.</summary>
    public Task EnlistDataSource(IDataSource ds) =>
        EnlistDataSource(ds, CancellationToken.None);

    public async Task EnlistDataSource(IDataSource ds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_trancount == 0 || _snapshots.Count == 0) return;
        if (ds is ITransactionalDataSource tds)
        {
            var current = _snapshots.Peek();
            if (!current.EnlistedDataSources.Contains(tds))
            {
                await tds.BeginTransactionAsync(cancellationToken);
                MutationGuard.Enlisted(tds);
                current.EnlistedDataSources.Add(tds);
            }
        }
    }

    /// <summary>
    /// Replaces a transactionally snapshotted source while retaining the original for rollback.
    /// The replacement remains connected on commit and is discarded when the root transaction rolls back.
    /// </summary>
    public void ReplaceDataSource(
        string connectionName,
        IDataSource original,
        IDataSource replacement,
        IDictionary<string, IDataSource> connections)
    {
        if (_trancount == 0 || _snapshots.Count == 0)
            throw new InvalidOperationException("A data source replacement requires an active transaction.");
        if (!connections.TryGetValue(connectionName, out var current) || !ReferenceEquals(current, original))
            throw new InvalidOperationException($"Connection {connectionName} changed before its transactional replacement.");

        var root = _snapshots.Last();
        var existingIndex = root.DataSourceReplacements.FindIndex(item =>
            item.ConnectionName.Equals(connectionName, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
        {
            // Keep the transaction's original table for rollback and replace only the newer copy.
            var existing = root.DataSourceReplacements[existingIndex];
            root.DataSourceReplacements[existingIndex] = new DataSourceReplacement(connectionName, existing.Original, replacement);
            connections[connectionName] = replacement;
            if (!ReferenceEquals(existing.Replacement, existing.Original) && !ReferenceEquals(existing.Replacement, replacement))
                existing.Replacement.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return;
        }

        root.DataSourceReplacements.Add(new DataSourceReplacement(connectionName, original, replacement));
        connections[connectionName] = replacement;
    }

    // Record the absence of a newly captured table so rollback removes it. Subsequent
    // replacements keep this original state through ReplaceDataSource.
    internal void RegisterNewCapture(string name, IDataSource table)
    {
        _snapshots.Last().DataSourceReplacements.Add(new DataSourceReplacement(name, null, table));
    }

    /// <summary>Commits the current transaction level. If it's the root transaction, clears snapshots.</summary>
    public Task CommitTransaction() => CommitTransaction(CancellationToken.None);

    public async Task CommitTransaction(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // COMPAT_BREAK: 0.20.0 — inner COMMIT must remain rollbackable by the outer transaction.
        if (_trancount > 1)
        {
            _trancount--;
            return;
        }
        if (_trancount > 0)
        {
            var snapshot = _snapshots.Count > 0 ? _snapshots.Peek() : null;
            if (snapshot != null)
            {
                foreach (var tds in snapshot.EnlistedDataSources)
                {
                    await MutationGuard.CommitAsync(tds, cancellationToken);
                }
            }

            _trancount--;
            if (_trancount == 0)
            {
                if (snapshot != null)
                {
                    foreach (var replacement in snapshot.DataSourceReplacements)
                        if (replacement.Original != null) await replacement.Original.DisposeAsync();
                    foreach (var table in snapshot.SavedTables.Values) table.ReleaseSnapshot();
                }
                _snapshots.Clear();
            }
            else if (_snapshots.Count > 0) _snapshots.Pop();
        }
    }

    /// <summary>Rolls back the current transaction level (defaults to full rollback in this implementation).</summary>
    public Task RollbackTransaction(IDictionary<string, object?> variables, IDictionary<string, IDataSource> connections) =>
        RollbackTransaction(variables, connections, CancellationToken.None);

    public async Task RollbackTransaction(
        IDictionary<string, object?> variables,
        IDictionary<string, IDataSource> connections,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_trancount > 0)
        {
            // Full rollback by default (standard SQL)
            await RollbackAll(variables, connections, cancellationToken);
        }
    }

    /// <summary>Rolls back all nested transactions and restores variables and data to the initial state.</summary>
    public Task RollbackAll(IDictionary<string, object?> variables, IDictionary<string, IDataSource> connections) =>
        RollbackAll(variables, connections, CancellationToken.None);

    public async Task RollbackAll(
        IDictionary<string, object?> variables,
        IDictionary<string, IDataSource> connections,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // #257: once started, a rollback reaches every enlisted connection and restores the saved state,
        // whatever the token does and whichever connection fails; failures are reported together at the end.
        var failures = new List<Exception>();
        try
        {
            if (_snapshots.Count > 0)
            {
                // Rollback all external transactions in reverse order of snapshots
                var allSnapshots = _snapshots.ToList();
                foreach (var snapshot in allSnapshots)
                {
                    foreach (var tds in snapshot.EnlistedDataSources)
                    {
                        try
                        {
                            await MutationGuard.RollbackAsync(tds, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            failures.Add(new ExecutionException(
                                $"ROLLBACK failed on connection '{ConnectionName(tds, connections)}': {ex.Message}", ex));
                        }
                    }
                }

                // Revert to the VERY FIRST snapshot (the root)
                TransactionSnapshot? root = allSnapshots.LastOrDefault();

                if (root != null)
                {
                    // Restore variables
                    variables.Clear();
                    foreach (var kvp in root.Variables) variables[kvp.Key] = kvp.Value;

                    // Restore original tables before applying row-store snapshots to them.
                    foreach (var replacement in root.DataSourceReplacements)
                    {
                        if (replacement.Original == null) connections.Remove(replacement.ConnectionName);
                        else connections[replacement.ConnectionName] = replacement.Original;
                        try
                        {
                            await replacement.Replacement.DisposeAsync();
                        }
                        catch (Exception ex)
                        {
                            failures.Add(new ExecutionException(
                                $"ROLLBACK could not release connection '{replacement.ConnectionName}': {ex.Message}", ex));
                        }
                    }

                    // Restore in-memory data
                    foreach (var kvp in root.DataSnapshots)
                    {
                        var saved = root.SavedTables[kvp.Key];
                        try
                        {
                            if (connections.TryGetValue(kvp.Key, out var ds) && ds is InMemoryDataSource table)
                                await table.RestoreAsync(saved, kvp.Value, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            failures.Add(new ExecutionException($"ROLLBACK could not restore table '{kvp.Key}': {ex.Message}", ex));
                        }
                        saved.ReleaseSnapshot();
                    }
                }
            }
        }
        finally
        {
            _trancount = 0;
            _snapshots.Clear();
        }

        if (failures.Count == 1)
            throw failures[0];
        if (failures.Count > 1)
            throw new ExecutionException(
                string.Join(Environment.NewLine, failures.Select(f => f.Message)),
                new AggregateException(failures));
    }

    private static string ConnectionName(ITransactionalDataSource source, IDictionary<string, IDataSource> connections)
    {
        foreach (var kvp in connections)
        {
            if (ReferenceEquals(kvp.Value, source)) return kvp.Key;
        }
        return source.ConnectorType;
    }
}

/// <summary>Represents a snapshot of state at the start of a transaction.</summary>
public class TransactionSnapshot
{
    public Dictionary<string, object?> Variables { get; set; } = new();
    public Dictionary<string, object?> DataSnapshots { get; set; } = new();
    /// <summary>The tables whose rows are in <see cref="DataSnapshots"/>, under the same names.</summary>
    public Dictionary<string, InMemoryDataSource> SavedTables { get; } = [];
    public List<ITransactionalDataSource> EnlistedDataSources { get; set; } = new();
    public List<DataSourceReplacement> DataSourceReplacements { get; set; } = new();
}

public sealed record DataSourceReplacement(string ConnectionName, IDataSource? Original, IDataSource Replacement);
