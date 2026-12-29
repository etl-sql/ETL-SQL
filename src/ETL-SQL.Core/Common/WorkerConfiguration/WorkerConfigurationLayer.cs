using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using ETL_SQL.Core.Governance;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;

namespace ETL_SQL.Common.WorkerConfiguration;

/// <summary>How a layer encodes an explicitly empty list.</summary>
internal enum WorkerLayerFormat
{
    /// <summary>A JSON document: only <c>[]</c> is an empty list; <c>{}</c>, <c>null</c> and <c>""</c> are malformed.</summary>
    Json,
    /// <summary>Flat key/value pairs (environment, overrides, policy, registry): a null or empty value is an empty list.</summary>
    Values,
}

/// <summary>
/// One configuration layer of the worker installation, read on its own (never merged). Layers are
/// built only by <see cref="WorkerConfigurationLayers"/>; the layer kind is the only provenance
/// label a projection carries, so no caller-supplied text reaches a diagnostic.
/// </summary>
public sealed class WorkerConfigurationLayer
{
    internal WorkerConfigurationLayer(WorkerSettingSources kind, IConfigurationProvider provider, WorkerLayerFormat format,
        JsonElement? document = null, ImmutableArray<string> collidedKeys = default)
    {
        if (kind == WorkerSettingSources.None || (kind & (kind - 1)) != 0)
            throw new ArgumentException("A layer has exactly one source kind.", nameof(kind));
        Kind = kind;
        Provider = provider;
        Format = format;
        Document = document;
        CollidedKeys = collidedKeys.IsDefault ? [] : collidedKeys;
    }

    public WorkerSettingSources Kind { get; }

    /// <summary>The trusted provenance label: the source kind's name.</summary>
    public string Name => Kind.ToString();

    internal IConfigurationProvider Provider { get; }
    internal WorkerLayerFormat Format { get; }
    internal JsonElement? Document { get; }

    /// <summary>
    /// Keys that two or more input entries of this one layer named after normalization (case,
    /// <c>__</c>). Only one of them survives in <see cref="Provider"/>, so the projector refuses any
    /// contract field they touch instead of trusting whichever entry happened to be copied last.
    /// </summary>
    internal ImmutableArray<string> CollidedKeys { get; }
}

/// <summary>A worker configuration file that cannot be read as configuration.</summary>
public sealed class WorkerConfigurationSourceException(WorkerSettingSources kind)
    : InvalidOperationException($"The worker's {kind} configuration file is not valid JSON configuration.")
{
    public WorkerSettingSources Kind { get; } = kind;
}

/// <summary>
/// Builds the worker installation's layers in host precedence order (installer defaults, registry,
/// appsettings.json, installed secrets, environment, overrides, enterprise policy), reusing the
/// host's layering helpers. Each JSON file is read once; its provider and its shape evidence come
/// from the same bytes. Values are read raw: nothing here decrypts <c>ENC:</c> values.
/// </summary>
public static class WorkerConfigurationLayers
{
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private static readonly JsonDocumentOptions ConfigurationJson = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static IReadOnlyList<WorkerConfigurationLayer> ForInstallation(
        string directory,
        IReadOnlyDictionary<string, string?> environment,
        IReadOnlyDictionary<string, string?>? overrides = null,
        EffectiveEnterprisePolicy? policy = null,
        IInstallerRegistry? registry = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(environment);

        var builder = new ConfigurationBuilder()
            .AddJsonFile(Path.GetFullPath(Path.Combine(directory, "appsettings.json")), optional: true, reloadOnChange: false)
            .AddInstallerLayers(directory, registry)
            .AddInstalledSecrets(directory);

        var layers = new List<WorkerConfigurationLayer>();
        foreach (var source in builder.Sources)
        {
            switch (source)
            {
                case JsonConfigurationSource json:
                    {
                        var kind = Path.GetFileName(json.Path) switch
                        {
                            var name when string.Equals(name, ConfigurationExtensions.DefaultsFileName, StringComparison.OrdinalIgnoreCase)
                                => WorkerSettingSources.Defaults,
                            var name when string.Equals(name, ConfigurationExtensions.InstalledSecretsFileName, StringComparison.OrdinalIgnoreCase)
                                => WorkerSettingSources.InstalledSecrets,
                            _ => WorkerSettingSources.Operator,
                        };
                        var file = (json.FileProvider ?? builder.GetFileProvider()).GetFileInfo(json.Path ?? string.Empty);
                        if (!file.Exists || file.PhysicalPath is null)
                        {
                            if (json.Optional) continue;
                            throw new WorkerConfigurationSourceException(kind);
                        }
                        layers.Add(FromJson(kind, File.ReadAllBytes(file.PhysicalPath)));
                        break;
                    }
                case InstallerRegistryConfigurationSource registrySource:
                    {
                        var provider = registrySource.Build(builder);
                        provider.Load();
                        layers.Add(new WorkerConfigurationLayer(WorkerSettingSources.Registry, provider, WorkerLayerFormat.Values));
                        break;
                    }
                default:
                    throw new InvalidOperationException("Unclassified worker configuration source.");
            }
        }

        // Environment names use "__" for ":"; two names that normalize to one key are a collision.
        layers.Add(FromValues(WorkerSettingSources.Environment, environment, normalizeSeparators: true));
        if (overrides is { Count: > 0 })
            layers.Add(FromValues(WorkerSettingSources.Override, overrides));
        if (policy is { IsAvailable: true })
            layers.Add(FromValues(WorkerSettingSources.Policy, policy.ConfigurationValues));
        return layers;
    }

    /// <summary>
    /// The current process environment, as a dictionary for <see cref="ForInstallation"/>. Names are
    /// kept exactly as the OS reports them (distinct on Linux even when they differ only in case), so
    /// the layer builder sees, and refuses, names that collide as configuration keys.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> ProcessEnvironment()
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key) result[key] = entry.Value as string;
        }
        return result;
    }

    /// <summary>
    /// A layer over flat key/value pairs (environment, overrides, policy, fixtures). Two pairs whose
    /// keys are one configuration key (case is ignored, as configuration ignores it) are recorded as
    /// a collision before either is discarded; the projector refuses any contract field they touch.
    /// </summary>
    public static WorkerConfigurationLayer FromValues(
        WorkerSettingSources kind, IEnumerable<KeyValuePair<string, string?>> values) =>
        FromValues(kind, values, normalizeSeparators: false);

    internal static WorkerConfigurationLayer FromValues(
        WorkerSettingSources kind, IEnumerable<KeyValuePair<string, string?>> values, bool normalizeSeparators)
    {
        ArgumentNullException.ThrowIfNull(values);
        var copy = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var collided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, value) in values)
        {
            var key = normalizeSeparators
                ? rawKey.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal)
                : rawKey;
            if (!copy.TryAdd(key, value)) collided.Add(key);
        }
        var provider = new ConfigurationBuilder().AddInMemoryCollection(copy).Build().Providers.Single();
        return new WorkerConfigurationLayer(kind, provider, WorkerLayerFormat.Values,
            collidedKeys: [.. collided.Order(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>
    /// A layer over one JSON configuration document. The provider and the shape evidence are built
    /// from the same bytes.
    /// </summary>
    public static WorkerConfigurationLayer FromJson(WorkerSettingSources kind, ReadOnlyMemory<byte> json)
    {
        IConfigurationProvider provider;
        JsonElement document;
        try
        {
            // The configuration reader accepts a UTF-8 byte order mark; the document parser does not.
            var body = json.Span.StartsWith(Utf8Bom) ? json[Utf8Bom.Length..] : json;
            // The configuration reader would replace invalid bytes with U+FFFD, making a corrupt
            // file indistinguishable from one that holds that character: refuse it instead.
            if (!System.Text.Unicode.Utf8.IsValid(body.Span)) throw new WorkerConfigurationSourceException(kind);
            using (var parsed = JsonDocument.Parse(body, ConfigurationJson))
                document = parsed.RootElement.Clone();
            var stream = new MemoryStream(json.ToArray(), writable: false);
            provider = new ConfigurationBuilder().AddJsonStream(stream).Build().Providers.Single();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException)
        {
            // The parser's message can quote file content: never propagate it.
            throw new WorkerConfigurationSourceException(kind);
        }
        return new WorkerConfigurationLayer(kind, provider, WorkerLayerFormat.Json, document);
    }
}
