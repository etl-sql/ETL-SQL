using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using PgpCore;

namespace ETL_SQL.Common;
/// <summary>
/// Utility class for encryption and decryption of strings and files.
/// Uses AES-256 with PBKDF2 key derivation or RSA (SSH) key pairs.
/// </summary>
public static class CryptoUtils
{
    private const int KeySize = 256;
    private const int Iterations = 600000;
    private const int SaltSize = 16;
    private const int IvSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int FileTagSize = 32;
    private const byte CURRENT_VERSION = 2;
    private static readonly byte[] FileMagicV2 = Encoding.ASCII.GetBytes("ETLSQL2");
    private static readonly byte[] SshFileMagicV2 = Encoding.ASCII.GetBytes("ETLSQLSSH2");

    /// <summary>
    /// Encrypts a string using the specified password and optional algorithm.
    /// </summary>
    public static string Encrypt(string plainText, string password, HashAlgorithmName? algo = null)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password cannot be null or empty.", nameof(password));
        var hashAlgo = algo ?? HashAlgorithmName.SHA256;
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, hashAlgo, KeySize / 8);

        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var plaintextBytes = Encoding.UTF8.GetBytes(plainText);
        var ciphertext = new byte[plaintextBytes.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plaintextBytes, ciphertext, tag);
        }

        using var ms = new MemoryStream(1 + SaltSize + NonceSize + TagSize + ciphertext.Length);
        ms.WriteByte(CURRENT_VERSION);
        ms.Write(salt, 0, SaltSize);
        ms.Write(nonce, 0, NonceSize);
        ms.Write(tag, 0, TagSize);
        ms.Write(ciphertext, 0, ciphertext.Length);

        return "ENC:" + Convert.ToBase64String(ms.ToArray());
    }

    /// <summary>
    /// True when <paramref name="value"/> is <c>ENC:</c> ciphertext from <see cref="Encrypt"/>. The prefix
    /// matches in any case, as script sealing has always matched it, so a value that sealing leaves
    /// alone is also one that decryption accepts.
    /// </summary>
    public static bool IsEncrypted(string? value) =>
        value is not null && value.StartsWith("ENC:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Decrypts a string that was encrypted using <see cref="Encrypt"/>.
    /// </summary>
    public static string Decrypt(string cipherText, string password, HashAlgorithmName? algo = null)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password cannot be null or empty.", nameof(password));
        if (string.IsNullOrEmpty(cipherText)) return cipherText;
        if (!IsEncrypted(cipherText)) return cipherText;

        try
        {
            var hashAlgo = algo ?? HashAlgorithmName.SHA256;
            byte[] fullBytes = Convert.FromBase64String(cipherText.Substring(4));

            int iterations = Iterations;
            int keySize = KeySize;

            if (fullBytes.Length > 0 && fullBytes[0] == CURRENT_VERSION)
            {
                if (fullBytes.Length < 1 + SaltSize + NonceSize + TagSize)
                    throw new ExecutionException("Invalid encrypted connection string format.");

                var v2Salt = fullBytes.AsSpan(1, SaltSize).ToArray();
                var nonce = fullBytes.AsSpan(1 + SaltSize, NonceSize).ToArray();
                var tag = fullBytes.AsSpan(1 + SaltSize + NonceSize, TagSize).ToArray();
                var v2Encrypted = fullBytes.AsSpan(1 + SaltSize + NonceSize + TagSize).ToArray();
                var v2Key = Rfc2898DeriveBytes.Pbkdf2(password, v2Salt, iterations, hashAlgo, keySize / 8);
                var plaintext = new byte[v2Encrypted.Length];
                using (var aesGcm = new AesGcm(v2Key, TagSize))
                {
                    aesGcm.Decrypt(nonce, v2Encrypted, tag, plaintext);
                }

                return Encoding.UTF8.GetString(plaintext);
            }

            // Only the authenticated (AES-GCM) format is accepted.
            throw new ExecutionException("Unsupported encrypted value format. Encrypt the value again with 'etl-sql encrypt'.");
        }
        catch (CryptographicException)
        {
            throw new ExecutionException("Failed to decrypt: Invalid password or corrupted data.");
        }
        catch (Exception ex) when (!(ex is ExecutionException))
        {
            throw new ExecutionException($"Decryption error: {ex.Message}");
        }
    }
    /// <summary>
    /// Encrypts a file on disk using a password.
    /// </summary>
    public static void EncryptFile(string inputFile, string outputFile, string password, bool overwrite, HashAlgorithmName? algo = null)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password cannot be null or empty.", nameof(password));
        if (File.Exists(outputFile) && !overwrite)
            throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {outputFile}");

        var hashAlgo = algo ?? HashAlgorithmName.SHA256;
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        var (encryptionKey, hmacKey) = DeriveFileKeys(password, salt, hashAlgo);
        var tempCipher = outputFile + ".tmp-" + Guid.NewGuid().ToString("N");

        try
        {
            using (var aes = Aes.Create())
            {
                aes.Key = encryptionKey;
                aes.GenerateIV();

                using (var fsIn = new FileStream(inputFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var fsCipher = new FileStream(tempCipher, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var encryptor = aes.CreateEncryptor(aes.Key, aes.IV))
                using (var cs = new CryptoStream(fsCipher, encryptor, CryptoStreamMode.Write))
                {
                    fsIn.CopyTo(cs);
                }

                WriteAuthenticatedFile(outputFile, salt, aes.IV, hmacKey, tempCipher);
            }
        }
        finally
        {
            TryDeleteFile(tempCipher);
        }
    }

    /// <summary>
    /// Decrypts a file on disk using a password.
    /// </summary>
    public static void DecryptFile(string inputFile, string outputFile, string password, bool overwrite, HashAlgorithmName? algo = null)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password cannot be null or empty.", nameof(password));
        if (File.Exists(outputFile) && !overwrite)
            throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {outputFile}");

        var hashAlgo = algo ?? HashAlgorithmName.SHA256;
        using (var fsIn = new FileStream(inputFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (TryReadFileMagicV2(fsIn))
            {
                byte[] v2Salt = new byte[SaltSize];
                byte[] v2Iv = new byte[IvSize];
                fsIn.ReadExactly(v2Salt, 0, SaltSize);
                fsIn.ReadExactly(v2Iv, 0, IvSize);
                var cipherStart = fsIn.Position;
                var cipherLength = fsIn.Length - cipherStart - FileTagSize;
                if (cipherLength < 0)
                    throw new ExecutionException("Invalid encrypted file format.");

                var (encryptionKey, hmacKey) = DeriveFileKeys(password, v2Salt, hashAlgo);
                try
                {
                    VerifyAuthenticatedFile(fsIn, v2Salt, v2Iv, hmacKey, cipherStart, cipherLength);
                }
                catch (CryptographicException)
                {
                    throw new ExecutionException(
                        $"Could not decrypt '{Path.GetFileName(inputFile)}': the password is wrong, or the file was changed after it was encrypted.");
                }

                fsIn.Position = cipherStart;
                using var limitedCipher = new LimitedReadStream(fsIn, cipherLength);
                using var v2Aes = Aes.Create();
                v2Aes.Key = encryptionKey;
                v2Aes.IV = v2Iv;
                using var v2Decryptor = v2Aes.CreateDecryptor(v2Aes.Key, v2Aes.IV);
                using var cs = new CryptoStream(limitedCipher, v2Decryptor, CryptoStreamMode.Read);
                using var fsOut = new FileStream(outputFile, FileMode.Create);
                cs.CopyTo(fsOut);
                return;
            }

            throw new ExecutionException(
                $"Could not decrypt '{Path.GetFileName(inputFile)}': it was not encrypted with PASSWORD by ETL-SQL. " +
                "It may be plain text, encrypted with KEYFILE or PGP_KEY, or from an older format; decrypt it with the method that encrypted it.");
        }
    }

    private static bool TryReadFileMagicV2(Stream fs)
    {
        if (fs.Length < FileMagicV2.Length) return false;
        Span<byte> magic = stackalloc byte[FileMagicV2.Length];
        fs.ReadExactly(magic);
        return magic.SequenceEqual(FileMagicV2);
    }

    public static Stream DecryptStream(Stream fsIn, string password, HashAlgorithmName? algo = null)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password cannot be null or empty.", nameof(password));

        var hashAlgo = algo ?? HashAlgorithmName.SHA256;
        if (TryReadFileMagicV2(fsIn))
        {
            byte[] salt = new byte[SaltSize];
            byte[] iv = new byte[IvSize];
            fsIn.ReadExactly(salt, 0, SaltSize);
            fsIn.ReadExactly(iv, 0, IvSize);
            var cipherStart = fsIn.Position;
            var cipherLength = fsIn.Length - cipherStart - FileTagSize;
            if (cipherLength < 0)
                throw new ExecutionException("Invalid encrypted file format.");

            var (encryptionKey, hmacKey) = DeriveFileKeys(password, salt, hashAlgo);
            VerifyStreamTag(fsIn, hmacKey, cipherStart, cipherLength, FileMagicV2, salt, iv);
            var limited = new LimitedReadStream(fsIn, cipherLength);
            var aes = Aes.Create();
            aes.Key = encryptionKey;
            aes.IV = iv;
            var decryptor = aes.CreateDecryptor(aes.Key, aes.IV);
            return new ChainedStream(new CryptoStream(limited, decryptor, CryptoStreamMode.Read), aes);
        }

        throw new ExecutionException("Unsupported encrypted file format. Encrypt the file again.");
    }

    public static Stream DecryptStreamWithSsh(Stream fsIn, string keyFile, string? passphrase = null)
    {
        string pem = File.ReadAllText(keyFile);
        var rsa = RSA.Create();
        if (string.IsNullOrEmpty(passphrase)) rsa.ImportFromPem(pem);
        else rsa.ImportFromEncryptedPem(pem, passphrase);

        if (TryReadMagic(fsIn, SshFileMagicV2))
        {
            byte[] lenBytes = new byte[4];
            fsIn.ReadExactly(lenBytes, 0, 4);
            int keyLen = BitConverter.ToInt32(lenBytes, 0);
            // The wrapped key is exactly one RSA block; check before allocating (TODO CR06).
            if (keyLen != rsa.KeySize / 8)
                throw new ExecutionException("Invalid SSH encrypted file format.");

            byte[] encryptedKey = new byte[keyLen];
            fsIn.ReadExactly(encryptedKey, 0, keyLen);

            byte[] iv = new byte[IvSize];
            fsIn.ReadExactly(iv, 0, IvSize);

            byte[] keyMaterial = rsa.Decrypt(encryptedKey, RSAEncryptionPadding.OaepSHA256);
            if (keyMaterial.Length < 64)
                throw new ExecutionException("Invalid SSH encrypted file key material.");

            byte[] aesKey = keyMaterial.AsSpan(0, 32).ToArray();
            byte[] hmacKey = keyMaterial.AsSpan(32, 32).ToArray();
            var cipherStart = fsIn.Position;
            var cipherLength = fsIn.Length - cipherStart - FileTagSize;
            if (cipherLength < 0)
                throw new ExecutionException("Invalid SSH encrypted file format.");

            VerifyStreamTag(fsIn, hmacKey, cipherStart, cipherLength, SshFileMagicV2, lenBytes, encryptedKey, iv);
            var limitedCipher = new LimitedReadStream(fsIn, cipherLength);
            var aes = Aes.Create();
            var decryptor = aes.CreateDecryptor(aesKey, iv);
            return new ChainedStream(new CryptoStream(limitedCipher, decryptor, CryptoStreamMode.Read), aes, rsa);
        }

        throw new ExecutionException("SSH stream decryption is not in a recognized format.");
    }

    private static bool TryReadMagic(Stream fs, byte[] expectedMagic)
    {
        if (fs.Length < expectedMagic.Length) return false;
        Span<byte> magic = stackalloc byte[expectedMagic.Length];
        fs.ReadExactly(magic);
        return magic.SequenceEqual(expectedMagic);
    }

    private static (byte[] EncryptionKey, byte[] HmacKey) DeriveFileKeys(string password, byte[] salt, HashAlgorithmName hashAlgo)
    {
        var keyMaterial = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, hashAlgo, 64);
        return (keyMaterial[..32], keyMaterial[32..]);
    }

    private static void WriteAuthenticatedFile(string outputFile, byte[] salt, byte[] iv, byte[] hmacKey, string tempCipher)
    {
        using var hmac = new HMACSHA256(hmacKey);
        using var fsOut = new FileStream(outputFile, FileMode.Create);
        WriteAndHash(fsOut, hmac, FileMagicV2);
        WriteAndHash(fsOut, hmac, salt);
        WriteAndHash(fsOut, hmac, iv);

        var buffer = new byte[81920];
        using (var fsCipher = new FileStream(tempCipher, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int read;
            while ((read = fsCipher.Read(buffer, 0, buffer.Length)) > 0)
            {
                fsOut.Write(buffer, 0, read);
                hmac.TransformBlock(buffer, 0, read, null, 0);
            }
        }

        hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        fsOut.Write(hmac.Hash!, 0, hmac.Hash!.Length);
    }

    private static void VerifyAuthenticatedFile(FileStream fsIn, byte[] salt, byte[] iv, byte[] hmacKey, long cipherStart, long cipherLength)
    {
        using var hmac = new HMACSHA256(hmacKey);
        hmac.TransformBlock(FileMagicV2, 0, FileMagicV2.Length, null, 0);
        hmac.TransformBlock(salt, 0, salt.Length, null, 0);
        hmac.TransformBlock(iv, 0, iv.Length, null, 0);

        var buffer = new byte[81920];
        var remaining = cipherLength;
        while (remaining > 0)
        {
            var read = fsIn.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0)
                throw new ExecutionException("Invalid encrypted file format.");
            hmac.TransformBlock(buffer, 0, read, null, 0);
            remaining -= read;
        }
        hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

        var expectedTag = new byte[FileTagSize];
        fsIn.ReadExactly(expectedTag, 0, expectedTag.Length);
        if (!CryptographicOperations.FixedTimeEquals(hmac.Hash!, expectedTag))
            throw new CryptographicException("Encrypted file authentication failed.");
    }

    /// <summary>
    /// Checks the HMAC-SHA256 tag that follows the ciphertext before any of it is decrypted, then
    /// leaves <paramref name="stream"/> at the start of the ciphertext. The streaming decryptors
    /// used to return plaintext from a file nobody had authenticated.
    /// </summary>
    internal static void VerifyStreamTag(Stream stream, byte[] hmacKey, long cipherStart, long cipherLength, params byte[][] header)
    {
        using var hmac = new HMACSHA256(hmacKey);
        foreach (var part in header)
            hmac.TransformBlock(part, 0, part.Length, null, 0);

        stream.Position = cipherStart;
        var buffer = new byte[81920];
        var remaining = cipherLength;
        while (remaining > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0)
                throw new CryptographicException("Encrypted stream is truncated.");
            hmac.TransformBlock(buffer, 0, read, null, 0);
            remaining -= read;
        }
        hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

        var expectedTag = new byte[FileTagSize];
        stream.ReadExactly(expectedTag, 0, expectedTag.Length);
        if (!CryptographicOperations.FixedTimeEquals(hmac.Hash!, expectedTag))
            throw new CryptographicException("Encrypted stream authentication failed.");
        stream.Position = cipherStart;
    }

    private static void WriteAndHash(Stream stream, HMAC hmac, byte[] bytes)
    {
        stream.Write(bytes, 0, bytes.Length);
        hmac.TransformBlock(bytes, 0, bytes.Length, null, 0);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private sealed class LimitedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _length;
        private long _remaining;

        public LimitedReadStream(Stream inner, long length)
        {
            _inner = inner;
            _length = length;
            _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _length - _remaining; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            var read = _inner.Read(buffer, offset, (int)Math.Min(count, _remaining));
            _remaining -= read;
            return read;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0) return 0;
            var read = await _inner.ReadAsync(buffer.Slice(0, (int)Math.Min(buffer.Length, _remaining)), cancellationToken).ConfigureAwait(false);
            _remaining -= read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Encrypts a file using an SSH (RSA) public key.
    /// </summary>
    public static async Task EncryptFileWithSshAsync(
        string inputFile,
        string outputFile,
        string keyFile,
        bool overwrite,
        CancellationToken cancellationToken = default,
        Action<string>? onWarning = null)
    {
        if (File.Exists(outputFile) && !overwrite)
            throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {outputFile}");

        string pem = await File.ReadAllTextAsync(keyFile, cancellationToken).ConfigureAwait(false);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        // Refuse a key under 2048 bits before anything is written; warn below 3072 (TODO CR03).
        var keyWarning = KeyStrengthPolicy.CheckRsaForNewOutput(rsa, $"KEYFILE '{Path.GetFileName(keyFile)}'");
        if (keyWarning != null) onWarning?.Invoke(keyWarning);

        byte[] aesKey = RandomNumberGenerator.GetBytes(KeySize / 8);
        byte[] hmacKey = RandomNumberGenerator.GetBytes(32);
        byte[] keyMaterial = new byte[aesKey.Length + hmacKey.Length];
        Buffer.BlockCopy(aesKey, 0, keyMaterial, 0, aesKey.Length);
        Buffer.BlockCopy(hmacKey, 0, keyMaterial, aesKey.Length, hmacKey.Length);
        byte[] encryptedKey = rsa.Encrypt(keyMaterial, RSAEncryptionPadding.OaepSHA256);

        using var aes = Aes.Create();
        aes.Key = aesKey;
        aes.GenerateIV();
        byte[] iv = aes.IV;
        var tempCipher = outputFile + ".tmp-" + Guid.NewGuid().ToString("N");

        try
        {
            using (var encryptor = aes.CreateEncryptor(aes.Key, aes.IV))
            await using (var fsIn = new FileStream(inputFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            await using (var fsCipher = new FileStream(tempCipher, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await using (var cs = new CryptoStream(fsCipher, encryptor, CryptoStreamMode.Write))
            {
                await fsIn.CopyToAsync(cs, cancellationToken).ConfigureAwait(false);
            }

            await WriteAuthenticatedSshFileAsync(outputFile, encryptedKey, iv, hmacKey, tempCipher, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(tempCipher);
        }
    }

    /// <summary>
    /// Decrypts a file using an SSH (RSA) private key.
    /// </summary>
    public static async Task DecryptFileWithSshAsync(
        string inputFile,
        string outputFile,
        string keyFile,
        bool overwrite,
        string? passphrase = null,
        CancellationToken cancellationToken = default,
        Action<string>? onWarning = null)
    {
        if (File.Exists(outputFile) && !overwrite)
            throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {outputFile}");

        string pem = await File.ReadAllTextAsync(keyFile, cancellationToken).ConfigureAwait(false);
        using var rsa = RSA.Create();
        if (string.IsNullOrEmpty(passphrase)) rsa.ImportFromPem(pem);
        else rsa.ImportFromEncryptedPem(pem, passphrase);
        // Old files stay readable whatever the key size; a small key is only reported (TODO CR03).
        if (KeyStrengthPolicy.ClassifyRsa(rsa.KeySize) == RsaKeyStrength.Refused)
            onWarning?.Invoke($"KEYFILE '{Path.GetFileName(keyFile)}' is a {rsa.KeySize}-bit RSA key, which can be broken. " +
                "The file was decrypted; re-encrypt what it protects to a key of 3072 bits or more.");

        await using (var fsIn = new FileStream(inputFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
        {
            if (await TryReadMagicAsync(fsIn, SshFileMagicV2, cancellationToken).ConfigureAwait(false))
            {
                byte[] lenBytesV2 = new byte[4];
                await fsIn.ReadExactlyAsync(lenBytesV2, cancellationToken).ConfigureAwait(false);
                int keyLenV2 = BitConverter.ToInt32(lenBytesV2, 0);
                // The wrapped key is exactly one RSA block; check before allocating (TODO CR06).
                if (keyLenV2 != rsa.KeySize / 8)
                    throw new ExecutionException("Invalid SSH encrypted file format.");

                byte[] encryptedKeyV2 = new byte[keyLenV2];
                await fsIn.ReadExactlyAsync(encryptedKeyV2, cancellationToken).ConfigureAwait(false);

                byte[] ivV2 = new byte[IvSize];
                await fsIn.ReadExactlyAsync(ivV2, cancellationToken).ConfigureAwait(false);

                byte[] keyMaterial;
                try
                {
                    keyMaterial = rsa.Decrypt(encryptedKeyV2, RSAEncryptionPadding.OaepSHA256);
                }
                catch (CryptographicException)
                {
                    throw new ExecutionException(
                        $"Could not decrypt '{Path.GetFileName(inputFile)}': the private key does not match the public key the file was encrypted to.");
                }
                if (keyMaterial.Length < 64)
                    throw new ExecutionException("Invalid SSH encrypted file key material.");

                byte[] aesKeyV2 = keyMaterial.AsSpan(0, 32).ToArray();
                byte[] hmacKeyV2 = keyMaterial.AsSpan(32, 32).ToArray();
                var cipherStart = fsIn.Position;
                var cipherLength = fsIn.Length - cipherStart - FileTagSize;
                if (cipherLength < 0)
                    throw new ExecutionException("Invalid SSH encrypted file format.");

                try
                {
                    await VerifyAuthenticatedSshFileAsync(fsIn, encryptedKeyV2, ivV2, hmacKeyV2, cipherStart, cipherLength, cancellationToken).ConfigureAwait(false);
                }
                catch (CryptographicException)
                {
                    throw new ExecutionException(
                        $"Could not decrypt '{Path.GetFileName(inputFile)}': the file was changed after it was encrypted.");
                }

                fsIn.Position = cipherStart;
                using var limitedCipher = new LimitedReadStream(fsIn, cipherLength);
                using var aesV2 = Aes.Create();
                using var decryptorV2 = aesV2.CreateDecryptor(aesKeyV2, ivV2);
                await using var fsOutV2 = new FileStream(outputFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await using var csV2 = new CryptoStream(limitedCipher, decryptorV2, CryptoStreamMode.Read);
                await csV2.CopyToAsync(fsOutV2, cancellationToken).ConfigureAwait(false);
                return;
            }

            throw new ExecutionException(
                $"Could not decrypt '{Path.GetFileName(inputFile)}': it was not encrypted with KEYFILE by ETL-SQL. " +
                "It may be plain text, encrypted with PASSWORD or PGP_KEY, or from an older format; decrypt it with the method that encrypted it.");
        }
    }

    private static async Task WriteAuthenticatedSshFileAsync(
        string outputFile,
        byte[] encryptedKey,
        byte[] iv,
        byte[] hmacKey,
        string tempCipher,
        CancellationToken cancellationToken)
    {
        using var hmac = new HMACSHA256(hmacKey);
        await using var fsOut = new FileStream(outputFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await WriteAndHashAsync(fsOut, hmac, SshFileMagicV2, cancellationToken).ConfigureAwait(false);
        await WriteAndHashAsync(fsOut, hmac, BitConverter.GetBytes(encryptedKey.Length), cancellationToken).ConfigureAwait(false);
        await WriteAndHashAsync(fsOut, hmac, encryptedKey, cancellationToken).ConfigureAwait(false);
        await WriteAndHashAsync(fsOut, hmac, iv, cancellationToken).ConfigureAwait(false);

        var buffer = new byte[81920];
        await using (var fsCipher = new FileStream(tempCipher, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
        {
            int read;
            while ((read = await fsCipher.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                await fsOut.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hmac.TransformBlock(buffer, 0, read, null, 0);
            }
        }

        hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        await fsOut.WriteAsync(hmac.Hash!, cancellationToken).ConfigureAwait(false);
    }

    private static async Task VerifyAuthenticatedSshFileAsync(FileStream fsIn, byte[] encryptedKey, byte[] iv, byte[] hmacKey, long cipherStart, long cipherLength, CancellationToken cancellationToken)
    {
        using var hmac = new HMACSHA256(hmacKey);
        hmac.TransformBlock(SshFileMagicV2, 0, SshFileMagicV2.Length, null, 0);
        var keyLengthBytes = BitConverter.GetBytes(encryptedKey.Length);
        hmac.TransformBlock(keyLengthBytes, 0, keyLengthBytes.Length, null, 0);
        hmac.TransformBlock(encryptedKey, 0, encryptedKey.Length, null, 0);
        hmac.TransformBlock(iv, 0, iv.Length, null, 0);

        var buffer = new byte[81920];
        var remaining = cipherLength;
        while (remaining > 0)
        {
            var read = await fsIn.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
                throw new ExecutionException("Invalid SSH encrypted file format.");
            hmac.TransformBlock(buffer, 0, read, null, 0);
            remaining -= read;
        }
        hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

        var expectedTag = new byte[FileTagSize];
        await fsIn.ReadExactlyAsync(expectedTag.AsMemory(0, expectedTag.Length), cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(hmac.Hash!, expectedTag))
            throw new CryptographicException("SSH encrypted file authentication failed.");
    }

    private static async Task WriteAndHashAsync(Stream stream, HMAC hmac, byte[] bytes, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        hmac.TransformBlock(bytes, 0, bytes.Length, null, 0);
    }

    private static async Task<bool> TryReadMagicAsync(FileStream fs, byte[] magic, CancellationToken cancellationToken)
    {
        if (fs.Length < magic.Length) return false;
        byte[] candidate = new byte[magic.Length];
        await fs.ReadExactlyAsync(candidate, cancellationToken).ConfigureAwait(false);
        return candidate.AsSpan().SequenceEqual(magic);
    }

    /// <summary>
    /// Highly secure, zero-password encryption bound to the current OS user and machine (DPAPI).
    /// Used primarily for session state and metadata hardening.
    /// </summary>
    public static string Protect(string plainText, string? optionalEntropy = null)
    {
        if (string.IsNullOrEmpty(plainText)) return plainText;
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return "DPAPI:" + Convert.ToBase64String(ProtectWindows(plainBytes, optionalEntropy));
        }

        return "MACHINE:" + Convert.ToBase64String(ProtectGeneric(plainBytes, optionalEntropy));
    }

    /// <summary>
    /// Machine-scoped variant of <see cref="Protect"/>: any account on this machine can decrypt
    /// (DPAPI LocalMachine on Windows; elsewhere AES-256-CBC with HMAC-SHA256 under keys derived from
    /// the machine key file, see <see cref="GetMachineKey"/>). Use when an
    /// administrator writes data that a differently privileged service account must read back,
    /// e.g. the OS secret store. Pair with restrictive filesystem ACLs.
    /// </summary>
    public static string ProtectMachine(string plainText, string? optionalEntropy = null)
    {
        if (string.IsNullOrEmpty(plainText)) return plainText;
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return "DPAPI-M:" + Convert.ToBase64String(ProtectWindowsMachine(plainBytes, optionalEntropy));
        }

        return "MACHINE:" + Convert.ToBase64String(ProtectGeneric(plainBytes, optionalEntropy));
    }

    /// <summary>
    /// Decrypts data that was protected using <see cref="Protect"/> or <see cref="ProtectMachine"/>.
    /// Throws if attempted on a different machine, or for user-scoped payloads by a different OS user.
    /// </summary>
    public static string Unprotect(string cipherText, string? optionalEntropy = null)
    {
        if (string.IsNullOrEmpty(cipherText)) return cipherText;

        if (cipherText.StartsWith("DPAPI-M:"))
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                throw new ExecutionException("DPAPI encrypted data can only be decrypted on Windows.");

            byte[] cipherBytes = Convert.FromBase64String(cipherText.Substring(8));
            return Encoding.UTF8.GetString(UnprotectWindowsMachine(cipherBytes, optionalEntropy));
        }

        if (cipherText.StartsWith("DPAPI:"))
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                throw new ExecutionException("DPAPI encrypted data can only be decrypted on Windows.");

            byte[] cipherBytes = Convert.FromBase64String(cipherText.Substring(6));
            return Encoding.UTF8.GetString(UnprotectWindows(cipherBytes, optionalEntropy));
        }

        if (cipherText.StartsWith("MACHINE:"))
        {
            byte[] cipherBytes = Convert.FromBase64String(cipherText.Substring(8));
            return Encoding.UTF8.GetString(UnprotectGeneric(cipherBytes, optionalEntropy));
        }

        return cipherText;
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWindows(byte[] plainBytes, string? entropy)
    {
        byte[]? entropyBytes = entropy != null ? Encoding.UTF8.GetBytes(entropy) : null;
        return ProtectedData.Protect(plainBytes, entropyBytes, DataProtectionScope.CurrentUser);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWindows(byte[] cipherBytes, string? entropy)
    {
        byte[]? entropyBytes = entropy != null ? Encoding.UTF8.GetBytes(entropy) : null;
        return ProtectedData.Unprotect(cipherBytes, entropyBytes, DataProtectionScope.CurrentUser);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWindowsMachine(byte[] plainBytes, string? entropy)
    {
        byte[]? entropyBytes = entropy != null ? Encoding.UTF8.GetBytes(entropy) : null;
        return ProtectedData.Protect(plainBytes, entropyBytes, DataProtectionScope.LocalMachine);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWindowsMachine(byte[] cipherBytes, string? entropy)
    {
        byte[]? entropyBytes = entropy != null ? Encoding.UTF8.GetBytes(entropy) : null;
        return ProtectedData.Unprotect(cipherBytes, entropyBytes, DataProtectionScope.LocalMachine);
    }

    // Authenticated (encrypt-then-MAC) machine-bound payload format:
    //   [MachineMagicG2 (8)] [IV (16)] [AES-CBC ciphertext] [HMAC-SHA256 tag (32)]
    // The HMAC covers magic||IV||ciphertext.
    private static readonly byte[] MachineMagicG2 = Encoding.ASCII.GetBytes("ETLSQLG2");

    internal static byte[] ProtectGeneric(byte[] plainBytes, string? entropy)
    {
        var (encKey, macKey) = DeriveMachineSubKeys(GetMachineKey(entropy));
        using var aes = Aes.Create();
        aes.Key = encKey;
        aes.GenerateIV();
        byte[] iv = aes.IV;

        byte[] ciphertext;
        using (var encryptor = aes.CreateEncryptor())
        using (var msCipher = new MemoryStream())
        {
            using (var cs = new CryptoStream(msCipher, encryptor, CryptoStreamMode.Write))
            {
                cs.Write(plainBytes, 0, plainBytes.Length);
            }
            ciphertext = msCipher.ToArray();
        }

        using var ms = new MemoryStream(MachineMagicG2.Length + iv.Length + ciphertext.Length + 32);
        ms.Write(MachineMagicG2);
        ms.Write(iv);
        ms.Write(ciphertext);
        using (var hmac = new HMACSHA256(macKey))
        {
            byte[] tag = hmac.ComputeHash(ms.GetBuffer(), 0, (int)ms.Length);
            ms.Write(tag);
        }
        return ms.ToArray();
    }

    internal static byte[] UnprotectGeneric(byte[] cipherBytes, string? entropy)
    {
        byte[] material = GetMachineKey(entropy);

        if (cipherBytes.Length >= MachineMagicG2.Length
            && cipherBytes.AsSpan(0, MachineMagicG2.Length).SequenceEqual(MachineMagicG2))
        {
            var (encKey, macKey) = DeriveMachineSubKeys(material);
            const int ivLength = 16;
            int tagOffset = cipherBytes.Length - 32;
            if (tagOffset < MachineMagicG2.Length + ivLength)
                throw new ExecutionException("Machine-protected payload is too short.");

            using (var hmac = new HMACSHA256(macKey))
            {
                byte[] expected = hmac.ComputeHash(cipherBytes, 0, tagOffset);
                if (!CryptographicOperations.FixedTimeEquals(expected, cipherBytes.AsSpan(tagOffset, 32)))
                    throw new ExecutionException("Machine-protected payload authentication failed.");
            }

            byte[] iv = new byte[ivLength];
            Buffer.BlockCopy(cipherBytes, MachineMagicG2.Length, iv, 0, ivLength);
            int cipherStart = MachineMagicG2.Length + ivLength;

            using var aes = Aes.Create();
            aes.Key = encKey;
            aes.IV = iv;
            using var decryptor = aes.CreateDecryptor();
            using var msOut = new MemoryStream();
            using (var msIn = new MemoryStream(cipherBytes, cipherStart, tagOffset - cipherStart))
            using (var cs = new CryptoStream(msIn, decryptor, CryptoStreamMode.Read))
            {
                cs.CopyTo(msOut);
            }
            return msOut.ToArray();
        }

        throw new ExecutionException("Unsupported machine-protected payload format.");
    }

    private static (byte[] EncKey, byte[] MacKey) DeriveMachineSubKeys(byte[] material)
    {
        byte[] encKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, material, 32, info: "etl-sql-machine-generic-aes"u8.ToArray());
        byte[] macKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, material, 32, info: "etl-sql-machine-generic-hmac"u8.ToArray());
        return (encKey, macKey);
    }

    internal static byte[] GetMachineKey(string? entropy)
    {
        // A server-mounted key is authoritative where one is provided. A disposable worker's
        // LocalApplicationData is its own single-use scratch, so the file below would be fresh random
        // material on every attempt — and everything it protected, checkpoints included, would be
        // unreadable to the next sandbox even for the same tenant.
        var mounted = ReadMountedMachineKey();
        if (mounted is not null)
        {
            return entropy is null
                ? mounted
                : Rfc2898DeriveBytes.Pbkdf2(mounted, Encoding.UTF8.GetBytes(entropy), 1000, HashAlgorithmName.SHA256, 32);
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        byte[] baseKey = LoadOrCreateMachineKeyFile(Path.Combine(appData, "etl-sql"));

        if (entropy == null) return baseKey;

        // Mix entropy into the key to make it user-bound if entropy is provided
        return Rfc2898DeriveBytes.Pbkdf2(baseKey, Encoding.UTF8.GetBytes(entropy), 1000, HashAlgorithmName.SHA256, 32);
    }

    /// <summary>
    /// Reads <c>machine.key</c> in <paramref name="directory"/>, or creates it on first use. The key appears
    /// under its name only when it is complete, so a program that is killed while it creates the key
    /// cannot leave an empty file that stops every later start (#540).
    /// </summary>
    internal static byte[] LoadOrCreateMachineKeyFile(string directory)
    {
        string keyPath = Path.Combine(directory, "machine.key");
        if (File.Exists(keyPath)) return ReadMachineKeyFile(keyPath);

        // Owner-only directory and files on Unix; on Windows the per-user profile already scopes them.
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else if (!Directory.Exists(directory))
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // Two programs starting together must not each keep a different key. A move cannot decide that:
        // on Unix it can replace a file that appeared a moment ago. The system frees the lock of a killed program.
        using var ownership = LockMachineKeyCreation(keyPath + ".lock");
        if (File.Exists(keyPath)) return ReadMachineKeyFile(keyPath);

        var key = RandomNumberGenerator.GetBytes(32);
        var newPath = keyPath + ".new";
        // Only the owner of the lock writes this file, so one that exists is left from a killed program.
        File.Delete(newPath);
        using (var stream = new FileStream(newPath, OwnerOnly(FileMode.CreateNew)))
        {
            stream.Write(key);
            stream.Flush(flushToDisk: true);
        }
        File.Move(newPath, keyPath);
        return key;
    }

    private static FileStream LockMachineKeyCreation(string lockPath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(lockPath, OwnerOnly(FileMode.OpenOrCreate));
            }
            catch (IOException) when (attempt < 400)
            {
                Thread.Sleep(25);
            }
        }
    }

    private static FileStreamOptions OwnerOnly(FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    private static byte[] ReadMachineKeyFile(string keyPath)
    {
        // A program of an older version may still be writing the file it just created.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var key = File.ReadAllBytes(keyPath);
                if (key.Length >= 32) return key;
            }
            catch (IOException) when (attempt < 20)
            {
            }
            if (attempt >= 20)
                throw new ExecutionException(
                    $"The ETL-SQL machine key file is unreadable or incomplete: {keyPath}. Restore it from a backup. " +
                    "If the file is empty and there is no backup, delete it and ETL-SQL creates a new key; values protected with a lost key cannot be read again.");
            Thread.Sleep(25);
        }
    }

    /// <summary>
    /// Reads the server-mounted machine key when the host provides one, applying the same contract as
    /// <c>SecurityService.GetMachineKey</c>: an absolute path holding at least 32 characters. A
    /// configured-but-unusable key fails rather than silently falling back to host-local material,
    /// because the fallback would protect data under a key the rest of the fleet cannot reproduce.
    /// </summary>
    private static byte[]? ReadMountedMachineKey()
    {
        var keyFile = Environment.GetEnvironmentVariable("ETLSQL_MACHINE_KEY_FILE");
        if (string.IsNullOrWhiteSpace(keyFile)) return null;
        if (!Path.IsPathFullyQualified(keyFile))
            throw new ExecutionException("ETLSQL_MACHINE_KEY_FILE must be an absolute server-mounted path.");

        var key = File.ReadAllText(keyFile).Trim();
        if (key.Length < 32)
            throw new ExecutionException("The mounted ETL-SQL machine key must contain at least 32 characters.");
        return SHA256.HashData(Encoding.UTF8.GetBytes(key));
    }
    /// <summary>
    /// Encrypts a file with a password as standard OpenPGP (#539), so other tools open it. The output appears
    /// only when it is complete.
    /// </summary>
    public static void EncryptFileWithPgpPassword(string inputFile, string outputFile, string password, bool overwrite,
        PgpProfile? profile = null, HashAlgorithmName? keyHash = null, string? contentName = null, CancellationToken cancellationToken = default)
    {
        if (File.Exists(outputFile) && !overwrite)
            throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {outputFile}");
        var tempFile = outputFile + ".etlsql-encrypt-" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            PgpPasswordFile.Encrypt(inputFile, tempFile, password, profile ?? PgpProfile.Default, keyHash,
                contentName ?? Path.GetFileName(inputFile), cancellationToken);
            File.Move(tempFile, outputFile, overwrite);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    /// <summary>
    /// Decrypts a file that was encrypted with a password: OpenPGP from any tool, or the format of ETL-SQL
    /// before 0.24. A wrong password or a changed file leaves no output.
    /// </summary>
    public static PgpDecryptResult DecryptFileWithPassword(string inputFile, string outputFile, string password, bool overwrite,
        bool requireIntegrity = false, HashAlgorithmName? algo = null, CancellationToken cancellationToken = default)
    {
        if (EncryptedFile.Detect(inputFile) != EncryptedFileFormat.OpenPgp)
        {
            // The old format always carries an integrity check.
            DecryptFile(inputFile, outputFile, password, overwrite, algo);
            return new PgpDecryptResult(IntegrityProtected: true);
        }

        if (File.Exists(outputFile) && !overwrite)
            throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {outputFile}");
        var tempFile = outputFile + ".etlsql-decrypt-" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var result = PgpPasswordFile.Decrypt(inputFile, tempFile, password, requireIntegrity, cancellationToken);
            File.Move(tempFile, outputFile, overwrite);
            return result;
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    /// <summary>
    /// Encrypts a file to a PGP public key and, when <paramref name="signingKeyFile"/> is given, signs it
    /// with that private key in the same pass (ROADMAP FO11).
    /// </summary>
    public static async Task EncryptFileWithPgp(string inputFile, string outputFile, string keyFile, bool overwrite,
        string? signingKeyFile = null, string? signingPassphrase = null, PgpProfile? profile = null, string? contentName = null)
    {
        if (File.Exists(outputFile) && !overwrite)
            throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {outputFile}");

        // PgpCore leaves a partial output when signing fails (a wrong passphrase, a public key given
        // as SIGNING_KEY), so write beside the destination and move into place only on success.
        var tempFile = outputFile + ".etlsql-encrypt-" + Guid.NewGuid().ToString("N")[..12];
        contentName ??= Path.GetFileName(inputFile);
        try
        {
            await PgpFactory.RequireRecipientKeyAsync(keyFile);
            using var recipient = PgpFactory.OpenRecipientKey(keyFile);
            if (signingKeyFile == null)
            {
                using var pgp = PgpFactory.Create(new EncryptionKeys(recipient), profile);
                await pgp.EncryptAsync(new FileInfo(inputFile), new FileInfo(tempFile), armor: profile?.Armor ?? true, name: contentName);
            }
            else
            {
                try
                {
                    using var signer = File.OpenRead(signingKeyFile);
                    var keys = new EncryptionKeys(recipient, signer, signingPassphrase ?? string.Empty);
                    using var pgp = PgpFactory.Create(keys, profile);
                    await pgp.EncryptAndSignAsync(new FileInfo(inputFile), new FileInfo(tempFile), armor: profile?.Armor ?? true, name: contentName);
                }
                catch (Exception ex) when (ex is not ExecutionException and not IOException and not OperationCanceledException)
                {
                    throw SigningKeyError(signingKeyFile, ex);
                }
            }
            File.Move(tempFile, outputFile, overwrite);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    /// <summary>
    /// PgpCore reports a wrong passphrase with the key id and a public key as "No PGP secret keys";
    /// name the clause instead. Neither the passphrase nor key material is echoed.
    /// </summary>
    private static ExecutionException SigningKeyError(string signingKeyFile, Exception inner)
    {
        var name = Path.GetFileName(signingKeyFile);
        var kind = inner.GetType().Name;
        if (kind.Contains("Passphrase", StringComparison.Ordinal))
            return new ExecutionException($"Could not sign with '{name}': the SIGNING_PASSWORD is wrong for this SIGNING_KEY.");
        if (kind.Contains("KeyMaterial", StringComparison.Ordinal) || inner.Message.Contains("secret key", StringComparison.OrdinalIgnoreCase))
            return new ExecutionException($"Could not sign with '{name}': SIGNING_KEY must be your PGP private key, not a public key.");
        return new ExecutionException($"Could not sign with '{name}': it is not a usable PGP private key ({kind}).");
    }

    /// <summary>
    /// Decrypts a file using a PGP private key. With <paramref name="verifyKeyFile"/>, the file must be
    /// signed by that public key; an unsigned file, another signer or a changed file fails (ROADMAP FO11).
    /// </summary>
    public static async Task<PgpDecryptResult> DecryptFileWithPgp(string inputFile, string outputFile, string keyFile, string? passphrase, bool overwrite,
        string? verifyKeyFile = null, bool requireIntegrity = false)
    {
        if (File.Exists(outputFile) && !overwrite)
            throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {outputFile}");

        // Decrypt beside the destination and move it into place only on success, so a wrong key,
        // a wrong passphrase, a failed signature check or a file that is not PGP data leaves no
        // partial output (ROADMAP FO06, FO11). PgpCore writes the plaintext before it checks.
        var tempFile = outputFile + ".etlsql-decrypt-" + Guid.NewGuid().ToString("N")[..12];
        var name = Path.GetFileName(inputFile);
        if (EncryptedFile.Detect(inputFile) is EncryptedFileFormat.Password or EncryptedFileFormat.KeyFile)
            throw new ExecutionException($"Could not decrypt '{name}': it is in the format of ETL-SQL before 0.24, not PGP. Use the PASSWORD or KEYFILE it was encrypted with.");
        if (PgpFactory.HoldsOnlyPublicKeys(keyFile))
            throw new ExecutionException($"Could not decrypt '{name}': PGP_KEY '{Path.GetFileName(keyFile)}' is a public key. Reading an encrypted file needs the private key.");
        // Old files without an integrity packet still open; the caller warns. Refuse first when asked,
        // so nothing unauthenticated is written (TODO CR01).
        // When the check can't tell, "required" fails closed.
        var detected = PgpFactory.IsIntegrityProtected(inputFile);
        if (requireIntegrity && detected != true)
            throw new ExecutionException(detected == false
                ? $"Could not decrypt '{name}': it has no integrity check (an old PGP format), so a change to it cannot be detected. " + PgpPasswordFile.NoIntegrityHelp
                : $"Could not decrypt '{name}': it is not a PGP-encrypted file, or its integrity check could not be read. No output was written.");
        var integrityProtected = detected ?? true;
        try
        {
            try
            {
                if (verifyKeyFile == null)
                {
                    using var pgp = PgpFactory.Create(new EncryptionKeys(new FileInfo(keyFile), passphrase ?? string.Empty));
                    await pgp.DecryptFileAsync(new FileInfo(inputFile), new FileInfo(tempFile));
                }
                else
                {
                    using var pgp = PgpFactory.Create(new EncryptionKeys(new FileInfo(verifyKeyFile), new FileInfo(keyFile), passphrase ?? string.Empty));
                    await pgp.DecryptAndVerifyAsync(new FileInfo(inputFile), new FileInfo(tempFile));
                }
            }
            catch (MessageIntegrityException)
            {
                throw new ExecutionException($"Could not decrypt '{name}': the file was changed after it was encrypted.");
            }
            catch (Org.BouncyCastle.Bcpg.OpenPgp.PgpException ex) when (ex.InnerException is Org.BouncyCastle.Crypto.InvalidCipherTextException)
            {
                // The session key would not decrypt: PgpCore says "exception decrypting secret key",
                // which reads like a wrong passphrase. It is a key the file was not encrypted to, or damage.
                throw new ExecutionException(
                    $"Could not decrypt '{name}': PGP_KEY is not the private key this file was encrypted to, or the file is damaged.");
            }
            catch (Org.BouncyCastle.Bcpg.OpenPgp.PgpException ex) when (verifyKeyFile != null && ex.Message.Contains("not signed", StringComparison.OrdinalIgnoreCase))
            {
                throw new ExecutionException($"Could not verify '{name}': it is not signed. No output was written.");
            }
            catch (Org.BouncyCastle.Bcpg.OpenPgp.PgpException ex) when (verifyKeyFile != null && ex.Message.Contains("verify", StringComparison.OrdinalIgnoreCase))
            {
                throw new ExecutionException(
                    $"Could not verify '{name}': it was not signed by the VERIFY_KEY '{Path.GetFileName(verifyKeyFile)}', " +
                    "or it was changed after it was signed. No output was written.");
            }
            File.Move(tempFile, outputFile, overwrite);
            return new PgpDecryptResult(integrityProtected);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    /// <summary>
    /// Creates an ASCII-armored detached OpenPGP signature (<c>.sig</c>) for <paramref name="inputFile"/>
    /// without encrypting it (ROADMAP FO12). Writes beside the destination and moves into place only on
    /// success so a wrong passphrase or public key never leaves a partial file. Never echoes key material.
    /// </summary>
    public static async Task SignFileWithPgpAsync(
        string inputFile,
        string outputFile,
        string signingKeyFile,
        string? passphrase,
        bool overwrite,
        PgpProfile? profile = null)
    {
        if (!File.Exists(inputFile))
            throw new ExecutionException($"Source file for SIGN FILE does not exist: {Path.GetFileName(inputFile)}");
        if (!File.Exists(signingKeyFile))
            throw new ExecutionException($"Signing key file not found: {Path.GetFileName(signingKeyFile)}");
        if (File.Exists(outputFile) && !overwrite)
            throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {outputFile}");

        var tempFile = outputFile + ".etlsql-sign-" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            try
            {
                var keys = new EncryptionKeys(new FileInfo(signingKeyFile), passphrase ?? string.Empty);
                using var pgp = PgpFactory.Create(keys, profile);
                await using var input = File.OpenRead(inputFile);
                await using var output = File.Create(tempFile);
                await pgp.SignDetachedAsync(input, output, armor: profile?.Armor ?? true, headers: null);
            }
            catch (Exception ex) when (ex is not ExecutionException and not IOException and not OperationCanceledException)
            {
                throw DetachedSigningKeyError(signingKeyFile, ex);
            }

            File.Move(tempFile, outputFile, overwrite);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    /// <summary>
    /// Verifies a detached OpenPGP signature (<c>.sig</c>) over <paramref name="inputFile"/> using the
    /// sender's public key (ROADMAP FO12). Fails closed on missing signature, wrong signer, tampered file,
    /// or unusable public key, and never echoes key material.
    /// </summary>
    public static async Task VerifyFileSignatureWithPgpAsync(
        string inputFile,
        string signatureFile,
        string verifyKeyFile)
    {
        var fileName = Path.GetFileName(inputFile);
        var sigName = Path.GetFileName(signatureFile);
        var keyName = Path.GetFileName(verifyKeyFile);

        if (!File.Exists(inputFile))
            throw new ExecutionException($"Source file for VERIFY FILE SIGNATURE does not exist: {fileName}");
        if (!File.Exists(signatureFile))
            throw new ExecutionException($"Signature file for VERIFY FILE SIGNATURE does not exist: {sigName}");
        if (!File.Exists(verifyKeyFile))
            throw new ExecutionException($"Public key file for VERIFY FILE SIGNATURE does not exist: {keyName}");

        EncryptionKeys keys;
        try
        {
            keys = new EncryptionKeys(new FileInfo(verifyKeyFile));
        }
        catch (Exception ex) when (ex is not ExecutionException and not IOException and not OperationCanceledException)
        {
            throw new ExecutionException($"Could not verify '{fileName}': PGP_KEY '{keyName}' is not a usable PGP public key.");
        }

        bool verified;
        try
        {
            using var pgp = PgpFactory.Create(keys);
            await using var input = File.OpenRead(inputFile);
            await using var signature = File.OpenRead(signatureFile);
            verified = await pgp.VerifyDetachedAsync(input, signature);
        }
        catch (Exception ex) when (ex is not ExecutionException and not IOException and not OperationCanceledException)
        {
            verified = false;
        }

        if (!verified)
        {
            throw new ExecutionException(
                $"Could not verify '{fileName}': signature '{sigName}' was not created by PGP_KEY '{keyName}', or the file was modified after signing.");
        }
    }

    private static ExecutionException DetachedSigningKeyError(string signingKeyFile, Exception inner)
    {
        var name = Path.GetFileName(signingKeyFile);
        var kind = inner.GetType().Name;
        if (kind.Contains("Passphrase", StringComparison.Ordinal))
            return new ExecutionException($"Could not sign with '{name}': the PASSWORD is wrong for this PGP_KEY.");
        if (kind.Contains("KeyMaterial", StringComparison.Ordinal) || inner.Message.Contains("secret key", StringComparison.OrdinalIgnoreCase))
            return new ExecutionException($"Could not sign with '{name}': PGP_KEY must be your PGP private key, not a public key.");
        return new ExecutionException($"Could not sign with '{name}': it is not a usable PGP private key ({kind}).");
    }

    /// <summary>
    /// Validates a file's lock status (waiting for lock to clear) and expected hash integrity.
    /// </summary>
    public static void ValidateFileAccess(string filePath, Dictionary<string, string>? options, ETL_SQL.Core.IExecutionContext context)
    {
        if (options == null) return;
        if (!File.Exists(filePath)) return;

        // 1. Wait for lock
        if (options.TryGetValue("WAIT_FOR_LOCK", out var wfl) &&
            (wfl.Equals("ON", StringComparison.OrdinalIgnoreCase) || wfl.Equals("TRUE", StringComparison.OrdinalIgnoreCase)))
        {
            int timeoutSec = 30;
            if (options.TryGetValue("LOCK_TIMEOUT_SEC", out var lts) && int.TryParse(lts, out var ltsv))
            {
                timeoutSec = ltsv;
            }

            var start = DateTime.UtcNow;
            var timeout = TimeSpan.FromSeconds(timeoutSec);
            bool success = false;
            while (DateTime.UtcNow - start < timeout)
            {
                if (File.Exists(filePath))
                {
                    try
                    {
                        using (var fs = File.Open(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        {
                            success = true;
                            break;
                        }
                    }
                    catch (IOException)
                    {
                        // locked
                    }
                }
                System.Threading.Thread.Sleep(200);
            }

            if (!success && !File.Exists(filePath))
            {
                throw new ExecutionException($"Timeout waiting for file to arrive and unlock: {filePath}");
            }
        }

        // 2. Hash validation
        if (options.TryGetValue("EXPECTED_HASH", out var eh) && !string.IsNullOrEmpty(eh))
        {
            string expectedHash = eh.Trim('\'', '\"').ToLowerInvariant();
            string algo = "SHA256";
            if (options.TryGetValue("ALGORITHM", out var a))
            {
                algo = a.ToUpperInvariant();
            }

            using var stream = File.OpenRead(filePath);
            byte[] hashBytes;
            if (algo == "MD5")
            {
                using var hasher = MD5.Create();
                hashBytes = hasher.ComputeHash(stream);
            }
            else if (algo == "SHA1" || algo == "SHA-1")
            {
                using var hasher = SHA1.Create();
                hashBytes = hasher.ComputeHash(stream);
            }
            else if (algo == "SHA256" || algo == "SHA-256" || algo == "SHA2_256")
            {
                using var hasher = SHA256.Create();
                hashBytes = hasher.ComputeHash(stream);
            }
            else if (algo == "SHA512" || algo == "SHA-512" || algo == "SHA2_512")
            {
                using var hasher = SHA512.Create();
                hashBytes = hasher.ComputeHash(stream);
            }
            else
            {
                throw new ExecutionException($"Unsupported hash algorithm: {algo}. Supported: MD5, SHA1, SHA256, SHA512.");
            }

            string actualHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
            if (actualHash != expectedHash)
            {
                throw new ExecutionException($"File integrity check failed: Expected hash '{expectedHash}' but got '{actualHash}' for file '{filePath}'.");
            }
        }
    }
}
