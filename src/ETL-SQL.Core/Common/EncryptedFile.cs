using System.Text;

namespace ETL_SQL.Common;

/// <summary>What the first bytes of a file say about how it is encrypted.</summary>
public enum EncryptedFileFormat
{
    /// <summary>Plain content, or a format this product does not know.</summary>
    Unknown,
    /// <summary>OpenPGP, binary or armored.</summary>
    OpenPgp,
    /// <summary>The ETL-SQL format for PASSWORD: files before 0.24, and dataset files.</summary>
    Password,
    /// <summary>The ETL-SQL format for KEYFILE: files before 0.24, and dataset files.</summary>
    KeyFile,
    /// <summary>The ETL-SQL format bound to one machine.</summary>
    Machine,
}

/// <summary>Tells the format of an encrypted file from its content, because its name can be from any version.</summary>
public static class EncryptedFile
{
    public static EncryptedFileFormat Detect(string path)
    {
        Span<byte> start = stackalloc byte[64];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        start = start[..stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)];
        if (start.IsEmpty) return EncryptedFileFormat.Unknown;
        if (start.StartsWith("ETLSQLSSH2"u8)) return EncryptedFileFormat.KeyFile;
        if (start.StartsWith("ETLSQLMF"u8)) return EncryptedFileFormat.Machine;
        if (start.StartsWith("ETLSQL2"u8)) return EncryptedFileFormat.Password;
        if (Encoding.ASCII.GetString(start).Contains("-----BEGIN PGP MESSAGE", StringComparison.Ordinal)) return EncryptedFileFormat.OpenPgp;
        return IsMessagePacket(start[0]) ? EncryptedFileFormat.OpenPgp : EncryptedFileFormat.Unknown;
    }

    // RFC 4880 §4.2: bit 7 marks a packet, bit 6 the new header form. An encrypted message starts with a
    // session key (1, 3), a marker (10) or the encrypted data itself (9, 18).
    private static bool IsMessagePacket(byte first)
    {
        if ((first & 0x80) == 0) return false;
        var tag = (first & 0x40) != 0 ? first & 0x3F : (first >> 2) & 0x0F;
        return tag is 1 or 3 or 9 or 10 or 18 or 20;
    }
}
