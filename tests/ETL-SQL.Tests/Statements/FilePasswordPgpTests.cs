using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Security;
using Microsoft.Extensions.DependencyInjection;
using Org.BouncyCastle.Bcpg;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>
/// #539: PASSWORD on ENCRYPT FILE and ENCRYPT DIRECTORY writes standard OpenPGP that other tools open,
/// not a format only ETL-SQL reads. Files in the old format still decrypt.
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class FilePasswordPgpTests : IDisposable
{
    private const string Password = "Pässword 539";
    private const string Content = "id,amount\n1,500.00\n";
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-539-").FullName;

    public FilePasswordPgpTests() => File.WriteAllText(P("orders.csv"), Content);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string P(string name) => Path.Combine(_root, name);

    private static async Task RunAsync(string sql)
    {
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.True(script.Diagnostics.Count == 0, string.Join("\n", script.Diagnostics.Select(d => d.Message)));
        await DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>().Evaluate(script);
    }

    private static string[] Errors(string sql) =>
        new Parser(new Lexer(sql).Tokenize(), sql).Parse().Diagnostics.Select(d => d.Message).ToArray();

    [Fact]
    public async Task EncryptFile_WithPassword_WritesOpenPgpThatAnotherToolOpens()
    {
        await RunAsync($"ENCRYPT FILE '{P("orders.csv")}' PASSWORD '{Password}';");

        Assert.False(File.Exists(P("orders.csv.enc")));
        var message = PgpInspector.OpenWithPassword(P("orders.csv.pgp"), Password);
        Assert.Equal(Content, message.Text);
        Assert.Equal("orders.csv", message.Name);
        Assert.True(message.IntegrityChecked);
        Assert.Equal((SymmetricKeyAlgorithmTag.Aes256, HashAlgorithmTag.Sha256, 65_011_712L), PgpInspector.PasswordPacket(P("orders.csv.pgp")));
    }

    [Theory]
    [InlineData("AES128", "NONE", "ON", SymmetricKeyAlgorithmTag.Aes128)]
    [InlineData("AES192", "ZIP", "OFF", SymmetricKeyAlgorithmTag.Aes192)]
    [InlineData("CAMELLIA256", "ZLIB", "OFF", SymmetricKeyAlgorithmTag.Camellia256)]
    [InlineData("AES256", "BZIP2", "ON", SymmetricKeyAlgorithmTag.Aes256)]
    public async Task EncryptFile_WithPassword_TakesThePgpOptions(string cipher, string compression, string armor, SymmetricKeyAlgorithmTag expected)
    {
        await RunAsync($"""
            ENCRYPT FILE '{P("orders.csv")}' PASSWORD '{Password}'
                WITH (PGP_CIPHER = '{cipher}', PGP_COMPRESSION = '{compression}', PGP_ARMOR = {armor});
            DECRYPT FILE '{P("orders.csv.pgp")}' TO '{P("back.csv")}' PASSWORD '{Password}' WITH (PGP_REQUIRE_INTEGRITY = ON);
            """);

        Assert.Equal(expected, PgpInspector.PasswordPacket(P("orders.csv.pgp")).Cipher);
        Assert.Equal(Content, PgpInspector.OpenWithPassword(P("orders.csv.pgp"), Password).Text);
        Assert.Equal(Content, File.ReadAllText(P("back.csv")));
        Assert.Equal(armor == "ON", File.ReadAllText(P("orders.csv.pgp")).StartsWith("-----BEGIN PGP MESSAGE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EncryptFile_WithPasswordAndTripleDes_NeedsTheOptIn()
    {
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            RunAsync($"ENCRYPT FILE '{P("orders.csv")}' PASSWORD '{Password}' WITH (PGP_CIPHER = 'TRIPLEDES');"));
        Assert.Contains("PGP_ALLOW_LEGACY", error.Message);
        Assert.False(File.Exists(P("orders.csv.pgp")));

        await RunAsync($"ENCRYPT FILE '{P("orders.csv")}' PASSWORD '{Password}' WITH (PGP_CIPHER = 'TRIPLEDES', PGP_ALLOW_LEGACY = ON);");
        Assert.Equal(Content, PgpInspector.OpenWithPassword(P("orders.csv.pgp"), Password).Text);
    }

    [Fact]
    public async Task DecryptFile_WithPassword_OpensAFileFromAnotherTool()
    {
        PgpInspector.WriteWithPassword(P("partner.csv.pgp"), Password, System.Text.Encoding.UTF8.GetBytes(Content));
        await RunAsync($"DECRYPT FILE '{P("partner.csv.pgp")}' PASSWORD '{Password}';");
        Assert.Equal(Content, File.ReadAllText(P("partner.csv")));
    }

    [Fact]
    public async Task DecryptFile_WithPassword_StillOpensTheOldFormat()
    {
        CryptoUtils.EncryptFile(P("orders.csv"), P("old.csv.enc"), Password, overwrite: false);
        await RunAsync($"DECRYPT FILE '{P("old.csv.enc")}' PASSWORD '{Password}';");
        Assert.Equal(Content, File.ReadAllText(P("old.csv")));
    }

    [Fact]
    public async Task DecryptFile_WithTheWrongPassword_WritesNothing()
    {
        await RunAsync($"ENCRYPT FILE '{P("orders.csv")}' PASSWORD '{Password}';");
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            RunAsync($"DECRYPT FILE '{P("orders.csv.pgp")}' TO '{P("out.csv")}' PASSWORD 'wrong';"));
        Assert.Contains("password is wrong", error.Message);
        Assert.Empty(Directory.GetFiles(_root, "out.csv*"));
    }

    [Fact]
    public async Task DecryptFile_AfterAChange_WritesNothing()
    {
        await RunAsync($"ENCRYPT FILE '{P("orders.csv")}' PASSWORD '{Password}' WITH (PGP_ARMOR = OFF);");
        var bytes = File.ReadAllBytes(P("orders.csv.pgp"));
        bytes[^30] ^= 1;
        File.WriteAllBytes(P("orders.csv.pgp"), bytes);

        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            RunAsync($"DECRYPT FILE '{P("orders.csv.pgp")}' TO '{P("out.csv")}' PASSWORD '{Password}';"));
        Assert.Contains("changed after it was encrypted", error.Message);
        Assert.Empty(Directory.GetFiles(_root, "out.csv*"));
    }

    [Fact]
    public async Task WithoutAnIntegrityCheck_PasswordFilesAreRefused_UnlessTheStatementAllowsIt()
    {
        PgpInspector.WriteWithPassword(P("partner.csv.pgp"), Password, System.Text.Encoding.UTF8.GetBytes(Content), integrity: false);
        foreach (var sql in new[]
        {
            $"DECRYPT FILE '{P("partner.csv.pgp")}' PASSWORD '{Password}';",
            $"DECRYPT DIRECTORY '{_root}' TO '{P("plain")}' PASSWORD '{Password}';",
            $"DECLARE @check VARCHAR(5) = NULL; DECRYPT FILE '{P("partner.csv.pgp")}' PASSWORD '{Password}' WITH (PGP_REQUIRE_INTEGRITY = @check);",
        })
        {
            var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => RunAsync(sql));
            Assert.Contains("no integrity check", error.Message);
            Assert.Contains("PGP_REQUIRE_INTEGRITY = OFF", error.Message);
        }
        Assert.Empty(Directory.GetFiles(_root, "partner.csv", SearchOption.AllDirectories));

        await RunAsync($"DECRYPT FILE '{P("partner.csv.pgp")}' PASSWORD '{Password}' WITH (PGP_REQUIRE_INTEGRITY = OFF);");
        Assert.Equal(Content, File.ReadAllText(P("partner.csv")));
    }

    [Fact]
    public void EncryptFile_WithKeyfile_IsRefusedAndNamesPgpKey()
    {
        var error = Assert.Single(Errors("ENCRYPT FILE 'a.csv' KEYFILE 'id_rsa.pub';"));
        Assert.Contains("PGP_KEY", error);
        Assert.Contains("only ETL-SQL", error);
        Assert.Empty(Errors("DECRYPT FILE 'a.csv.enc' KEYFILE 'id_rsa';"));
    }

    [Fact]
    public void EncryptFile_RecipientCipher_NeedsAKey()
    {
        var error = Assert.Single(Errors("ENCRYPT FILE 'a.csv' PASSWORD 'p' WITH (PGP_CIPHER = 'RECIPIENT');"));
        Assert.Contains("PGP_KEY", error);
    }

    [Fact]
    public async Task Directory_WithPassword_WritesOpenPgpAndReadsBothFormats()
    {
        Directory.CreateDirectory(P("in/sub"));
        File.WriteAllText(P("in/a.csv"), "a");
        File.WriteAllText(P("in/sub/b.csv"), "b");
        await RunAsync($"ENCRYPT DIRECTORY '{P("in")}' TO '{P("enc")}' PASSWORD '{Password}';");
        Assert.Equal("a", PgpInspector.OpenWithPassword(P("enc/a.csv.pgp"), Password).Text);
        Assert.Equal("b", PgpInspector.OpenWithPassword(P("enc/sub/b.csv.pgp"), Password).Text);

        CryptoUtils.EncryptFile(P("orders.csv"), P("enc/old.csv.enc"), Password, overwrite: false);
        await RunAsync($"DECRYPT DIRECTORY '{P("enc")}' TO '{P("out")}' PASSWORD '{Password}';");
        Assert.Equal("a", File.ReadAllText(P("out/a.csv")));
        Assert.Equal("b", File.ReadAllText(P("out/sub/b.csv")));
        Assert.Equal(Content, File.ReadAllText(P("out/old.csv")));
    }

    /// <summary>A partner's key that only signs, or a file that is no key, is named instead of a library error.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task PgpKey_ThatCannotEncrypt_IsNamed(bool signOnlyKey, bool sign)
    {
        File.WriteAllText(P("a.csv"), "id\n1\n");
        File.WriteAllText(P("partner.asc"), signOnlyKey ? PgpInspector.SignOnlyPublicKey() : "not a key");
        await RunAsync($"CREATE PGP_KEY_PAIR '{P("us")}' WITH (BITS = 3072, IDENTITY = 'us <us@example.test>', PASSPHRASE = 'us-pass');");
        var signing = sign ? $" SIGNING_KEY '{Path.Combine(P("us"), "private.asc")}' SIGNING_PASSWORD 'us-pass'" : "";

        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            RunAsync($"ENCRYPT FILE '{P("a.csv")}' TO '{P("a.csv.pgp")}' PGP_KEY '{P("partner.asc")}'{signing};"));

        Assert.Contains("PGP_KEY 'partner.asc'", error.Message);
        Assert.Contains(signOnlyKey ? "can sign but not encrypt" : "not a PGP public key", error.Message);
        Assert.False(File.Exists(P("a.csv.pgp")));
    }
}
