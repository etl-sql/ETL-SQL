using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Portability;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using PgpCore;
using Xunit;

namespace ETL_SQL.Tests.Hardening;

/// <summary>
/// PGP output uses modern algorithms by default, vendors can pick theirs, and old files still open
/// (TODO CR01). Measured before the fix: every file was TripleDES and every signature SHA-1, the
/// PgpCore 7.2.0 defaults that no call site overrode. Each test parses the produced bytes with
/// BouncyCastle, so it checks what a partner would receive, not what we asked for.
/// </summary>
public sealed class PgpAlgorithmProfileTests : IDisposable
{
    private const string Pass = "synthetic-test-passphrase";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-cr01-" + Guid.NewGuid().ToString("N"));
    private readonly string _plain;

    public PgpAlgorithmProfileTests()
    {
        Directory.CreateDirectory(_dir);
        _plain = P("plain.csv");
        File.WriteAllText(_plain, string.Concat(Enumerable.Repeat("id,name\n1,alpha\n", 200)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private string P(string name) => Path.Combine(_dir, name);

    private async Task<(string Pub, string Priv)> NewPair(string name)
    {
        var pub = P(name + "_public.asc");
        var priv = P(name + "_private.asc");
        using var pgp = new PGP();
        await pgp.GenerateKeyAsync(new FileInfo(pub), new FileInfo(priv), name + "@example.test", Pass, 2048);
        return (pub, priv);
    }

    private sealed record Inspected(SymmetricKeyAlgorithmTag Cipher, bool IntegrityProtected, bool Compressed, HashAlgorithmTag? Hash, bool Armored);

    /// <summary>Opens an encrypted file with the recipient's private key and reports what it is made of.</summary>
    private static Inspected InspectEncrypted(string file, string privateKey)
    {
        var armored = File.ReadAllText(file).StartsWith("-----BEGIN PGP MESSAGE", StringComparison.Ordinal);
        using var raw = File.OpenRead(file);
        using var decoder = PgpUtilities.GetDecoderStream(raw);
        var factory = new PgpObjectFactory(decoder);
        var obj = factory.NextPgpObject();
        while (obj is PgpMarker) obj = factory.NextPgpObject();
        var list = (PgpEncryptedDataList)obj;

        using var keyStream = PgpUtilities.GetDecoderStream(File.OpenRead(privateKey));
        var secrets = new PgpSecretKeyRingBundle(keyStream);
        foreach (var data in list.GetEncryptedDataObjects().OfType<PgpPublicKeyEncryptedData>())
        {
            var secret = secrets.GetSecretKey(data.KeyId);
            if (secret == null) continue;
            var key = secret.ExtractPrivateKey(Pass.ToCharArray());
            var cipher = data.GetSymmetricAlgorithm(key);
            var inner = new PgpObjectFactory(data.GetDataStream(key));
            var next = inner.NextPgpObject();
            var compressed = false;
            if (next is PgpCompressedData compressedData)
            {
                compressed = true;
                inner = new PgpObjectFactory(compressedData.GetDataStream());
                next = inner.NextPgpObject();
            }
            HashAlgorithmTag? hash = next is PgpOnePassSignatureList onePass ? onePass[0].HashAlgorithm : null;
            return new Inspected(cipher, data.IsIntegrityProtected(), compressed, hash, armored);
        }
        throw new InvalidOperationException("No encrypted data for the test key.");
    }

    private static HashAlgorithmTag DetachedSignatureHash(string signatureFile)
    {
        using var raw = File.OpenRead(signatureFile);
        using var decoder = PgpUtilities.GetDecoderStream(raw);
        var obj = new PgpObjectFactory(decoder).NextPgpObject();
        return ((PgpSignatureList)obj)[0].HashAlgorithm;
    }

    [Fact]
    public async Task Encrypt_DefaultsToAes256_WithIntegrityPacket_NoCompression_Armored()
    {
        var (pub, priv) = await NewPair("rcpt");
        await CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), pub, overwrite: true);

        var result = InspectEncrypted(P("a.pgp"), priv);
        Assert.Equal(SymmetricKeyAlgorithmTag.Aes256, result.Cipher);
        Assert.True(result.IntegrityProtected);
        Assert.False(result.Compressed);
        Assert.True(result.Armored);
    }

    [Fact]
    public async Task EncryptAndSign_DefaultsToSha512Signature()
    {
        var (pub, priv) = await NewPair("rcpt");
        var (_, signer) = await NewPair("signer");
        await CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), pub, overwrite: true, signer, Pass);

        var result = InspectEncrypted(P("a.pgp"), priv);
        Assert.Equal(SymmetricKeyAlgorithmTag.Aes256, result.Cipher);
        Assert.Equal(HashAlgorithmTag.Sha512, result.Hash);
    }

    [Fact]
    public async Task DetachedSign_DefaultsToSha512()
    {
        var (_, priv) = await NewPair("signer");
        await CryptoUtils.SignFileWithPgpAsync(_plain, P("a.sig"), priv, Pass, overwrite: true);

        Assert.Equal(HashAlgorithmTag.Sha512, DetachedSignatureHash(P("a.sig")));
    }

    [Theory]
    [InlineData("AES128", SymmetricKeyAlgorithmTag.Aes128)]
    [InlineData("AES192", SymmetricKeyAlgorithmTag.Aes192)]
    [InlineData("AES256", SymmetricKeyAlgorithmTag.Aes256)]
    [InlineData("CAMELLIA256", SymmetricKeyAlgorithmTag.Camellia256)]
    public async Task Encrypt_UsesTheRequestedCipher(string option, SymmetricKeyAlgorithmTag expected)
    {
        var (pub, priv) = await NewPair("rcpt");
        var profile = PgpProfile.FromOptions(cipher: option);
        await CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), pub, overwrite: true, profile: profile);

        Assert.Equal(expected, InspectEncrypted(P("a.pgp"), priv).Cipher);
    }

    [Theory]
    [InlineData("SHA256", HashAlgorithmTag.Sha256)]
    [InlineData("SHA384", HashAlgorithmTag.Sha384)]
    [InlineData("SHA512", HashAlgorithmTag.Sha512)]
    public async Task SignAndEncryptAndSign_UseTheRequestedHash(string option, HashAlgorithmTag expected)
    {
        var (pub, priv) = await NewPair("rcpt");
        var (_, signer) = await NewPair("signer");
        var profile = PgpProfile.FromOptions(hash: option);

        await CryptoUtils.SignFileWithPgpAsync(_plain, P("a.sig"), signer, Pass, overwrite: true, profile);
        Assert.Equal(expected, DetachedSignatureHash(P("a.sig")));

        await CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), pub, overwrite: true, signer, Pass, profile);
        Assert.Equal(expected, InspectEncrypted(P("a.pgp"), priv).Hash);
    }

    [Theory]
    [InlineData("ZIP")]
    [InlineData("ZLIB")]
    [InlineData("BZIP2")]
    public async Task Encrypt_CompressesWhenAsked(string option)
    {
        var (pub, priv) = await NewPair("rcpt");
        await CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), pub, overwrite: true,
            profile: PgpProfile.FromOptions(compression: option));

        Assert.True(InspectEncrypted(P("a.pgp"), priv).Compressed);
    }

    [Fact]
    public async Task Encrypt_ArmorOff_WritesBinary()
    {
        var (pub, priv) = await NewPair("rcpt");
        await CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), pub, overwrite: true,
            profile: PgpProfile.FromOptions(armor: false));

        var result = InspectEncrypted(P("a.pgp"), priv);
        Assert.False(result.Armored);
        Assert.Equal(SymmetricKeyAlgorithmTag.Aes256, result.Cipher);
    }

    [Theory]
    [InlineData("TRIPLEDES", null)]
    [InlineData(null, "SHA1")]
    public void LegacyValues_AreRefusedWithoutTheOptIn(string? cipher, string? hash)
    {
        var error = Assert.Throws<ExecutionException>(() => PgpProfile.FromOptions(cipher: cipher, hash: hash));
        Assert.Contains("PGP_ALLOW_LEGACY", error.Message);
    }

    [Theory]
    [InlineData("BLOWFISH", null, null)]
    [InlineData(null, "MD5", null)]
    [InlineData(null, null, "LZMA")]
    public void UnknownValues_AreRefused(string? cipher, string? hash, string? compression)
    {
        Assert.Throws<ExecutionException>(() => PgpProfile.FromOptions(cipher, hash, compression));
    }

    [Fact]
    public async Task LegacyValues_WithTheOptIn_ProduceTripleDesAndSha1()
    {
        var (pub, priv) = await NewPair("rcpt");
        var (_, signer) = await NewPair("signer");
        var profile = PgpProfile.FromOptions(cipher: "TRIPLEDES", hash: "SHA1", allowLegacy: true);
        Assert.True(profile.UsesLegacyAlgorithms);

        await CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), pub, overwrite: true, signer, Pass, profile);
        var result = InspectEncrypted(P("a.pgp"), priv);
        Assert.Equal(SymmetricKeyAlgorithmTag.TripleDes, result.Cipher);
        Assert.Equal(HashAlgorithmTag.Sha1, result.Hash);
    }

    [Fact]
    public void ProfileBuiltInCode_CannotSkipTheLegacyCheck()
    {
        var profile = PgpProfile.Default with { Cipher = PgpCipher.TripleDes };
        Assert.Throws<ExecutionException>(() => profile.Validate());
    }

    private async Task<(string Pub, string Priv)> NewModernPair(string name)
    {
        var pub = P(name + "_public.asc");
        var priv = P(name + "_private.asc");
        await PgpFactory.GenerateKeyPairAsync(pub, priv, name + "@example.test", Pass, 3072);
        return (pub, priv);
    }

    private static PgpSecretKey ReadSecretKey(string privateKey)
    {
        using var stream = PgpUtilities.GetDecoderStream(File.OpenRead(privateKey));
        return new PgpSecretKeyRingBundle(stream).GetKeyRings().First().GetSecretKey();
    }

    [Fact]
    public async Task PgpCoreDefaultKeys_AdvertiseOnlyTripleDes_SoRecipientRefusesThemWithoutOptIn()
    {
        // What CREATE PGP KEY PAIR wrote before CR01: PgpCore builds the preference list from its own
        // TripleDES default. A partner key like this needs the legacy opt-in under RECIPIENT.
        var (pub, priv) = await NewPair("rcpt");
        var error = await Assert.ThrowsAsync<ExecutionException>(() => CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), pub,
            overwrite: true, profile: PgpProfile.FromOptions(cipher: "RECIPIENT")));
        Assert.Contains("PGP_ALLOW_LEGACY", error.Message);

        await CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), pub, overwrite: true,
            profile: PgpProfile.FromOptions(cipher: "RECIPIENT", allowLegacy: true));
        Assert.Equal(SymmetricKeyAlgorithmTag.TripleDes, InspectEncrypted(P("a.pgp"), priv).Cipher);
    }

    [Fact]
    public async Task RecipientCipher_UsesTheKeysFirstModernPreference()
    {
        var (pub, priv) = await NewModernPair("rcpt");
        await CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), pub, overwrite: true,
            profile: PgpProfile.FromOptions(cipher: "RECIPIENT"));

        Assert.Equal(SymmetricKeyAlgorithmTag.Aes256, InspectEncrypted(P("a.pgp"), priv).Cipher);
    }

    [Fact]
    public async Task GeneratedKeys_AdvertiseModernPreferences_AndProtectTheSecretWithAes256()
    {
        var (_, priv) = await NewModernPair("owner");
        var secret = ReadSecretKey(priv);

        Assert.Equal(SymmetricKeyAlgorithmTag.Aes256, secret.KeyEncryptionAlgorithm);
        var selfSignature = secret.PublicKey.GetSignatures().First();
        Assert.Equal(HashAlgorithmTag.Sha512, selfSignature.HashAlgorithm);
        var packets = selfSignature.GetHashedSubPackets();
        Assert.Equal((int)SymmetricKeyAlgorithmTag.Aes256, packets.GetPreferredSymmetricAlgorithms()[0]);
        Assert.DoesNotContain((int)SymmetricKeyAlgorithmTag.TripleDes, packets.GetPreferredSymmetricAlgorithms());
        Assert.Equal((int)HashAlgorithmTag.Sha512, packets.GetPreferredHashAlgorithms()[0]);
        Assert.DoesNotContain((int)HashAlgorithmTag.Sha1, packets.GetPreferredHashAlgorithms());

        // The key still works end to end.
        await CryptoUtils.EncryptFileWithPgp(_plain, P("a.pgp"), P("owner_public.asc"), overwrite: true);
        await CryptoUtils.DecryptFileWithPgp(P("a.pgp"), P("out.csv"), priv, Pass, overwrite: true);
        Assert.Equal(File.ReadAllText(_plain), File.ReadAllText(P("out.csv")));
    }

    [Fact]
    public void RecipientCipher_SkipsLegacyPreferencesUnlessAllowed()
    {
        int[] prefs = [(int)SymmetricKeyAlgorithmTag.TripleDes, (int)SymmetricKeyAlgorithmTag.Cast5, (int)SymmetricKeyAlgorithmTag.Aes128];
        Assert.Equal(SymmetricKeyAlgorithmTag.Aes128, PgpFactory.PickRecipientCipher(prefs, allowLegacy: false));
        Assert.Equal(SymmetricKeyAlgorithmTag.TripleDes, PgpFactory.PickRecipientCipher(prefs, allowLegacy: true));
        // No preference list at all: RFC 4880 says assume TripleDES; we use the modern default instead.
        Assert.Equal(SymmetricKeyAlgorithmTag.Aes256, PgpFactory.PickRecipientCipher(null, allowLegacy: false));
        var error = Assert.Throws<ExecutionException>(() =>
            PgpFactory.PickRecipientCipher([(int)SymmetricKeyAlgorithmTag.TripleDes], allowLegacy: false));
        Assert.Contains("PGP_ALLOW_LEGACY", error.Message);
    }

    /// <summary>Old partner files: 3DES or CAST5, SHA-1 signatures, and no integrity packet.</summary>
    private async Task WriteLegacyFile(string pub, string output, SymmetricKeyAlgorithmTag cipher, bool withIntegrity,
        string? signerPriv = null)
    {
        var keys = signerPriv == null
            ? new EncryptionKeys(new FileInfo(pub))
            : new EncryptionKeys(new FileInfo(pub), new FileInfo(signerPriv), Pass);
        using var pgp = new PGP(keys) { SymmetricKeyAlgorithm = cipher, HashAlgorithmTag = HashAlgorithmTag.Sha1 };
        if (signerPriv == null)
            await pgp.EncryptAsync(new FileInfo(_plain), new FileInfo(output), armor: true, withIntegrityCheck: withIntegrity);
        else
            await pgp.EncryptAndSignAsync(new FileInfo(_plain), new FileInfo(output), armor: true, withIntegrityCheck: withIntegrity);
    }

    [Theory]
    [InlineData(SymmetricKeyAlgorithmTag.TripleDes)]
    [InlineData(SymmetricKeyAlgorithmTag.Cast5)]
    public async Task OldFiles_StillDecrypt(SymmetricKeyAlgorithmTag cipher)
    {
        var (pub, priv) = await NewPair("rcpt");
        var (signerPub, signerPriv) = await NewPair("signer");
        await WriteLegacyFile(pub, P("old.pgp"), cipher, withIntegrity: true, signerPriv);

        var result = await CryptoUtils.DecryptFileWithPgp(P("old.pgp"), P("out.csv"), priv, Pass, overwrite: true, signerPub);
        Assert.True(result.IntegrityProtected);
        Assert.Equal(File.ReadAllText(_plain), File.ReadAllText(P("out.csv")));
    }

    [Fact]
    public async Task OldSha1DetachedSignature_StillVerifies()
    {
        var (pub, priv) = await NewPair("signer");
        using (var pgp = new PGP(new EncryptionKeys(new FileInfo(priv), Pass)) { HashAlgorithmTag = HashAlgorithmTag.Sha1 })
            await pgp.SignDetachedAsync(new FileInfo(_plain), new FileInfo(P("old.sig")));
        Assert.Equal(HashAlgorithmTag.Sha1, DetachedSignatureHash(P("old.sig")));

        await CryptoUtils.VerifyFileSignatureWithPgpAsync(_plain, P("old.sig"), pub);
    }

    [Fact]
    public async Task FileWithoutIntegrityPacket_DecryptsAndSaysSo()
    {
        var (pub, priv) = await NewPair("rcpt");
        await WriteLegacyFile(pub, P("nomdc.pgp"), SymmetricKeyAlgorithmTag.Cast5, withIntegrity: false);

        var result = await CryptoUtils.DecryptFileWithPgp(P("nomdc.pgp"), P("out.csv"), priv, Pass, overwrite: true);
        Assert.False(result.IntegrityProtected);
        Assert.Equal(File.ReadAllText(_plain), File.ReadAllText(P("out.csv")));
    }

    [Fact]
    public async Task AFileWhoseIntegrityCannotBeRead_FailsWhenIntegrityIsRequired()
    {
        // Security review: "required" must fail closed when the integrity check can't tell.
        var (_, priv) = await NewPair("rcpt");
        File.WriteAllBytes(P("unknown.pgp"), [0x00, 0x01, 0x02, 0x03]);

        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            CryptoUtils.DecryptFileWithPgp(P("unknown.pgp"), P("out.csv"), priv, Pass, overwrite: true, requireIntegrity: true));
        Assert.Contains("integrity", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(P("out.csv")));
    }

    [Fact]
    public void RecipientCipher_WithLegacyAllowed_GoesThroughTheLegacyPolicyCheck()
    {
        // Security review: RECIPIENT with PGP_ALLOW_LEGACY can pick TripleDES, CAST5 or Blowfish from the
        // partner key, so Security:ForbidLegacyCrypto has to see it.
        Assert.True(PgpProfile.FromOptions(cipher: "RECIPIENT", allowLegacy: true).UsesLegacyAlgorithms);
        Assert.False(PgpProfile.FromOptions(cipher: "RECIPIENT").UsesLegacyAlgorithms);
    }

    [Fact]
    public async Task FileWithoutIntegrityPacket_FailsWhenIntegrityIsRequired()
    {
        var (pub, priv) = await NewPair("rcpt");
        await WriteLegacyFile(pub, P("nomdc.pgp"), SymmetricKeyAlgorithmTag.Cast5, withIntegrity: false);

        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            CryptoUtils.DecryptFileWithPgp(P("nomdc.pgp"), P("out.csv"), priv, Pass, overwrite: true, requireIntegrity: true));
        Assert.Contains("integrity", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(P("out.csv")));
    }

    [Fact]
    public async Task TenantBundleManifest_IsSignedWithSha512()
    {
        var (_, priv) = await NewPair("tenant");
        File.WriteAllText(P("manifest.json"), "{\"manifest\":1}");
        await TenantBundleCrypto.SignDetachedAsync(P("manifest.json"), P("m.sig"), priv, Pass);

        Assert.Equal(HashAlgorithmTag.Sha512, DetachedSignatureHash(P("m.sig")));
    }

    [Fact]
    public async Task TenantBundle_IsEncryptedWithAes256()
    {
        var (pub, priv) = await NewPair("tenant");
        var cipherText = await TenantBundleCrypto.EncryptAsync("payload"u8.ToArray(), pub);
        File.WriteAllBytes(P("b.pgp"), cipherText);

        Assert.Equal(SymmetricKeyAlgorithmTag.Aes256, InspectEncrypted(P("b.pgp"), priv).Cipher);
    }
}
