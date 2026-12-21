using ETL_SQL.Core.Functions;
using ETL_SQL.Core.Interfaces;

namespace ETL_SQL.Analysis.Services;

/// <summary>
/// Resolves hover documentation for an ETL-SQL / Report-SQL token from the embedded language help
/// corpus (<c>docs/reference</c>, embedded into ETL-SQL.Core as <c>Resources/Help</c>), falling back
/// to runtime function descriptions and current-script symbol declarations.
/// </summary>
/// <remarks>
/// Host-neutral on purpose. The desktop Workstation Editor and the Portal both serve hover from this
/// one implementation so that hover text, <c>HELP</c>, and Studio's explanations cannot drift apart.
/// </remarks>
public sealed class LanguageHoverService(
    ILanguageHelpRegistry languageHelp,
    IFunctionRegistry functionRegistry)
{
    /// <summary>Looks up help markdown for <paramref name="word"/>, or null when nothing matches.</summary>
    /// <returns>The markdown and the kind of match ("function", "keyword", "help", "declaration"), or (null, null).</returns>
    public (string? Markdown, string? Kind) Lookup(string? word, string? script = null)
    {
        var token = (word ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(token))
            return (null, null);

        var resolved = AuthoritativeHelpResolver.ResolveToken(token, languageHelp, functionRegistry);
        if (resolved is not null)
            return (AuthoritativeHelpResolver.ScaleDownHeaders(resolved.Content), resolved.Kind);

        if (!string.IsNullOrWhiteSpace(script))
        {
            var declaration = ScriptDeclarationIndex.FindInScript(script, token);
            if (declaration is not null)
            {
                var markdown = $"#### Declaration `{declaration.Name}`\n- **Line**: {declaration.Line}";
                return (markdown, "declaration");
            }
        }

        return (null, null);
    }
}
