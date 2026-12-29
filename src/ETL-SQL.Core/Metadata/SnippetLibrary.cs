using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ETL_SQL.Core.Metadata;

public record SnippetDef(
    string Trigger,
    string Label,
    string Description,
    string TuiBody,
    string LspBody,
    bool IsBuiltIn = true
);

public class SnippetLibrary
{
    private static string? _userSnippetsPath;
    private static readonly Lazy<SnippetLibrary> _instance = new(() => new SnippetLibrary());
    public static SnippetLibrary Instance => _instance.Value;

    private readonly Lazy<(IReadOnlyList<SnippetDef> Snippets, IReadOnlyList<string> Skipped)> _lazySnippets;

    // Call once at startup (before Instance is first accessed) to enable user snippets.
    public static void Initialize(string? userSnippetsPath)
    {
        _userSnippetsPath = userSnippetsPath;
    }

    public SnippetLibrary()
    {
        _lazySnippets = new(() => Load(_userSnippetsPath));
    }

    public SnippetLibrary(string? userSnippetsPath)
    {
        _lazySnippets = new(() => Load(userSnippetsPath));
    }

    public IReadOnlyList<SnippetDef> GetAll() => _lazySnippets.Value.Snippets;

    /// <summary>
    /// User snippet files that were not loaded, each as "file name: reason", so HELP SNIPPETS can
    /// say why a snippet the user wrote is missing.
    /// </summary>
    public IReadOnlyList<string> SkippedUserFiles => _lazySnippets.Value.Skipped;

    public IEnumerable<SnippetDef> GetByPrefix(string prefix) =>
        _lazySnippets.Value.Snippets.Where(s => s.Trigger.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static (IReadOnlyList<SnippetDef> Snippets, IReadOnlyList<string> Skipped) Load(string? userSnippetsPath)
    {
        var skipped = new List<string>();
        var assembly = typeof(SnippetLibrary).Assembly;
        var names = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("ETL_SQL.Core.Resources.Help.Snippets.") && n.EndsWith(".md"));

        var result = new List<SnippetDef>();
        foreach (var name in names)
        {
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream == null) continue;
            using var reader = new StreamReader(stream);
            var def = ParseSnippet(reader.ReadToEnd());
            if (def != null)
            {
                // Embedded built-ins only; user snippet files never earn trusted status.
                ETL_SQL.Core.Common.TrustedDocumentation.RegisterEmbedded(def.Description);
                ETL_SQL.Core.Common.TrustedDocumentation.RegisterEmbedded(def.TuiBody);
                result.Add(def);
            }
        }

        // User snippets: any .md file in the configured directory is loaded and merged.
        // User snippets with the same trigger as a built-in override the built-in.
        if (!string.IsNullOrWhiteSpace(userSnippetsPath) && Directory.Exists(userSnippetsPath))
        {
            foreach (var file in Directory.EnumerateFiles(userSnippetsPath, "*.md", SearchOption.TopDirectoryOnly))
            {
                SnippetDef? def;
                string? reason;
                try
                {
                    def = TryParseSnippet(File.ReadAllText(file), out reason);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped.Add($"{ETL_SQL.Core.Common.LogSanitizer.Clean(Path.GetFileName(file))}: could not be read ({ex.GetType().Name})");
                    continue;
                }
                if (def == null)
                {
                    skipped.Add($"{ETL_SQL.Core.Common.LogSanitizer.Clean(Path.GetFileName(file))}: {ETL_SQL.Core.Common.LogSanitizer.Clean(reason ?? "invalid snippet")}");
                    continue;
                }
                def = def with { IsBuiltIn = false };
                var existing = result.FindIndex(s => s.Trigger.Equals(def.Trigger, StringComparison.OrdinalIgnoreCase));
                if (existing >= 0)
                    result[existing] = def;
                else
                    result.Add(def);
            }
        }

        return (result.OrderBy(s => s.Trigger).ToList(), skipped);
    }

    /// <summary>
    /// A trigger is <c>$</c> followed by a letter and then letters, digits, <c>_</c> or <c>-</c>.
    /// It must be a single token so it can be typed, completed, and named in HELP SNIPPETS.
    /// </summary>
    public static bool IsValidTrigger(string? trigger) =>
        !string.IsNullOrEmpty(trigger) && TriggerPattern.IsMatch(trigger);

    private static readonly Regex TriggerPattern = new(@"^\$[A-Za-z][A-Za-z0-9_\-]*$", RegexOptions.CultureInvariant);

    public static SnippetDef? ParseSnippet(string content) => TryParseSnippet(content, out _);

    /// <summary>
    /// Parses and structurally validates a snippet: front matter, trigger grammar and placeholder
    /// structure. Returns <see langword="null"/> and a reason when the definition is rejected.
    /// </summary>
    public static SnippetDef? TryParseSnippet(string content, out string? reason)
    {
        reason = null;
        if (!content.StartsWith("---"))
        {
            reason = "no snippet front matter (--- trigger/description ---)";
            return null;
        }

        var end = content.IndexOf("\n---", 3);
        if (end < 0)
        {
            reason = "no snippet front matter (--- trigger/description ---)";
            return null;
        }

        var frontmatter = content.Substring(3, end - 3).Trim();
        var body = content.Substring(end + 4).TrimStart('\r', '\n');

        string? trigger = null, label = null, description = null;
        foreach (var rawLine in frontmatter.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("trigger:"))
                trigger = line.Substring("trigger:".Length).Trim();
            else if (line.StartsWith("label:"))
                label = line.Substring("label:".Length).Trim();
            else if (line.StartsWith("description:"))
                description = line.Substring("description:".Length).Trim();
        }

        if (trigger == null || label == null)
        {
            reason = "no snippet front matter (--- trigger/description ---)";
            return null;
        }

        if (!IsValidTrigger(trigger))
        {
            reason = "invalid trigger (use $ followed by a letter, then letters, digits, _ or -)";
            return null;
        }

        var tuiBody = body.TrimEnd();
        var placeholderError = ValidatePlaceholders(tuiBody);
        if (placeholderError != null)
        {
            reason = placeholderError;
            return null;
        }

        var lspBody = ConvertToLspTabStops(tuiBody);
        return new SnippetDef(trigger, label, description ?? label, tuiBody, lspBody);
    }

    /// <summary>
    /// Placeholders are «name» pairs: balanced, never nested, never empty or whitespace-only.
    /// </summary>
    public static string? ValidatePlaceholders(string body)
    {
        var open = false;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '«')
            {
                if (open) return "nested placeholder";
                open = true;
                start = i + 1;
            }
            else if (c == '»')
            {
                if (!open) return "unbalanced placeholder";
                if (string.IsNullOrWhiteSpace(body.Substring(start, i - start))) return "empty placeholder";
                open = false;
            }
        }

        return open ? "unbalanced placeholder" : null;
    }
    // «placeholder text» → ${N:placeholder text}
    public static string ConvertToLspTabStops(string body)
    {
        int n = 0;
        return Regex.Replace(body, @"«([^»]*)»", m => $"${{{++n}:{m.Groups[1].Value}}}");
    }
}
