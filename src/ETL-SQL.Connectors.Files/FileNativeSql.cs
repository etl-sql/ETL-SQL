using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Connectors.Files;

/// <summary>The one native SQL statement that a file connection has: the read of the whole file.</summary>
internal static class FileNativeSql
{
    /// <summary>
    /// Refuses every text but <paramref name="read"/>. A file cannot filter, so text after it, or a value for it,
    /// would have no effect on the rows.
    /// </summary>
    public static void EnsureWholeRead(string sql, IEnumerable<object?>? parameters, string type, string read = "SELECT * FROM FILE")
    {
        // COMPAT_BREAK: 0.24.0 — the statement was left out without a message (#398), and so was text after the read (#499).
        if (!sql.Trim().TrimEnd(';').TrimEnd().Equals(read, StringComparison.OrdinalIgnoreCase) || parameters?.Any() == true)
            throw new ExecutionException($"This {type} connection cannot run SQL statements of its own. "
                + "Read it with a query such as SELECT * FROM f WHERE id = 1, and write rows to it with SELECT ... INTO or INSERT INTO.");
    }
}
