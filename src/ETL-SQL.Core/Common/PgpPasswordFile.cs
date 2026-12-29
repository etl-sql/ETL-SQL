using System.Security.Cryptography;
using System.Text;
using ETL_SQL.Core.Common.Exceptions;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace ETL_SQL.Common;

/// <summary>
/// Password-based OpenPGP files (#539), which GnuPG, Kleopatra and other OpenPGP tools open. PgpCore has
/// no password mode, and BouncyCastle always writes 65,536 rounds of key derivation, which makes a weak
/// password cheap to guess. This writes the RFC 4880 packets itself with the highest count the format has,
/// and reads through BouncyCastle.
/// </summary>
internal static class PgpPasswordFile
{
    // RFC 4880 §3.7.1.3: the count is stored in one byte, and 0xFF is the highest, 65,011,712.
    public const string NoIntegrityHelp = "No output was written. Ask the sender for a current PGP format, or, if your organization allows it, "
        + "set PGP_REQUIRE_INTEGRITY = OFF on the connection or on DECRYPT FILE to read it anyway.";

    private const byte CodedCount = 0xFF;
    private const long Count = (16L + (CodedCount & 15)) << ((CodedCount >> 4) + 6);
    private const int SaltSize = 8;
    private const int BufferSize = 1 << 16;

    /// <summary>Writes <paramref name="input"/> to <paramref name="output"/> as an OpenPGP message.</summary>
    /// <param name="contentName">The file name stored in the message; some tools use it when they decrypt.</param>
    public static void Encrypt(string input, string output, string password, PgpProfile profile,
        HashAlgorithmName? keyHash, string contentName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ExecutionException("A PASSWORD to encrypt a file cannot be empty.");
        profile.Validate();
        if (profile.Cipher == PgpCipher.Recipient)
            throw new ExecutionException("PGP_CIPHER = 'RECIPIENT' takes the cipher from the recipient's key, so it needs PGP_KEY.");

        using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var target = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None);
        if (!profile.Armor)
        {
            WriteMessage(source, target, password, profile, keyHash ?? HashAlgorithmName.SHA256, contentName, cancellationToken);
            return;
        }
        var armored = new ArmoredOutputStream(target);
        armored.SetHeader("Version", null);
        WriteMessage(source, armored, password, profile, keyHash ?? HashAlgorithmName.SHA256, contentName, cancellationToken);
        armored.Close();
    }

    private static void WriteMessage(FileStream source, Stream target, string password, PgpProfile profile,
        HashAlgorithmName keyHash, string contentName, CancellationToken cancellationToken)
    {
        var (tag, name, keySize, blockSize) = profile.Cipher switch
        {
            PgpCipher.Aes192 => (SymmetricKeyAlgorithmTag.Aes192, "AES", 24, 16),
            PgpCipher.Aes128 => (SymmetricKeyAlgorithmTag.Aes128, "AES", 16, 16),
            PgpCipher.Camellia256 => (SymmetricKeyAlgorithmTag.Camellia256, "CAMELLIA", 32, 16),
            PgpCipher.TripleDes => (SymmetricKeyAlgorithmTag.TripleDes, "DESEDE", 24, 8),
            _ => (SymmetricKeyAlgorithmTag.Aes256, "AES", 32, 16),
        };
        var hashTag = keyHash == HashAlgorithmName.SHA512 ? HashAlgorithmTag.Sha512 : HashAlgorithmTag.Sha256;
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var key = DeriveKey(keyHash, password, salt, keySize);
        try
        {
            // Symmetric-key encrypted session key packet, version 4, iterated and salted (§5.3).
            target.Write([0xC3, 4 + SaltSize + 1, 4, (byte)tag, 3, (byte)hashTag, .. salt, CodedCount]);

            // Integrity-protected data packet, version 1 (§5.13): CFB with a zero IV, a random first block
            // whose last two bytes repeat, the content, and a SHA-1 over all of it.
            var cipher = CipherUtilities.GetCipher(name + "/CFB/NoPadding");
            cipher.Init(forEncryption: true, new ParametersWithIV(new KeyParameter(key), new byte[blockSize]));
            var packet = new BcpgOutputStream(target, PacketTag.SymmetricEncryptedIntegrityProtected, new byte[BufferSize]);
            packet.WriteByte(1);
            using var body = new ProtectedBody(packet, cipher);
            var prefix = RandomNumberGenerator.GetBytes(blockSize + 2);
            prefix[blockSize] = prefix[blockSize - 2];
            prefix[blockSize + 1] = prefix[blockSize - 1];
            body.Write(prefix);

            var compression = profile.Compression switch
            {
                PgpCompression.Zip => CompressionAlgorithmTag.Zip,
                PgpCompression.Zlib => CompressionAlgorithmTag.ZLib,
                PgpCompression.Bzip2 => CompressionAlgorithmTag.BZip2,
                _ => CompressionAlgorithmTag.Uncompressed,
            };
            if (compression == CompressionAlgorithmTag.Uncompressed)
            {
                WriteLiteral(source, body, contentName, cancellationToken);
            }
            else
            {
                using var compressed = new PgpCompressedDataGenerator(compression).Open(body);
                WriteLiteral(source, compressed, contentName, cancellationToken);
            }
            body.Complete();
            packet.Finish();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static void WriteLiteral(FileStream source, Stream target, string contentName, CancellationToken cancellationToken)
    {
        // The name has one length byte, so a longer one is left out rather than cut.
        var name = Encoding.UTF8.GetByteCount(contentName) > byte.MaxValue ? string.Empty : contentName;
        using var literal = new PgpLiteralDataGenerator().Open(target, PgpLiteralData.Binary, name, source.Length, DateTime.UtcNow);
        var buffer = new byte[BufferSize];
        for (int read; (read = source.Read(buffer)) > 0;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            literal.Write(buffer, 0, read);
        }
    }

    /// <summary>The iterated and salted string-to-key function (§3.7.1.3).</summary>
    private static byte[] DeriveKey(HashAlgorithmName hash, string password, byte[] salt, int size)
    {
        byte[] unit = [.. salt, .. Encoding.UTF8.GetBytes(password)];
        var block = new byte[unit.Length * (BufferSize / unit.Length + 1)];
        for (var at = 0; at < block.Length; at += unit.Length) unit.CopyTo(block, at);
        var key = new byte[size];
        try
        {
            for (int done = 0, pass = 0; done < size; pass++)
            {
                using var digest = IncrementalHash.CreateHash(hash);
                digest.AppendData(new byte[pass]);
                for (var left = Math.Max(Count, unit.Length); left > 0;)
                {
                    var take = (int)Math.Min(left, block.Length);
                    digest.AppendData(block, 0, take);
                    left -= take;
                }
                var part = digest.GetHashAndReset();
                var used = Math.Min(part.Length, size - done);
                part.AsSpan(0, used).CopyTo(key.AsSpan(done));
                CryptographicOperations.ZeroMemory(part);
                done += used;
            }
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(unit);
            CryptographicOperations.ZeroMemory(block);
        }
    }

    /// <summary>
    /// Decrypts an OpenPGP file with its password. The content is in <paramref name="output"/> before its
    /// integrity check runs, so the caller must discard that file when this throws.
    /// </summary>
    public static PgpDecryptResult Decrypt(string input, string output, string password, bool requireIntegrity, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(input);
        using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var target = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None);

        var data = Guard(name, "it is not a complete OpenPGP file.", () => FindPasswordData(source))
            ?? throw new ExecutionException($"Could not decrypt '{name}': it was encrypted for a key, not with a password. Use PGP_KEY with your private key.");
        var integrityProtected = data.IsIntegrityProtected();
        if (requireIntegrity && !integrityProtected)
            throw new ExecutionException($"Could not decrypt '{name}': it has no integrity check (an old PGP format), so a change to it cannot be detected. " + NoIntegrityHelp);

        const string wrong = "the password is wrong, or the file was changed after it was encrypted.";
        using var clear = Guard(name, wrong, () => data.GetDataStreamUtf8(password.ToCharArray()));
        using var content = Guard(name, wrong, () => FindContent(clear));
        var buffer = new byte[BufferSize];
        for (int read; (read = Guard(name, wrong, () => content.Read(buffer, 0, buffer.Length))) > 0;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            target.Write(buffer, 0, read);
        }
        if (integrityProtected && !Guard(name, wrong, data.Verify))
            throw new ExecutionException($"Could not decrypt '{name}': the file was changed after it was encrypted.");
        return new PgpDecryptResult(integrityProtected);
    }

    private static PgpPbeEncryptedData? FindPasswordData(Stream source)
    {
        var factory = new PgpObjectFactory(PgpUtilities.GetDecoderStream(source));
        var item = factory.NextPgpObject();
        while (item is PgpMarker) item = factory.NextPgpObject();
        return item is PgpEncryptedDataList list
            ? list.GetEncryptedDataObjects().OfType<PgpPbeEncryptedData>().FirstOrDefault()
            : throw new PgpException("No encrypted data.");
    }

    private static Stream FindContent(Stream clear)
    {
        var factory = new PgpObjectFactory(clear);
        while (true)
        {
            switch (factory.NextPgpObject())
            {
                case PgpCompressedData compressed: factory = new PgpObjectFactory(compressed.GetDataStream()); break;
                case PgpLiteralData literal: return literal.GetInputStream();
                case null: throw new PgpException("No content.");
            }
        }
    }

    // A wrong password can pass the format's two-byte check and then fail anywhere in the parser, so
    // every failure to read the message gets the same answer. Failures to write are not caught here.
    private static T Guard<T>(string name, string problem, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is PgpException or IOException or CryptoException or GeneralSecurityException
            or InvalidCastException or ArgumentException or InvalidOperationException or IndexOutOfRangeException or NotSupportedException)
        {
            throw new ExecutionException($"Could not decrypt '{name}': {problem}", ex);
        }
    }

    /// <summary>Encrypts what is written to it and hashes it for the integrity check.</summary>
    private sealed class ProtectedBody(Stream target, IBufferedCipher cipher) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        private byte[] _output = [];

        public void Complete()
        {
            byte[] header = [0xD3, 20];
            Write(header);
            Encrypt(_hash.GetHashAndReset());
            target.Write(cipher.DoFinal());
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _hash.AppendData(buffer);
            Encrypt(buffer);
        }

        private void Encrypt(ReadOnlySpan<byte> buffer)
        {
            var size = cipher.GetUpdateOutputSize(buffer.Length);
            if (_output.Length < size) _output = new byte[size];
            target.Write(_output, 0, cipher.ProcessBytes(buffer, _output));
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void WriteByte(byte value) => Write([value]);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _hash.Dispose();
            base.Dispose(disposing);
        }
    }
}
