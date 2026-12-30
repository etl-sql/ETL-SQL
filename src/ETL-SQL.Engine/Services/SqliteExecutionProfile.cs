using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Planning;
using ETL_SQL.Core.Quality;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// GitHub #188, contract amendment 11: the minimal SQLite execution profile.
///
/// <para>ETL-SQL never runs SQL it compiled from a query, a mutation or an insert on SQLite. SQLite
/// serves the connector's own operations: reading one table (<c>SELECT *</c>), writing rows
/// (one parameterized <c>INSERT</c> per row), schema introspection, connections and transactions.
/// Every query is evaluated by the engine. Explicit <c>EXECUTE</c> still runs SQLite's own SQL with
/// SQLite's semantics.</para>
///
/// <para>A route whose contract the profile cannot keep is refused before any effect, WHAT_IF
/// included:</para>
/// <list type="bullet">
/// <item>UPDATE and DELETE (there is no native form, and the engine's route would rewrite the whole
/// table);</item>
/// <item>a table named with a schema or database part;</item>
/// <item>INSERT OR REPLACE into a SQLite table;</item>
/// <item>a write of a persistent destination from a query that reads SQLite, except an
/// INSERT … SELECT into a SQLite table outside a transaction, whose rows the connector writes in one
/// transaction of its own and rolls back on any failure;</item>
/// <item>a TRANSFORM into a persistent SQLite table, or into any persistent destination from a source
/// that reads SQLite (amendment 11A);</item>
/// <item>a FOREACH whose body may change what it iterates, over a query that reads SQLite.</item>
/// </list>
/// </summary>
public static class SqliteExecutionProfile
{
    public const string DiagnosticPrefix = "ETLSQL-SQLITE-PROFILE-";

    // COMPAT_BREAK: 0.24 — queries, UPDATE and DELETE used to be compiled to SQLite SQL.
    /// <summary>True when <paramref name="source"/> is a SQLite connection (the minimal profile applies).</summary>
    public static bool Applies(IDataSource? source) =>
        source is IPushdownSemanticsCapability { PreservesExactDecimal: false };

    /// <summary>True when <paramref name="connectionName"/> names a SQLite connection of this session.</summary>
    public static bool Applies(string? connectionName, IExecutionContext context) =>
        connectionName != null && (context.Connections.TryGetValue(connectionName, out var source)
            || context is Evaluator { IsWhatIf: true } ev && ev.PreviewConnections.TryGetValue(connectionName, out source))
            && Applies(source);

    /// <summary>
    /// True for a destination that lives only in this session (a temporary table or dataset). Any other
    /// destination is persistent: a database table, a file, a remote store.
    /// </summary>
    public static bool IsSessionLocal(IDataSource destination) =>
        destination is InMemoryDataSource or AppendOnlyColumnDataSource;

    // ---- Refusals ---------------------------------------------------------------------------------

    /// <summary>UPDATE and DELETE on a SQLite connection. Call before the target is resolved.</summary>
    public static void RefuseMutation(Statement mutation, string connectionName, IExecutionContext context)
    {
        var kind = mutation is UpdateStatement ? "UPDATE" : "DELETE";
        Refuse(context, kind.ToLowerInvariant(), connectionName, "Mutation",
            $"{kind} on connection '{connectionName}' was not run ({DiagnosticPrefix}Mutation): ETL-SQL does not run "
            + "UPDATE or DELETE on SQLite. No data was changed. Run the statement with SQLite's own semantics "
            + $"inside EXECUTE {connectionName} BEGIN ... END, or with EXEC ('...') AT {connectionName}.");
    }

    /// <summary>
    /// A SQLite table is named by one identifier after the connection. A schema or database part is
    /// refused: the connector reads and writes one table name, and would otherwise be handed a
    /// different object.
    /// </summary>
    public static void EnsurePlainTableName(TableReference table, IExecutionContext context)
    {
        if (table.SchemaName == null && table.DatabaseName == null) return;
        var connectionName = table.ConnectionName ?? string.Empty;
        Refuse(context, "table", connectionName, "QualifiedName",
            $"A table on connection '{connectionName}' was given with a schema or database part "
            + $"({DiagnosticPrefix}QualifiedName). ETL-SQL refers to a SQLite table by one identifier after the "
            + $"connection, as {connectionName}.orders or {connectionName}.[order lines]. Nothing was read or written. "
            + $"To reach a table in an attached database, use EXEC ('...') AT {connectionName}.");
    }

    /// <summary>
    /// The checks an INSERT makes before its destination is written, WHAT_IF included:
    /// INSERT OR REPLACE into SQLite, and a persistent destination written from a query that reads SQLite.
    /// </summary>
    public static void EnsureInsertAllowed(InsertStatement insert, IDataSource destination, IExecutionContext context)
    {
        var connectionName = insert.TargetTable.ConnectionName ?? insert.TargetTable.TableName;
        if (insert.IsReplace && Applies(destination))
            Refuse(context, "insert", connectionName, "Replace",
                $"INSERT OR REPLACE into connection '{connectionName}' was not run ({DiagnosticPrefix}Replace): "
                + "ETL-SQL does not replace rows in a SQLite table. Nothing was written. Use INSERT for new rows, or run "
                + $"SQLite's own INSERT OR REPLACE inside EXECUTE {connectionName} BEGIN ... END.");

        if (IsSessionLocal(destination)) return;
        var scan = Scan(insert.SelectQuery, insert.Values, context);
        if (!scan.ReadsSqlite) return;

        // The one persistent route kept: rows from a query that reads SQLite, appended to a SQLite table
        // by the connector in a transaction it owns (none is active), with nothing else written.
        var reason = !Applies(destination) ? "its destination is not a SQLite table"
            : context.TranCount > 0 ? "a transaction is active, and a failure part way would leave rows in it"
            : insert.Output != null ? "it has an OUTPUT clause"
            : scan.HasDataQualityRules ? "its query applies data-quality rules, which write outside the destination"
            : null;
        if (reason == null) return;
        Refuse(context, "insert", connectionName, "PersistentDestination",
            $"INSERT into connection '{connectionName}' was not run ({DiagnosticPrefix}PersistentDestination): its "
            + $"query reads SQLite and {reason}. Nothing was written. Select into a temporary #table first, then "
            + "write the destination from it.");
    }

    /// <summary>
    /// SELECT INTO empties its destination before the query runs. Refused before the destination is
    /// touched, WHAT_IF included: a SELECT INTO a SQLite table, whatever the query reads (a temporary
    /// table included; there is no supported replacement of a SQLite table), and a SELECT INTO any other
    /// persistent destination from a query that reads SQLite.
    /// </summary>
    public static void EnsureSelectIntoAllowed(Statement query, TableReference intoTable, IDataSource destination, IExecutionContext context)
    {
        if (IsSessionLocal(destination)) return;
        var connectionName = intoTable.ConnectionName ?? intoTable.TableName;
        // Amendment 11A, D-3: the destination rule is stated on its own, not left to the query scan
        // (which also meets the INTO table), so the explanation names the restriction that applies.
        if (Applies(destination))
            Refuse(context, "select-into", connectionName, "PersistentDestination",
                $"SELECT INTO connection '{connectionName}' was not run ({DiagnosticPrefix}PersistentDestination): SELECT INTO "
                + "would empty the SQLite table before the query runs, and ETL-SQL does not replace the rows of a SQLite table, "
                + "whatever the query reads. Nothing was changed. INSERT appends rows; run SQLite's own statements inside "
                + $"EXECUTE {connectionName} BEGIN ... END to replace them.");
        if (!Scan(query, null, context).ReadsSqlite) return;
        Refuse(context, "select-into", connectionName, "PersistentDestination",
            $"SELECT INTO connection '{connectionName}' was not run ({DiagnosticPrefix}PersistentDestination): its query "
            + "reads SQLite, and SELECT INTO empties a persistent destination before the query runs. Nothing was changed. "
            + "Select into a temporary #table first, then write the destination from it.");
    }

    /// <summary>
    /// Amendment 11A. TRANSFORM empties a database destination when its output opens, before the
    /// algorithm has produced a row, then writes it a batch at a time. On SQLite the emptying is a
    /// <c>DELETE</c> of its own (firing the table's delete triggers and foreign-key actions) and each batch
    /// is a transaction of its own, so a late failure or a cancellation leaves the table empty or part
    /// written. Refused before anything is read or written, WHAT_IF included: a TRANSFORM into a
    /// persistent SQLite table, and, as for SELECT INTO, a TRANSFORM into any persistent destination
    /// from a source that reads SQLite. Sessions without SQLite are not touched.
    /// </summary>
    public static async Task EnsureTransformAllowedAsync(TransformStatement transform, IExecutionContext context)
    {
        var target = transform.TargetTable;
        if (target.TableName.StartsWith('#')) return;

        var targetIsSqlite = Applies(target.ConnectionName ?? target.TableName, context);
        var sourceReadsSqlite = Scan(transform.SourceTable ?? target, transform.Options, context).ReadsSqlite;
        if (!targetIsSqlite && !sourceReadsSqlite) return;

        var destination = await DestinationReplacement.ResolveTargetAsync(context, target);
        if (destination == null || IsSessionLocal(destination)) return;

        var connectionName = target.ConnectionName ?? target.TableName;
        if (Applies(destination))
            Refuse(context, "transform", connectionName, "PersistentDestination",
                $"TRANSFORM into '{connectionName}' was not run ({DiagnosticPrefix}PersistentDestination): TRANSFORM would "
                + "empty the SQLite table before it writes the result, a batch at a time, and ETL-SQL does not replace the "
                + "rows of a SQLite table. Nothing was changed. TRANSFORM into a temporary #table; INSERT from it appends rows.");
        if (!sourceReadsSqlite) return;
        Refuse(context, "transform", connectionName, "PersistentDestination",
            $"TRANSFORM into '{connectionName}' was not run ({DiagnosticPrefix}PersistentDestination): its source reads "
            + "SQLite, and TRANSFORM empties a persistent destination before it writes the result. Nothing was changed. "
            + "TRANSFORM into a temporary #table first, then write the destination from it.");
    }

    /// <summary>
    /// PD-9 (#188, PO decision on SQLite destination safety). GENERATE, GENERATE CALENDAR and COMPARE DATASETS
    /// empty their destination with a <c>DELETE</c> of its own, then write it a batch at a time, so a failure or
    /// cancellation part way leaves a SQLite table empty or part written, and the <c>DELETE</c> fires its delete
    /// triggers and foreign-key actions. A persistent SQLite destination is refused, WHAT_IF included, after the
    /// destination is resolved and before it is touched. Expressions the statement evaluated earlier (a row
    /// count, dates, the compared datasets) are reads; this protects the destination, not anything those reads do.
    /// </summary>
    public static void EnsureNotReplaced(string statement, TableReference target, IDataSource? destination, IExecutionContext context)
    {
        if (destination == null || IsSessionLocal(destination) || !Applies(destination)) return;
        var connectionName = target.ConnectionName ?? target.TableName;
        Refuse(context, statement.ToLowerInvariant().Replace(' ', '-'), connectionName, "PersistentDestination",
            $"{statement} into '{connectionName}' was not run ({DiagnosticPrefix}PersistentDestination): {statement} "
            + "empties its destination before it writes the result, and ETL-SQL does not replace the rows of a SQLite "
            + $"table. Nothing was changed. Write into a temporary #table; INSERT from it appends rows.");
    }

    /// <summary>
    /// PD-9. EXEC ... INTO, EXECUTE ... INTO and a remote block's INTO load the captured rowset by emptying the
    /// destination with a <c>DELETE</c> of its own and then writing it. The destination is found the way the
    /// loaders find it (by its name among the session's connections), so the refusal names exactly the
    /// destination they would write. Called before the native statement is sent: refusing afterwards would
    /// leave the statement's own effects in place with no rowset loaded. WHAT_IF included.
    /// </summary>
    public static void EnsureIntoAllowed(string statement, TableReference? into, IExecutionContext context)
    {
        if (into == null || into.TableName.StartsWith('#') || into.TableName.StartsWith('@')) return;
        if (!context.Connections.TryGetValue(into.ConnectionName ?? into.TableName, out var destination)) return;
        if (IsSessionLocal(destination) || !Applies(destination)) return;
        Refuse(context, statement.ToLowerInvariant().Replace(' ', '-'), into.ConnectionName ?? into.TableName, "PersistentDestination",
            $"{statement} INTO '{into.FullyQualifiedName}' was not run ({DiagnosticPrefix}PersistentDestination): INTO empties its "
            + "destination before it loads the rowset, and ETL-SQL does not replace the rows of a SQLite table. Nothing was "
            + "sent or changed. Load the rowset INTO a temporary #table; INSERT from it appends rows.");
    }

    /// <summary>
    /// A FOREACH whose body may change what it iterates (or calls something opaque) over a query that
    /// reads SQLite. The pages would be read natively between body runs, or the list held whole in
    /// memory; neither is kept. Refused before the body runs.
    /// </summary>
    public static void EnsureForeachAllowed(ForeachStatement loop, IExecutionContext context)
    {
        if (!Scan(loop.ListExpression, null, context).ReadsSqlite) return;
        Refuse(context, "foreach", string.Empty, "PagedIteration",
            $"FOREACH was not run ({DiagnosticPrefix}PagedIteration): it iterates a query that reads SQLite, and its body "
            + "may change the rows it iterates. Nothing was run. Select the rows into a temporary #table first and "
            + "iterate that.");
    }

    private static void Refuse(IExecutionContext context, string queryKind, string connectionName, string rule, string message)
    {
        context.Telemetry.RecordPlanDecision(new PlanDecision(
            QueryId: $"{queryKind}:{context.SessionId}",
            OperatorId: $"{queryKind}.sqlite-profile",
            CandidatePath: "SqlPushdown",
            Outcome: PlanDecisionOutcome.Rejected,
            ReasonCode: PlanDecisionReasonCodes.SemanticGuard,
            Message: "The minimal SQLite profile does not run this statement.",
            Attributes: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["connectionName"] = connectionName,
                ["fallbackDestination"] = "none",
                ["diagnosticCode"] = DiagnosticPrefix + rule,
            }));
        throw new ExecutionException(message);
    }

    // ---- Does a query read SQLite? ------------------------------------------------------------------

    internal readonly record struct QueryScan(bool ReadsSqlite, bool HasDataQualityRules);

    /// <summary>
    /// Walks every node of <paramref name="query"/> and <paramref name="values"/>: joins, subqueries,
    /// CTEs, set operations, table functions, and the queries of the views and the bodies of the
    /// functions they name. <c>EXEC ('...') AT conn</c> reads SQLite when conn is a SQLite connection.
    /// Fails closed: any other statement that runs something (a procedure, a loop, a remote block), or
    /// an EXEC whose connection is computed, counts as reading SQLite whenever the session has a SQLite
    /// connection.
    /// </summary>
    internal static QueryScan Scan(object? query, object? values, IExecutionContext context)
    {
        var walk = new Walk(context);
        walk.Visit(query);
        walk.Visit(values);
        return new QueryScan(walk.ReadsSqlite, walk.HasDataQualityRules);
    }

    /// <summary>
    /// Whether <paramref name="query"/> reads <paramref name="target"/>, also through a view or a function. True as well
    /// when it runs something that can't be looked into, or writes refused rows to SQLite while the statement writes there.
    /// </summary>
    internal static bool Reads(object query, TableReference target, IExecutionContext context)
    {
        var walk = new Walk(context, target);
        walk.Visit(query);
        return walk.ReadsTarget;
    }

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Properties = new();

    private sealed class Walk(IExecutionContext context, TableReference? target = null)
    {
        private readonly bool _anySqlite = context.Connections.Values.Any(Applies)
            || context is Evaluator { IsWhatIf: true } ev && ev.PreviewConnections.Values.Any(Applies);
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _routines = new(StringComparer.OrdinalIgnoreCase);

        public bool ReadsSqlite { get; private set; }
        public bool HasDataQualityRules { get; private set; }
        public bool ReadsTarget { get; private set; }

        public void Visit(object? value)
        {
            if (value is null or string || value.GetType().IsPrimitive || value is decimal or Enum) return;
            if (!_seen.Add(value)) return;

            switch (value)
            {
                case TableReference table:
                    VisitTable(table);
                    break;
                case FunctionCallExpression call
                    when context.TryGetFunction(call.FunctionName, out var function) && function != null
                         && _routines.Add("f:" + call.FunctionName):
                    Visit(function.Body);
                    break;
                case ExecutePushdownStatement exec:
                    // EXEC ('...') AT conn: native SQL on the connection it names.
                    ReadsSqlite |= exec.ConnectionName is IdentifierExpression { Name: var name } && !name.StartsWith('@')
                        ? Applies(name, context)
                        : _anySqlite;
                    break;
                case SelectColumn column when ColumnExpectProjection.HasRules(column):
                    HasDataQualityRules = true;
                    break;
                case Statement statement when !IsQueryShaped(statement):
                    ReadsTarget = true;
                    ReadsSqlite |= _anySqlite;
                    break;
            }

            switch (value)
            {
                // Its table is written, not read (#726).
                case FailureActionClause { Target: { } captured } clause:
                    // SQLite has one writer at a time: the refused rows can't be written while the INSERT writes.
                    ReadsTarget |= target != null && Applies(target.ConnectionName ?? target.TableName, context)
                        && Applies(clause.TargetTable?.ConnectionName ?? captured, context);
                    break;
                case AstNode node:
                    foreach (var property in Properties.GetOrAdd(node.GetType(), Readable))
                        Visit(property.GetValue(node));
                    break;
                case IDictionary dictionary:
                    foreach (DictionaryEntry entry in dictionary) Visit(entry.Value);
                    break;
                case IEnumerable items:
                    foreach (var item in items) Visit(item);
                    break;
                case ITuple tuple:
                    for (var i = 0; i < tuple.Length; i++) Visit(tuple[i]);
                    break;
                // A part of the syntax tree that is not a node, such as the columns of JSON_TABLE, can hold a query too.
                case var part when part.GetType().Namespace == typeof(AstNode).Namespace:
                    foreach (var property in Properties.GetOrAdd(part.GetType(), Readable))
                        Visit(property.GetValue(part));
                    break;
            }
        }

        private void VisitTable(TableReference table)
        {
            if (table.ConnectionName == null && context.TryGetView(table.TableName, out var view) && view != null
                && _routines.Add("v:" + table.TableName))
                Visit(view.Query);
            // A table function names its connection first, or in the schema position (db.fn(...)).
            var connection = table.ConnectionName
                ?? (table.FunctionCall != null ? table.SchemaName : null)
                ?? table.TableName;
            if (Applies(connection, context)) ReadsSqlite = true;
            // The schema may be left out in one of the two names, so it is not compared.
            if (target != null && LastPart(table.TableName).Equals(LastPart(target.TableName), StringComparison.OrdinalIgnoreCase)
                && string.Equals(table.ConnectionName, target.ConnectionName, StringComparison.OrdinalIgnoreCase))
                ReadsTarget = true;
        }

        private static string LastPart(string name) => name[(name.LastIndexOf('.') + 1)..];

        // Statements that only compute a value or a result set; anything else runs something.
        private static bool IsQueryShaped(Statement statement) => statement is SelectStatement or SetOperationStatement
            or InsertStatement or CreateViewStatement or CreateFunctionStatement or BlockStatement or ReturnStatement
            or DeclareStatement or SetVariableStatement or IfStatement or PrintStatement or NoOpStatement;

        private static PropertyInfo[] Readable(Type type) => type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && p.DeclaringType != typeof(AstNode))
            .ToArray();
    }
}
