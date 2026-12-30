using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Data;

/// <summary>How well a system can hold the values of one ETL-SQL type (docs/architecture/decisions/type-catalog.md, "The negotiation").</summary>
public enum TypeFit
{
    /// <summary>The system has this type. A value comes back as it was, with the same type.</summary>
    Exact,

    /// <summary>Another form that holds every value. CAST gives the value back.</summary>
    Converted,

    /// <summary>The form holds only some values. The others stop the statement.</summary>
    Checked,

    /// <summary>There is no safe form.</summary>
    Refused
}

/// <summary>What a connector does with one ETL-SQL type.</summary>
/// <param name="StoredAs">The system's own name for the type that the value gets.</param>
/// <param name="Instead">The type to use in a CAST if the script wants a form that holds every value.</param>
/// <param name="Keeps">What is kept if the column's own type decides that, such as whole microseconds. Null for everything.</param>
/// <param name="Back">The expression that gives the value back, with ... for the column. Null for a CAST to the type.</param>
public sealed record TypeAnswer(TypeFit Fit, string StoredAs, string? Instead = null, string? Keeps = null, string? Back = null);

public static class TypeAnswers
{
    /// <summary>The answers of a connector, by the type's name in <see cref="TypeCatalog"/>. It must answer for every type.</summary>
    public static IReadOnlyDictionary<string, TypeAnswer> Of(params (string Type, TypeAnswer Answer)[] answers)
    {
        var result = answers.ToFrozenDictionary(answer => answer.Type, answer => answer.Answer, StringComparer.Ordinal);
        return result.Keys.ToHashSet().SetEquals(TypeCatalog.All.Select(type => type.Name))
            ? result
            : throw new ArgumentException("There must be one answer for each type in the catalog.", nameof(answers));
    }

    public static readonly IReadOnlyDictionary<string, TypeAnswer> None = FrozenDictionary<string, TypeAnswer>.Empty;

    /// <summary>What becomes of a value, for the author of a script. HELP, the editor and the type mapping page show it.</summary>
    public static string Describe(string type, TypeAnswer answer)
    {
        var instead = answer.Instead is { } other ? $" To avoid that, use `CAST(... AS {other})`." : "";
        var keeps = answer.Keeps is { } kept ? ", " + kept : "";
        var value = $"The {(keeps == "" ? "same value" : "value")}{keeps}.{(answer.Back == "..." ? "" : $" Read it with `{answer.Back ?? $"CAST(... AS {type})"}`.")}";
        return answer.Fit switch
        {
            TypeFit.Exact => $"The same value and type{keeps}.",
            TypeFit.Converted => value,
            TypeFit.Checked => $"{value} A value that would change stops the statement.{instead}",
            _ => $"The statement stops before it changes anything.{instead}"
        };
    }

    /// <summary>
    /// The error for a value that the system can't hold without changing it. It never shows the value, which may be
    /// confidential.
    /// </summary>
    /// <param name="row">The place of the row in this write, from 1.</param>
    /// <param name="instead">The type to use in a CAST.</param>
    public static ExecutionException NotStorable(string connector, string column, long row, object value, string instead) =>
        new($"{connector} [VALUE_NOT_STORABLE]: the column '{column}' has a value in row {row} that would change when it is stored"
            + $" ({TypeCatalog.OfValue(value)?.Name ?? value.GetType().Name}). Use CAST({column} AS {instead}) to choose another form.");
}
