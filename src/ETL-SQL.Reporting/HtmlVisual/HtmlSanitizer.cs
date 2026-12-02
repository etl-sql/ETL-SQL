using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Reporting.Semantics;

namespace ETL_SQL.Reporting.HtmlVisual;

/// <summary>
/// Validates and sanitizes HTML visual templates and CSS against the closed allowlists in
/// <see cref="ConstrainedHtmlPolicy"/>.
/// Operates at analysis/build time — invalid content is rejected with diagnostics,
/// not silently stripped at render time.
/// </summary>
public sealed class HtmlSanitizer
{
    /// <summary>
    /// Validates an HTML template against the element, attribute, and URL allowlists.
    /// Returns a list of violations. An empty list means the template is safe.
    /// </summary>
    public IReadOnlyList<SanitizationViolation> ValidateTemplate(string template)
    {
        return ConstrainedHtmlPolicy.ValidateTemplate(template)
            .Select(violation => new SanitizationViolation(
                Enum.TryParse<SanitizationCategory>(violation.Category, ignoreCase: true, out var category)
                    ? category : SanitizationCategory.Element,
                violation.Message,
                violation.Position))
            .ToList();
    }

    /// <summary>Counts element nodes in the authored template before row expansion.</summary>
    public int CountElementNodes(string template) => ConstrainedHtmlPolicy.CountElementNodes(template);

    /// <summary>
    /// Validates CSS content against the CSS security policy.
    /// Returns a list of violations.
    /// </summary>
    public IReadOnlyList<SanitizationViolation> ValidateCss(string css)
    {
        return ConstrainedHtmlPolicy.ValidateCss(css)
            .Select(violation => new SanitizationViolation(SanitizationCategory.Css, violation.Message, violation.Position))
            .ToList();
    }

    /// <summary>
    /// Scopes CSS selectors under a visual container ID.
    /// </summary>
    public string ScopeCss(string css, string visualContainerId)
    {
        return ConstrainedHtmlPolicy.ScopeCss(css, visualContainerId);
    }
}

public enum SanitizationCategory
{
    Element,
    Attribute,
    Url,
    Css
}

public sealed record SanitizationViolation(
    SanitizationCategory Category,
    string Message,
    int Position);
