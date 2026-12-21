using System;
using System.Collections.Generic;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Data;

namespace ETL_SQL.Reporting;

/// <summary>
/// Decides which variables a report's automatic metadata may carry: the manifest's parameters, and so
/// every surface built from them (export banners, built and offline reports, snapshots, the player's
/// manifest). A variable is admitted only when the report itself declares it and nothing marks it, or
/// its value, as protected. Everything else is left out, whatever display settings say.
/// </summary>
/// <remarks>
/// A query that selects a variable is the author's explicit choice and is not governed here.
/// </remarks>
public static class ReportParameterExposure
{
    /// <summary>Values the engine seeds for interactions; they describe a reader's pointer, not a filter.</summary>
    private static readonly HashSet<string> InteractionVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "@hover_value", "@click_value", "@selected_value", "@drill_value", "@param_value",
    };

    /// <summary>A protected value shorter than this is matched only exactly, not inside another value.</summary>
    private const int ContainedValueMinimumLength = 8;

    /// <summary>
    /// The report's admitted variables, by name, with the text of their values, in declaration order.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, (object? Value, VariableMetadata Metadata)>> Admitted(IVariableContext variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var protectedValues = ProtectedValues(variables);
        var admitted = new List<KeyValuePair<string, (object? Value, VariableMetadata Metadata)>>();
        foreach (var entry in variables.GetVariablesWithMetadata())
        {
            if (IsAdmitted(entry.Key, entry.Value.Value, entry.Value.Metadata, protectedValues))
                admitted.Add(entry);
        }

        return admitted;
    }

    private static bool IsAdmitted(string name, object? value, VariableMetadata metadata, IReadOnlyCollection<string> protectedValues)
    {
        if (name.StartsWith("@@", StringComparison.Ordinal) || InteractionVariables.Contains(name))
            return false;
        // Protected, or a runtime input the report never classified.
        if (metadata.ShouldMaskDisplay)
            return false;
        // Declared by this report, or an input this report declared non-sensitive. A value inherited
        // from a calling script has no declaration here.
        if (!metadata.IsDeclared && !metadata.IsClassifiedNonSensitive)
            return false;

        var text = ReportParameterBinding.Text(value);
        if (string.IsNullOrEmpty(text))
            return true;
        if (IsProtectedForm(text) || !string.Equals(SecretRedactor.RedactRuntimeSecrets(text), text, StringComparison.Ordinal))
            return false;
        // Protection follows the value: a copy or alias of a protected value is protected too.
        foreach (var protectedValue in protectedValues)
        {
            if (string.Equals(text, protectedValue, StringComparison.Ordinal))
                return false;
            if (protectedValue.Length >= ContainedValueMinimumLength && text.Contains(protectedValue, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    /// <summary>A secret reference or a sealed literal, which never belongs in metadata.</summary>
    private static bool IsProtectedForm(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith("SECRET:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ENC:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The values no admitted variable may repeat: every protected or unclassified variable visible
    /// here (this scope and the session's), and every value in this scope with no declaration of its
    /// own, such as one inherited from a calling script.
    /// </summary>
    private static IReadOnlyCollection<string> ProtectedValues(IVariableContext variables)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        void Add(object? value)
        {
            var text = ReportParameterBinding.Text(value);
            if (!string.IsNullOrEmpty(text))
                values.Add(text);
        }

        foreach (var (name, metadata) in variables.VariableMetadata)
        {
            if (!metadata.ShouldMaskDisplay || !variables.Variables.TryGetValue(name, out var value))
                continue;
            // A runtime input the session never classified is classified by this report when the
            // report declares it without protection. An explicitly protected one never is.
            if (!metadata.IsProtected && DeclaredWithoutProtection(variables, name))
                continue;
            Add(value);
        }

        foreach (var (name, value) in variables.CurrentVariables)
        {
            if (!variables.CurrentMetadata.TryGetValue(name, out var metadata) || metadata.ShouldMaskDisplay)
                Add(value);
        }

        return values;
    }

    private static bool DeclaredWithoutProtection(IVariableContext variables, string name) =>
        variables.CurrentMetadata.TryGetValue(name, out var local)
        && local.IsDeclared
        && !local.ShouldMaskDisplay;
}
