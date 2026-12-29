using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Reads a script and every child it names with a literal path before the first statement runs, and works
/// out which variables hold a value that some script in the chain declares protected. A
/// caller's input is then protected from the first event, not from the moment the child declares it.
/// </summary>
/// <remarks>
/// A child chosen at run time is read by the same rules just before it starts; a public value bound to one
/// of its protected variables ends the run, because the caller may already have shown that value. Each file
/// read is pinned by content: a child that differs when it runs is refused.
/// </remarks>
public sealed partial class ProtectionPreflight
{
    /// <summary>The longest chain of scripts that is followed.</summary>
    public const int MaxDepth = 16;

    /// <summary>The most scripts that are read for one run.</summary>
    public const int MaxScripts = 256;

    private sealed record Call(string Child, IReadOnlyDictionary<string, Expression> Bindings);

    private sealed class Node(Script script, string digest)
    {
        public Script Script { get; } = script;
        public string Digest { get; set; } = digest;
        public List<Call> Calls { get; } = [];
        public Dictionary<string, DeclareStatement> Declared { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Target, Expression Value)> Assignments { get; } = [];
        public HashSet<string> OwnProtected { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Protected { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Node> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Statement> _staticCalls = new(ReferenceEqualityComparer.Instance);
    private readonly string _rootKey;

    private ProtectionPreflight(Script root, string rootKey)
    {
        Root = root;
        _rootKey = rootKey;
    }

    public Script Root { get; }

    /// <summary>False when a child could not be read, or the chain is over a bound: every run input is then masked.</summary>
    public bool IsComplete { get; private set; } = true;

    /// <summary>Reads <paramref name="script"/> and the children it names, and settles their classes.</summary>
    public static async Task<ProtectionPreflight> RunAsync(Script script, IExecutionContext context)
    {
        var preflight = new ProtectionPreflight(script, Key(context.CurrentScriptPath));
        await preflight.AddAsync(preflight._rootKey, script, ArtifactBinding.DigestOf(script.SourceText ?? string.Empty), context, depth: 0);
        preflight.Settle();
        return preflight;
    }

    /// <summary>True when the named variable of the script at <paramref name="scriptPath"/> holds a protected value.</summary>
    public bool IsProtected(string? scriptPath, string variable)
    {
        lock (_lock) return _nodes.TryGetValue(Key(scriptPath), out var node) && node.Protected.Contains(variable);
    }

    /// <summary>
    /// The script to run for a child, after checking what it is given. Throws <c>PREFLIGHT_PIN_MISMATCH</c> when
    /// a file that was read has changed, and <c>PROTECTION_CONFLICT</c> when a public value reaches a variable
    /// the child protects and the caller was not told before the run started.
    /// </summary>
    public async Task<Script> EnterAsync(Statement call, string childPath, string source, Func<Script> parse,
        IReadOnlyDictionary<string, (Expression Expression, object? Value)> bindings, IExecutionContext context)
    {
        var key = Key(childPath);
        var digest = ArtifactBinding.DigestOf(source);
        Node? node;
        bool isStatic;
        lock (_lock)
        {
            isStatic = _staticCalls.Contains(call);
            if (_nodes.TryGetValue(key, out node) && node.Digest.Length > 0 && node.Digest != digest)
                throw new PreflightPinMismatchException();
        }

        if (node is null)
        {
            await AddAsync(key, parse(), digest, context, depth: 1);
            Settle();
            lock (_lock) node = _nodes[key];
        }

        foreach (var name in node.Protected)
        {
            object? value;
            if (bindings.TryGetValue(name, out var binding))
            {
                // A literal given to a child that was read in time was never shown: the statement text masks it.
                if (isStatic && !Variables(binding.Expression).Any()) continue;
                value = binding.Value;
            }
            else if (node.Declared.TryGetValue(name, out var declared)
                // Its own variable takes a caller's value only when both are the same run input.
                ? declared.IsInput && context.VarContext.TryGetVariableMetadata(name, out var outer) && outer.IsInput
                // Not declared in the child, so the child reads its caller's variable.
                : context.VarContext.ContainsVariable(name))
                value = context.VarContext.GetVariable(name);
            else continue;

            if (value is not (null or DBNull or ProtectedValue)) throw new ProtectionConflictException(name);
        }
        return node.Script;
    }

    /// <summary>The engine sealed a pinned script's secrets on disk, so its text changed and its meaning did not.</summary>
    public void Resealed(string scriptPath, string before, string after)
    {
        lock (_lock)
            if (_nodes.TryGetValue(Key(scriptPath), out var node) && node.Digest == ArtifactBinding.DigestOf(before))
                node.Digest = ArtifactBinding.DigestOf(after);
    }

    /// <summary>
    /// The content of the root and of every child reached by a literal path, or null when some of it could
    /// not be read: a run without complete pins can't be resumed.
    /// </summary>
    public PreflightPins? GetPins(string sessionId)
    {
        lock (_lock)
        {
            if (!IsComplete || Root.SourceText is not { Length: > 0 }) return null;
            var children = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var pending = new Stack<Node>([_nodes[_rootKey]]);
            while (pending.TryPop(out var node))
                foreach (var call in node.Calls)
                    if (call.Child != _rootKey && children.TryAdd(call.Child, _nodes[call.Child].Digest))
                        pending.Push(_nodes[call.Child]);
            return new PreflightPins(sessionId, _nodes[_rootKey].Digest, children);
        }
    }

    private static string Key(string? path) => path?.Replace('\\', '/') ?? string.Empty;

    private async Task AddAsync(string key, Script script, string digest, IExecutionContext context, int depth)
    {
        var node = new Node(script, digest);
        lock (_lock) _nodes[key] = node;

        foreach (var statement in Flatten(script.Statements))
        {
            switch (statement)
            {
                case DeclareStatement declare:
                    node.Declared.TryAdd(declare.VariableName, declare);
                    if (declare.IsProtected) node.OwnProtected.Add(declare.VariableName);
                    else if (declare.InitialValue != null) node.Assignments.Add((declare.VariableName, declare.InitialValue));
                    break;
                case SetVariableStatement set:
                    node.Assignments.Add((set.VariableName, set.Value));
                    break;
                case RunScriptStatement { PathExpression: LiteralExpression { Value: string path } } run when !path.Contains("${"):
                    var withList = new Dictionary<string, Expression>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in run.Parameters) withList[p.Name] = p.Value;
                    await FollowAsync(node, run, path, withList, context, depth, isFile: false);
                    break;
                case ExecuteStatement execute when ScriptSource.IsScriptFile(execute.ProcedureName):
                    var arguments = new Dictionary<string, Expression>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in execute.Parameters)
                        if ((p.Name ?? (p.Expression as VariableExpression)?.Name) is { } name) arguments[name] = p.Expression;
                    await FollowAsync(node, execute, execute.ProcedureName, arguments, context, depth, isFile: true);
                    break;
            }
        }
        node.Protected.UnionWith(node.OwnProtected);
    }

    private async Task FollowAsync(Node caller, Statement call, string path, IReadOnlyDictionary<string, Expression> bindings,
        IExecutionContext context, int depth, bool isFile)
    {
        // Hosted runs refuse a child that is not bound to them, so there is nothing to read.
        var refused = MutationGuard.Current is not null && ArtifactBinding.Current is null;
        if (refused || depth >= MaxDepth || _nodes.Count >= MaxScripts)
        {
            IsComplete = false;
            return;
        }

        var callerPath = context.CurrentScriptPath;
        try
        {
            var source = isFile ? await ScriptSource.LoadFileAsync(context, path) : await ScriptSource.LoadAsync(context, path);
            var key = Key(source.Path);
            if (!_nodes.ContainsKey(key))
            {
                var script = source.Parse();
                if (script.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)) IsComplete = false;
                context.CurrentScriptPath = source.Path;
                await AddAsync(key, script, ArtifactBinding.DigestOf(source.Text), context, depth + 1);
            }
            caller.Calls.Add(new Call(key, bindings));
            lock (_lock) _staticCalls.Add(call);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not an error yet: the statement may never run, and reports its own failure if it does.
            IsComplete = false;
        }
        finally
        {
            context.CurrentScriptPath = callerPath;
        }
    }

    /// <summary>Carries protection from each child to the variables that feed it, until nothing changes.</summary>
    private void Settle()
    {
        lock (_lock)
        {
            bool changed;
            do
            {
                changed = false;
                foreach (var (key, node) in _nodes)
                {
                    foreach (var call in node.Calls)
                    {
                        if (!_nodes.TryGetValue(call.Child, out var child)) continue;
                        foreach (var name in child.Protected.ToArray())
                        {
                            if (call.Bindings.TryGetValue(name, out var source))
                                changed |= AddAll(node, Variables(source));
                            else if (!child.Declared.TryGetValue(name, out var declared))
                                changed |= node.Protected.Add(name); // the child reads its caller's variable
                            else if (declared.IsInput && _nodes.TryGetValue(_rootKey, out var root)
                                && (!root.Declared.TryGetValue(name, out var rootDeclare) || rootDeclare.IsInput))
                                changed |= root.Protected.Add(name); // both are the same run input
                        }
                    }

                    // A value copied into a variable that feeds a protected one is the same value.
                    foreach (var (target, value) in node.Assignments)
                        if (value is VariableExpression or IdentifierExpression
                            && node.Protected.Contains(target) && !node.OwnProtected.Contains(target))
                            changed |= AddAll(node, Variables(value));
                }
            } while (changed);
        }

        static bool AddAll(Node node, IEnumerable<string> names)
        {
            var added = false;
            foreach (var name in names) added |= node.Protected.Add(name);
            return added;
        }
    }

    /// <summary>Every variable an expression mentions, <c>${name}</c> inside its text included.</summary>
    private static IEnumerable<string> Variables(Expression expression) =>
        VariableName().Matches(expression.ToSql()).Select(m => "@" + (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));

    [GeneratedRegex(@"\$\{@?(\w+)\}|(?<!@)@(\w+)", RegexOptions.CultureInvariant)]
    private static partial Regex VariableName();

    private static IEnumerable<Statement> Flatten(IEnumerable<Statement?> statements)
    {
        foreach (var statement in statements)
        {
            if (statement is null) continue;
            yield return statement;
            IEnumerable<Statement?> inner = statement switch
            {
                BlockStatement s => [.. s.Statements],
                IfStatement s => [s.IfBody, .. (s.ElseIfClauses ?? []).Select(c => c.Body), s.ElseBody],
                WhileStatement s => [s.Body],
                ForStatement s => [s.Body],
                ForeachStatement s => [s.Body],
                TryCatchStatement s => [s.TryBody, s.CatchBody],
                ParallelStatement s => [s.Body],
                ParallelForStatement s => [s.Body],
                CreateProcedureStatement s => [s.Body],
                _ => [],
            };
            foreach (var child in Flatten(inner)) yield return child;
        }
    }
}
