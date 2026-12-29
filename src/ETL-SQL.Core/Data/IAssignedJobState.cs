using System.Collections.Generic;

namespace ETL_SQL.Core.Data;

/// <summary>
/// A hosted run's job state (the design contract): the parent's committed snapshot as of dispatch plus the
/// run's own changes. When the engine's services provide one, every job-state read and write of an assigned job goes
/// here and never to a store. <c>GET_JOB_STATE</c> and the watermark snapshot step read it; committed values written by
/// another writer during the run are not visible (the commit's revision check refuses such a run instead).
/// </summary>
public interface IAssignedJobState
{
    /// <summary>The revision the snapshot was read at.</summary>
    long BaseRevision { get; }

    /// <summary>The run's own value for <paramref name="key"/> if it changed one, otherwise the snapshot's.</summary>
    bool TryGet(string key, out string? value);

    /// <summary>Records the run's change to <paramref name="key"/>; a null value is a change to null.</summary>
    void Record(string key, string? value);

    /// <summary>The run's changes, in the order first recorded; the delta the parent commits (C3).</summary>
    IReadOnlyList<KeyValuePair<string, string?>> Changes { get; }
}
