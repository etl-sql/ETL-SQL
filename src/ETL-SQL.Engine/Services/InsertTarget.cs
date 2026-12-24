using System;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>The table that <c>INSERT</c> and <c>BULK INSERT</c> add rows to.</summary>
internal static class InsertTarget
{
    /// <summary>
    /// Stops when nothing has created the temp table. A dry run gives a warning and uses a table that is gone when it
    /// ends, because it does not create the table of an earlier INTO, so the script may be correct.
    /// </summary>
    // COMPAT_BREAK: 0.24 — both used to create the table, so a misspelt name took the rows without a message (#397),
    // and BULK INSERT lost every value (#402).
    public static void RequireCreated(IExecutionContext context, TableReference table, string verb, AstNode at)
    {
        var name = table.TableName;
        if (table.ConnectionName != null || !(name.StartsWith('#') || name.StartsWith('&')) || context.Connections.ContainsKey(name)) return;

        if (!context.IsWhatIf)
            throw new ExecutionException(
                $"Unknown {verb} target '{name}'. Nothing has created it; check the spelling, or create it first with CREATE TABLE or SELECT ... INTO.",
                null, at.Line, at.Column);

        context.Log($"WHAT IF: nothing has created '{name}' (line {at.Line}). {verb} fails in a real run unless an earlier statement creates it.", ConsoleColor.Yellow);
        context.Connections[name] = new InMemoryDataSource();
        if (context is Evaluator evaluator) evaluator.PreviewTempTables.Add(name);
    }
}
