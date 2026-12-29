using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Opens an encrypted file the way another tool would: with the BouncyCastle OpenPGP reader and no
/// ETL-SQL code, so a file in a private format fails here.
/// </summary>
internal static class PgpInspector
{
    internal sealed record Message(byte[] Content, string Name, bool IntegrityChecked)
    {
        public string Text => System.Text.Encoding.UTF8.GetString(Content).TrimStart('\uFEFF');

        public (string Name, string Text) SingleZipEntry()
        {
            using var zip = new ZipArchive(new MemoryStream(Content), ZipArchiveMode.Read);
            var entry = zip.Entries.Single();
            using var reader = new StreamReader(entry.Open());
            return (entry.FullName, reader.ReadToEnd());
        }
    }

    public static Message OpenWithPassword(string file, string password)
    {
        using var decoder = PgpUtilities.GetDecoderStream(File.OpenRead(file));
        var data = List(decoder).GetEncryptedDataObjects().OfType<PgpPbeEncryptedData>().Single();
        using var clear = data.GetDataStreamUtf8(password.ToCharArray());
        var (content, name) = ReadLiteral(clear);
        return new Message(content, name, data.IsIntegrityProtected() && data.Verify());
    }

    public static Message OpenWithKey(string file, string privateKeyFile, string passphrase)
    {
        using var decoder = PgpUtilities.GetDecoderStream(File.OpenRead(file));
        using var keyStream = PgpUtilities.GetDecoderStream(File.OpenRead(privateKeyFile));
        var secrets = new PgpSecretKeyRingBundle(keyStream);
        var data = List(decoder).GetEncryptedDataObjects().OfType<PgpPublicKeyEncryptedData>().Single();
        using var clear = data.GetDataStream(secrets.GetSecretKey(data.KeyId).ExtractPrivateKey(passphrase.ToCharArray()));
        var (content, name) = ReadLiteral(clear);
        return new Message(content, name, data.IsIntegrityProtected() && data.Verify());
    }

    /// <summary>Cipher, key-derivation hash and iteration count from the password packet of the file.</summary>
    public static (SymmetricKeyAlgorithmTag Cipher, HashAlgorithmTag Hash, long Count) PasswordPacket(string file)
    {
        using var decoder = PgpUtilities.GetDecoderStream(File.OpenRead(file));
        var packet = (SymmetricKeyEncSessionPacket)new BcpgInputStream(decoder).ReadPacket();
        return (packet.EncAlgorithm, packet.S2k.HashAlgorithm, packet.S2k.IterationCount);
    }

    /// <summary>A password file as an ordinary tool writes it: compressed, with a separate session key.</summary>
    public static void WriteWithPassword(string file, string password, byte[] content, bool integrity = true)
    {
        using var output = File.Create(file);
        var encrypted = new PgpEncryptedDataGenerator(SymmetricKeyAlgorithmTag.Aes256, integrity);
        encrypted.AddMethodUtf8(password.ToCharArray(), HashAlgorithmTag.Sha1);
        using var encryptedStream = encrypted.Open(output, new byte[1 << 12]);
        using var compressedStream = new PgpCompressedDataGenerator(CompressionAlgorithmTag.ZLib).Open(encryptedStream);
        using var literal = new PgpLiteralDataGenerator().Open(compressedStream, PgpLiteralData.Binary, "partner.csv", content.Length, DateTime.UtcNow);
        literal.Write(content);
    }

    private static PgpEncryptedDataList List(Stream decoder)
    {
        var factory = new PgpObjectFactory(decoder);
        var first = factory.NextPgpObject();
        return (PgpEncryptedDataList)(first is PgpMarker ? factory.NextPgpObject() : first);
    }

    private static (byte[] Content, string Name) ReadLiteral(Stream clear)
    {
        var factory = new PgpObjectFactory(clear);
        for (var item = factory.NextPgpObject(); item != null; item = factory.NextPgpObject())
        {
            if (item is PgpCompressedData compressed) factory = new PgpObjectFactory(compressed.GetDataStream());
            if (item is not PgpLiteralData literal) continue;
            using var buffer = new MemoryStream();
            literal.GetInputStream().CopyTo(buffer);
            return (buffer.ToArray(), literal.FileName);
        }
        throw new InvalidDataException("No literal data.");
    }

    /// <summary>An RSA public key whose self-signature allows signing only, as GnuPG makes for a primary key.</summary>
    public static string SignOnlyPublicKey()
    {
        var generator = new RsaKeyPairGenerator();
        generator.Init(new RsaKeyGenerationParameters(BigInteger.ValueOf(0x10001), new SecureRandom(), 2048, 80));
        var pair = new PgpKeyPair(PublicKeyAlgorithmTag.RsaGeneral, generator.GenerateKeyPair(), DateTime.UtcNow);
        var flags = new PgpSignatureSubpacketGenerator();
        flags.SetKeyFlags(true, PgpKeyFlags.CanCertify | PgpKeyFlags.CanSign);
        var ring = new PgpKeyRingGenerator(PgpSignature.PositiveCertification, pair, "partner <partner@example.test>",
            SymmetricKeyAlgorithmTag.Aes256, HashAlgorithmTag.Sha256, Array.Empty<char>(), true, flags.Generate(), null, new SecureRandom());
        using var output = new MemoryStream();
        using (var armor = new ArmoredOutputStream(output))
            ring.GeneratePublicKeyRing().Encode(armor);
        return System.Text.Encoding.ASCII.GetString(output.ToArray());
    }
}
