using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Services;
using ETL_SQL.Core.Functions;

namespace ETL_SQL.Analysis.Linting.Rules;

/// <summary>
/// #376: warns about a call with too many or too few arguments, with the message that the run would give. A statement
/// that uses a connection is left out, because the function may be the database's own and take other arguments.
/// </summary>
public class FunctionArgumentCountRule : ILintRule
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> s_properties = new();

    public string Name => "FunctionArgumentCount";
    public string Description => "Warns when a function is called with too many or too few arguments.";

    /// <summary>The functions of the engine. Without them the rule reports nothing.</summary>
    public IFunctionRegistry? Functions { get; set; }

    public Task<IEnumerable<LintResult>> AnalyzeAsync(Script script, ILintContext context)
    {
        var results = new List<LintResult>();
        if (Functions is not { } functions) return Task.FromResult<IEnumerable<LintResult>>(results);

        var statements = ScriptTextEditing.Flatten(script.Statements).ToList();
        // The body of EXECUTE ... BEGIN ... END runs in the other system.
        var remote = new HashSet<object>(
            statements.OfType<ExecuteRemoteBlockStatement>().SelectMany(block => ScriptTextEditing.Flatten([block.Body])),
            ReferenceEqualityComparer.Instance);
        var own = statements.OfType<CreateFunctionStatement>().Select(function => function.FunctionName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<object>(statements, ReferenceEqualityComparer.Instance);

        foreach (var statement in statements.Where(statement => !remote.Contains(statement)))
        {
            var calls = new List<FunctionCallExpression>();
            if (Collect(statement, calls, seen)) continue;
            foreach (var call in calls)
            {
                if (own.Contains(call.FunctionName) || functions.GetSignature(call.FunctionName)?.Check(call.Arguments.Count) is not { } wrong) continue;
                results.Add(new LintResult
                {
                    RuleName = Name,
                    Message = wrong,
                    Severity = LintSeverity.Warning,
                    LineNumber = call.Line > 0 ? call.Line : statement.Line,
                    ColumnNumber = call.Line > 0 ? call.Column : statement.Column
                });
            }
        }
        return Task.FromResult<IEnumerable<LintResult>>(results);
    }

    /// <summary>Collects the calls below <paramref name="node"/>, and says whether a connection is used there.</summary>
    private static bool Collect(object node, List<FunctionCallExpression> calls, HashSet<object> seen)
    {
        // TRIM(LEADING ...) and the like have their own syntax, which the parser checks.
        if (node.GetType() == typeof(FunctionCallExpression)) calls.Add((FunctionCallExpression)node);
        var usesConnection = node is TableReference { ConnectionName: not null };
        foreach (var property in s_properties.GetOrAdd(node.GetType(), Readable))
            usesConnection |= CollectValue(property.GetValue(node), calls, seen);
        return usesConnection;
    }

    private static bool CollectValue(object? value, List<FunctionCallExpression> calls, HashSet<object> seen)
    {
        switch (value)
        {
            case null or string or Type:
                return false;
            case ITuple tuple:
                return CollectValue(Enumerable.Range(0, tuple.Length).Select(i => tuple[i]), calls, seen);
            case IDictionary dictionary:
                return CollectValue(dictionary.Values, calls, seen);
            case IEnumerable items:
                var usesConnection = false;
                foreach (var item in items) usesConnection |= CollectValue(item, calls, seen);
                return usesConnection;
        }
        var type = value.GetType();
        return !type.IsValueType && type.Assembly == typeof(AstNode).Assembly && seen.Add(value) && Collect(value, calls, seen);
    }

    private static PropertyInfo[] Readable(Type type) =>
        type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod is { IsPublic: true }
                && !p.PropertyType.IsValueType && p.PropertyType != typeof(string) && p.PropertyType != typeof(Type))
            .ToArray();
}
