using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Core.Common;
/// <summary>
/// Represents the encryption configuration for a data source and provides
/// helper methods to process files based on those settings.
/// <para>
/// A file encrypted with PASSWORD or PGP_KEY is standard OpenPGP, because it is written to be sent to
/// somebody (#539). The ETL-SQL format is only for files that ETL-SQL itself reads: ENCRYPT = MACHINE,
/// ENCRYPT = PORTAL and dataset files. Files from before 0.24 are recognized by their content.
/// </para>
/// </summary>
public class EncryptionOptions
{
    /// <summary>
    /// Process-level secret holding the portal at-rest key (base64), set by the portal/orchestrator
    /// host from <c>Portal:Dataset:AtRestKey</c>. <c>ENCRYPT = PORTAL</c> resolves the key from here at
    /// run time so it is never embedded in (and persisted with) scheduled-job SQL.
    /// </summary>
    public const string PortalAtRestKeyEnvVar = "ETLSQL_DATASET_ATREST_KEY";

    /// <summary>
    /// Marks a dataset file, which keeps the ETL-SQL format and its exact path. The engine adds it after it
    /// has checked the options of a connection, so a script cannot set it.
    /// </summary>
    public const string DatasetFileOption = "DATASET_FILE";

    /// <summary>The options that a file connector takes for encryption.</summary>
    public static IReadOnlyList<string> OptionNames { get; } =
    [
        "ENCRYPT", "PASSWORD", "PGP_KEY", "PASSPHRASE", "SIGNING_KEY", "SIGNING_PASSWORD", "VERIFY_KEY",
        "PGP_CIPHER", "PGP_HASH", "PGP_COMPRESSION", "PGP_ARMOR", "PGP_ALLOW_LEGACY", "PGP_REQUIRE_INTEGRITY",
        "KEYFILE", "ALGORITHM",
    ];

    /// <summary>The values of ENCRYPT.</summary>
    public static IReadOnlyList<string> Modes { get; } = ["ON", "OFF", "PASSWORD", "PGP_KEY", "MACHINE", "PORTAL", "KEYFILE"];

    private readonly ILogger? _logger;
    private readonly bool _isDatasetFile;
    private readonly bool _isPortal;

    public bool Enabled { get; }
    /// <summary>True when ENCRYPT = MACHINE; data is bound to this machine via DPAPI (Windows) or the engine machine key file, a random owner-only key or ETLSQL_MACHINE_KEY_FILE (Linux/macOS).</summary>
    public bool IsMachineBound { get; }
    public HashAlgorithmName Algorithm { get; }
    public string? KeyFile { get; }
    public string? Passphrase { get; }
    public string Password { get; }
    /// <summary>The recipient's public key when writing, and the private key when reading.</summary>
    public string? PgpKey { get; }
    public string? SigningKey { get; }
    public string? SigningPassword { get; }
    public string? VerifyKey { get; }
    /// <summary>How PGP output is written. Also set when encryption is off, so a wrong value always fails.</summary>
    public PgpProfile Pgp { get; } = PgpProfile.Default;
    public bool RequireIntegrity { get; }
    /// <summary>False when the key is a public one, which only writes.</summary>
    public bool CanRead => !Enabled || PgpKey == null || !PgpFactory.HoldsOnlyPublicKeys(PgpKey);

    /// <summary>True for files only ETL-SQL reads. They keep its own format.</summary>
    private bool UsesInternalFormat => IsMachineBound || _isPortal || _isDatasetFile;

    public EncryptionOptions(Dictionary<string, string>? options) : this(options, context: null)
    {
    }

    /// <param name="context">Resolves and authorizes the key files that the options name.</param>
    public EncryptionOptions(Dictionary<string, string>? options, IExecutionContext? context)
    {
        Enabled = false;
        Algorithm = HashAlgorithmName.SHA256;
        Password = "";
        _logger = context?.Logger;

        if (options == null) return;
        _isDatasetFile = options.ContainsKey(DatasetFileOption);

        var mode = "OFF";
        if (options.TryGetValue("ENCRYPT", out var enc))
        {
            mode = enc.Trim().ToUpperInvariant();
            if (mode == "TRUE") mode = "ON";
            if (mode == "FALSE") mode = "OFF";
            // Fail closed: an unrecognized value used to mean "off", so a typo wrote plaintext.
            if (!Modes.Contains(mode))
                throw new ExecutionException(
                    $"Unsupported ENCRYPT value '{enc}'. Use {string.Join(", ", Modes.Take(Modes.Count - 1))} or {Modes[^1]}.");
            IsMachineBound = mode == "MACHINE";
            _isPortal = mode == "PORTAL";
            Enabled = mode != "OFF";

            if (_isPortal)
            {
                // Resolve the portal at-rest key from the process secret; behaves as ENCRYPT=PASSWORD
                // with that key. The key is never present in the connection options / persisted SQL.
                var portalKey = Environment.GetEnvironmentVariable(PortalAtRestKeyEnvVar);
                if (string.IsNullOrWhiteSpace(portalKey))
                    throw new ExecutionException(
                        $"ENCRYPT = PORTAL requires the portal at-rest key (env {PortalAtRestKeyEnvVar}) to be configured.");
                Password = portalKey;
            }
        }

        if (options.TryGetValue("ALGORITHM", out var algo))
        {
            Algorithm = algo.ToUpperInvariant() switch
            {
                "SHA2_256" or "SHA256" => HashAlgorithmName.SHA256,
                "SHA2_512" or "SHA512" => HashAlgorithmName.SHA512,
                // MD5/SHA1 are intentionally rejected for encryption key derivation (cryptographically
                // broken). They remain available only for non-security checksum HASH() functions.
                "MD5" or "SHA1" => throw new ExecutionException(
                    $"Encryption algorithm '{algo}' is not allowed (weak). Use SHA256 or SHA512."),
                _ => throw new ExecutionException($"Unsupported encryption algorithm: {algo}")
            };
        }

        KeyFile = Text(options, "KEYFILE");
        Passphrase = Text(options, "PASSPHRASE");
        if (options.TryGetValue("PASSWORD", out var p)) Password = p;
        PgpKey = Text(options, "PGP_KEY");
        SigningKey = Text(options, "SIGNING_KEY");
        SigningPassword = Text(options, "SIGNING_PASSWORD");
        VerifyKey = Text(options, "VERIFY_KEY");
        // A file without an integrity check could have been changed, so reading one is an explicit choice.
        RequireIntegrity = Switch(options, "PGP_REQUIRE_INTEGRITY") ?? true;
        Pgp = PgpProfile.FromOptions(
            Text(options, "PGP_CIPHER"), Text(options, "PGP_HASH"), Text(options, "PGP_COMPRESSION"),
            Switch(options, "PGP_ARMOR"), Switch(options, "PGP_ALLOW_LEGACY") ?? false);

        RejectOptionsWithoutEffect(options, mode);

        // Fail closed: a password-based encryption mode must supply an actual key. Previously a
        // missing PASSWORD silently fell back to a hardcoded, source-public default, which gave
        // only the appearance of confidentiality. MACHINE/PORTAL/KEYFILE provide their own key.
        if (Enabled && !IsMachineBound && KeyFile == null && PgpKey == null && string.IsNullOrEmpty(Password))
            throw new ExecutionException(
                "Encryption is enabled but no key was supplied. Provide PASSWORD or PGP_KEY, " +
                "or use ENCRYPT = MACHINE or ENCRYPT = PORTAL.");

        if (!Enabled || context == null) return;
        KeyFile = AuthorizeKeyFile(context, KeyFile);
        PgpKey = AuthorizeKeyFile(context, PgpKey);
        SigningKey = AuthorizeKeyFile(context, SigningKey);
        VerifyKey = AuthorizeKeyFile(context, VerifyKey);
    }

    /// <summary>The options for a dataset file, which keeps the ETL-SQL format whatever its credential.</summary>
    public static EncryptionOptions ForDatasetFile(Dictionary<string, string> options) =>
        new(new Dictionary<string, string>(options, StringComparer.OrdinalIgnoreCase) { [DatasetFileOption] = "ON" });

    private static string? Text(Dictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static bool? Switch(Dictionary<string, string> options, string name)
    {
        if (Text(options, name) is not { } value) return null;
        return value.Trim().ToUpperInvariant() switch
        {
            "ON" or "TRUE" or "YES" or "1" => true,
            "OFF" or "FALSE" or "NO" or "0" => false,
            _ => throw new ExecutionException($"{name} must be ON or OFF, not '{value}'."),
        };
    }

    /// <summary>
    /// A PGP option that the connection would ignore is an error, so nobody believes a file is signed,
    /// checked or encrypted for a key when it is not.
    /// </summary>
    private void RejectOptionsWithoutEffect(Dictionary<string, string> options, string mode)
    {
        var pgp = OptionNames.Where(o => o is "PGP_KEY" or "SIGNING_KEY" or "SIGNING_PASSWORD" or "VERIFY_KEY"
            || o.StartsWith("PGP_", StringComparison.Ordinal)).Where(o => Text(options, o) != null).ToList();
        // ENCRYPT = OFF is an explicit choice, often a variable; a missing ENCRYPT is a mistake.
        if (pgp.Count == 0 || (!Enabled && options.ContainsKey("ENCRYPT"))) return;
        if (!Enabled)
            throw new ExecutionException($"{string.Join(", ", pgp)} needs ENCRYPT = ON. Without it the file is not encrypted.");
        // The engine adds PGP_REQUIRE_INTEGRITY when policy asks for it; the ETL-SQL format always has a check.
        pgp.Remove("PGP_REQUIRE_INTEGRITY");
        if (pgp.Count > 0 && (UsesInternalFormat || mode == "KEYFILE" || KeyFile != null))
            throw new ExecutionException(
                $"{string.Join(", ", pgp)} cannot be used with {(KeyFile != null ? "KEYFILE" : "ENCRYPT = " + mode)}, which does not write PGP. Use ENCRYPT = ON with PASSWORD or PGP_KEY.");

        if (PgpKey != null && (mode == "PASSWORD" || !string.IsNullOrEmpty(Password)))
            throw new ExecutionException("Use PASSWORD or PGP_KEY to encrypt a file, not both. The passphrase of a private PGP_KEY goes in PASSPHRASE.");
        if (PgpKey == null)
        {
            if (mode == "PGP_KEY")
                throw new ExecutionException("ENCRYPT = PGP_KEY needs PGP_KEY = '<key file>'.");
            if (SigningKey != null || SigningPassword != null || VerifyKey != null)
                throw new ExecutionException("SIGNING_KEY, SIGNING_PASSWORD and VERIFY_KEY work with PGP_KEY only. A file encrypted with PASSWORD carries no signature.");
            if (Pgp.Cipher == PgpCipher.Recipient)
                throw new ExecutionException("PGP_CIPHER = 'RECIPIENT' takes the cipher from the recipient's key, so it needs PGP_KEY.");
        }
        if (SigningKey == null && SigningPassword != null)
            throw new ExecutionException("SIGNING_PASSWORD needs SIGNING_KEY: it is the passphrase of the private key that signs.");
        if (SigningKey == null && Text(options, "PGP_HASH") != null)
            throw new ExecutionException("PGP_HASH sets the signature hash, so it needs SIGNING_KEY.");
    }

    private static string? AuthorizeKeyFile(IExecutionContext context, string? path) =>
        path == null ? null : new FileSystemPolicyAuthorizer(context.SecurityService)
            .Authorize(context, context.ResolvePath(path), FileSystemAccessKind.Read).CanonicalPath;

    /// <summary>
    /// The name a connection writes to: <c>.zip</c> for compressed content, then <c>.pgp</c> for OpenPGP or
    /// <c>.etlenc</c> for the ETL-SQL format. A dataset file keeps the path its catalog has.
    /// </summary>
    public string NameFor(string path, bool compress) =>
        _isDatasetFile ? path : FileConnectorPathHelper.CoerceFilePathExtension(path, Enabled, compress, UsesInternalFormat);

    /// <summary>
    /// The file a connection reads: <paramref name="writePath"/>, or, when that does not exist, a file under the
    /// name the script gives or the name versions before 0.24 used.
    /// </summary>
    public string ReadPath(string writePath, string givenPath, bool compress)
    {
        if (_isDatasetFile || (!Enabled && !compress) || File.Exists(writePath)) return writePath;
        var oldZip = FileConnectorPathHelper.WithoutEncryptedExtension(givenPath) + ".zip";
        if (!Enabled) return File.Exists(oldZip) ? oldZip : writePath;
        string[] others = compress ? [givenPath, oldZip, oldZip + ".pgp"] : [givenPath, givenPath + ".pgp"];
        foreach (var other in others)
        {
            // Without COMPRESS a .zip would be read as if it were the data.
            if (!compress && other.Contains(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(other) && EncryptedFile.Detect(other) != EncryptedFileFormat.Unknown) return other;
        }
        return writePath;
    }

    /// <summary>
    /// Decrypts a file if encryption is enabled.
    /// </summary>
    /// <param name="inputFile">The encrypted source file.</param>
    /// <param name="outputFile">The target decrypted file.</param>
    public async Task DecryptFileAsync(string inputFile, string outputFile, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enabled)
        {
            await using var source = new FileStream(inputFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await using var target = new FileStream(outputFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (IsMachineBound)
        {
            await MachineBoundCrypto.DecryptFileAsync(inputFile, outputFile, cancellationToken).ConfigureAwait(false);
        }
        else if (KeyFile != null)
        {
            await CryptoUtils.DecryptFileWithSshAsync(inputFile, outputFile, KeyFile, true, Passphrase, cancellationToken).ConfigureAwait(false);
        }
        else if (UsesInternalFormat)
        {
            CryptoUtils.DecryptFile(inputFile, outputFile, Password, true, Algorithm);
        }
        else
        {
            var result = PgpKey != null
                ? await CryptoUtils.DecryptFileWithPgp(inputFile, outputFile, PgpKey, Passphrase, true, VerifyKey, RequireIntegrity).ConfigureAwait(false)
                : CryptoUtils.DecryptFileWithPassword(inputFile, outputFile, Password, true, RequireIntegrity, Algorithm, cancellationToken);
            if (!result.IntegrityProtected)
                _logger?.Warning($"'{Path.GetFileName(inputFile)}' has no integrity check (an old PGP format), so a change to it would not be detected. " +
                    "Ask the sender for a current PGP format.");
        }
    }

    /// <summary>
    /// Opens the content of an encrypted file. PGP content is decrypted into a private file first, because
    /// its integrity check is at the end: nothing is returned from a file that was changed.
    /// </summary>
    public Stream OpenDecrypted(string filePath, CancellationToken cancellationToken = default)
    {
        if (!Enabled) return new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        if (EncryptedFile.Detect(filePath) != EncryptedFileFormat.OpenPgp && PgpKey == null)
        {
            var encrypted = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                return new ChainedStream(DecryptInternalFormat(encrypted), encrypted);
            }
            catch
            {
                encrypted.Dispose();
                throw;
            }
        }

        var content = FileConnectorPathHelper.CreatePrivateWorkPath();
        try
        {
            // On a pool thread, so waiting cannot block a caller's synchronization context.
            Task.Run(() => DecryptFileAsync(filePath, content, cancellationToken), cancellationToken).GetAwaiter().GetResult();
            return new ChainedStream(new FileStream(content, FileMode.Open, FileAccess.Read, FileShare.Read), new TemporaryFile(content, _logger));
        }
        catch
        {
            TempFileHelper.SafeDelete(content, _logger);
            throw;
        }
    }

    private Stream DecryptInternalFormat(Stream encrypted)
    {
        if (IsMachineBound) return MachineBoundCrypto.DecryptStream(encrypted);
        return KeyFile != null
            ? CryptoUtils.DecryptStreamWithSsh(encrypted, KeyFile, Passphrase)
            : CryptoUtils.DecryptStream(encrypted, Password, Algorithm);
    }

    /// <summary>
    /// Encrypts a file if encryption is enabled.
    /// </summary>
    /// <param name="inputFile">The plain source file.</param>
    /// <param name="outputFile">The target encrypted file.</param>
    /// <param name="cancellationToken">Stops the encryption.</param>
    /// <param name="finalPath">Where the file will be published, for the name that PGP stores inside it.</param>
    public async Task EncryptFileAsync(string inputFile, string outputFile, CancellationToken cancellationToken = default, string? finalPath = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enabled)
        {
            await using var source = new FileStream(inputFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await using var target = new FileStream(outputFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            return;
        }

        var contentName = FileConnectorPathHelper.WithoutEncryptedExtension(Path.GetFileName(finalPath ?? outputFile));
        if (IsMachineBound)
        {
            await MachineBoundCrypto.EncryptFileAsync(inputFile, outputFile, cancellationToken).ConfigureAwait(false);
        }
        else if (UsesInternalFormat && KeyFile != null)
        {
            await CryptoUtils.EncryptFileWithSshAsync(inputFile, outputFile, KeyFile, true, cancellationToken).ConfigureAwait(false);
        }
        else if (UsesInternalFormat)
        {
            CryptoUtils.EncryptFile(inputFile, outputFile, Password, true, Algorithm);
        }
        else if (KeyFile != null)
        {
            // COMPAT_BREAK: 0.24. KEYFILE wrote a format that only ETL-SQL reads (#539).
            throw new ExecutionException(KeyFileRetired);
        }
        else if (PgpKey != null)
        {
            await CryptoUtils.EncryptFileWithPgp(inputFile, outputFile, PgpKey, true, SigningKey, SigningPassword, Pgp, contentName).ConfigureAwait(false);
        }
        else
        {
            // COMPAT_BREAK: 0.24. PASSWORD wrote a format that only ETL-SQL reads (#539).
            CryptoUtils.EncryptFileWithPgpPassword(inputFile, outputFile, Password, true, Pgp, Algorithm, contentName, cancellationToken);
        }
    }

    /// <summary>The answer to KEYFILE wherever a file would be encrypted with it.</summary>
    public const string KeyFileRetired =
        "KEYFILE no longer encrypts files, because only ETL-SQL can open the result. Use PGP_KEY with the recipient's public key; " +
        "CREATE PGP_KEY_PAIR makes one. KEYFILE still reads files that were encrypted with it.";

    private sealed class TemporaryFile(string path, ILogger? logger) : IDisposable
    {
        public void Dispose() => TempFileHelper.SafeDelete(path, logger);
    }
}
