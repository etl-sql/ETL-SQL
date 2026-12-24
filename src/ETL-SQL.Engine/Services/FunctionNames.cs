using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Functions;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Refuses an unknown function before a statement reads or changes a row. Otherwise the error came only when a row
/// reached the call, so a query on an empty table succeeded (#391).
/// </summary>
internal static class FunctionNames
{
    private static readonly ConditionalWeakTable<Statement, FunctionCalls> s_calls = new();

    // The evaluator and MATCH_RECOGNIZE handle these themselves.
    private static readonly HashSet<string> s_builtIn = new(StringComparer.OrdinalIgnoreCase)
    {
        "CHAR_LENGTH", "CHARACTER_LENGTH", "OCTET_LENGTH", "SYSDATE", "GETDATE", "CURRENT_TIMESTAMP", "CURRENT_DATE", "CURRENT_TIME", "GROUPING", "PREV",
    };

    public static void RequireKnown(Statement statement, IExecutionContext context)
    {
        if (statement is not (SelectStatement or SetOperationStatement or InsertStatement or UpdateStatement or DeleteStatement or MergeStatement)) return;
        var found = s_calls.GetValue(statement, static node => new FunctionCalls(node));
        if (found.Calls.Count == 0) return;

        FunctionCallExpression? unknown = null;
        foreach (var call in found.Calls)
        {
            if (call.Window != null || IsBuiltIn(call, context) || context.TryGetFunction(call.FunctionName, out _)
                // A function used as a table, such as LINEAGE, is resolved when the table is opened, also without rows.
                || found.Tables.Any(table => ReferenceEquals(table.FunctionCall, call))) continue;
            unknown = call;
            break;
        }
        // The function may be the database's own. MATCH_RECOGNIZE has functions such as LAST.
        if (unknown == null || found.HasMatchRecognize || found.Tables.Any(table => UsesDatabase(table, context))) return;
        throw Unknown(unknown);
    }

    /// <summary>Whether the engine calls its own function for this name, also when the script has a function with that name.</summary>
    public static bool IsBuiltIn(FunctionCallExpression call, IExecutionContext context) =>
        s_builtIn.Contains(call.FunctionName) || context.FunctionRegistry.IsRegistered(call.FunctionName)
        || new AggregateEngine(context, context.Logger).IsAggregate(call);

    public static ExecutionException Unknown(FunctionCallExpression call) => new(
        $"Unknown function: {call.FunctionName}. If this is a database-specific function, check that the query is being pushed down to the remote source (e.g. by avoiding local-only operations like joins with CSV files).",
        null, call.Line, call.Column);

    private static bool UsesDatabase(TableReference table, IExecutionContext context) =>
        (table.ConnectionName ?? table.TableName) is { } name && context.Connections.TryGetValue(name, out var source)
            ? source is IDatabaseSource
            : table.ConnectionName != null;
}
