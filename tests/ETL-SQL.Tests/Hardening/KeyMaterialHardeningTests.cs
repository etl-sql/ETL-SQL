using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Xunit;

namespace ETL_SQL.Tests.Hardening;

/// <summary>
/// Key sizes have a floor and private keys are written carefully (TODO CR03). Measured before the
/// fix: <c>CREATE SSH_KEY_PAIR</c> and <c>CREATE PGP_KEY_PAIR</c> took any BITS and defaulted to
/// 2048, silently replaced an existing private key, wrote it with default permissions, and said
/// nothing when it had no passphrase; KEYFILE encryption accepted a 1024-bit RSA key.
/// </summary>
[Trait("CompatBreak", "0.24.0")]
public sealed class KeyMaterialHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "etlsql_cr03_" + Guid.NewGuid().ToString("N"));

    public KeyMaterialHardeningTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string P(string name) => Path.Combine(_root, name);

    /// <summary>Runs a script and returns every message the engine logged.</summary>
    private static async Task<List<string>> RunAsync(string sql)
    {
        var services = DependencyInjectionSetup.BuildServiceProvider();
        var messages = new List<string>();
        services.GetRequiredService<ILogger>().OnMessage += (message, _, _) => messages.Add(message);
        await services.GetRequiredService<Evaluator>().Evaluate(new Parser(new Lexer(sql).Tokenize()).Parse());
        return messages;
    }

    private static int RsaBits(string publicKeyPem)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(File.ReadAllText(publicKeyPem));
        return rsa.KeySize;
    }

    private static int PgpBits(string publicKeyFile)
    {
        using var stream = PgpUtilities.GetDecoderStream(File.OpenRead(publicKeyFile));
        return new PgpPublicKeyRingBundle(stream).GetKeyRings().First().GetPublicKey().BitStrength;
    }

    // ── Generation ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SshKeyPair_DefaultsTo4096Bits()
    {
        await RunAsync($"CREATE SSH_KEY_PAIR '{P("ssh")}' WITH (PASSPHRASE = 'synthetic');");
        Assert.Equal(4096, RsaBits(Path.Combine(P("ssh"), "id_rsa.pub")));
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(2048)]
    public async Task SshKeyPair_BelowTheFloor_IsRefused(int bits)
    {
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            RunAsync($"CREATE SSH_KEY_PAIR '{P("ssh")}' WITH (BITS = {bits}, PASSPHRASE = 'synthetic');"));
        Assert.Contains("3072", error.Message);
        Assert.False(File.Exists(Path.Combine(P("ssh"), "id_rsa")));
    }

    [Fact]
    public async Task PgpKeyPair_DefaultsTo4096Bits_AndRefuses2048()
    {
        await RunAsync($"CREATE PGP_KEY_PAIR '{P("pgp")}' WITH (IDENTITY = 'cr03 <cr03@example.test>', PASSPHRASE = 'synthetic');");
        Assert.Equal(4096, PgpBits(Path.Combine(P("pgp"), "public.asc")));

        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            RunAsync($"CREATE PGP_KEY_PAIR '{P("pgp2")}' WITH (BITS = 2048, IDENTITY = 'x <x@example.test>', PASSPHRASE = 'synthetic');"));
        Assert.Contains("3072", error.Message);
    }

    [Theory]
    [InlineData("SSH", "id_rsa")]
    [InlineData("PGP", "private.asc")]
    public async Task KeyPair_DoesNotReplaceAnExistingKey_UnlessOverwriteIsOn(string kind, string privateName)
    {
        var dir = P(kind);
        var identity = kind == "PGP" ? ", IDENTITY = 'cr03 <cr03@example.test>'" : "";
        var sql = $"CREATE {kind}_KEY_PAIR '{dir}' WITH (BITS = 3072, PASSPHRASE = 'synthetic'{identity});";
        await RunAsync(sql);
        var original = File.ReadAllText(Path.Combine(dir, privateName));

        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(sql));
        Assert.Contains("OVERWRITE", error.Message);
        Assert.Equal(original, File.ReadAllText(Path.Combine(dir, privateName)));

        await RunAsync(sql.Replace("BITS = 3072", "BITS = 3072, OVERWRITE = ON"));
        Assert.NotEqual(original, File.ReadAllText(Path.Combine(dir, privateName)));
    }

    [Theory]
    [InlineData("SSH", "id_rsa")]
    [InlineData("PGP", "private.asc")]
    public async Task KeyPair_WithoutPassphrase_Warns(string kind, string privateName)
    {
        var identity = kind == "PGP" ? " WITH (IDENTITY = 'cr03 <cr03@example.test>', BITS = 3072)" : " WITH (BITS = 3072)";
        var messages = await RunAsync($"CREATE {kind}_KEY_PAIR '{P(kind)}'{identity};");
        Assert.True(File.Exists(Path.Combine(P(kind), privateName)));
        Assert.Contains(messages, m => m.Contains("no passphrase", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("SSH", "id_rsa")]
    [InlineData("PGP", "private.asc")]
    public async Task KeyPair_PrivateKeyIsOwnerOnly_OnUnix(string kind, string privateName)
    {
        if (OperatingSystem.IsWindows()) return; // The Linux CI lane checks the mode.
        var identity = kind == "PGP" ? ", IDENTITY = 'cr03 <cr03@example.test>'" : "";
        await RunAsync($"CREATE {kind}_KEY_PAIR '{P(kind)}' WITH (BITS = 3072, PASSPHRASE = 'synthetic'{identity});");
        var mode = File.GetUnixFileMode(Path.Combine(P(kind), privateName));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
    }

    // ── Using RSA keys ────────────────────────────────────────────────────────────────

    private string PublicKey(int bits)
    {
        using var rsa = RSA.Create(bits);
        var pub = P($"rsa{bits}.pub");
        File.WriteAllText(pub, rsa.ExportSubjectPublicKeyInfoPem());
        File.WriteAllText(P($"rsa{bits}"), rsa.ExportPkcs8PrivateKeyPem());
        return pub;
    }

    [Fact]
    public async Task KeyfileEncrypt_To1024BitKey_IsRefused()
    {
        File.WriteAllText(P("plain.csv"), "a\n1\n");
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            CryptoUtils.EncryptFileWithSshAsync(P("plain.csv"), P("a.enc"), PublicKey(1024), overwrite: true));
        Assert.Contains("2048", error.Message);
        Assert.False(File.Exists(P("a.enc")));
    }

    [Fact]
    public async Task Keyfile_WritesNoNewFiles_AndOldFilesStillDecrypt()
    {
        File.WriteAllText(P("plain.csv"), "a\n1\n");
        var pub = PublicKey(2048);
        // #539: KEYFILE wrote a format that only ETL-SQL reads. A file from before 0.24 is made with the old writer.
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            RunAsync($"ENCRYPT FILE '{P("plain.csv")}' TO '{P("a.enc")}' KEYFILE '{pub}';"));
        Assert.Contains("PGP_KEY", error.Message);
        Assert.False(File.Exists(P("a.enc")));
        await CryptoUtils.EncryptFileWithSshAsync(P("plain.csv"), P("a.enc"), pub, overwrite: true);

        await RunAsync($"DECRYPT FILE '{P("a.enc")}' TO '{P("out.csv")}' KEYFILE '{P("rsa2048")}';");
        Assert.Equal("a\n1\n", File.ReadAllText(P("out.csv")));
    }

    [Theory]
    [InlineData(1024, RsaKeyStrength.Refused)]
    [InlineData(2047, RsaKeyStrength.Refused)]
    [InlineData(2048, RsaKeyStrength.Weak)]
    [InlineData(3071, RsaKeyStrength.Weak)]
    [InlineData(3072, RsaKeyStrength.Acceptable)]
    [InlineData(4096, RsaKeyStrength.Acceptable)]
    public void RsaKeySizes_AreClassified(int bits, RsaKeyStrength expected)
    {
        Assert.Equal(expected, KeyStrengthPolicy.ClassifyRsa(bits));
    }

    [Fact]
    public void PolicySigningKey_Below2048_IsRefusedAtVerification_And2048Warns()
    {
        using var small = RSA.Create(1024);
        var error = Assert.Throws<InvalidOperationException>(() =>
            EnterprisePolicySignature.RequirePolicySigningKeySize(small));
        Assert.Contains("2048", error.Message);

        using var medium = RSA.Create(2048);
        EnterprisePolicySignature.RequirePolicySigningKeySize(medium);
        Assert.Contains("3072", EnterpriseEnrollmentStore.PolicySigningKeyWarning(medium.ExportSubjectPublicKeyInfoPem()));

        using var large = RSA.Create(3072);
        Assert.Null(EnterpriseEnrollmentStore.PolicySigningKeyWarning(large.ExportSubjectPublicKeyInfoPem()));
    }
}
