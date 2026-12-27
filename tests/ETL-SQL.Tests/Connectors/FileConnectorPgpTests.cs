using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Security;
using Microsoft.Extensions.DependencyInjection;
using Org.BouncyCastle.Bcpg;
using PgpCore;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// #539: a file that a connection encrypts with a password or key is standard OpenPGP, so the person who
/// receives it can open it without ETL-SQL. MACHINE, PORTAL and dataset files keep the internal format.
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class FileConnectorPgpTests : IDisposable
{
    private const string Password = "Sharing 539";
    private const string Pass = "synthetic-test-passphrase";
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-539c-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string P(string name) => Path.Combine(_root, name);

    private static async Task<Evaluator> RunAsync(string sql)
    {
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.True(script.Diagnostics.Count == 0, string.Join("\n", script.Diagnostics.Select(d => d.Message)));
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(script);
        return evaluator;
    }

    private async Task<(string Pub, string Priv)> NewPair(string name)
    {
        var (pub, priv) = (P(name + "_public.asc"), P(name + "_private.asc"));
        using var pgp = new PGP();
        await pgp.GenerateKeyAsync(new FileInfo(pub), new FileInfo(priv), name + "@example.test", Pass, 2048);
        return (pub, priv);
    }

    private static string Insert(string alias) => $"INSERT INTO {alias}.FILE SELECT 7 AS id, 'Alice' AS name;";

    private static async Task<string?> ReadName(string connection)
    {
        var evaluator = await RunAsync($"{connection} SELECT name FROM src.FILE;");
        return evaluator.LastResult!.Rows.Single()["name"]?.ToString();
    }

    [Theory]
    [InlineData("FLATFILE", "csv")]
    [InlineData("JSON", "json")]
    [InlineData("XML", "xml")]
    [InlineData("EXCEL", "xlsx")]
    [InlineData("PARQUET", "parquet")]
    [InlineData("AVRO", "avro")]
    public async Task Password_WritesOpenPgp_AndReadsItBack(string type, string extension)
    {
        var connection = $"CREATE CONNECTION src AS {type}('{P("out." + extension)}', ENCRYPT = ON, PASSWORD = '{Password}');";
        await RunAsync(connection + Insert("src"));

        var file = P($"out.{extension}.pgp");
        Assert.Equal([file], Directory.GetFiles(_root));
        var message = PgpInspector.OpenWithPassword(file, Password);
        Assert.True(message.IntegrityChecked);
        Assert.Equal("out." + extension, message.Name);
        Assert.Equal((SymmetricKeyAlgorithmTag.Aes256, HashAlgorithmTag.Sha256, 65_011_712L), PgpInspector.PasswordPacket(file));
        File.WriteAllBytes(P("plain." + extension), message.Content);
        Assert.Equal("Alice", await ReadName($"CREATE CONNECTION src AS {type}('{P("plain." + extension)}');"));

        Assert.Equal("Alice", await ReadName(connection));
    }

    [Theory]
    [InlineData("FLATFILE", "csv")]
    [InlineData("JSON", "json")]
    [InlineData("XML", "xml")]
    [InlineData("EXCEL", "xlsx")]
    public async Task PasswordAndCompress_WritesAZipInsidePgp(string type, string extension)
    {
        var connection = $"CREATE CONNECTION src AS {type}('{P("out." + extension)}', ENCRYPT = ON, COMPRESS = ON, PASSWORD = '{Password}');";
        await RunAsync(connection + Insert("src"));

        var file = P($"out.{extension}.zip.pgp");
        Assert.Equal([file], Directory.GetFiles(_root));
        var message = PgpInspector.OpenWithPassword(file, Password);
        Assert.Equal($"out.{extension}.zip", message.Name);
        Assert.Equal("out." + extension, message.SingleZipEntry().Name);
        Assert.Equal("Alice", await ReadName(connection));
    }

    [Fact]
    public async Task PgpKey_WritesForTheRecipient_AndThePrivateKeyReads()
    {
        var (pub, priv) = await NewPair("rcpt");
        await RunAsync($"CREATE CONNECTION src AS FLATFILE('{P("out.csv")}', ENCRYPT = ON, COMPRESS = ON, PGP_KEY = '{pub}');" + Insert("src"));

        var message = PgpInspector.OpenWithKey(P("out.csv.zip.pgp"), priv, Pass);
        Assert.Equal("out.csv.zip", message.Name);
        Assert.Contains("Alice", message.SingleZipEntry().Text);
        Assert.Equal("Alice", await ReadName(
            $"CREATE CONNECTION src AS FLATFILE('{P("out.csv")}', ENCRYPT = ON, COMPRESS = ON, PGP_KEY = '{priv}', PASSPHRASE = '{Pass}');"));
    }

    [Fact]
    public async Task PgpKey_WithThePrivateKey_CanAddRows()
    {
        var (_, priv) = await NewPair("own");
        var connection = $"CREATE CONNECTION src AS PARQUET('{P("out.parquet")}', ENCRYPT = ON, PGP_KEY = '{priv}', PASSPHRASE = '{Pass}');";
        await RunAsync(connection + Insert("src"));
        await RunAsync(connection + Insert("src"));
        var evaluator = await RunAsync(connection + "SELECT * FROM src.FILE;");
        Assert.Equal(2, evaluator.LastResult!.Rows.Count);
    }

    [Theory]
    [InlineData("FLATFILE", "csv")]
    [InlineData("JSON", "json")]
    [InlineData("XML", "xml")]
    [InlineData("EXCEL", "xlsx")]
    [InlineData("PARQUET", "parquet")]
    [InlineData("AVRO", "avro")]
    public async Task PgpKey_WithOnlyThePublicKey_CannotAddRowsAndKeepsTheFile(string type, string extension)
    {
        var (pub, _) = await NewPair("rcpt");
        var connection = $"CREATE CONNECTION src AS {type}('{P("out." + extension)}', ENCRYPT = ON, PGP_KEY = '{pub}');";
        await RunAsync(connection + Insert("src"));
        var before = File.ReadAllBytes(P($"out.{extension}.pgp"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(connection + Insert("src")));
        Assert.Contains("private key", error.ToString());
        Assert.Equal(before, File.ReadAllBytes(P($"out.{extension}.pgp")));
    }

    [Fact]
    public async Task SigningKey_SignsAndVerifyKeyChecks()
    {
        var (pub, priv) = await NewPair("rcpt");
        var (senderPub, senderPriv) = await NewPair("sender");
        var (otherPub, _) = await NewPair("other");
        await RunAsync($"CREATE CONNECTION src AS FLATFILE('{P("out.csv")}', ENCRYPT = ON, PGP_KEY = '{pub}', SIGNING_KEY = '{senderPriv}', SIGNING_PASSWORD = '{Pass}');" + Insert("src"));

        string Reader(string verify) =>
            $"CREATE CONNECTION src AS FLATFILE('{P("out.csv")}', ENCRYPT = ON, PGP_KEY = '{priv}', PASSPHRASE = '{Pass}', VERIFY_KEY = '{verify}');";
        Assert.Equal("Alice", await ReadName(Reader(senderPub)));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => ReadName(Reader(otherPub)));
        Assert.Contains("not signed by the VERIFY_KEY", error.ToString());
    }

    [Theory]
    [InlineData("out.csv", "out.csv.pgp", false)]
    [InlineData("out.csv.pgp", "out.csv.pgp", false)]
    [InlineData("out.csv.gpg", "out.csv.gpg", false)]
    [InlineData("out.csv", "out.csv.zip.pgp", true)]
    [InlineData("out.csv.zip", "out.csv.zip.pgp", true)]
    [InlineData("out.csv.zip.pgp", "out.csv.zip.pgp", true)]
    [InlineData("out.csv.pgp", "out.csv.zip.pgp", true)]
    [InlineData("sales_2026.parquet", "sales_2026.parquet.pgp", false)]
    public void Names_SayWhatIsInsideTheFile(string given, string expected, bool compress)
    {
        Assert.Equal(expected, FileConnectorPathHelper.CoerceFilePathExtension(given, encrypt: true, compress));
    }

    [Fact]
    public async Task Machine_KeepsTheInternalFormatUnderItsOwnName()
    {
        var connection = $"CREATE CONNECTION src AS FLATFILE('{P("out.csv")}', ENCRYPT = MACHINE, COMPRESS = ON);";
        await RunAsync(connection + Insert("src"));
        Assert.Equal([P("out.csv.zip.etlenc")], Directory.GetFiles(_root));
        Assert.StartsWith("ETLSQLMF4", Encoding.ASCII.GetString(File.ReadAllBytes(P("out.csv.zip.etlenc"))));
        Assert.Equal("Alice", await ReadName(connection));
    }

    [Theory]
    [InlineData("out.csv.pgp", false)]
    [InlineData("out.csv.zip", true)]
    public async Task OldFiles_AreStillRead_AndNewRowsGoToAPgpFile(string oldName, bool compress)
    {
        File.WriteAllText(P("old.csv"), "id,name\n1,Old\n");
        var plain = P("old.csv");
        if (compress)
        {
            plain = P("old.tmpzip");
            using var zip = ZipFile.Open(plain, ZipArchiveMode.Create);
            zip.CreateEntryFromFile(P("old.csv"), "out.csv");
        }
        CryptoUtils.EncryptFile(plain, P(oldName), Password, overwrite: false);
        var connection = $"CREATE CONNECTION src AS FLATFILE('{P("out.csv")}', ENCRYPT = ON, COMPRESS = {(compress ? "ON" : "OFF")}, PASSWORD = '{Password}');";

        Assert.Equal("Old", await ReadName(connection));

        await RunAsync(connection + Insert("src"));
        var message = PgpInspector.OpenWithPassword(P(compress ? "out.csv.zip.pgp" : "out.csv.pgp"), Password);
        var text = compress ? message.SingleZipEntry().Text : message.Text;
        Assert.Contains("Old", text);
        Assert.Contains("Alice", text);
    }

    [Fact]
    public async Task Keyfile_ReadsOldFiles_ButWritesNoNewOnes()
    {
        await RunAsync($"CREATE SSH_KEY_PAIR '{P("keys")}' WITH (BITS = 3072, ALGORITHM = 'RSA');");
        var (pub, priv) = (P("keys/id_rsa.pub"), P("keys/id_rsa"));
        File.WriteAllText(P("old.csv"), "id,name\n1,Old\n");
        await CryptoUtils.EncryptFileWithSshAsync(P("old.csv"), P("out.csv.pgp"), pub, true);
        Assert.Equal("Old", await ReadName($"CREATE CONNECTION src AS FLATFILE('{P("out.csv")}', ENCRYPT = KEYFILE, KEYFILE = '{priv}');"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync($"CREATE CONNECTION src AS FLATFILE('{P("new.csv")}', ENCRYPT = KEYFILE, KEYFILE = '{pub}');" + Insert("src")));
        Assert.Contains("PGP_KEY", error.ToString());
        Assert.Empty(Directory.GetFiles(_root, "new.csv*"));
    }

    [Theory]
    [InlineData("ENCRYPT = ON, PGP_KEY = 'k.asc', PASSWORD = 'p'", "PASSPHRASE")]
    [InlineData("ENCRYPT = ON, PGP_KEY = 'k.asc', KEYFILE = 'k'", "KEYFILE")]
    [InlineData("ENCRYPT = ON, PASSWORD = 'p', SIGNING_KEY = 'k.asc'", "PGP_KEY")]
    [InlineData("ENCRYPT = ON, PASSWORD = 'p', VERIFY_KEY = 'k.asc'", "PGP_KEY")]
    [InlineData("ENCRYPT = ON, PGP_KEY = 'k.asc', SIGNING_PASSWORD = 'p'", "SIGNING_KEY")]
    [InlineData("ENCRYPT = ON, PGP_KEY = 'k.asc', PGP_HASH = 'SHA256'", "SIGNING_KEY")]
    [InlineData("ENCRYPT = ON, PASSWORD = 'p', PGP_CIPHER = 'RECIPIENT'", "PGP_KEY")]
    [InlineData("ENCRYPT = ON, PASSWORD = 'p', PGP_CIPHER = 'BLOWFISH'", "Unsupported PGP_CIPHER")]
    [InlineData("ENCRYPT = ON, PASSWORD = 'p', PGP_CIPHER = 'TRIPLEDES'", "PGP_ALLOW_LEGACY")]
    [InlineData("ENCRYPT = MACHINE, PGP_ARMOR = OFF", "PGP_ARMOR")]
    [InlineData("PGP_KEY = 'k.asc'", "ENCRYPT = ON")]
    [InlineData("ENCRYPT = ON", "PGP_KEY")]
    [InlineData("ENCRYPT = ON, PASSWORD = 'p', DATASET_FILE = ON", "DATASET_FILE")]
    public async Task OptionsThatWouldBeIgnored_AreRefused(string options, string expected)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync($"CREATE CONNECTION src AS FLATFILE('{P("out.csv")}', {options});"));
        Assert.Contains(expected, error.ToString());
    }

    [Fact]
    public async Task AFileThatWasChanged_ReturnsNoRows()
    {
        var connection = $"CREATE CONNECTION src AS FLATFILE('{P("out.csv")}', ENCRYPT = ON, PASSWORD = '{Password}', PGP_ARMOR = OFF);";
        await RunAsync(connection + Insert("src"));
        var bytes = File.ReadAllBytes(P("out.csv.pgp"));
        bytes[^26] ^= 1;
        File.WriteAllBytes(P("out.csv.pgp"), bytes);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => ReadName(connection));
        Assert.Contains("changed after it was encrypted", error.ToString());
    }

    [Fact]
    public async Task RequireIntegrity_RefusesAFileWithoutACheck()
    {
        PgpInspector.WriteWithPassword(P("in.csv.pgp"), Password, Encoding.UTF8.GetBytes("id,name\n1,Alice\n"), integrity: false);
        var options = $"ENCRYPT = ON, PASSWORD = '{Password}'";
        Assert.Equal("Alice", await ReadName($"CREATE CONNECTION src AS FLATFILE('{P("in.csv")}', {options});"));
        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            ReadName($"CREATE CONNECTION src AS FLATFILE('{P("in.csv")}', {options}, PGP_REQUIRE_INTEGRITY = ON);"));
        Assert.Contains("integrity", error.ToString());
    }
}
