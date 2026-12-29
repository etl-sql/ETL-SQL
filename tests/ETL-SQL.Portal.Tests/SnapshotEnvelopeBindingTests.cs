using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Storage;
using ETL_SQL.Portal.Services;
using ETL_SQL.Reporting;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Portal.Tests;

/// <summary>
/// Snapshot packages are bound to their scope and storage key, and a host-bound package stops being
/// trusted once a real key is configured (TODO CR06). Measured before: a machine-bound package was
/// accepted even with <c>Portal:Dataset:AtRestKey</c> set, which DPAPI LocalMachine lets any local
/// process forge on Windows; and the keyed envelope authenticated only the key version, so one
/// report's snapshot could be copied over another's.
/// </summary>
[Trait("Category", "Portal")]
public sealed class SnapshotEnvelopeBindingTests
{
    private const string KeyA = "report_1_a.etlsnap";
    private const string KeyB = "report_2_b.etlsnap";

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add($"{logLevel}: {formatter(state, exception)}");
    }

    private static PortalConfig Keyed(bool refuseMachineBound = false) => new()
    {
        Dataset = new DatasetConfig
        {
            AtRestKey = HostedPortalFactory.DefaultAtRestKey,
            AtRestKeyVersion = "v1",
            RefuseMachineBoundSnapshots = refuseMachineBound,
        }
    };

    private static SnapshotPackageService Service(PortalConfig config, IArtifactStorage storage, ListLogger<SnapshotPackageService>? log = null) =>
        new(config, storage, log ?? new ListLogger<SnapshotPackageService>());

    private static ReportManifest Manifest(string value) => new()
    {
        Source = "binding.rptsql",
        Title = "Binding",
        Visuals = { new VisualManifest { Name = "T", VisualType = "TABLE", Columns = ["Value"], Rows = [[value]] } }
    };

    private static async Task<byte[]> MachineBoundPackageAsync(InMemoryArtifactStorage storage, string key, string value)
    {
        await Service(new PortalConfig { Dataset = new DatasetConfig { AtRestKey = null } }, storage)
            .SaveAsync(Manifest(value), key);
        return await storage.ReadAllBytesAsync(ArtifactArea.Snapshots, key);
    }

    [Fact]
    public async Task AMachineBoundSnapshot_IsReencryptedUnderTheConfiguredKey_OnRead()
    {
        var storage = new InMemoryArtifactStorage();
        await MachineBoundPackageAsync(storage, KeyA, "machine-bound");
        var log = new ListLogger<SnapshotPackageService>();

        var loaded = await Service(Keyed(), storage, log).LoadAsync(KeyA);

        Assert.Equal("machine-bound", loaded!.Visuals[0].Rows[0][0]);
        var stored = await storage.ReadAllBytesAsync(ArtifactArea.Snapshots, KeyA);
        Assert.True(stored.AsSpan(0, 8).SequenceEqual("ETLSNAP2"u8), "The package was not rewritten under the key.");
        Assert.Contains(log.Messages, m => m.StartsWith("Warning", StringComparison.Ordinal) && m.Contains("machine", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AMachineBoundSnapshot_IsRefused_WhenConfigured()
    {
        var storage = new InMemoryArtifactStorage();
        var original = await MachineBoundPackageAsync(storage, KeyA, "machine-bound");

        await Assert.ThrowsAsync<InvalidDataException>(() => Service(Keyed(refuseMachineBound: true), storage).LoadAsync(KeyA));
        Assert.Equal(original, await storage.ReadAllBytesAsync(ArtifactArea.Snapshots, KeyA));
    }

    [Fact]
    public async Task ASnapshotCopiedOverAnother_DoesNotDecrypt()
    {
        var storage = new InMemoryArtifactStorage();
        var service = Service(Keyed(), storage);
        await service.SaveAsync(Manifest("report-a"), KeyA);
        await service.SaveAsync(Manifest("report-b"), KeyB);

        await storage.WriteAllBytesAsync(ArtifactArea.Snapshots, KeyB,
            await storage.ReadAllBytesAsync(ArtifactArea.Snapshots, KeyA));

        await Assert.ThrowsAnyAsync<CryptographicException>(() => service.LoadAsync(KeyB));
        Assert.Equal("report-a", (await service.LoadAsync(KeyA))!.Visuals[0].Rows[0][0]);
    }

    [Fact]
    public async Task ALegacyEtlsnap1Package_StillReads()
    {
        var storage = new InMemoryArtifactStorage();
        // The compressed package, taken from a machine-bound write, re-wrapped in the pre-0.24 format.
        var compressed = MachineBoundCrypto.Unprotect(await MachineBoundPackageAsync(storage, KeyA, "legacy"));
        var key = SHA256.HashData(Convert.FromBase64String(HostedPortalFactory.DefaultAtRestKey));
        var version = "v1"u8.ToArray();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[compressed.Length];
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, compressed, cipher, tag, version);
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)version.Length);
        await storage.WriteAllBytesAsync(ArtifactArea.Snapshots, KeyA,
            (byte[])[.. "ETLSNAP1"u8, .. length, .. version, .. nonce, .. tag, .. cipher]);

        Assert.Equal("legacy", (await Service(Keyed(), storage).LoadAsync(KeyA))!.Visuals[0].Rows[0][0]);
    }
}
