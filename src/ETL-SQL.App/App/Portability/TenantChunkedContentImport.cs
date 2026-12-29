using System.Security.Cryptography;
using System.Text;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Portability;
using ETL_SQL.Core.Storage;

namespace ETL_SQL.App.Portability;

/// <summary>Receives a bundle's large content after every chunk of it has been verified (SA34).</summary>
public interface IChunkedContentTarget
{
    /// <summary>Writes one piece of verified content. Never called for content that failed a check.</summary>
    Task WriteAsync(TenantChunkedContent content, Stream plaintext, CancellationToken ct);
}

/// <summary>
/// Writes imported content into the target's artifact storage, in the Datasets area under
/// <c>portability/imported/</c>, named by a hash of its stable id. The tenant scope is chosen
/// explicitly at construction: <see cref="ForTenant"/> writes through the target tenant's partition,
/// and only <see cref="ForUnboundTarget"/> (a single-tenant install) writes to unscoped storage.
/// Re-importing the same content for the same tenant replaces it, which a resumed import relies on.
/// </summary>
public sealed class ArtifactStorageChunkedContentTarget : IChunkedContentTarget
{
    private readonly IArtifactStorage storage;

    private ArtifactStorageChunkedContentTarget(IArtifactStorage storage) => this.storage = storage;

    public static ArtifactStorageChunkedContentTarget ForTenant(ITenantArtifactStorageFactory storage, TenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(tenant);
        return new(storage.ForTenant(tenant));
    }

    public static ArtifactStorageChunkedContentTarget ForUnboundTarget(IArtifactStorage storage) =>
        new(storage ?? throw new ArgumentNullException(nameof(storage)));

    public static string PathFor(string stableId) =>
        "portability/imported/" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stableId))).ToLowerInvariant() + ".content";

    public Task WriteAsync(TenantChunkedContent content, Stream plaintext, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        return storage.WriteAsync(ArtifactArea.Datasets, PathFor(content.StableId), plaintext, overwrite: true, ct);
    }
}

/// <summary>
/// Where an import reads a bundle's chunks (the export's companion object store) and where the
/// reassembled content goes.
/// </summary>
public sealed record TenantChunkedContentImport(
    ObjectNativeArtifactStorage Source,
    IChunkedContentTarget Target,
    ITenantChunkProtector? Protector = null);

/// <summary>
/// Reassembles and verifies every chunked content item into local staging files before anything is
/// written to the target. Disposing deletes the staging directory.
/// </summary>
internal sealed class StagedChunkedContent : IAsyncDisposable
{
    private readonly string _directory;
    private readonly List<(TenantChunkedContent Content, string File)> _items = [];

    private StagedChunkedContent(string directory) => _directory = directory;

    public int Count => _items.Count;

    /// <summary>
    /// Returns the staged content, or a refusal when any chunk is missing, tampered with, out of
    /// order, or outside its content's location. Nothing is written to the target here.
    /// </summary>
    public static async Task<(StagedChunkedContent? Staged, string? Refusal)> StageAsync(
        TenantBundleManifest manifest, TenantChunkedContentImport import, CancellationToken ct)
    {
        var contents = manifest.ChunkedContent ?? [];
        var duplicate = contents.GroupBy(c => c.StableId, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            return (null, $"The bundle indexes content '{duplicate.Key}' more than once.");

        // Only content the inventory declares as included, with the same length, hash and owning
        // tenant, is imported; an index the inventory does not account for is refused, not skipped.
        var inventory = (manifest.Inventory ?? []).GroupBy(i => i.StableId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var content in contents)
        {
            if (!inventory.TryGetValue(content.StableId, out var item)
                || item.Disposition != TenantInventoryDisposition.Included
                || item.ByteLength != content.TotalLength
                || !string.Equals(item.Sha256, content.ContentSha256, StringComparison.OrdinalIgnoreCase)
                || (item.SourceTenantId is not null
                    && !string.Equals(item.SourceTenantId, manifest.TenantExportIdentity, StringComparison.Ordinal)))
                return (null, $"Content '{content.StableId}' is not an included inventory item with the same " +
                    "length, hash and tenant. Nothing was applied.");
        }

        // Staged content is decrypted tenant data. On Unix the shared temp root is world-listable, so
        // the directory and every file in it are owner-only; on Windows %TEMP% is already per-user.
        var stagingPath = Path.Combine(Path.GetTempPath(), $"etlsql-tenant-import-{Guid.NewGuid():N}");
        var staged = new StagedChunkedContent(OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(stagingPath).FullName
            : Directory.CreateDirectory(stagingPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName);
        try
        {
            foreach (var content in contents)
            {
                if (!string.Equals(content.TenantId, manifest.TenantExportIdentity, StringComparison.Ordinal))
                    return await RefuseAsync(staged, $"Content '{content.StableId}' belongs to another tenant than the bundle.");

                var file = Path.Combine(staged._directory, $"{staged._items.Count:D6}.content");
                try
                {
                    var options = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None
                    };
                    if (!OperatingSystem.IsWindows())
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    await using var output = new FileStream(file, options);
                    await TenantChunkTransfer.ImportAsync(import.Source, content, output, import.Protector, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                {
                    return await RefuseAsync(staged, $"Content '{content.StableId}' failed verification: {ex.Message}");
                }
                staged._items.Add((content, file));
            }
            return (staged, null);
        }
        catch
        {
            await staged.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Writes every staged item to the target, in manifest order.</summary>
    public async Task WriteAsync(IChunkedContentTarget target, CancellationToken ct)
    {
        foreach (var (content, file) in _items)
        {
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            await target.WriteAsync(content, input, ct).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
        return ValueTask.CompletedTask;
    }

    private static async Task<(StagedChunkedContent?, string?)> RefuseAsync(StagedChunkedContent staged, string reason)
    {
        await staged.DisposeAsync().ConfigureAwait(false);
        return (null, reason + " Nothing was applied.");
    }
}
