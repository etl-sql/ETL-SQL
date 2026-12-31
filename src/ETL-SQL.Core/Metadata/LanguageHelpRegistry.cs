using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Interfaces;

namespace ETL_SQL.Core.Metadata;

public class LanguageHelpRegistry : ILanguageHelpRegistry
{
    private readonly Dictionary<string, string> _topLevelHelp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _subTopicHelp = new(StringComparer.OrdinalIgnoreCase);

    public LanguageHelpRegistry()
    {
        LoadResources();
        RegisterReferenceAliases();
    }

    private void LoadResources()
    {
        var assembly = typeof(LanguageHelpRegistry).Assembly;
        var resourceNames = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("ETL_SQL.Core.Resources.Help.") && n.EndsWith(".md"));

        foreach (var name in resourceNames)
        {
            // Format: ETL_SQL.Core.Resources.Help.Category.Topic.md
            // Or: ETL_SQL.Core.Resources.Help.Category.Topic.SubTopic.md
            var parts = name.Replace("ETL_SQL.Core.Resources.Help.", "").Replace(".md", "").Split('.');
            if (parts.Length < 2) continue;

            var category = parts[0]; // e.g. Keywords, Visuals
            var topic = parts[1];    // e.g. SELECT, BAR
            var subTopic = parts.Length > 2 ? parts[2] : null;

            using var stream = assembly.GetManifestResourceStream(name);
            if (stream == null) continue;
            using var reader = new System.IO.StreamReader(stream);
            var content = reader.ReadToEnd();

            string? mappedTopic = null;
            string? mappedSubTopic = null;

            switch (category.ToUpperInvariant())
            {
                case "SNIPPETS":
                    // Snippet markdown is consumed by SnippetLibrary, not the help system
                    continue;
                case "KEYWORDS":
                    mappedTopic = topic;
                    mappedSubTopic = subTopic;
                    break;
                case "SET":
                    mappedTopic = "SET";
                    mappedSubTopic = NormalizeSetSubTopic(topic);
                    break;
                case "VISUALS":
                    mappedTopic = "VISUAL";
                    mappedSubTopic = topic;
                    break;
                case "CONNECTORS":
                    mappedTopic = "CONNECTION";
                    mappedSubTopic = topic;
                    break;
                case "VARIABLES":
                    mappedTopic = "VARIABLES";
                    mappedSubTopic = topic;
                    break;
                case "FUNCTIONS":
                    mappedTopic = "FUNCTION";
                    mappedSubTopic = topic;
                    break;
                case "OPERATIONS":
                    mappedTopic = topic;
                    mappedSubTopic = subTopic;
                    break;
                case "REPORT":
                    mappedTopic = "REPORT";
                    mappedSubTopic = topic;
                    break;
                case "ALGORITHMS":
                    mappedTopic = "TRANSFORM";
                    mappedSubTopic = topic;
                    break;
                default:
                    mappedTopic = topic;
                    mappedSubTopic = subTopic;
                    break;
            }

            if (mappedTopic != null)
            {
                // Only text read here (embedded resources) earns trusted-documentation status.
                ETL_SQL.Core.Common.TrustedDocumentation.RegisterEmbedded(content);
                // If the subtopic is INDEX, it's actually the help for the topic itself
                if (string.Equals(mappedSubTopic, "INDEX", StringComparison.OrdinalIgnoreCase))
                {
                    RegisterHelp(mappedTopic, content, null);
                }
                else
                {
                    RegisterHelp(mappedTopic, content, mappedSubTopic);
                    if (mappedTopic == "SET" && mappedSubTopic == "BATCHSIZE")
                        RegisterHelp("SET", content, "BATCH_SIZE");
                    if (mappedTopic == "SET" && mappedSubTopic == "MAX_GROUPING_SETS")
                        RegisterHelp("SET", content, "SET_CUBE_LIMIT");
                    if (mappedTopic == "VISUAL" && string.Equals(mappedSubTopic, "CHART", StringComparison.OrdinalIgnoreCase))
                        RegisterHelp(mappedTopic, content, "CUSTOM");
                    // Preserve direct keyword lookup (e.g. HELP BULK) when a compound keyword
                    // (e.g. BULK.INSERT) is embedded under Keywords without a separate parent page.
                    if (category.Equals("KEYWORDS", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(mappedSubTopic)
                        && !_topLevelHelp.ContainsKey(mappedTopic))
                    {
                        RegisterHelp(mappedTopic, content, null);
                    }
                }
            }
        }
    }

    private void RegisterReferenceAliases()
    {
        foreach (var (verb, page) in new[] { ("COPY", "COPY"), ("COMPRESS", "COMPRESS"), ("DECOMPRESS", "COMPRESS"),
                     ("ENCRYPT", "ENCRYPT"), ("DECRYPT", "ENCRYPT"), ("DELETE", "FILE"), ("RENAME", "FILE") })
        {
            if (_topLevelHelp.TryGetValue(page, out var content))
            {
                RegisterHelp(verb, content, "FILE");
                if (verb is "DECOMPRESS" or "DECRYPT") _topLevelHelp.TryAdd(verb, content);
            }
        }

        if (_topLevelHelp.TryGetValue("DIRECTORY", out var directory))
            foreach (var verb in new[] { "CREATE", "DELETE", "COPY", "MOVE", "RENAME", "COMPRESS", "ENCRYPT", "DECRYPT" })
                RegisterHelp(verb, directory, "DIRECTORY");

        if (_subTopicHelp.TryGetValue("SET", out var settings))
        {
            if (settings.TryGetValue("MAX_SMTP_EMAILS", out var smtp))
                settings["MAX_SMTP_EMAILS_PER_SCRIPT"] = smtp;
            if (_topLevelHelp.TryGetValue("SET", out var overview))
            {
                // A focused page takes precedence when one is added.
                foreach (var option in new[]
                {
                    "INTERACTIVE_MODE", "PERSIST", "TELEMETRY", "CASE_SENSITIVE", "MAX_MESSAGES",
                    "MAX_SESSION_SIZE", "MAX_INTERNAL_OPERATIONS", "MAX_RECURSIVE_DEPTH", "MAX_IN_MEMORY_BATCHES",
                    "OPERATOR_MEMORY_GRANT", "CONNECTION_PREVIEW_LIMIT", "DATA_QUALITY_DRY_RUN", "TRUNCATE_STRING",
                    "SKIP_ERROR", "LINEAGE", "LINEAGE_NAMESPACE", "LINEAGE_IMPORT_CATALOG",
                    "SCRIPT_HASH_POLICY", "TEMPLATE_PATH"
                })
                    settings.TryAdd(option, overview);
            }
            if (settings.TryGetValue("ALLOW_FILE_OPERATIONS", out var operations))
                settings.TryAdd("MAX_FILE_OPERATIONS", operations);
        }

        foreach (var verb in new[] { "MOVE", "SPLIT", "SIGN" })
            if (GetHelp(verb, "FILE") is { } page) _topLevelHelp.TryAdd(verb, page);
        if (GetHelp("SIGN", "FILE") is { } signature)
            RegisterHelp("VERIFY", signature, "FILE");
    }

    private static string NormalizeSetSubTopic(string filenameWithoutExtension)
    {
        var name = filenameWithoutExtension.StartsWith("set-", StringComparison.OrdinalIgnoreCase)
            ? filenameWithoutExtension[4..]
            : filenameWithoutExtension;
        return name.Replace('-', '_').ToUpperInvariant();
    }

    public void RegisterHelp(string topic, string helpText, string? subTopic = null)
    {
        if (string.IsNullOrEmpty(subTopic))
        {
            _topLevelHelp[topic] = helpText;
        }
        else
        {
            if (!_subTopicHelp.TryGetValue(topic, out var subs))
            {
                subs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _subTopicHelp[topic] = subs;
            }
            subs[subTopic] = helpText;
        }
    }

    public string? GetHelp(string topic, string? subTopic = null)
    {
        if (string.IsNullOrEmpty(subTopic))
        {
            if (_topLevelHelp.TryGetValue(topic, out var help)) return help;

            // Fallback: if user asked for a subtopic directly (e.g. HELP SELECT)
            foreach (var subDict in _subTopicHelp.Values)
            {
                if (subDict.TryGetValue(topic, out var subHelp)) return subHelp;
            }

            return null;
        }

        if (_subTopicHelp.TryGetValue(topic, out var subs) && subs.TryGetValue(subTopic, out var helpText))
        {
            return helpText;
        }

        return null;
    }

    public string? GetTopLevelHelp(string topic) =>
        _topLevelHelp.TryGetValue(topic, out var help) ? help : null;

    public IEnumerable<string> GetTopics() => _topLevelHelp.Keys.Concat(_subTopicHelp.Keys).Distinct();

    public IEnumerable<string> GetSubTopics(string topic)
    {
        if (_subTopicHelp.TryGetValue(topic, out var subs)) return subs.Keys;
        return Enumerable.Empty<string>();
    }
}
