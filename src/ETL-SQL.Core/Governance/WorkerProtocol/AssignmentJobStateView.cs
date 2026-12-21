using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>
/// The worker's job state: the assignment's snapshot plus the run's changes. Nothing here reaches a
/// store; the changes leave the worker only as the result's delta.
/// </summary>
public sealed class AssignmentJobStateView : IAssignedJobState
{
    private readonly Dictionary<string, string?> _snapshot;
    private readonly Dictionary<string, string?> _changes = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private readonly object _gate = new();

    public AssignmentJobStateView(WorkerJobState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        BaseRevision = state.BaseRevision;
        _snapshot = state.Entries.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
    }

    public long BaseRevision { get; }

    public bool TryGet(string key, out string? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (_changes.TryGetValue(key, out value)) return true;
        }
        return _snapshot.TryGetValue(key, out value);
    }

    public void Record(string key, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        lock (_gate)
        {
            if (!_changes.ContainsKey(key)) _order.Add(key);
            _changes[key] = value;
        }
    }

    public IReadOnlyList<KeyValuePair<string, string?>> Changes
    {
        get
        {
            lock (_gate)
            {
                return _order.Select(k => new KeyValuePair<string, string?>(k, _changes[k])).ToList();
            }
        }
    }
}
