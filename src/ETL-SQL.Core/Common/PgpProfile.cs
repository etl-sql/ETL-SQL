using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Common;

/// <summary>Session cipher for PGP output. <see cref="Recipient"/> follows the recipient key's preferences.</summary>
public enum PgpCipher { Aes256, Aes192, Aes128, Camellia256, Recipient, TripleDes }

/// <summary>Signature hash for PGP output.</summary>
public enum PgpHash { Sha512, Sha384, Sha256, Sha1 }

/// <summary>Compression applied inside the PGP message.</summary>
public enum PgpCompression { None, Zip, Zlib, Bzip2 }

/// <summary>
/// How ETL-SQL writes PGP output (TODO CR01). Defaults are set high once: AES-256, SHA-512, no
/// compression, armored. TripleDES and SHA-1 exist only for vendors that still require them, and only
/// with <see cref="AllowLegacy"/>. Reading never consults this: any file PgpCore can open still opens.
/// </summary>
public sealed record PgpProfile
{
    public static PgpProfile Default { get; } = new();

    public PgpCipher Cipher { get; init; } = PgpCipher.Aes256;
    public PgpHash Hash { get; init; } = PgpHash.Sha512;
    public PgpCompression Compression { get; init; } = PgpCompression.None;
    public bool Armor { get; init; } = true;
    public bool AllowLegacy { get; init; }

    /// <summary>
    /// True when this profile can write a legacy algorithm: TripleDES, SHA-1, or RECIPIENT with
    /// <see cref="AllowLegacy"/>, which may pick TripleDES, CAST5 or Blowfish from the partner's key.
    /// The caller logs it and checks policy.
    /// </summary>
    public bool UsesLegacyAlgorithms =>
        Cipher == PgpCipher.TripleDes || Hash == PgpHash.Sha1 || (Cipher == PgpCipher.Recipient && AllowLegacy);

    /// <summary>
    /// Builds a profile from statement option values. Null means the default. Unknown values and legacy
    /// values without <paramref name="allowLegacy"/> throw, naming the option.
    /// </summary>
    public static PgpProfile FromOptions(string? cipher = null, string? hash = null, string? compression = null,
        bool? armor = null, bool allowLegacy = false)
    {
        var profile = new PgpProfile
        {
            Cipher = cipher == null ? PgpCipher.Aes256 : ParseCipher(cipher),
            Hash = hash == null ? PgpHash.Sha512 : ParseHash(hash),
            Compression = compression == null ? PgpCompression.None : ParseCompression(compression),
            Armor = armor ?? true,
            AllowLegacy = allowLegacy,
        };
        profile.Validate();
        return profile;
    }

    /// <summary>Throws when the profile writes a legacy algorithm without the opt-in.</summary>
    public void Validate()
    {
        if (Cipher == PgpCipher.TripleDes && !AllowLegacy)
            throw new ExecutionException("PGP_CIPHER = 'TRIPLEDES' is a legacy cipher. Set PGP_ALLOW_LEGACY = ON if the recipient cannot read AES.");
        if (Hash == PgpHash.Sha1 && !AllowLegacy)
            throw new ExecutionException("PGP_HASH = 'SHA1' is a broken hash for signatures. Set PGP_ALLOW_LEGACY = ON if the recipient cannot check SHA-256 or stronger.");
    }

    /// <summary>The option values, for an error message or a security event.</summary>
    public string Describe() =>
        $"PGP_CIPHER={Cipher.ToString().ToUpperInvariant()}, PGP_HASH={Hash.ToString().ToUpperInvariant()}";

    public static PgpCipher ParseCipher(string value) => value.Trim().ToUpperInvariant() switch
    {
        "AES256" => PgpCipher.Aes256,
        "AES192" => PgpCipher.Aes192,
        "AES128" => PgpCipher.Aes128,
        "CAMELLIA256" => PgpCipher.Camellia256,
        "RECIPIENT" => PgpCipher.Recipient,
        "TRIPLEDES" => PgpCipher.TripleDes,
        _ => throw new ExecutionException(
            $"Unsupported PGP_CIPHER '{value}'. Use AES256, AES192, AES128, CAMELLIA256, RECIPIENT, or TRIPLEDES with PGP_ALLOW_LEGACY = ON."),
    };

    public static PgpHash ParseHash(string value) => value.Trim().ToUpperInvariant() switch
    {
        "SHA512" => PgpHash.Sha512,
        "SHA384" => PgpHash.Sha384,
        "SHA256" => PgpHash.Sha256,
        "SHA1" => PgpHash.Sha1,
        _ => throw new ExecutionException(
            $"Unsupported PGP_HASH '{value}'. Use SHA512, SHA384, SHA256, or SHA1 with PGP_ALLOW_LEGACY = ON."),
    };

    public static PgpCompression ParseCompression(string value) => value.Trim().ToUpperInvariant() switch
    {
        "NONE" => PgpCompression.None,
        "ZIP" => PgpCompression.Zip,
        "ZLIB" => PgpCompression.Zlib,
        "BZIP2" => PgpCompression.Bzip2,
        _ => throw new ExecutionException($"Unsupported PGP_COMPRESSION '{value}'. Use NONE, ZIP, ZLIB or BZIP2."),
    };
}

/// <summary>What decrypting a PGP file found out about it.</summary>
/// <param name="IntegrityProtected">False for old files with no integrity (MDC) packet.</param>
public sealed record PgpDecryptResult(bool IntegrityProtected);
