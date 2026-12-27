using ETL_SQL.Core.Common.Exceptions;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using PgpCore;
using PgpCore.Abstractions;

namespace ETL_SQL.Common;

/// <summary>
/// The one place a <see cref="PGP"/> instance is built (TODO CR01). PgpCore 7.2.0 defaults to TripleDES
/// and SHA-1; building through here applies a <see cref="PgpProfile"/> instead.
/// </summary>
public static class PgpFactory
{
    // Ciphers PgpCore and BouncyCastle can write that are not legacy. Order does not matter: the
    // recipient's list decides.
    private static readonly HashSet<SymmetricKeyAlgorithmTag> Modern =
    [
        SymmetricKeyAlgorithmTag.Aes256, SymmetricKeyAlgorithmTag.Aes192, SymmetricKeyAlgorithmTag.Aes128,
        SymmetricKeyAlgorithmTag.Camellia256, SymmetricKeyAlgorithmTag.Camellia192, SymmetricKeyAlgorithmTag.Camellia128,
        SymmetricKeyAlgorithmTag.Twofish,
    ];

    // Old ciphers still written on request with PGP_ALLOW_LEGACY. IDEA and plain-text are never written.
    private static readonly HashSet<SymmetricKeyAlgorithmTag> Legacy =
    [
        SymmetricKeyAlgorithmTag.TripleDes, SymmetricKeyAlgorithmTag.Cast5, SymmetricKeyAlgorithmTag.Blowfish,
    ];

    /// <summary>
    /// Builds a <see cref="PGP"/> that writes with <paramref name="profile"/> (the modern default when
    /// null). Reading is unaffected: PgpCore takes the cipher and hash from the file itself.
    /// </summary>
    public static PGP Create(IEncryptionKeys keys, PgpProfile? profile = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        // COMPAT_BREAK: 0.24. PGP output moves from PgpCore's TripleDES/SHA-1 to AES-256/SHA-512.
        profile ??= PgpProfile.Default;
        profile.Validate();
        return new PGP(keys)
        {
            SymmetricKeyAlgorithm = profile.Cipher == PgpCipher.Recipient
                ? PickRecipientCipher(RecipientPreferences(keys), profile.AllowLegacy)
                : ToTag(profile.Cipher),
            HashAlgorithmTag = profile.Hash switch
            {
                PgpHash.Sha256 => HashAlgorithmTag.Sha256,
                PgpHash.Sha384 => HashAlgorithmTag.Sha384,
                PgpHash.Sha1 => HashAlgorithmTag.Sha1,
                _ => HashAlgorithmTag.Sha512,
            },
            CompressionAlgorithm = profile.Compression switch
            {
                PgpCompression.Zip => CompressionAlgorithmTag.Zip,
                PgpCompression.Zlib => CompressionAlgorithmTag.ZLib,
                PgpCompression.Bzip2 => CompressionAlgorithmTag.BZip2,
                _ => CompressionAlgorithmTag.Uncompressed,
            },
        };
    }

    private static SymmetricKeyAlgorithmTag ToTag(PgpCipher cipher) => cipher switch
    {
        PgpCipher.Aes192 => SymmetricKeyAlgorithmTag.Aes192,
        PgpCipher.Aes128 => SymmetricKeyAlgorithmTag.Aes128,
        PgpCipher.Camellia256 => SymmetricKeyAlgorithmTag.Camellia256,
        PgpCipher.TripleDes => SymmetricKeyAlgorithmTag.TripleDes,
        _ => SymmetricKeyAlgorithmTag.Aes256,
    };

    /// <summary>The preferred-cipher list from the first recipient key's self-signatures, or null.</summary>
    private static int[]? RecipientPreferences(IEncryptionKeys keys)
    {
        var ring = keys.PublicKeyRings.FirstOrDefault()?.PgpPublicKeyRing;
        var master = ring?.GetPublicKey();
        if (master == null) return null;
        foreach (var signature in master.GetSignatures())
        {
            var preferences = signature.GetHashedSubPackets()?.GetPreferredSymmetricAlgorithms();
            if (preferences is { Length: > 0 }) return preferences;
        }
        return null;
    }

    /// <summary>
    /// Picks the session cipher for <c>PGP_CIPHER = 'RECIPIENT'</c>: the first entry of the recipient
    /// key's preference list that is not a legacy cipher (or any supported one with the opt-in).
    /// </summary>
    public static SymmetricKeyAlgorithmTag PickRecipientCipher(int[]? preferences, bool allowLegacy)
    {
        // RFC 4880 says a key with no list takes TripleDES. Every current OpenPGP tool reads AES-256,
        // so the modern default is the safer reading of "no stated preference".
        if (preferences == null || preferences.Length == 0) return SymmetricKeyAlgorithmTag.Aes256;
        foreach (var value in preferences)
        {
            var tag = (SymmetricKeyAlgorithmTag)value;
            if (Modern.Contains(tag) || (allowLegacy && Legacy.Contains(tag))) return tag;
        }
        throw new ExecutionException(
            "PGP_CIPHER = 'RECIPIENT': the recipient key lists only legacy ciphers. " +
            "Set PGP_ALLOW_LEGACY = ON to use one, or name a cipher the recipient can read.");
    }

    /// <summary>
    /// Opens the key a file is encrypted for. A private key file is accepted too, and its public half is used,
    /// so one connection can write a file and read it again.
    /// </summary>
    public static Stream OpenRecipientKey(string keyFile)
    {
        var secrets = ReadSecretKeys(keyFile);
        if (secrets == null) return File.OpenRead(keyFile);
        var publicKeys = new MemoryStream();
        foreach (var ring in secrets.GetKeyRings())
            foreach (var key in ring.GetSecretKeys())
                key.PublicKey.Encode(publicKeys);
        publicKeys.Position = 0;
        return publicKeys;
    }

    /// <summary>Names a recipient key that is no key, or that its owner made for signing only, before anything is written.</summary>
    public static async Task RequireRecipientKeyAsync(string keyFile)
    {
        using var recipient = OpenRecipientKey(keyFile);
        try
        {
            // PgpCore looks for the encryption key when it encrypts, so encrypt nothing to find out.
            using var pgp = new PGP(new EncryptionKeys(recipient));
            using var nothing = new MemoryStream();
            using var discarded = new MemoryStream();
            await pgp.EncryptAsync(nothing, discarded);
        }
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            var name = Path.GetFileName(keyFile);
            throw new ExecutionException(HoldsOnlyPublicKeys(keyFile)
                ? $"PGP_KEY '{name}' can sign but not encrypt. Ask the recipient for a public key with an encryption key."
                : $"PGP_KEY '{name}' is not a PGP public key.");
        }
    }

    /// <summary>True when the file is a usable PGP key file without a private key.</summary>
    public static bool HoldsOnlyPublicKeys(string keyFile)
    {
        if (ReadSecretKeys(keyFile) != null) return false;
        try
        {
            using var raw = File.OpenRead(keyFile);
            using var decoder = PgpUtilities.GetDecoderStream(raw);
            return new PgpPublicKeyRingBundle(decoder).GetKeyRings().Any();
        }
        catch (Exception ex) when (ex is PgpException or IOException or InvalidCastException or ArgumentException)
        {
            // Not a key file, or a missing one: the operation that uses it names the problem.
            return false;
        }
    }

    private static PgpSecretKeyRingBundle? ReadSecretKeys(string keyFile)
    {
        try
        {
            using var raw = File.OpenRead(keyFile);
            using var decoder = PgpUtilities.GetDecoderStream(raw);
            var secrets = new PgpSecretKeyRingBundle(decoder);
            return secrets.GetKeyRings().Any() ? secrets : null;
        }
        catch (Exception ex) when (ex is PgpException or IOException or InvalidCastException or ArgumentException)
        {
            // A public key, or not a key at all.
            return null;
        }
    }

    /// <summary>
    /// Reads only the packet headers of an encrypted file and reports whether it carries an integrity
    /// (MDC) packet. PgpCore checks the MDC only when one is present, so a file without one decrypts
    /// silently; this lets the caller warn or refuse first. Null when the file is not PGP-encrypted
    /// data, so PgpCore's own error still reports that.
    /// </summary>
    public static bool? IsIntegrityProtected(string encryptedFile)
    {
        try
        {
            using var raw = File.OpenRead(encryptedFile);
            using var decoder = PgpUtilities.GetDecoderStream(raw);
            var factory = new PgpObjectFactory(decoder);
            var obj = factory.NextPgpObject();
            while (obj is PgpMarker) obj = factory.NextPgpObject();
            if (obj is not PgpEncryptedDataList list) return null;
            var data = list.GetEncryptedDataObjects().FirstOrDefault();
            return data?.IsIntegrityProtected();
        }
        catch (Exception ex) when (ex is PgpException or IOException or InvalidCastException or ArgumentException)
        {
            // Not PGP data: the decrypt that follows names the problem for the user.
            return null;
        }
    }

    /// <summary>
    /// Generates an RSA key pair whose self-signature advertises AES-256 and SHA-512 first, and whose
    /// secret key is protected with AES-256. PgpCore 7.2.0 otherwise derives both from its TripleDES
    /// and SHA-1 defaults, so a generated key told partners to send 3DES (TODO CR01). Keys are 4096 bits
    /// unless <paramref name="bits"/> says otherwise, never under 3072, and an existing key file is
    /// replaced only with <paramref name="overwrite"/>; the private key is owner-only (TODO CR03).
    /// </summary>
    public static async Task GenerateKeyPairAsync(string publicKeyFile, string privateKeyFile, string identity,
        string? passphrase, int? bits = null, bool overwrite = false)
    {
        var strength = KeyStrengthPolicy.RequireGeneratedRsaBits(bits, "CREATE PGP_KEY_PAIR");
        KeyStrengthPolicy.RequireKeyFilesAbsent(overwrite, "CREATE PGP_KEY_PAIR", privateKeyFile, publicKeyFile);
        using var pgp = new PGP
        {
            SymmetricKeyAlgorithm = SymmetricKeyAlgorithmTag.Aes256,
            HashAlgorithmTag = HashAlgorithmTag.Sha512,
        };
        using var publicStream = new MemoryStream();
        using var privateStream = new MemoryStream();
        await pgp.GenerateKeyAsync(publicStream, privateStream, identity, passphrase, strength,
            preferredCompressionAlgorithms: [CompressionAlgorithmTag.Uncompressed, CompressionAlgorithmTag.ZLib, CompressionAlgorithmTag.Zip],
            preferredHashAlgorithmTags: [HashAlgorithmTag.Sha512, HashAlgorithmTag.Sha384, HashAlgorithmTag.Sha256],
            preferredSymmetricKeyAlgorithms: [SymmetricKeyAlgorithmTag.Aes256, SymmetricKeyAlgorithmTag.Aes192, SymmetricKeyAlgorithmTag.Aes128]).ConfigureAwait(false);
        await KeyStrengthPolicy.WritePrivateKeyAsync(privateKeyFile, System.Text.Encoding.UTF8.GetString(privateStream.ToArray()), overwrite).ConfigureAwait(false);
        await KeyStrengthPolicy.WritePublicKeyAsync(publicKeyFile, System.Text.Encoding.UTF8.GetString(publicStream.ToArray()), overwrite).ConfigureAwait(false);
    }
}
