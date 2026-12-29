using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Parser;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>Why hosted admission refuses a script: a route it can reach is unsupported for DD execution.</summary>
public enum UnsupportedRoute
{
    /// <summary>Part of the script did not parse, so what it does is unknown.</summary>
    Unparsed,

    /// <summary>ETL-SQL text run by a local EXEC that is not a literal, or nests too deeply to classify.</summary>
    DynamicScript,

    /// <summary>
    /// RUN SCRIPT in a run that records its effects but has no manifest of bound scripts. A run-time
    /// refusal only: admission binds every literal include (<see cref="UnresolvedDependency"/> otherwise).
    /// </summary>
    IncludedScript,

    /// <summary>
    /// RUN SCRIPT whose target admission cannot bind: a path from a variable or expression, a target
    /// the host cannot resolve, or includes nested too deeply.
    /// </summary>
    UnresolvedDependency,

    /// <summary>
    /// EXECUTE of a procedure that no unconditional top-level CREATE or ALTER PROCEDURE before the call defines, or
    /// that the script drops: the procedure run may come from outside the script, and its body cannot be classified.
    /// </summary>
    UnresolvedProcedure,

    /// <summary>
    /// A connection named by an expression, a qualified connection that neither the script nor the catalog defines,
    /// or a declaration without a type.
    /// </summary>
    UnresolvedConnection,

    /// <summary>A connection of a connector type that is unsupported for DD execution (Kafka, the Orchestrator API).</summary>
    UnsupportedConnector,
}

/// <summary>A literal RUN SCRIPT target and the line of the top-level script it is on.</summary>
public readonly record struct IncludedTarget(string Target, int Line);

/// <summary>
/// The refusals of a classified script, the literal RUN SCRIPT targets admission must bind, and the procedures the
/// script defines or drops anywhere (an include that changes a procedure changes what the including script calls).
/// </summary>
public sealed record ScriptAnalysis(
    IReadOnlyList<RouteRefusal> Refusals,
    IReadOnlyList<IncludedTarget> Includes,
    IReadOnlySet<string> ProceduresDefined,
    IReadOnlySet<string> ProceduresDropped);

/// <summary>One reason to refuse: the route, the script line, and an identifier (a statement kind, connection alias or connector type), never data.</summary>
public readonly record struct RouteRefusal(UnsupportedRoute Route, int Line, string Subject);

/// <summary>
/// durable dispatch c3, the design contract: a static, fail-closed check of whether a script can reach a route that is unsupported
/// for DD execution. It walks every node of the parsed script, including nested blocks, procedure bodies defined in
/// the script and literal EXEC text. What it cannot classify counts as reaching an unsupported route.
/// </summary>
public static class EffectRouteClassifier
{
    /// <summary>
    /// Connector names and aliases unsupported for DD execution, from the effect-route inventory: KAFKA until
    /// idempotence is enabled, HTTP-ORCHESTRATOR until the API takes an idempotency key.
    /// </summary>
    public static readonly IReadOnlySet<string> UnsupportedConnectorTypes =
        new HashSet<string>(["KAFKA", "ORCHESTRATOR", "ORCH"], StringComparer.OrdinalIgnoreCase);

    private const int MaxDepth = 8;
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Properties = new();

    /// <summary>
    /// Whether an AST property names a connection the statement routes to: a name ending in <c>ConnectionName</c>,
    /// <c>At</c> (the remote routing of job and bundle statements, <c>TRIGGER JOB j AT conn</c>), or
    /// <c>OrchestratorAlias</c> (the Orchestrator a portal refresh job is created on). A sweep test
    /// requires every AST property that looks like a connection name to satisfy this or be listed as not one.
    /// </summary>
    internal static bool NamesConnection(string propertyName) =>
        propertyName is "At" or "OrchestratorAlias" || propertyName.EndsWith("ConnectionName", StringComparison.Ordinal);

    /// <summary>Parses <paramref name="scriptText"/> and classifies it.</summary>
    /// <param name="connectorTypeOf">The catalog connector type of a connection alias, or null when the catalog has no such connection.</param>
    public static IReadOnlyList<RouteRefusal> Classify(string scriptText, Func<string, string?> connectorTypeOf) =>
        Analyze(scriptText, connectorTypeOf).Refusals;

    /// <summary>
    /// Classifies <paramref name="scriptText"/> and lists the literal targets of its RUN SCRIPT statements, which
    /// admission must bind. Included scripts are not read here.
    /// </summary>
    public static ScriptAnalysis Analyze(string scriptText, Func<string, string?> connectorTypeOf)
    {
        ArgumentNullException.ThrowIfNull(scriptText);
        ArgumentNullException.ThrowIfNull(connectorTypeOf);
        var walk = new Walk();
        walk.Text(scriptText, default, depth: 0);
        return new(walk.Resolve(connectorTypeOf), walk.Includes, walk.Created, walk.Dropped);
    }

    /// <summary>A position in the top-level script; statements inside literal EXEC text take the EXEC's position.</summary>
    private readonly record struct Position(int Line, int Column) : IComparable<Position>
    {
        public int CompareTo(Position other) => Line != other.Line ? Line.CompareTo(other.Line) : Column.CompareTo(other.Column);
    }

    private sealed class Walk
    {
        private readonly List<RouteRefusal> _refusals = [];
        private readonly Dictionary<string, List<(string? Type, int Line)>> _declared = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<Position>> _definitions = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _dropped = new(StringComparer.OrdinalIgnoreCase);
        private bool _jumps;
        private readonly List<(string Name, int Line, bool Qualified)> _connections = [];
        private readonly List<(string Name, Position At)> _calls = [];
        private readonly List<IncludedTarget> _includes = [];

        private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<IncludedTarget> Includes => _includes;
        public IReadOnlySet<string> Created => _created;
        public IReadOnlySet<string> Dropped => _dropped;

        public void Text(string text, Position at, int depth)
        {
            Script script;
            try
            {
                script = new Parser.Parser(new Lexer(text).Tokenize(), text).Parse();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A lexer failure means nothing in the text was classified.
                _refusals.Add(new(UnsupportedRoute.Unparsed, at.Line, ex.GetType().Name));
                return;
            }

            foreach (var diagnostic in script.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                _refusals.Add(new(UnsupportedRoute.Unparsed, depth == 0 ? diagnostic.Line : at.Line, diagnostic.Code ?? "SYNTAX"));

            // Only an unconditional top-level definition is certain to have run before a later call. One inside
            // control flow, a procedure or EXEC text may not run, and the call then reaches a procedure from elsewhere.
            if (depth == 0)
            {
                foreach (var procedure in script.Statements.OfType<CreateProcedureStatement>())
                {
                    if (!_definitions.TryGetValue(procedure.ProcedureName, out var list)) _definitions[procedure.ProcedureName] = list = [];
                    list.Add(new(procedure.Line, procedure.Column));
                }
            }

            Visit(script, at, depth);
        }

        public IReadOnlyList<RouteRefusal> Resolve(Func<string, string?> connectorTypeOf)
        {
            foreach (var (name, line, qualified) in _connections)
            {
                // A script declaration does not hide the catalog: a declaration may sit in a branch that does not
                // run, and then the name reaches the catalog connection. Every type the name can have is checked.
                var catalogType = connectorTypeOf(name);
                var declared = _declared.GetValueOrDefault(name);
                if (catalogType is not null && UnsupportedConnectorTypes.Contains(catalogType))
                    _refusals.Add(new(UnsupportedRoute.UnsupportedConnector, line, catalogType));

                foreach (var (type, at) in declared ?? [])
                {
                    if (type is null) _refusals.Add(new(UnsupportedRoute.UnresolvedConnection, at, name));
                    else if (UnsupportedConnectorTypes.Contains(type)) _refusals.Add(new(UnsupportedRoute.UnsupportedConnector, line, type));
                }

                // A qualified name can only be a connection. A bare table name that neither the script nor the
                // catalog defines is a session or temporary table, which the engine holds locally.
                if (catalogType is null && declared is null && qualified)
                    _refusals.Add(new(UnsupportedRoute.UnresolvedConnection, line, name));
            }

            foreach (var (name, at) in _calls)
            {
                // A GOTO can jump over a definition, and a run resumed at a label skips everything before it, so
                // with any GOTO or label no definition is certain to have run.
                var defined = !_jumps
                              && !_dropped.Contains(name)
                              && _definitions.TryGetValue(name, out var positions)
                              && positions.Any(position => position.CompareTo(at) < 0);
                if (!defined) _refusals.Add(new(UnsupportedRoute.UnresolvedProcedure, at.Line, name));
            }

            return _refusals.Distinct().OrderBy(r => r.Line).ThenBy(r => r.Route).ToArray();
        }

        private void Visit(object? node, Position at, int depth)
        {
            switch (node)
            {
                case null or string:
                    return;
                case IEnumerable items:
                    foreach (var item in items) Visit(item, at, depth);
                    return;
            }

            var type = node.GetType();
            if (type.IsPrimitive || type.IsEnum) return;
            if (node is AstNode ast && ast.Line > 0 && depth == 0) at = new(ast.Line, ast.Column);
            var line = at.Line;

            if (node is SectionLabelStatement) _jumps = true;

            switch (node)
            {
                case RunScriptStatement { PathExpression: LiteralExpression { Value: string target } }:
                    _includes.Add(new(target, line));
                    break;
                case RunScriptStatement:
                    _refusals.Add(new(UnsupportedRoute.UnresolvedDependency, line, "RUN SCRIPT"));
                    break;
                case ExecStatement { ConnectionName: null } exec:
                    if (depth >= MaxDepth || exec.SqlExpression is not LiteralExpression { Value: string text })
                        _refusals.Add(new(UnsupportedRoute.DynamicScript, line, "EXEC"));
                    else
                        Text(text, at, depth + 1);
                    break;
                case ExecuteStatement call:
                    var dot = call.ProcedureName.IndexOf('.', StringComparison.Ordinal);
                    if (dot > 0) _connections.Add((call.ProcedureName[..dot], line, true));
                    else _calls.Add((call.ProcedureName, at));
                    break;
                case GotoStatement:
                    _jumps = true;
                    break;
                case DropProcedureStatement drop:
                    _dropped.Add(drop.ProcedureName);
                    break;
                case CreateProcedureStatement created:
                    _created.Add(created.ProcedureName);
                    break;
                case CreateConnectionStatement created:
                    Declare(created.ConnectionName, created.ConnectionType, line);
                    break;
                case AlterConnectionStatement altered when altered.ConnectionType is not null:
                    Declare(altered.ConnectionName, altered.ConnectionType, line);
                    break;
                case TableReference table:
                    if (table.ConnectionName is { Length: > 0 } qualifier) _connections.Add((qualifier, line, true));
                    else if (table.TableName is { Length: > 0 } name && name[0] is not ('#' or '@')) _connections.Add((name, line, false));
                    break;
            }

            foreach (var property in Properties.GetOrAdd(type, Readable))
            {
                var value = property.GetValue(node);
                if (value is null) continue;
                if (node is AstNode && NamesConnection(property.Name)
                    && node is not (TableReference or CreateConnectionStatement or AlterConnectionStatement))
                {
                    Connection(value, line);
                    continue;
                }

                Visit(value, at, depth);
            }
        }

        private void Declare(string name, string? type, int line)
        {
            if (!_declared.TryGetValue(name, out var list)) _declared[name] = list = [];
            list.Add((type, line));
            _connections.Add((name, line, true));
        }

        private void Connection(object value, int line)
        {
            switch (value)
            {
                case string { Length: > 0 } name:
                    _connections.Add((name, line, true));
                    break;
                case LiteralExpression { Value: string name }:
                    _connections.Add((name, line, true));
                    break;
                case IdentifierExpression identifier:
                    _connections.Add((identifier.Name, line, true));
                    break;
                case string:
                    break;
                default:
                    _refusals.Add(new(UnsupportedRoute.UnresolvedConnection, line, "expression"));
                    break;
            }
        }

        private static PropertyInfo[] Readable(Type type) =>
            type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(p => p.Name is not ("Line" or "Column" or "EndLine" or "EndColumn" or "EqualityContract"))
                .Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod is { IsPublic: true })
                .ToArray();
    }
}
