using System.Security.Cryptography;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Common;

/// <summary>How an RSA key size is treated for new output (TODO CR03).</summary>
public enum RsaKeyStrength
{
    /// <summary>Below 2048 bits: refused for new output. Old files it protects still open, with a warning.</summary>
    Refused,
    /// <summary>2048 to 3071 bits: accepted with a warning.</summary>
    Weak,
    /// <summary>3072 bits or more.</summary>
    Acceptable,
}

/// <summary>
/// Key-size floors and private-key file handling (TODO CR03). Defaults are set high once: generated RSA
/// keys are 4096 bits, and nothing new is made below 3072.
/// </summary>
public static class KeyStrengthPolicy
{
    public const int MinimumRsaBits = 2048;
    public const int RecommendedRsaBits = 3072;
    public const int DefaultGeneratedRsaBits = 4096;

    public static RsaKeyStrength ClassifyRsa(int bits) =>
        bits < MinimumRsaBits ? RsaKeyStrength.Refused
        : bits < RecommendedRsaBits ? RsaKeyStrength.Weak
        : RsaKeyStrength.Acceptable;

    /// <summary>Checks BITS for a key ETL-SQL generates. Null means the 4096-bit default.</summary>
    // COMPAT_BREAK: 0.24. Generated RSA keys default to 4096 bits and refuse fewer than 3072.
    public static int RequireGeneratedRsaBits(int? bits, string statement)
    {
        var value = bits ?? DefaultGeneratedRsaBits;
        if (value < RecommendedRsaBits)
            throw new ExecutionException(
                $"{statement}: BITS = {value} is too small. RSA keys must be at least {RecommendedRsaBits} bits; " +
                $"leave BITS out for {DefaultGeneratedRsaBits}.");
        return value;
    }

    /// <summary>
    /// Checks an RSA key that new output will depend on. Throws below 2048 bits; returns a warning to
    /// log for 2048 to 3071 bits, or null.
    /// </summary>
    public static string? CheckRsaForNewOutput(RSA key, string what) => ClassifyRsa(key.KeySize) switch
    {
        RsaKeyStrength.Refused => throw new ExecutionException(
            $"{what} is a {key.KeySize}-bit RSA key. Keys under {MinimumRsaBits} bits can be broken; use a key of {RecommendedRsaBits} bits or more."),
        RsaKeyStrength.Weak =>
            $"{what} is a {key.KeySize}-bit RSA key. It still works, but {RecommendedRsaBits} bits or more is recommended; plan to replace it.",
        _ => null,
    };

    /// <summary>
    /// Fails when either key file exists and <paramref name="overwrite"/> is off, so a generated pair
    /// never replaces a key that may still protect data.
    /// </summary>
    public static void RequireKeyFilesAbsent(bool overwrite, string statement, params string[] paths)
    {
        if (overwrite) return;
        var existing = paths.FirstOrDefault(File.Exists);
        if (existing != null)
            throw new ExecutionException(
                $"{statement}: '{Path.GetFileName(existing)}' already exists in {Path.GetDirectoryName(existing)}. " +
                "Replacing a key makes anything encrypted to the old one unreadable. Set OVERWRITE = ON to replace it.");
    }

    /// <summary>
    /// Writes a private key readable only by its owner: created new (never truncating a file opened by
    /// someone else) with mode 0600 on Unix. On Windows the folder's permissions apply.
    /// </summary>
    public static async Task WritePrivateKeyAsync(string path, string content, bool overwrite, CancellationToken ct = default)
    {
        RequireKeyFilesAbsent(overwrite, "Key generation", path);
        if (overwrite && File.Exists(path)) File.Delete(path);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var stream = new FileStream(path, options);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
    }

    /// <summary>Writes a public key. It is not secret, but it is still never replaced without OVERWRITE.</summary>
    public static async Task WritePublicKeyAsync(string path, string content, bool overwrite, CancellationToken ct = default)
    {
        RequireKeyFilesAbsent(overwrite, "Key generation", path);
        await File.WriteAllTextAsync(path, content, ct).ConfigureAwait(false);
    }

    /// <summary>The warning for a private key written without a passphrase.</summary>
    public static string NoPassphraseWarning(string privateKeyPath) =>
        $"The private key '{privateKeyPath}' has no passphrase, so anyone who can read the file can use it. " +
        "Set PASSPHRASE, or keep the file where only this account can read it.";
}
