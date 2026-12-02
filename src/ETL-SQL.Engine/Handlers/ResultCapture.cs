using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// The one rule for what <c>INTO #t</c> loads from native SQL, shared by
/// <c>EXECUTE conn INTO #t BEGIN ... END</c>, <c>EXEC (...) AT conn INTO #t</c> and a remote
/// stored-procedure call: the last result-producing rowset wins.
/// </summary>
internal static class ResultCapture
{
    /// <summary>
    /// The rowset to load: the last one with columns, an empty one included. Statements without
    /// a rowset (INSERT, DDL) never replace it; some connectors still report them as a batch with
    /// no columns. When no statement returned columns, the last result is kept, as before.
    /// </summary>
    public static DataTable Select(IReadOnlyList<DataTable> resultSets, string target, Action<string> warn)
    {
        var withColumns = resultSets.Where(r => r.ColumnNames.Count > 0).ToList();
        // COMPAT_BREAK: 0.24.0 — INTO used to load the first rowset on SQLite, every statement's rows
        // on Oracle, and every rowset under the first one's columns for EXEC ... AT. It now loads only
        // the last rowset, and says so whenever earlier rowsets are left out.
        if (withColumns.Count > 1)
            warn($"INTO {target}: the SQL returned {withColumns.Count} rowsets; only the last is loaded. " +
                 "Run one result-producing statement per INTO to keep the others.");
        return withColumns.Count > 0 ? withColumns[^1] : resultSets[^1];
    }
}
