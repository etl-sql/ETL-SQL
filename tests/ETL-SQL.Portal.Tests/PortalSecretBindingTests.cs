using System.Security.Cryptography;
using System.Text;
using ETL_SQL.Core.Security;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace ETL_SQL.Portal.Tests;

/// <summary>
/// A stored secret is bound to its tenant and name (TODO CR06). Before, the provider envelope
/// authenticated only the key version and the DataProtection one nothing at all, so anyone who could
/// write the secrets table could copy one row's ciphertext into another and the Portal would hand
/// it out under the wrong name. Rows written the old way still read.
/// </summary>
public sealed class PortalSecretBindingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "etl-sql-secret-binding-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] KeyBytes = Enumerable.Repeat((byte)77, 32).ToArray();

    public void Dispose()
    {
        SqliteConnectionPoolCleanup();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static void SqliteConnectionPoolCleanup() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

    private PortalDbContext NewDb()
    {
        Directory.CreateDirectory(_root);
        var db = new PortalDbContext(new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, Guid.NewGuid().ToString("N") + ".db")}").Options);
        db.Database.EnsureCreated();
        return db;
    }

    private static ResolvedKeyMaterialProvider Keys() => new("vault",
        [(new KeyMaterialDescriptor("vault", "credential-alpha", "tenant-alpha", KeyPurpose.Credential, "v1"), KeyBytes)]);

    private static PortalSecretStoreService Store(PortalDbContext db, IDataProtectionProvider dp, bool provider) =>
        new(db, dp, new PortalConfig { TenantId = "tenant-alpha" }, provider ? Keys() : null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACiphertextCopiedToAnotherRow_DoesNotDecrypt(bool provider)
    {
        await using var db = NewDb();
        var dp = new EphemeralDataProtectionProvider();
        var store = Store(db, dp, provider);
        await store.StoreAsync("payroll_password", "payroll-value");
        await store.StoreAsync("reporting_password", "reporting-value");

        var payroll = await db.PortalSecrets.SingleAsync(s => s.Name == "payroll_password");
        var reporting = await db.PortalSecrets.SingleAsync(s => s.Name == "reporting_password");
        reporting.EncryptedValue = payroll.EncryptedValue;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ResolveAsync("reporting_password"));
        Assert.Equal("payroll-value", await store.ResolveAsync("payroll_password"));
    }

    [Fact]
    public async Task ALegacyProviderRow_StillReads()
    {
        await using var db = NewDb();
        var dp = new EphemeralDataProtectionProvider();
        // The pre-0.24 provider format: km1:<version>:base64(nonce|tag|ciphertext), AAD = version only.
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes("legacy-value");
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(SHA256.HashData(KeyBytes), 16))
            aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes("v1"));
        await InsertAsync(db, "legacy_secret", "km1:v1:" + Convert.ToBase64String([.. nonce, .. tag, .. cipher]));

        Assert.Equal("legacy-value", await Store(db, dp, provider: true).ResolveAsync("legacy_secret"));
    }

    [Fact]
    public async Task ALegacyDataProtectionRow_StillReads()
    {
        await using var db = NewDb();
        var dp = new EphemeralDataProtectionProvider();
        var legacy = "dp:" + dp.CreateProtector("ETL_SQL.Portal.SecretStore.v1").Protect("legacy-value");
        await InsertAsync(db, "legacy_secret", legacy);

        Assert.Equal("legacy-value", await Store(db, dp, provider: false).ResolveAsync("legacy_secret"));
    }

    private static async Task InsertAsync(PortalDbContext db, string name, string encrypted)
    {
        db.PortalSecrets.Add(new PortalSecret
        {
            TenantId = "tenant-alpha",
            Name = name,
            EncryptedValue = encrypted,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
            Version = 1,
        });
        await db.SaveChangesAsync();
    }
}
