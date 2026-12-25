using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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

    /// <summary>
    /// Stops when a statement names a column twice, or one that the target does not have. A document store takes any
    /// column, and a database that runs the statement itself checks the names itself.
    /// </summary>
    // COMPAT_BREAK: 0.24 — the value was lost without an error (#445).
    public static async Task RequireColumnsAsync(
        IReadOnlyCollection<string>? names, IDataSource destination, string statement, AstNode at, IExecutionContext context)
    {
        if (names is not { Count: > 0 }) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var twice = names.FirstOrDefault(name => !seen.Add(name));
        if (twice != null)
            throw new ExecutionException($"Column '{twice}' is named more than once in {statement}.", null, at.Line, at.Column);

        if (destination is not IFileBackedDataSource && destination.Writes.KeepsQueryColumns) return;
        if (destination is IDatabaseSource { SupportsSqlPushdown: true } && !SqliteExecutionProfile.Applies(destination)) return;

        var known = (await destination.GetColumnsAsync(context.CancellationToken)).ToList();
        if (known.Count == 0) return;
        var unknown = names.FirstOrDefault(name => !known.Contains(name, StringComparer.OrdinalIgnoreCase));
        if (unknown != null)
            throw new ExecutionException(
                $"Unknown column '{unknown}' in {statement}. Known columns: {string.Join(", ", known)}.", null, at.Line, at.Column);
    }
}
