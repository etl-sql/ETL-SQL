using System.Security.Cryptography;
using ETL_SQL.App.Portability;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Portability;
using ETL_SQL.Core.Storage;
using Xunit;

namespace ETL_SQL.Tests.Portability;

/// <summary>
/// SA34: a bundle's chunked content is reassembled and every chunk verified before anything is
/// written. A tampered, missing, reordered or misplaced chunk refuses the bundle with the content
/// target, the Portal and the Orchestrator all untouched.
/// </summary>
public sealed class TenantChunkedContentImportTests : IDisposable
{
    private const int ChunkSize = 64 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tenant-chunks-{Guid.NewGuid():N}");
    private readonly ObjectNativeArtifactStorage _companion = new(new InMemoryObjectStore(), new Authority());
    private readonly byte[] _content = Enumerable.Range(0, 200_000).Select(i => (byte)(i % 251)).ToArray();

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task VerifiedContentIsWrittenBeforeThePortalHalf()
    {
        var content = await ExportAsync();
        var bundle = await BundleAsync(content);
        var order = new List<string>();
        var target = new RecordingTarget(order);

        var result = await ImportAsync(bundle, new FakePortal(order), target);

        Assert.True(result.Applied, result.RefusalReason);
        Assert.Equal(["content:dataset:large", "portal"], order);
        Assert.Equal(_content, target.Written["dataset:large"]);
    }

    [Fact]
    public async Task ATamperedChunkRefusesWithNothingWritten()
    {
        var content = await ExportAsync();
        var victim = content.Chunks[1];
        var forged = new byte[victim.StoredLength];
        await using (var stream = new MemoryStream(forged))
            await _companion.PublishAsync(ArtifactArea.Datasets, victim.ArtifactPath, stream, fenceToken: 7, overwrite: true);

        await AssertRefusedAsync(await BundleAsync(content), "Stored chunk 1 does not match");
    }

    [Fact]
    public async Task AMissingChunkRefusesWithNothingWritten()
    {
        var content = await ExportAsync();
        var bundle = await BundleAsync(content);
        var empty = new ObjectNativeArtifactStorage(new InMemoryObjectStore(), new Authority());

        await AssertRefusedAsync(bundle, "Missing chunk", source: empty);
    }

    [Fact]
    public async Task ReorderedChunksRefuseWithNothingWritten()
    {
        var content = await ExportAsync();
        var swapped = content with
        {
            Chunks = [content.Chunks[1] with { Index = 0 }, content.Chunks[0] with { Index = 1 }, .. content.Chunks.Skip(2)]
        };

        await AssertRefusedAsync(await BundleAsync(swapped), "not contiguous");
    }

    [Fact]
    public async Task AChunkPathOutsideItsContentRefusesWithNothingWritten()
    {
        var content = await ExportAsync();
        // Another tenant's object at an otherwise valid-looking path.
        var foreign = content.Chunks[0] with { ArtifactPath = content.Chunks[0].ArtifactPath.Replace("tenant-acme", "tenant-other") };
        var edited = content with { Chunks = [foreign, .. content.Chunks.Skip(1)] };

        await AssertRefusedAsync(await BundleAsync(edited), "outside its content's location");
    }

    [Fact]
    public async Task ABundleWithChunksButNoChunkStoreIsRefused()
    {
        var bundle = await BundleAsync(await ExportAsync());
        var order = new List<string>();

        var result = await TenantBundleImporter.ImportAsync(bundle,
            new TenantImportOptions(new Dictionary<string, string>(), RequireSignature: false), new FakePortal(order));

        Assert.False(result.Applied);
        Assert.Contains("no chunk store", result.RefusalReason!, StringComparison.Ordinal);
        Assert.Empty(order);
    }

    [Fact]
    public async Task ADryRunVerifiesChunksAndWritesNothing()
    {
        var content = await ExportAsync();
        var bundle = await BundleAsync(content);
        var order = new List<string>();

        var result = await TenantBundleImporter.ImportAsync(bundle,
            new TenantImportOptions(new Dictionary<string, string>(), RequireSignature: false, DryRun: true), new FakePortal(order),
            chunkedContent: new TenantChunkedContentImport(_companion, new RecordingTarget(order)));

        Assert.Equal(TenantPortabilityExitCode.Ok, result.ExitCode);
        Assert.Empty(order);
    }

    [Fact]
    public async Task TheArtifactStorageTargetWritesIntoTheTargetTenantsDatasetsArea()
    {
        var content = await ExportAsync();
        var datasets = Directory.CreateDirectory(Path.Combine(_root, "datasets")).FullName;
        var storage = new TenantArtifactStorageFactory(new FileSystemArtifactStorage(
            new Dictionary<ArtifactArea, string> { [ArtifactArea.Datasets] = datasets }), requireExclusiveBackend: false);
        var target = ETL_SQL.Core.Multitenancy.TenantContext.FromVerifiedCredential("tenant-target");
        var other = ETL_SQL.Core.Multitenancy.TenantContext.FromVerifiedCredential("tenant-other");

        var result = await TenantBundleImporter.ImportAsync(await BundleAsync(content),
            new TenantImportOptions(new Dictionary<string, string>(), RequireSignature: false), new FakePortal([]),
            chunkedContent: new TenantChunkedContentImport(_companion,
                ArtifactStorageChunkedContentTarget.ForTenant(storage, target)));

        Assert.True(result.Applied, result.RefusalReason);
        var path = ArtifactStorageChunkedContentTarget.PathFor("dataset:large");
        Assert.Equal(_content, await storage.ForTenant(target).ReadAllBytesAsync(ArtifactArea.Datasets, path));
        Assert.False(await storage.ForTenant(other).ExistsAsync(ArtifactArea.Datasets, path));
    }

    [Fact]
    public async Task AChunkIndexTheInventoryDoesNotDeclareIsRefused()
    {
        var content = await ExportAsync();
        var undeclared = content with { StableId = "dataset:smuggled" };
        var order = new List<string>();

        var result = await ImportAsync(await BundleAsync(content, extra: undeclared), new FakePortal(order),
            new RecordingTarget(order));

        Assert.False(result.Applied);
        Assert.Contains(result.Findings, f => f.Code == "bundle.inventory.chunk-undeclared");
        Assert.Empty(order);
    }

    private async Task AssertRefusedAsync(string bundle, string reason, ObjectNativeArtifactStorage? source = null)
    {
        var order = new List<string>();
        var result = await ImportAsync(bundle, new FakePortal(order), new RecordingTarget(order), source);

        Assert.False(result.Applied);
        Assert.Equal(TenantPortabilityExitCode.BundleInvalid, result.ExitCode);
        Assert.Contains(reason, result.RefusalReason!, StringComparison.Ordinal);
        Assert.Empty(order);
    }

    private Task<TenantImportResult> ImportAsync(string bundle, FakePortal portal, RecordingTarget target,
        ObjectNativeArtifactStorage? source = null) =>
        TenantBundleImporter.ImportAsync(bundle, new TenantImportOptions(new Dictionary<string, string>(), RequireSignature: false), portal,
            chunkedContent: new TenantChunkedContentImport(source ?? _companion, target));

    private async Task<TenantChunkedContent> ExportAsync()
    {
        await using var input = new MemoryStream(_content, writable: false);
        var content = await TenantChunkTransfer.ExportAsync(_companion, "tenant-acme", "export-1", "dataset:large",
            input, fenceToken: 7, chunkSize: ChunkSize);
        Assert.True(content.Chunks.Count >= 3);
        return content;
    }

    private async Task<string> BundleAsync(TenantChunkedContent content, TenantChunkedContent? extra = null)
    {
        var payload = new TenantBundlePayload("catalog:portal-configuration", "catalog",
            "application/x-etlsql", "catalog/portal-configuration.etlsql", "CREATE FOLDER 'Sales';");
        var payloadHash = Convert.ToHexString(SHA256.HashData(payload.Content)).ToLowerInvariant();
        var point = TenantExportConsistencyCoordinator.Declare("tenant-acme", [new("portal", "r1")], [], 0, false,
            DateTimeOffset.Parse("2026-12-01T00:00:00Z"));
        var dir = Path.Combine(_root, $"bundle-{Guid.NewGuid():N}");
        await TenantBundleWriter.WriteAsync(dir, new TenantBundleRequest(
            "bundle-1", DateTimeOffset.Parse("2026-12-01T00:00:00Z"), "0.24.0", "Enterprise", "tenant-acme",
            TenantBundleExportMode.ConfigurationWithSelectedContent, point.Digest, [payload], [], [],
            DeclaredConsistencyPoint: point,
            Inventory:
            [
                new("catalog:portal-configuration", "catalog", TenantInventoryDisposition.Included,
                    payload.Content.Length, payloadHash, "user:owner", [], null, null, "tenant-acme"),
                new("dataset:large", "dataset", TenantInventoryDisposition.Included,
                    content.TotalLength, content.ContentSha256, "user:owner", [], null, null, "tenant-acme")
            ],
            ChunkedContent: extra is null ? [content] : [content, extra]));
        return dir;
    }

    private sealed class FakePortal(List<string> order) : IPortalConfigurationTarget
    {
        public Task<IReadOnlyList<PortalPlanEntry>> PlanAsync(
            string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PortalPlanEntry>>([]);

        public Task ApplyAsync(string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct)
        {
            order.Add("portal");
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingTarget(List<string> order) : IChunkedContentTarget
    {
        public Dictionary<string, byte[]> Written { get; } = [];

        public async Task WriteAsync(TenantChunkedContent content, Stream plaintext, CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            await plaintext.CopyToAsync(buffer, ct);
            Written[content.StableId] = buffer.ToArray();
            order.Add($"content:{content.StableId}");
        }
    }

    private sealed class Authority : IWriteEpochStore
    {
        private readonly Dictionary<string, long> _epochs = [];

        public Task<long> GetWriteEpochAsync(string scope, string key)
        {
            lock (_epochs) return Task.FromResult(_epochs.GetValueOrDefault($"{scope}:{key}"));
        }

        public Task<bool> TryClaimWriteEpochAsync(string scope, string key, long epoch)
        {
            lock (_epochs)
            {
                var k = $"{scope}:{key}";
                if (epoch < _epochs.GetValueOrDefault(k)) return Task.FromResult(false);
                _epochs[k] = epoch;
                return Task.FromResult(true);
            }
        }
    }
}
