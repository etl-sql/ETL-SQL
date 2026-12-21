using System.Net;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using ETL_SQL.Core.Common;

namespace ETL_SQL.Common;

/// <summary>
/// Removes HTTP query values from log text. A host cannot know whether a query value is sensitive, so
/// every value is masked and only parameter names stay readable.
/// </summary>
public static partial class RequestQueryMask
{
    private const int WholeWordLength = 4;

    [GeneratedRegex(@"(?<=\S)\?\S+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex QueryInTarget();

    /// <summary><c>?a=1&amp;b</c> becomes <c>?a=********&amp;********</c>: a part without '=' may itself be the value.</summary>
    public static string MaskQuery(string query)
    {
        var parts = query.TrimStart('?').Split('&').Select(part =>
        {
            var equals = part.IndexOf('=');
            return part.Length == 0 ? part
                : equals <= 0 ? SecretRedactor.Mask
                : part[..(equals + 1)] + (equals + 1 < part.Length ? SecretRedactor.Mask : "");
        });
        return (query.StartsWith('?') ? "?" : "") + string.Join('&', parts);
    }

    /// <summary>
    /// Masks the current request's query, and each of its values in raw, decoded and re-encoded form.
    /// With <paramref name="requestTargets"/> (web server categories) any query in a request target is
    /// masked too, which covers requests rejected before they exist. <paramref name="shortValues"/> also
    /// masks values under four characters where they stand as whole words.
    /// </summary>
    public static string MaskText(string text, string? query, bool requestTargets = false, bool shortValues = true)
    {
        if (text.Length == 0) return text;
        if (!string.IsNullOrEmpty(query) && query != "?")
        {
            text = text.Replace(query, MaskQuery(query), StringComparison.Ordinal);
            foreach (var value in Values(query))
            {
                if (value.Length >= WholeWordLength)
                    text = text.Replace(value, SecretRedactor.Mask, StringComparison.OrdinalIgnoreCase);
                else if (shortValues && text.Contains(value, StringComparison.OrdinalIgnoreCase))
                    text = Regex.Replace(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(value)}(?![\p{{L}}\p{{N}}])",
                        SecretRedactor.Mask, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
        }
        return requestTargets ? QueryInTarget().Replace(text, match => MaskQuery(match.Value)) : text;
    }

    private static IEnumerable<string> Values(string query)
    {
        var forms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in query.TrimStart('?').Split('&'))
        {
            var raw = part.IndexOf('=') is > 0 and var equals ? part[(equals + 1)..] : part;
            var decoded = Uri.UnescapeDataString(raw.Replace('+', ' '));
            forms.UnionWith([raw, decoded, Uri.UnescapeDataString(raw), Uri.EscapeDataString(decoded), WebUtility.UrlEncode(decoded),
                WebUtility.HtmlEncode(decoded), JavaScriptEncoder.Default.Encode(decoded)]);
            // Path-style encoding leaves '/' and ':' readable.
            forms.Add(Uri.EscapeDataString(decoded).Replace("%2F", "/", StringComparison.Ordinal).Replace("%3A", ":", StringComparison.Ordinal));
        }
        return forms.Where(form => form.Any(char.IsLetterOrDigit) || form.Trim('*', ' ').Length >= WholeWordLength)
            .OrderByDescending(form => form.Length);
    }
}
