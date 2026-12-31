using System;
using System.Runtime.CompilerServices;
using ETL_SQL.Core.Functions;

namespace ETL_SQL.Engine.Functions;

/// <summary>All functions that are part of the language.</summary>
public static class BuiltInFunctions
{
    private static readonly ConditionalWeakTable<IFunctionRegistry, Lazy<bool>> s_registered = [];

    /// <summary>
    /// Registers the functions, once for each registry. The sessions of a process share a registry, and one that starts
    /// must not replace the functions that another is calling (#759). A second session waits until the first is done.
    /// </summary>
    public static void Register(IFunctionRegistry registry) =>
        _ = s_registered.GetValue(registry, static target => new Lazy<bool>(() =>
        {
            StandardFunctions.Register(target);
            FileFunctions.Register(target);
            LineageFunctions.Register(target);
            RegexFunctions.Register(target);
            JsonFunctions.Register(target);
            XmlFunctions.Register(target);
            FuzzyFunctions.Register(target);
            return true;
        })).Value;
}
