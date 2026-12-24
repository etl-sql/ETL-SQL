using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ETL_SQL.Core.Functions;

/// <summary>The function calls, tables and queries below a node, also in subqueries (#376, #391).</summary>
public sealed class FunctionCalls
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> s_properties = new();
    private readonly HashSet<object> _seen;

    /// <param name="exclude">Nodes to leave out, with everything below them.</param>
    public FunctionCalls(object node, IEnumerable<object>? exclude = null)
    {
        _seen = new HashSet<object>(exclude ?? [], ReferenceEqualityComparer.Instance);
        Collect(node);
    }

    /// <summary>Calls such as TRIM(LEADING ...) have their own syntax, which the parser checks, so they are not here.</summary>
    public List<FunctionCallExpression> Calls { get; } = [];
    public List<IdentifierExpression> Identifiers { get; } = [];
    public List<TableReference> Tables { get; } = [];
    public List<SelectStatement> Selects { get; } = [];
    public bool HasMatchRecognize { get; private set; }

    private void Collect(object node)
    {
        if (node.GetType() == typeof(FunctionCallExpression)) Calls.Add((FunctionCallExpression)node);
        else if (node is IdentifierExpression identifier) Identifiers.Add(identifier);
        else if (node is TableReference table) Tables.Add(table);
        else if (node is SelectStatement select) Selects.Add(select);
        else if (node is MatchRecognizeClause) HasMatchRecognize = true;
        foreach (var property in s_properties.GetOrAdd(node.GetType(), Readable)) CollectValue(property.GetValue(node));
    }

    private void CollectValue(object? value)
    {
        switch (value)
        {
            case null or string or Type:
                return;
            case ITuple tuple:
                for (var i = 0; i < tuple.Length; i++) CollectValue(tuple[i]);
                return;
            case IDictionary dictionary:
                CollectValue(dictionary.Values);
                return;
            case IEnumerable items:
                foreach (var item in items) CollectValue(item);
                return;
        }
        var type = value.GetType();
        if (!type.IsValueType && type.Assembly == typeof(AstNode).Assembly && _seen.Add(value)) Collect(value);
    }

    private static PropertyInfo[] Readable(Type type) =>
        type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod is { IsPublic: true }
                && (!p.PropertyType.IsValueType || typeof(ITuple).IsAssignableFrom(p.PropertyType)) && p.PropertyType != typeof(string) && p.PropertyType != typeof(Type))
            .ToArray();
}
