using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>
/// One script a bound run may include: its canonical name, the SHA-256 of its text and, in an execution snapshot,
/// the text itself as admission captured it. The run executes that text and never reopens the source.
/// </summary>
public readonly record struct BoundArtifact(string CanonicalName, string Sha256, string? Text = null);

/// <summary>
/// Record 46a B-1..B-3: the scripts a hosted run may include, fixed at admission. While a manifest is attached, an
/// included script runs only if it is listed under the name the run resolves it to and its text has the listed
/// digest. Anything else fails before any of it runs. With no manifest attached (standalone and legacy runs) nothing
/// is checked here. When the manifest carries the captured texts (an execution snapshot), the run executes those
/// texts: a source changed or removed after admission affects the next run, not this one.
/// </summary>
public sealed class ArtifactBinding
{
    private static readonly AsyncLocal<ArtifactBinding?> Attached = new();
    internal static readonly StringComparer NameComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Dictionary<string, string> _digests;
    private readonly Dictionary<string, string> _texts;

    /// <exception cref="ArgumentException">A captured text does not have its listed digest.</exception>
    public ArtifactBinding(IEnumerable<BoundArtifact> artifacts)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        _digests = new(NameComparer);
        _texts = new(NameComparer);
        foreach (var artifact in artifacts)
        {
            var name = Canonical(artifact.CanonicalName);
            var digest = artifact.Sha256.ToLowerInvariant();
            _digests[name] = digest;
            if (artifact.Text is null) continue;
            if (!string.Equals(DigestOf(artifact.Text), digest, StringComparison.Ordinal))
                throw new ArgumentException("A captured script text does not match its digest.", nameof(artifacts));
            _texts[name] = artifact.Text;
        }
    }

    /// <summary>The bound run's manifest, or null when the run is not bound.</summary>
    public static ArtifactBinding? Current => Attached.Value;

    /// <summary>The listed artifacts, in canonical order, with their captured texts where the manifest has them.</summary>
    public IReadOnlyList<BoundArtifact> Artifacts =>
        _digests.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => new BoundArtifact(entry.Key, entry.Value, _texts.GetValueOrDefault(entry.Key)))
            .ToList();

    /// <summary>
    /// The text admission captured for <paramref name="canonicalName"/> in the attached snapshot, or null when no
    /// manifest is attached or it captured no text under that name. A run uses it in place of reading the source.
    /// </summary>
    public static string? AdmittedText(string canonicalName) =>
        Attached.Value is { } binding && binding._texts.TryGetValue(Canonical(canonicalName), out var text) ? text : null;

    /// <summary>Attaches <paramref name="binding"/> for the current flow until the returned scope is disposed.</summary>
    public static IDisposable Attach(ArtifactBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var previous = Attached.Value;
        Attached.Value = binding;
        return new Scope(previous);
    }

    /// <summary>The SHA-256 of an included script's text, as both admission and the run compute it.</summary>
    public static string DigestOf(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>
    /// The digest a bound attempt is authorized under: the script's own SHA-256 when it includes
    /// nothing, otherwise the SHA-256 of the script bytes followed by the canonical manifest.
    /// </summary>
    public static string ComposeDigest(ReadOnlySpan<byte> script, ArtifactBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding._digests.Count == 0) return Convert.ToHexString(SHA256.HashData(script)).ToLowerInvariant();
        var manifest = new StringBuilder();
        foreach (var artifact in binding.Artifacts)
            manifest.Append("script\t").Append(artifact.CanonicalName).Append('\t').Append(artifact.Sha256).Append('\n');
        var tail = Encoding.UTF8.GetBytes(manifest.ToString());
        var buffer = new byte[script.Length + 1 + tail.Length];
        script.CopyTo(buffer);
        tail.CopyTo(buffer, script.Length + 1);
        return Convert.ToHexString(SHA256.HashData(buffer)).ToLowerInvariant();
    }

    /// <summary>
    /// B-3: verifies the text an included script is about to run. Throws when a manifest is attached and the script
    /// is not listed under <paramref name="canonicalName"/>, or its text is not the admitted text.
    /// </summary>
    public static void VerifyIncluded(string canonicalName, string text)
    {
        var binding = Attached.Value;
        if (binding is null) return;
        if (!binding._digests.TryGetValue(Canonical(canonicalName), out var expected))
            throw new ExecutionException(
                "RUN SCRIPT refused: the included script is not bound to this hosted run. Hosted runs include only scripts fixed at admission.");
        if (!string.Equals(expected, DigestOf(text), StringComparison.Ordinal))
            throw new ExecutionException(
                "RUN SCRIPT refused: the included script changed after this hosted run was admitted. It was not run.");
    }

    /// <summary>File paths compare in their full form; bundle URIs and other names compare as given.</summary>
    private static string Canonical(string name) =>
        name.Contains("://", StringComparison.Ordinal) ? name : System.IO.Path.GetFullPath(name);

    private sealed class Scope(ArtifactBinding? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Attached.Value = previous;
        }
    }
}
