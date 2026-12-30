using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Functions;
using ETL_SQL.Core.Interfaces;
using ETL_SQL.Data;

namespace ETL_SQL.Analysis.Services;

/// <summary>
/// Shared Markdown-first documentation resolver across HELP, LSP Hover, TUI contextual help,
/// and Studio Desktop/Portal Hover. Embedded Markdown pages in <see cref="ILanguageHelpRegistry"/>
/// are authoritative for syntax, descriptions, and examples; runtime registries provide fallback
/// descriptions and live option metadata.
/// </summary>
public static class AuthoritativeHelpResolver
{
    /// <summary>
    /// Resolved documentation. <see cref="Content"/> is the complete text for hover-style consumers.
    /// <see cref="EmbeddedContent"/> is the unmodified embedded Markdown when the page came from the
    /// embedded help registry, and <see cref="RuntimeSupplement"/> is dynamic registry data appended
    /// to it. Output paths that distinguish provenance (HELP) render the two parts separately so
    /// runtime data never inherits embedded-documentation status.
    /// </summary>
    public sealed record ResolvedHelp(
        string Content,
        string Kind,
        bool FromMarkdown,
        string? EmbeddedContent = null,
        string? RuntimeSupplement = null);

    /// <summary>
    /// Resolves documentation for a single token (identifier, keyword, function, connector, or
    /// dotted <c>CATEGORY.TOPIC</c> key) using Markdown-first precedence.
    /// </summary>
    public static ResolvedHelp? ResolveToken(
        string? rawToken,
        ILanguageHelpRegistry? languageHelp,
        IFunctionRegistry? functionRegistry)
    {
        var token = (rawToken ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(token))
            return null;

        // 1. Dotted sub-topic lookup (e.g. CONNECTION.MSSQL, VISUAL.BAR, SET.BATCHSIZE).
        if (token.Contains('.', StringComparison.Ordinal) && languageHelp is not null)
        {
            var parts = token.Split('.', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2)
            {
                var subTopicHelp = languageHelp.GetHelp(parts[0], parts[1]);
                if (!string.IsNullOrWhiteSpace(subTopicHelp))
                    return FromMarkdown(subTopicHelp, "help");
            }
        }

        // 2. Embedded Markdown function reference (authoritative over 1-line registry summary).
        var functionMarkdown = languageHelp?.GetHelp("FUNCTION", token);
        if (!string.IsNullOrWhiteSpace(functionMarkdown))
            return FromMarkdown(functionMarkdown, "function");

        // 3. Embedded Markdown keyword / statement / connector / visual / SET option reference.
        var keywordMarkdown = languageHelp?.GetHelp(token);
        if (!string.IsNullOrWhiteSpace(keywordMarkdown))
            return FromMarkdown(keywordMarkdown, "keyword");

        // 4. Runtime function registry fallback when no Markdown page exists.
        var runtimeFunctionHelp = functionRegistry?.GetHelp(token);
        if (!string.IsNullOrWhiteSpace(runtimeFunctionHelp))
            return new ResolvedHelp(SanitizeUntrusted(runtimeFunctionHelp), "function", false);

        return null;
    }

    /// <summary>
    /// Resolves documentation for <c>HELP FUNCTION &lt;name&gt;</c>: embedded Markdown first,
    /// falling back to the runtime <see cref="IFunctionRegistry"/> description.
    /// </summary>
    public static ResolvedHelp? ResolveFunction(
        string? functionName,
        ILanguageHelpRegistry? languageHelp,
        IFunctionRegistry? functionRegistry)
    {
        var name = (functionName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var markdown = languageHelp?.GetHelp("FUNCTION", name);
        if (!string.IsNullOrWhiteSpace(markdown))
            return FromMarkdown(markdown, "function");

        // Some functions (e.g. RELDATE) are embedded at top-level Keywords as well.
        if (functionRegistry?.IsRegistered(name) == true)
        {
            var topLevel = languageHelp?.GetHelp(name);
            if (!string.IsNullOrWhiteSpace(topLevel))
                return FromMarkdown(topLevel, "function");
        }

        var runtimeHelp = functionRegistry?.GetHelp(name);
        if (!string.IsNullOrWhiteSpace(runtimeHelp))
            return new ResolvedHelp(SanitizeUntrusted(runtimeHelp), "function", false);

        return null;
    }

    /// <summary>
    /// Resolves documentation for <c>HELP CONNECTION &lt;name&gt;</c>: embedded Markdown first
    /// enriched with runtime supported options, or connector registry prose + options as fallback.
    /// </summary>
    public static ResolvedHelp? ResolveConnector(
        string? connectorName,
        ILanguageHelpRegistry? languageHelp,
        IConnectorRegistry? connectorRegistry)
    {
        var name = (connectorName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var connector = connectorRegistry?.GetConnector(name);
        var canonicalName = connector?.Name ?? name;

        var markdown = languageHelp?.GetHelp("CONNECTION", canonicalName)
            ?? (!canonicalName.Equals(name, StringComparison.OrdinalIgnoreCase)
                ? languageHelp?.GetHelp("CONNECTION", name)
                : null);

        var options = connector?.GetSupportedOptions();
        if (!string.IsNullOrWhiteSpace(markdown))
        {
            var supplement = BuildRuntimeSupplement(options, connector);
            var safeSupplement = supplement is null ? null : SanitizeUntrusted(supplement);
            var isEmbedded = TrustedDocumentation.TryCreate(markdown) is not null;
            var safeBody = SanitizeByProvenance(markdown);
            return new ResolvedHelp(
                Join(safeBody, safeSupplement),
                "connector",
                true,
                isEmbedded ? markdown : null,
                safeSupplement);
        }

        if (connector is not null)
        {
            var prose = SanitizeUntrusted(connector.GetHelp());
            var supplement = BuildRuntimeSupplement(options, connector);
            var safeSupplement = supplement is null ? null : SanitizeUntrusted(supplement);
            return new ResolvedHelp(Join(prose, safeSupplement), "connector", false);
        }

        return null;
    }

    /// <summary>
    /// Demotes Markdown ATX headings by three levels so standalone reference pages render cleanly
    /// inside editor hover tooltips.
    /// </summary>
    public static string ScaleDownHeaders(string markdown)
    {
        if (string.IsNullOrEmpty(markdown))
            return markdown;

        var lines = markdown.Split(["\r\n", "\r", "\n"], StringSplitOptions.None);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("#", StringComparison.Ordinal))
                continue;

            var hashCount = 0;
            while (hashCount < line.Length && line[hashCount] == '#')
                hashCount++;

            if (hashCount > 0 && hashCount < line.Length && line[hashCount] == ' ')
                lines[i] = new string('#', Math.Min(6, hashCount + 3)) + line[hashCount..];
        }

        return string.Join("\n", lines);
    }

    private static ResolvedHelp FromMarkdown(string markdown, string kind)
    {
        var isEmbedded = TrustedDocumentation.TryCreate(markdown) is not null;
        return new ResolvedHelp(
            SanitizeByProvenance(markdown),
            kind,
            true,
            isEmbedded ? markdown : null);
    }

    private static string SanitizeByProvenance(string text) =>
        TrustedDocumentation.TryCreate(text) is not null
            ? SecretRedactor.RedactRuntimeSecrets(text) ?? string.Empty
            : SanitizeUntrusted(text);

    private static string SanitizeUntrusted(string text) =>
        SecretRedactor.Redact(text) ?? string.Empty;

    private static string Join(string body, string? supplement) =>
        supplement is null ? body : body.TrimEnd() + Environment.NewLine + Environment.NewLine + supplement;

    private static string? BuildRuntimeSupplement(IDictionary<string, string[]>? options, IConnector? connector)
    {
        var parts = new[] { BuildRuntimeOptions(options), BuildStoredTypes(connector) }.OfType<string>().ToList();
        return parts.Count == 0 ? null : string.Join(Environment.NewLine + Environment.NewLine, parts);
    }

    private static string? BuildStoredTypes(IConnector? connector)
    {
        var types = connector?.DescribeWrites(new Dictionary<string, string>())?.Types;
        if (types is null || types.Count == 0)
            return null;

        var sb = new StringBuilder();
        sb.AppendLine("How Each Type Is Stored, And What Comes Back:");
        foreach (var type in TypeCatalog.All)
        {
            var answer = types[type.Name];
            var form = answer.Fit == TypeFit.Refused ? "not stored" : answer.StoredAs;
            sb.AppendLine($"  {type.Name} -> {form}. {TypeAnswers.Describe(type.Name, answer)}");
        }

        return sb.ToString().TrimEnd();
    }

    private static string? BuildRuntimeOptions(IDictionary<string, string[]>? options)
    {
        if (options is null || options.Count == 0)
            return null;

        var sb = new StringBuilder();
        sb.AppendLine("Supported Runtime Options:");
        foreach (var opt in options)
        {
            var values = opt.Value is { Length: > 0 } ? $" ({string.Join("|", opt.Value)})" : string.Empty;
            sb.AppendLine($"  {opt.Key}{values}");
        }
        return sb.ToString().TrimEnd();
    }
}
