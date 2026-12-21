using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>One committed job-state entry of a dispatch snapshot.</summary>
public sealed record WorkerJobStateEntry(string Key, string? Value);

/// <summary>
/// A job's committed state as of dispatch and the revision it was read at (durable dispatch C1; the design contract
/// §10.2). The worker reads it as <c>GET_JOB_STATE</c> and as the snapshot step of the watermark order. The parent
/// records <see cref="BaseRevision"/> on the attempt row and compares a state commit against its own record, never
/// against this frame. Entries are in canonical order (ordinal by key, unique), so the frame and its digest are
/// deterministic.
/// </summary>
public sealed record WorkerJobState
{
    public const int MaximumEntries = 1000;
    public const long MaximumBytes = 1024 * 1024;
    public const int MaximumKeyLength = 256;

    private WorkerJobState(long baseRevision, IReadOnlyList<WorkerJobStateEntry> entries)
    {
        BaseRevision = baseRevision;
        Entries = entries;
    }

    public long BaseRevision { get; }

    public IReadOnlyList<WorkerJobStateEntry> Entries { get; }

    /// <summary>The canonical snapshot of <paramref name="entries"/>; throws when it exceeds a frame's bounds.</summary>
    public static WorkerJobState Create(long baseRevision, IEnumerable<WorkerJobStateEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var sorted = entries.OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
        if (Validate(baseRevision, sorted) is { } problem)
            throw new ArgumentException(problem, nameof(entries));
        return new WorkerJobState(baseRevision, sorted);
    }

    /// <summary>Reader-side construction: the entries must already be canonical.</summary>
    internal static WorkerJobState? FromCanonical(long baseRevision, List<WorkerJobStateEntry> entries) =>
        Validate(baseRevision, entries) is null ? new WorkerJobState(baseRevision, entries) : null;

    /// <summary>Null when valid; otherwise the reason.</summary>
    private static string? Validate(long baseRevision, IReadOnlyList<WorkerJobStateEntry> entries)
    {
        if (baseRevision < 0) return "The base revision is negative.";
        if (entries.Count > MaximumEntries) return $"More than {MaximumEntries} state entries.";
        long bytes = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var key = entries[i].Key;
            if (string.IsNullOrEmpty(key) || key.Length > MaximumKeyLength) return "A state key is empty or too long.";
            if (i > 0 && string.CompareOrdinal(entries[i - 1].Key, key) >= 0) return "State keys are not unique and ordered.";
            bytes += Encoding.UTF8.GetByteCount(key) + (entries[i].Value is { } value ? Encoding.UTF8.GetByteCount(value) : 0);
            if (bytes > MaximumBytes) return $"The state exceeds {MaximumBytes} bytes.";
        }
        return null;
    }
}

/// <summary>
/// A run's changes to its job's state, reported in the result frame (durable dispatch C3; the design contract): keys set to a value
/// and keys removed. The parent commits it against the base revision it recorded at dispatch, never against
/// <see cref="BaseRevision"/>, which is only checked for consistency. Canonical: each list ordinal and unique, no key in
/// both, and the snapshot's bounds over both lists together.
/// </summary>
public sealed record WorkerJobStateDelta
{
    private WorkerJobStateDelta(long baseRevision, IReadOnlyList<WorkerJobStateEntry> set, IReadOnlyList<string> remove)
    {
        BaseRevision = baseRevision;
        Set = set;
        Remove = remove;
    }

    public long BaseRevision { get; }

    /// <summary>Keys set to a value (never null).</summary>
    public IReadOnlyList<WorkerJobStateEntry> Set { get; }

    /// <summary>Keys removed: their state becomes null, as a delete through the API makes it.</summary>
    public IReadOnlyList<string> Remove { get; }

    public bool IsEmpty => Set.Count == 0 && Remove.Count == 0;

    /// <summary>The canonical delta of <paramref name="changes"/>, or null when it exceeds a result's bounds.</summary>
    public static WorkerJobStateDelta? TryCreate(long baseRevision, IEnumerable<KeyValuePair<string, string?>> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var last = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var change in changes)
            last[change.Key] = change.Value;
        var set = last.Where(c => c.Value is not null).Select(c => new WorkerJobStateEntry(c.Key, c.Value))
            .OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
        var remove = last.Where(c => c.Value is null).Select(c => c.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        return FromCanonical(baseRevision, set, remove);
    }

    /// <summary>Reader-side construction: the lists must already be canonical.</summary>
    internal static WorkerJobStateDelta? FromCanonical(long baseRevision, List<WorkerJobStateEntry> set, List<string> remove) =>
        Validate(baseRevision, set, remove) is null ? new WorkerJobStateDelta(baseRevision, set, remove) : null;

    /// <summary>The UTF-8 size of the delta's keys and values, as bounded.</summary>
    internal static long Size(IEnumerable<WorkerJobStateEntry> set, IEnumerable<string> remove) =>
        set.Sum(e => (long)Encoding.UTF8.GetByteCount(e.Key) + (e.Value is null ? 0 : Encoding.UTF8.GetByteCount(e.Value)))
        + remove.Sum(k => (long)Encoding.UTF8.GetByteCount(k));

    private static string? Validate(long baseRevision, List<WorkerJobStateEntry> set, List<string> remove)
    {
        if (baseRevision < 0) return "negative base revision";
        if (set.Count + remove.Count > WorkerJobState.MaximumEntries) return "too many keys";
        if (Size(set, remove) > WorkerJobState.MaximumBytes) return "too many bytes";
        for (var i = 0; i < set.Count; i++)
        {
            if (!IsKey(set[i].Key) || set[i].Value is null) return "invalid set entry";
            if (i > 0 && string.CompareOrdinal(set[i - 1].Key, set[i].Key) >= 0) return "set not canonical";
        }
        for (var i = 0; i < remove.Count; i++)
        {
            if (!IsKey(remove[i])) return "invalid removed key";
            if (i > 0 && string.CompareOrdinal(remove[i - 1], remove[i]) >= 0) return "remove not canonical";
        }
        var removed = new HashSet<string>(remove, StringComparer.Ordinal);
        return set.Any(e => removed.Contains(e.Key)) ? "a key is both set and removed" : null;
    }

    private static bool IsKey(string? key) => key is { Length: > 0 and <= WorkerJobState.MaximumKeyLength };
}

/// <summary>
/// The job identity carried in an assignment: the store's job id, verbatim. A store mints 32 lower-case hex digits, but
/// an id is opaque text, so the frame accepts any 1–64 ASCII letters, digits, '-' or '_' and never normalizes it.
/// </summary>
public static class WorkerJobIds
{
    public const int MaximumLength = 64;

    public static bool IsValid(string? value) =>
        value is { Length: > 0 and <= MaximumLength } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
