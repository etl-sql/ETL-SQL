using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Common;
/// <summary>
/// Represents the encryption configuration for a data source and provides
/// helper methods to process files based on those settings.
/// </summary>
public class EncryptionOptions
{
    /// <summary>
    /// Process-level secret holding the portal at-rest key (base64), set by the portal/orchestrator
    /// host from <c>Portal:Dataset:AtRestKey</c>. <c>ENCRYPT = PORTAL</c> resolves the key from here at
    /// run time so it is never embedded in (and persisted with) scheduled-job SQL.
    /// </summary>
    public const string PortalAtRestKeyEnvVar = "ETLSQL_DATASET_ATREST_KEY";

    public bool Enabled { get; }
    /// <summary>True when ENCRYPT = MACHINE; data is bound to this machine via DPAPI (Windows) or the engine machine key file, a random owner-only key or ETLSQL_MACHINE_KEY_FILE (Linux/macOS).</summary>
    public bool IsMachineBound { get; }
    public HashAlgorithmName Algorithm { get; }
    public string? KeyFile { get; }
    public string? Passphrase { get; }
    public string Password { get; }

    public EncryptionOptions(Dictionary<string, string>? options)
    {
        Enabled = false;
        Algorithm = HashAlgorithmName.SHA256;
        Password = "";

        if (options == null) return;

        if (options.TryGetValue("ENCRYPT", out var enc))
        {
            var mode = enc.Trim().ToUpperInvariant();
            // Fail closed: an unrecognized value used to mean "off", so a typo wrote plaintext.
            if (mode is not ("ON" or "TRUE" or "OFF" or "FALSE" or "MACHINE" or "PASSWORD" or "KEYFILE" or "PORTAL"))
                throw new ExecutionException(
                    $"Unsupported ENCRYPT value '{enc}'. Use ON, OFF, MACHINE, PASSWORD, KEYFILE or PORTAL.");
            IsMachineBound = mode == "MACHINE";
            Enabled = mode is "ON" or "TRUE" or "MACHINE" or "PASSWORD" or "KEYFILE" or "PORTAL";

            if (mode == "PORTAL")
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

        if (options.TryGetValue("KEYFILE", out var kf)) KeyFile = kf;
        if (options.TryGetValue("PASSPHRASE", out var pp)) Passphrase = pp;
        if (options.TryGetValue("PASSWORD", out var p)) Password = p;

        // Fail closed: a password-based encryption mode must supply an actual key. Previously a
        // missing PASSWORD silently fell back to a hardcoded, source-public default, which gave
        // only the appearance of confidentiality. MACHINE/PORTAL/KEYFILE provide their own key.
        if (Enabled && !IsMachineBound && string.IsNullOrEmpty(KeyFile) && string.IsNullOrEmpty(Password))
            throw new ExecutionException(
                "Encryption is enabled but no key was supplied. Provide PASSWORD or KEYFILE, " +
                "or use ENCRYPT = MACHINE or ENCRYPT = PORTAL.");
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
        else if (!string.IsNullOrEmpty(KeyFile))
        {
            await CryptoUtils.DecryptFileWithSshAsync(inputFile, outputFile, KeyFile, true, Passphrase, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            CryptoUtils.DecryptFile(inputFile, outputFile, Password, true, Algorithm);
        }
    }

    /// <summary>
    /// Decrypts a stream if encryption is enabled.
    /// </summary>
    public Stream DecryptStream(Stream inputStream)
    {
        if (!Enabled)
        {
            return inputStream;
        }

        if (IsMachineBound)
        {
            return MachineBoundCrypto.DecryptStream(inputStream);
        }
        else if (!string.IsNullOrEmpty(KeyFile))
        {
            return CryptoUtils.DecryptStreamWithSsh(inputStream, KeyFile, Passphrase);
        }
        else
        {
            return CryptoUtils.DecryptStream(inputStream, Password, Algorithm);
        }
    }

    /// <summary>
    /// Encrypts a file if encryption is enabled.
    /// </summary>
    /// <param name="inputFile">The plain source file.</param>
    /// <param name="outputFile">The target encrypted file.</param>
    public async Task EncryptFileAsync(string inputFile, string outputFile, CancellationToken cancellationToken = default)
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
            await MachineBoundCrypto.EncryptFileAsync(inputFile, outputFile, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrEmpty(KeyFile))
        {
            await CryptoUtils.EncryptFileWithSshAsync(inputFile, outputFile, KeyFile, true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            CryptoUtils.EncryptFile(inputFile, outputFile, Password, true, Algorithm);
        }
    }
}
