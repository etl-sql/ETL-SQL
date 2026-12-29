using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;
/// <summary>
/// Manages variable scopes, procedure registries, and function registries for the ETL-SQL engine.
/// Handles scope pushing/popping and identifier resolution.
/// </summary>
public class VariableScopeManager : IVariableContext
{
    private readonly object _lock = new();

    /// <summary>Says which variables hold a protected value although their own declaration does not say so.</summary>
    internal Func<string, VariableMetadata, bool>? ProtectedByRun { get; set; }
    private IDictionary<string, object?> _variables = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    private IDictionary<string, VariableMetadata> _variableMetadata = new Dictionary<string, VariableMetadata>(StringComparer.OrdinalIgnoreCase);
    private readonly Stack<IDictionary<string, object?>> _scopeStack = new();
    private readonly Stack<IDictionary<string, VariableMetadata>> _metadataStack = new();

    private readonly Dictionary<string, CreateProcedureStatement> _procedures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CreateFunctionStatement> _functions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CreateViewStatement> _views = new(StringComparer.OrdinalIgnoreCase);

    public IDictionary<string, object?> Variables { get { lock (_lock) { return _variables; } } }
    public IDictionary<string, VariableMetadata> VariableMetadata { get { lock (_lock) { return _variableMetadata; } } }

    /// <summary>Gets the current set of variables in the active scope.</summary>
    public IDictionary<string, object?> CurrentVariables { get { lock (_lock) { return _scopeStack.Count > 0 ? _scopeStack.Peek() : _variables; } } }

    /// <summary>Gets the current set of variable metadata in the active scope.</summary>
    public IDictionary<string, VariableMetadata> CurrentMetadata { get { lock (_lock) { return _metadataStack.Count > 0 ? _metadataStack.Peek() : _variableMetadata; } } }

    /// <summary>Pushes a new variable scope onto the stack.</summary>
    public void PushScope(Dictionary<string, object?> vars, Dictionary<string, VariableMetadata>? metadata = null)
    {
        lock (_lock)
        {
            _scopeStack.Push(vars);
            _metadataStack.Push(metadata ?? new Dictionary<string, VariableMetadata>(StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>Pops the current variable scope from the stack.</summary>
    public void PopScope()
    {
        lock (_lock)
        {
            if (_scopeStack.Count > 0)
            {
                _scopeStack.Pop();
                _metadataStack.Pop();
            }
        }
    }

    /// <summary>Checks if a variable exists in any accessible scope.</summary>
    public bool ContainsVariable(string name)
    {
        lock (_lock)
        {
            if (_variables.ContainsKey(name)) return true;
            foreach (var scope in _scopeStack)
            {
                if (scope.ContainsKey(name)) return true;
            }
            return false;
        }
    }

    /// <summary>Retrieves a variable value from the current scope, falling back to global scope.</summary>
    public object? GetVariable(string name)
    {
        lock (_lock)
        {
            // Search from top of stack down (local shadowing)
            using var metas = _metadataStack.GetEnumerator();
            foreach (var scope in _scopeStack)
            {
                metas.MoveNext();
                if (scope.TryGetValue(name, out var val)) return AsRead(name, val, metas.Current);
            }
            // Fall back to global session variables
            if (_variables.TryGetValue(name, out var gval)) return AsRead(name, gval, _variableMetadata);
            return null;
        }
    }

    /// <summary>
    /// A variable that is declared protected, or is an input nobody has classified yet, gives out a
    /// protected value however it was stored. Any other variable gives out what it holds, which is still
    /// protected when a protected value was assigned to it.
    /// </summary>
    private static object? AsRead(string name, object? value, IDictionary<string, VariableMetadata> metadata) =>
        value is not null and not ProtectedValue && metadata.TryGetValue(name, out var meta) && meta.ShouldMaskDisplay
            ? ProtectedValue.Protect(value)
            : value;

    /// <summary>Finds metadata in the scope <see cref="GetVariable"/> reads from: innermost local scope first, then global.</summary>
    public bool TryGetVariableMetadata(string name,
        [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out VariableMetadata metadata)
    {
        lock (_lock)
        {
            var scopes = _scopeStack.ToArray();
            var metas = _metadataStack.ToArray();
            for (int i = 0; i < scopes.Length; i++)
            {
                // A local that shadows a global owns the metadata, even when it has none recorded.
                if (metas[i].TryGetValue(name, out metadata)) return true;
                if (scopes[i].ContainsKey(name)) { metadata = null!; return false; }
            }
            return _variableMetadata.TryGetValue(name, out metadata);
        }
    }

    /// <summary>Sets a variable value. Updates in the scope where it was first defined. Throws if not found.</summary>
    public void SetVariable(string name, object? value)
    {
        lock (_lock)
        {
            // Try to find existing definition in stack to update
            foreach (var scope in _scopeStack)
            {
                if (scope.ContainsKey(name))
                {
                    scope[name] = value;
                    return;
                }
            }

            // Try global
            if (_variables.ContainsKey(name))
            {
                _variables[name] = value;
                return;
            }

            throw new KeyNotFoundException($"Variable {name} must be declared before it can be assigned.");
        }
    }

    /// <summary>Declares a new variable in the current local scope.</summary>
    public void DeclareVariable(string name, object? value, VariableMetadata? metadata = null)
    {
        lock (_lock)
        {
            metadata ??= new VariableMetadata { IsDeclared = true };
            CurrentVariables[name] = value;
            CurrentMetadata[name] = !metadata.IsProtected && ProtectedByRun?.Invoke(name, metadata) == true ? AsProtected(metadata) : metadata;
        }
    }

    /// <inheritdoc/>
    public void MarkProtected(string name)
    {
        lock (_lock)
        {
            // Replace the entry rather than changing the object: a forked session shares its parent's
            // metadata objects.
            var scopes = _scopeStack.ToArray();
            var metas = _metadataStack.ToArray();
            for (int i = 0; i < scopes.Length; i++)
            {
                if (!scopes[i].ContainsKey(name)) continue;
                metas[i][name] = AsProtected(metas[i].TryGetValue(name, out var local) ? local : null);
                return;
            }
            if (_variables.ContainsKey(name))
                _variableMetadata[name] = AsProtected(_variableMetadata.TryGetValue(name, out var global) ? global : null);
        }
    }

    private static VariableMetadata AsProtected(VariableMetadata? m) => new()
    {
        IsSensitive = true,
        IsSecret = m?.IsSecret ?? false,
        IsInput = m?.IsInput ?? false,
        IsOutput = m?.IsOutput ?? false,
        IsRequired = m?.IsRequired ?? false,
        IsDeclared = m?.IsDeclared ?? true,
        DataType = m?.DataType
    };

    /// <summary>Filters and returns variables from the current scope that match a predicate based on their metadata.</summary>
    public IDictionary<string, (object? Value, VariableMetadata Metadata)> GetVariablesWithMetadata(Func<VariableMetadata, bool>? predicate = null)
    {
        lock (_lock)
        {
            var results = new Dictionary<string, (object? Value, VariableMetadata Metadata)>(StringComparer.OrdinalIgnoreCase);
            var currentVars = CurrentVariables;
            var currentMeta = CurrentMetadata;

            foreach (var kvp in currentMeta)
            {
                if (predicate == null || predicate(kvp.Value))
                {
                    if (currentVars.TryGetValue(kvp.Key, out var val))
                    {
                        results[kvp.Key] = (AsRead(kvp.Key, val, currentMeta), kvp.Value);
                    }
                }
            }
            return results;
        }
    }

    public bool ContainsVariableInCurrentScope(string name)
    {
        lock (_lock)
        {
            return CurrentVariables.ContainsKey(name);
        }
    }

    /// <summary>Resolves an identifier to a value, checking row columns first, then variables.</summary>
    public object? ResolveIdentifier(string name, Row? row)
    {
        if (row != null && row.Columns.TryGetValue(name, out var val)) return val;
        return GetVariable(name);
    }

    /// <summary>Registers a stored procedure.</summary>
    public void SetProcedure(string name, CreateProcedureStatement stmt) { lock (_lock) { _procedures[name] = stmt; } }

    /// <summary>Removes a stored procedure.</summary>
    public bool RemoveProcedure(string name) { lock (_lock) { return _procedures.Remove(name); } }

    /// <summary>Attempts to retrieve a stored procedure by name.</summary>
    public bool TryGetProcedure(string name, out CreateProcedureStatement? stmt) { lock (_lock) { return _procedures.TryGetValue(name, out stmt); } }

    /// <summary>Registers a user-defined function.</summary>
    public void SetFunction(string name, CreateFunctionStatement stmt) { lock (_lock) { _functions[name] = stmt; } }

    /// <summary>Removes a user-defined function.</summary>
    public bool RemoveFunction(string name) { lock (_lock) { return _functions.Remove(name); } }

    /// <summary>Attempts to retrieve a user-defined function by name.</summary>
    public bool TryGetFunction(string name, out CreateFunctionStatement? stmt) { lock (_lock) { return _functions.TryGetValue(name, out stmt); } }

    /// <summary>Registers a session-scoped query view.</summary>
    public void SetView(string name, CreateViewStatement stmt) { lock (_lock) { _views[name] = stmt; } }

    /// <summary>Removes a session-scoped query view.</summary>
    public bool RemoveView(string name) { lock (_lock) { return _views.Remove(name); } }

    /// <summary>Attempts to retrieve a session-scoped query view by name.</summary>
    public bool TryGetView(string name, out CreateViewStatement? stmt) { lock (_lock) { return _views.TryGetValue(name, out stmt); } }

    /// <summary>Returns a snapshot of all session-scoped query views.</summary>
    public IReadOnlyDictionary<string, CreateViewStatement> GetViews()
    {
        lock (_lock)
        {
            return new Dictionary<string, CreateViewStatement>(_views, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Creates a snapshot for parallel execution. Child gains copies of all current scopes.</summary>
    public VariableScopeManager Fork()
    {
        lock (_lock)
        {
            var fork = new VariableScopeManager();
            // Forked evaluators read from the parent snapshot and record only local writes.
            // This avoids copying 10k+ variables per PARALLEL iteration when most branches read
            // shared state and modify only one or two loop-local values.
            fork._variables = new CopyOnWriteDictionary<object?>(_variables);
            fork._variableMetadata = new CopyOnWriteDictionary<VariableMetadata>(_variableMetadata);

            // Shallow copy procedure/function registries
            foreach (var kvp in _procedures) fork._procedures[kvp.Key] = kvp.Value;
            foreach (var kvp in _functions) fork._functions[kvp.Key] = kvp.Value;
            foreach (var kvp in _views) fork._views[kvp.Key] = kvp.Value;

            // Reconstruct the scope stack as copies
            var scopes = _scopeStack.ToArray();
            var metas = _metadataStack.ToArray();
            Array.Reverse(scopes);
            Array.Reverse(metas);
            for (int i = 0; i < scopes.Length; i++)
            {
                fork._scopeStack.Push(new CopyOnWriteDictionary<object?>(scopes[i]));
                fork._metadataStack.Push(new CopyOnWriteDictionary<VariableMetadata>(metas[i]));
            }
            return fork;
        }
    }

    /// <summary>Captures the global state of the variables for session persistence.</summary>
    public (Dictionary<string, object?>, Dictionary<string, VariableMetadata>) GetGlobalState()
    {
        lock (_lock)
        {
            var values = new Dictionary<string, object?>(_variables, StringComparer.OrdinalIgnoreCase);
            var metadata = new Dictionary<string, VariableMetadata>(_variableMetadata, StringComparer.OrdinalIgnoreCase);
            // The caller seals the values whose metadata is protected. A variable that merely holds a
            // protected value is saved the same way, so it comes back protected.
            foreach (var (name, value) in _variables)
            {
                if (value is not ProtectedValue) continue;
                values[name] = ProtectedValue.Reveal(value, RevealCapability.SealedPersistence);
                metadata[name] = AsProtected(metadata.GetValueOrDefault(name));
            }
            return (values, metadata);
        }
    }

    /// <summary>Loads the global state of the variables from a session snapshot.</summary>
    public void LoadGlobalState(Dictionary<string, object?> vars, Dictionary<string, VariableMetadata> meta)
    {
        lock (_lock)
        {
            _variables.Clear();
            foreach (var kvp in vars) _variables[kvp.Key] = kvp.Value;
            _variableMetadata.Clear();
            foreach (var kvp in meta) _variableMetadata[kvp.Key] = kvp.Value;
        }
    }

    /// <summary>
    /// Clears the values of protected variables (ENCRYPTED and its aliases SECRET and SENSITIVE,
    /// or the PASSWORD modifier), and of inputs no script declared, when the session ends.
    /// </summary>
    public void PurgeSecretVariables()
    {
        lock (_lock)
        {
            // Purge globals
            var globalSecretKeys = _variableMetadata
                .Where(kv => kv.Value.ShouldMaskDisplay)
                .Select(kv => kv.Key)
                .ToList();

            globalSecretKeys.AddRange(_variables.Where(kv => kv.Value is ProtectedValue).Select(kv => kv.Key).ToList());

            foreach (var key in globalSecretKeys)
            {
                _variables[key] = null;
            }

            // Purge all stacked scopes
            var scopeList = _scopeStack.ToList();
            var metaList = _metadataStack.ToList();

            for (int i = 0; i < metaList.Count; i++)
            {
                var scope = scopeList[i];
                var meta = metaList[i];
                var localSecrets = meta.Where(kv => kv.Value.ShouldMaskDisplay).Select(kv => kv.Key).ToList();
                localSecrets.AddRange(scope.Where(kv => kv.Value is ProtectedValue).Select(kv => kv.Key).ToList());
                foreach (var key in localSecrets)
                {
                    scope[key] = null;
                }
            }
        }
    }

    /// <summary>Merges changes from a forked scope back into this one.</summary>
    public void Merge(VariableScopeManager spawned)
    {
        lock (_lock)
        {
            MergeWrites(_variables, spawned._variables);
            // Metadata too: a SECRET declared inside a PARALLEL branch must stay masked here.
            MergeWrites(_variableMetadata, spawned._variableMetadata);

            // A PARALLEL inside a procedure or RUN SCRIPT writes to the forked copies of the
            // local scopes. The fork mirrors this stack level for level, so fold them back.
            if (spawned._scopeStack.Count == _scopeStack.Count)
            {
                var scopes = _scopeStack.ToArray();
                var metas = _metadataStack.ToArray();
                var spawnedScopes = spawned._scopeStack.ToArray();
                var spawnedMetas = spawned._metadataStack.ToArray();
                for (int i = 0; i < scopes.Length; i++)
                {
                    MergeWrites(scopes[i], spawnedScopes[i]);
                    MergeWrites(metas[i], spawnedMetas[i]);
                }
            }
        }
    }

    private static void MergeWrites<T>(IDictionary<string, T> target, IDictionary<string, T> spawned)
    {
        if (ReferenceEquals(target, spawned)) return;
        var writes = spawned is CopyOnWriteDictionary<T> cow ? cow.LocalValues : spawned;
        foreach (var kvp in writes)
            target[kvp.Key] = kvp.Value;
    }
    /// <summary>Purges all variables, procedures, functions, and scopes from the context.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _variables.Clear();
            _variableMetadata.Clear();
            _scopeStack.Clear();
            _metadataStack.Clear();
            _procedures.Clear();
            _functions.Clear();
            _views.Clear();
        }
    }

    private sealed class CopyOnWriteDictionary<T> : IDictionary<string, T>
    {
        private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
        private readonly IDictionary<string, T> _parent;
        private readonly Dictionary<string, T> _local = new(Comparer);
        private readonly HashSet<string> _removed = new(Comparer);

        public CopyOnWriteDictionary(IDictionary<string, T> parent)
        {
            _parent = parent;
        }

        public IEnumerable<KeyValuePair<string, T>> LocalValues => _local;

        public T this[string key]
        {
            get
            {
                if (_local.TryGetValue(key, out var value))
                    return value;
                if (!_removed.Contains(key) && _parent.TryGetValue(key, out value))
                    return value;
                throw new KeyNotFoundException();
            }
            set
            {
                _removed.Remove(key);
                _local[key] = value;
            }
        }

        public ICollection<string> Keys => Enumerate().Select(kvp => kvp.Key).ToList();
        public ICollection<T> Values => Enumerate().Select(kvp => kvp.Value).ToList();
        public int Count => Enumerate().Count();
        public bool IsReadOnly => false;

        public void Add(string key, T value)
        {
            if (ContainsKey(key))
                throw new ArgumentException($"An item with the same key has already been added. Key: {key}", nameof(key));
            this[key] = value;
        }

        public bool ContainsKey(string key) =>
            _local.ContainsKey(key) || (!_removed.Contains(key) && _parent.ContainsKey(key));

        public bool Remove(string key)
        {
            var existed = ContainsKey(key);
            _local.Remove(key);
            _removed.Add(key);
            return existed;
        }

        public bool TryGetValue(string key, out T value)
        {
            if (_local.TryGetValue(key, out value!))
                return true;
            if (!_removed.Contains(key) && _parent.TryGetValue(key, out value!))
                return true;

            value = default!;
            return false;
        }

        public void Add(KeyValuePair<string, T> item) => Add(item.Key, item.Value);
        public void Clear()
        {
            foreach (var key in _parent.Keys)
                _removed.Add(key);
            _local.Clear();
        }

        public bool Contains(KeyValuePair<string, T> item) =>
            TryGetValue(item.Key, out var value) && EqualityComparer<T>.Default.Equals(value, item.Value);

        public void CopyTo(KeyValuePair<string, T>[] array, int arrayIndex)
        {
            foreach (var item in Enumerate())
                array[arrayIndex++] = item;
        }

        public bool Remove(KeyValuePair<string, T> item) =>
            Contains(item) && Remove(item.Key);

        public IEnumerator<KeyValuePair<string, T>> GetEnumerator() => Enumerate().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private IEnumerable<KeyValuePair<string, T>> Enumerate()
        {
            var yielded = new HashSet<string>(Comparer);
            foreach (var kvp in _local)
            {
                yielded.Add(kvp.Key);
                yield return kvp;
            }

            foreach (var kvp in _parent)
            {
                if (!_removed.Contains(kvp.Key) && yielded.Add(kvp.Key))
                    yield return kvp;
            }
        }
    }
}
