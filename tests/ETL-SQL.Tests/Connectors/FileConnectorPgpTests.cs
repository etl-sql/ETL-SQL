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
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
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

        var file = P("out.zip.pgp");
        Assert.Equal([file], Directory.GetFiles(_root));
        var message = PgpInspector.OpenWithPassword(file, Password);
        Assert.Equal("out.zip", message.Name);
        Assert.Equal("out." + extension, message.SingleZipEntry().Name);
        Assert.Equal("Alice", await ReadName(connection));
        // Reading leaves no unpacked copy beside it.
        Assert.Equal([file], Directory.GetFiles(_root));
    }

    [Fact]
    public async Task PgpKey_WritesForTheRecipient_AndThePrivateKeyReads()
    {
        var (pub, priv) = await NewPair("rcpt");
        await RunAsync($"CREATE CONNECTION src AS FLATFILE('{P("out.csv")}', ENCRYPT = ON, COMPRESS = ON, PGP_KEY = '{pub}');" + Insert("src"));

        var message = PgpInspector.OpenWithKey(P("out.zip.pgp"), priv, Pass);
        Assert.Equal("out.zip", message.Name);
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
    [InlineData("out.csv", "out.zip.pgp", true)]
    [InlineData("out", "out.zip.pgp", true)]
    [InlineData("out.zip", "out.zip.pgp", true)]
    [InlineData("out.csv.zip", "out.csv.zip.pgp", true)]
    [InlineData("out.csv.zip.pgp", "out.csv.zip.pgp", true)]
    [InlineData("out.csv.pgp", "out.zip.pgp", true)]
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
        Assert.Equal([P("out.zip.etlenc")], Directory.GetFiles(_root));
        Assert.StartsWith("ETLSQLMF4", Encoding.ASCII.GetString(File.ReadAllBytes(P("out.zip.etlenc"))));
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
        var message = PgpInspector.OpenWithPassword(P(compress ? "out.zip.pgp" : "out.csv.pgp"), Password);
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

    [Theory]
    [InlineData("FLATFILE", "csv")]
    [InlineData("JSON", "json")]
    [InlineData("XML", "xml")]
    [InlineData("EXCEL", "xlsx")]
    public async Task Compress_ReplacesTheExtension_AndKeepsItInside(string type, string extension)
    {
        await RunAsync($"CREATE CONNECTION a AS {type}('{P("sales." + extension)}', COMPRESS = ON); {Insert("a")}"
            + $"CREATE CONNECTION b AS {type}('{P("named.zip")}', COMPRESS = ON); {Insert("b")}");
        Assert.Equal([P("named.zip"), P("sales.zip")], Directory.GetFiles(_root).Order());
        Assert.Equal("sales." + extension, Assert.Single(Entries("sales.zip")));
        Assert.Equal("named." + extension, Assert.Single(Entries("named.zip")));
        Assert.Equal("Alice", await ReadName($"CREATE CONNECTION src AS {type}('{P("sales." + extension)}', COMPRESS = ON);"));
    }

    private string[] Entries(string zip)
    {
        using var archive = ZipFile.OpenRead(P(zip));
        return [.. archive.Entries.Select(e => e.FullName)];
    }

    /// <summary>sales.csv and sales.json both become sales.zip, so neither may replace the other or be read as the other.</summary>
    [Theory]
    [InlineData("COMPRESS = ON")]
    [InlineData("COMPRESS = ON, ENCRYPT = ON, PASSWORD = 'Sharing 539'")]
    public async Task TwoFilesWithOneZipName_AreNotMixedUp(string options)
    {
        await RunAsync($"CREATE CONNECTION a AS JSON('{P("sales.json")}', {options}); {Insert("a")}");
        var zip = Directory.GetFiles(_root).Single();
        var before = File.ReadAllBytes(zip);
        var csv = $"CREATE CONNECTION src AS FLATFILE('{P("sales.csv")}', {options});";
        foreach (var sql in new[] { $"{csv} {Insert("src")}", $"{csv} SELECT 1 AS id INTO src.FILE;", $"{csv} SELECT * FROM src.FILE;" })
        {
            var error = (await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(sql))).ToString();
            Assert.Contains("sales.json", error);
            Assert.Contains("sales.csv.zip", error);
        }
        Assert.Equal(before, File.ReadAllBytes(zip));

        // The name the message gives keeps both files.
        await RunAsync($"CREATE CONNECTION b AS FLATFILE('{P("sales.csv.zip")}', {options}); {Insert("b")}");
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public async Task APathWithoutAnExtension_CanBeWrittenAgain()
    {
        var connection = $"CREATE CONNECTION src AS FLATFILE('{P("sales")}', COMPRESS = ON);";
        await RunAsync(connection + Insert("src"));
        var rows = (await RunAsync($"{connection} {Insert("src")} SELECT name FROM src.FILE;")).LastResult!.Rows;
        Assert.Equal(2, rows.Count);
        Assert.Equal(["sales.csv"], Entries("sales.zip"));
    }

    [Fact]
    public async Task ACompressedFileWithTheOldName_IsStillRead_AndNewRowsGoToTheNewName()
    {
        using (var zip = ZipFile.Open(P("sales.csv.zip"), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("sales.csv").Open()))
            writer.Write("id,name\n1,Old\n");
        var connection = $"CREATE CONNECTION src AS FLATFILE('{P("sales.csv")}', COMPRESS = ON);";
        Assert.Equal("Old", await ReadName(connection));
        var rows = (await RunAsync($"{connection} {Insert("src")} SELECT name FROM src.FILE;")).LastResult!.Rows;
        Assert.Equal(["Old", "Alice"], rows.Select(r => r["name"]?.ToString()));
        Assert.True(File.Exists(P("sales.zip")));
    }

    private string WriteUnprotected()
    {
        PgpInspector.WriteWithPassword(P("in.csv.pgp"), Password, Encoding.UTF8.GetBytes("id,name\n1,Alice\n"), integrity: false);
        return P("in.csv.pgp");
    }

    /// <summary>A stripped integrity packet is how a changed file is passed off, so reading one takes an opt-out.</summary>
    [Fact]
    public async Task AFileWithoutAnIntegrityCheck_IsRefused_UnlessTheConnectionAllowsIt()
    {
        var file = WriteUnprotected();
        var options = $"ENCRYPT = ON, PASSWORD = '{Password}'";
        var error = await Assert.ThrowsAnyAsync<Exception>(() => ReadName($"CREATE CONNECTION src AS FLATFILE('{file}', {options});"));
        Assert.Contains("no integrity check", error.ToString());
        Assert.Contains("PGP_REQUIRE_INTEGRITY = OFF", error.ToString());
        Assert.Equal("Alice", await ReadName($"CREATE CONNECTION src AS FLATFILE('{file}', {options}, PGP_REQUIRE_INTEGRITY = OFF);"));
    }

    private static async Task UnderPolicy(CryptographyPolicySection section, Func<Task> body)
    {
        var document = new OrganizationPolicyDocument { Cryptography = section };
        EnterprisePolicyRuntime.SetCurrent(new EffectiveEnterprisePolicy(true, true, "Live", "v1", "test",
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow, document,
            EnterprisePolicyConfiguration.Flatten(document.ToPolicyValues())));
        try { await body(); }
        finally { EnterprisePolicyRuntime.SetCurrent(EffectiveEnterprisePolicy.Standalone); }
    }

    [Fact]
    public async Task ThePolicy_OverridesTheOptOut_OnEveryWayToOpenAFile()
    {
        var file = WriteUnprotected();
        var options = $"ENCRYPT = ON, PASSWORD = '{Password}', PGP_REQUIRE_INTEGRITY = OFF";
        var bulk = $"CREATE TABLE #t (id INT, name VARCHAR(50)); BULK INSERT #t FROM '{file}' WITH ({options}, FIRSTROW = 2); SELECT name FROM #t;";
        // Without the policy both ways read the file, so the refusals below come from the policy.
        Assert.Equal("Alice", await ReadName($"CREATE CONNECTION src AS FLATFILE('{file}', {options});"));
        Assert.Equal("Alice", (await RunAsync(bulk)).LastResult!.Rows.Single()["name"]?.ToString());
        var restored = await Restored(file, options: new() { ["ENCRYPT"] = "ON", ["PASSWORD"] = Password, ["PGP_REQUIRE_INTEGRITY"] = "OFF" });
        Assert.Equal("Alice", await FirstName(restored));

        await UnderPolicy(new CryptographyPolicySection { RequirePgpIntegrity = true }, async () =>
        {
            foreach (var read in new Func<Task>[]
            {
                () => ReadName($"CREATE CONNECTION src AS FLATFILE('{file}', {options});"),
                () => RunAsync(bulk),
                async () => await FirstName(await Restored(file, new() { ["ENCRYPT"] = "ON", ["PASSWORD"] = Password, ["PGP_REQUIRE_INTEGRITY"] = "OFF" })),
            })
                Assert.Contains("no integrity check", (await Assert.ThrowsAnyAsync<Exception>(read)).ToString());
        });
    }

    [Fact]
    public async Task ARestoredConnection_WithLegacyOutput_IsDroppedWhenThePolicyForbidsIt()
    {
        Dictionary<string, string> options = new() { ["ENCRYPT"] = "ON", ["PASSWORD"] = Password, ["PGP_CIPHER"] = "TRIPLEDES", ["PGP_ALLOW_LEGACY"] = "ON" };
        Assert.True((await Restored(P("out.csv"), options)).Connections.ContainsKey("src"));
        await UnderPolicy(new CryptographyPolicySection { ForbidLegacyAlgorithms = true }, async () =>
            Assert.False((await Restored(P("out.csv"), options)).Connections.ContainsKey("src")));
    }

    private static async Task<Evaluator> Restored(string file, Dictionary<string, string> options)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.LoadSessionState(new SessionState
        {
            SessionId = "pgp-restore",
            Connections = [new() { Name = "src", Type = "FLATFILE", ConnectionString = file, Options = options }],
        });
        return evaluator;
    }

    private static async Task<string?> FirstName(Evaluator evaluator)
    {
        await foreach (var batch in evaluator.Connections["src"].ReadBatches(10))
            return batch.Rows.Single()["name"]?.ToString();
        return null;
    }
}
