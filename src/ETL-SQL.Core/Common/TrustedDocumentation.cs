using System;
using System.Collections.Generic;

namespace ETL_SQL.Core.Common;

/// <summary>
/// Documentation text whose provenance is verified as an immutable embedded resource of this
/// assembly. It is the only input that <c>ILogger.WriteStaticDocumentation</c> accepts, because it
/// is the only text allowed to skip credential-pattern redaction (so static option labels such as
/// <c>PASSWORD: ...</c> stay readable).
/// </summary>
/// <remarks>
/// Trust is not asserted by a caller. <see cref="TryCreate"/> succeeds only when the exact text was
/// registered by the embedded-resource loaders (<c>LanguageHelpRegistry</c> and the built-in
/// snippets in <c>SnippetLibrary</c>). User snippets, runtime registry prose, connector metadata,
/// runtime option listings and any concatenation or edit of embedded text are not in that set, so
/// they fall back to ordinary redaction. There is no way to combine two values into a trusted one.
/// </remarks>
public sealed class TrustedDocumentation
{
    private static readonly object Gate = new();
    private static readonly HashSet<string> EmbeddedTexts = new(StringComparer.Ordinal);

    private TrustedDocumentation(string text) => Text = text;

    /// <summary>The verified embedded text.</summary>
    public string Text { get; }

    /// <summary>
    /// Returns trusted documentation only when <paramref name="text"/> is exactly an embedded
    /// resource text recorded at load time; otherwise returns <see langword="null"/>.
    /// </summary>
    public static TrustedDocumentation? TryCreate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        lock (Gate)
            return EmbeddedTexts.Contains(text) ? new TrustedDocumentation(text) : null;
    }

    /// <summary>Records text read from an embedded resource. Callable only inside this assembly.</summary>
    internal static void RegisterEmbedded(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (Gate)
            EmbeddedTexts.Add(text);
    }
}
