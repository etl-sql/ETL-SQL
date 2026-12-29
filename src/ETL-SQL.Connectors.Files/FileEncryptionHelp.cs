using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Common;

namespace ETL_SQL.Connectors.Files;

/// <summary>The encryption options every file connector takes, listed once for metadata and HELP (#539).</summary>
internal static class FileEncryptionHelp
{
    public static string[] Modes => [.. EncryptionOptions.Modes];

    private static readonly string[] OnOff = ["ON", "OFF"];

    /// <summary>Adds the encryption options to those of a connector.</summary>
    public static Dictionary<string, string[]> WithEncryption(this Dictionary<string, string[]> options)
    {
        foreach (var name in EncryptionOptions.OptionNames)
        {
            options[name] = name switch
            {
                "ENCRYPT" => Modes,
                "PGP_CIPHER" => ["AES256", "AES192", "AES128", "CAMELLIA256", "RECIPIENT", "TRIPLEDES"],
                "PGP_HASH" => ["SHA512", "SHA384", "SHA256", "SHA1"],
                "PGP_COMPRESSION" => ["NONE", "ZIP", "ZLIB", "BZIP2"],
                "PGP_ARMOR" or "PGP_ALLOW_LEGACY" or "PGP_REQUIRE_INTEGRITY" => OnOff,
                "ALGORITHM" => ["SHA256", "SHA512"],
                _ => [],
            };
        }
        return options;
    }

    public const string Text =
        "  ENCRYPT: ON | OFF | PASSWORD | PGP_KEY | MACHINE | PORTAL. ON writes standard OpenPGP that other tools open;\n" +
        "    sales.csv becomes sales.csv.pgp (sales.zip.pgp with COMPRESS). MACHINE and PORTAL files (.etlenc) open only in ETL-SQL.\n" +
        "  PASSWORD: Password for the file. Use PGP_KEY instead for a partner or an automated system.\n" +
        "  PGP_KEY: The recipient's public key to write, or your private key to read, with its PASSPHRASE.\n" +
        "  SIGNING_KEY, SIGNING_PASSWORD: Your private key and its passphrase, to sign the file. VERIFY_KEY: the sender's\n" +
        "    public key; reading fails unless that key signed the file.\n" +
        "  PGP_CIPHER, PGP_HASH, PGP_COMPRESSION, PGP_ARMOR, PGP_ALLOW_LEGACY, PGP_REQUIRE_INTEGRITY: as in ENCRYPT FILE.\n" +
        "  KEYFILE: Reads files that versions before 0.24 encrypted with an SSH key. It writes none.";
}
