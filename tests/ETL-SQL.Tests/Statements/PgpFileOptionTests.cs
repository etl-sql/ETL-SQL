using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using PgpCore;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>
/// The PGP options on ENCRYPT FILE, DECRYPT FILE and SIGN FILE (TODO CR01): parsing, what the run
/// writes, and the organization-policy floor.
/// </summary>
[Trait("CompatBreak", "0.24.0")]
public sealed class PgpFileOptionTests : IDisposable
{
    private const string Pass = "synthetic-test-passphrase";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "etlsql_cr01_" + Guid.NewGuid().ToString("N"));
    private readonly string _plain;

    public PgpFileOptionTests()
    {
        Directory.CreateDirectory(_root);
        _plain = P("plain.csv");
        File.WriteAllText(_plain, "id,amount\n1,500.00\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string P(string name) => Path.Combine(_root, name);

    private static string[] Errors(string sql) =>
        new Parser(new Lexer(sql).Tokenize(), sql).Parse().Diagnostics.Select(d => d.Message).ToArray();

    private static async Task RunAsync(string sql)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await eval.Evaluate(new Parser(new Lexer(sql).Tokenize()).Parse());
    }

    private async Task<(string Pub, string Priv)> NewPair(string name)
    {
        var pub = P(name + "_public.asc");
        var priv = P(name + "_private.asc");
        using var pgp = new PGP();
        await pgp.GenerateKeyAsync(new FileInfo(pub), new FileInfo(priv), name + "@example.test", Pass, 2048);
        return (pub, priv);
    }

    private static SymmetricKeyAlgorithmTag CipherOf(string file, string privateKey)
    {
        using var decoder = PgpUtilities.GetDecoderStream(File.OpenRead(file));
        var list = (PgpEncryptedDataList)new PgpObjectFactory(decoder).NextPgpObject();
        using var keyStream = PgpUtilities.GetDecoderStream(File.OpenRead(privateKey));
        var secrets = new PgpSecretKeyRingBundle(keyStream);
        var data = list.GetEncryptedDataObjects().OfType<PgpPublicKeyEncryptedData>().First(d => secrets.GetSecretKey(d.KeyId) != null);
        return data.GetSymmetricAlgorithm(secrets.GetSecretKey(data.KeyId).ExtractPrivateKey(Pass.ToCharArray()));
    }

    // ── Parsing ───────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("ENCRYPT FILE 'a' TO 'b' PGP_KEY 'pub.asc' WITH (PGP_CIPHER = 'AES128', PGP_COMPRESSION = 'ZIP', PGP_ARMOR = OFF);")]
    [InlineData("ENCRYPT FILE 'a' TO 'b' PGP_KEY 'pub.asc' SIGNING_KEY 'me.asc' WITH (PGP_HASH = 'SHA384');")]
    [InlineData("ENCRYPT FILE 'a' TO 'b' PGP_KEY 'pub.asc' WITH (PGP_CIPHER = 'TRIPLEDES', PGP_ALLOW_LEGACY = ON);")]
    [InlineData("ENCRYPT FILE 'a' TO 'b' PGP_KEY 'pub.asc' WITH (PGP_CIPHER = 'RECIPIENT');")]
    [InlineData("DECRYPT FILE 'a' TO 'b' PGP_KEY 'priv.asc' PASSWORD 'p' WITH (PGP_REQUIRE_INTEGRITY = ON);")]
    [InlineData("SIGN FILE 'a' PGP_KEY 'priv.asc' WITH (PGP_HASH = 'SHA256', PGP_ARMOR = OFF);")]
    [InlineData("ENCRYPT FILE 'a' TO 'b' PASSWORD 'p' WITH (PGP_CIPHER = 'AES128');")]
    [InlineData("DECRYPT FILE 'a' TO 'b' PASSWORD 'p' WITH (PGP_REQUIRE_INTEGRITY = ON);")]
    public void PgpOptions_Parse(string sql)
    {
        Assert.Empty(Errors(sql));
    }

    [Theory]
    [InlineData("ENCRYPT FILE 'a' TO 'b' PASSWORD 'p' WITH (PGP_CIPHER = 'RECIPIENT');", "PGP_KEY")]
    [InlineData("ENCRYPT FILE 'a' TO 'b' KEYFILE 'k.pem' WITH (PGP_ARMOR = OFF);", "PGP_KEY")]
    [InlineData("DECRYPT FILE 'a' TO 'b' KEYFILE 'k' WITH (PGP_REQUIRE_INTEGRITY = ON);", "PGP_KEY")]
    [InlineData("ENCRYPT FILE 'a' TO 'b' PGP_KEY 'pub.asc' WITH (PGP_HASH = 'SHA512');", "SIGNING_KEY")]
    [InlineData("ENCRYPT FILE 'a' TO 'b' PGP_KEY 'pub.asc' WITH (PGP_CIPHER = 'BLOWFISH');", "Unsupported PGP_CIPHER")]
    [InlineData("SIGN FILE 'a' PGP_KEY 'priv.asc' WITH (PGP_HASH = 'MD5');", "Unsupported PGP_HASH")]
    [InlineData("ENCRYPT FILE 'a' TO 'b' PGP_KEY 'pub.asc' WITH (PGP_COMPRESSION = 'LZMA');", "Unsupported PGP_COMPRESSION")]
    public void PgpOptions_InTheWrongPlace_AreSyntaxErrors(string sql, string expected)
    {
        var error = Assert.Single(Errors(sql));
        Assert.Contains(expected, error);
    }

    [Theory]
    [InlineData("SIGN FILE 'a' PGP_KEY 'priv.asc' WITH (PGP_CIPHER = 'AES256');", "SIGN FILE", "PGP_CIPHER")]
    [InlineData("DECRYPT FILE 'a' TO 'b' PGP_KEY 'priv.asc' WITH (PGP_CIPHER = 'AES256');", "DECRYPT FILE", "PGP_CIPHER")]
    [InlineData("ENCRYPT FILE 'a' TO 'b' PGP_KEY 'pub.asc' WITH (PGP_REQUIRE_INTEGRITY = ON);", "ENCRYPT FILE", "PGP_REQUIRE_INTEGRITY")]
    public void PgpOptions_OnTheWrongStatement_AreUnknownOptions(string sql, string statement, string key)
    {
        var error = Assert.Single(Errors(sql));
        Assert.Contains($"{statement} has no WITH option '{key}'", error);
    }

    [Fact]
    public void PgpOptions_SurviveSerialization()
    {
        const string sql = "ENCRYPT FILE 'a' TO 'b' PGP_KEY 'pub.asc' SIGNING_KEY 'me.asc' WITH (PGP_CIPHER = 'CAMELLIA256', PGP_HASH = 'SHA384', PGP_COMPRESSION = 'ZLIB', PGP_ARMOR = OFF, PGP_ALLOW_LEGACY = ON);";
        var statement = new Parser(new Lexer(sql).Tokenize(), sql).Parse().Statements.Single();
        var text = statement.ToSql();
        foreach (var key in new[] { "PGP_CIPHER", "PGP_HASH", "PGP_COMPRESSION", "PGP_ARMOR", "PGP_ALLOW_LEGACY", "CAMELLIA256", "SHA384", "ZLIB" })
            Assert.Contains(key, text);
    }

    // ── Running ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task EncryptFile_WithoutOptions_WritesAes256()
    {
        var (pub, priv) = await NewPair("rcpt");
        await RunAsync($"ENCRYPT FILE '{_plain}' TO '{P("a.pgp")}' PGP_KEY '{pub}';");
        Assert.Equal(SymmetricKeyAlgorithmTag.Aes256, CipherOf(P("a.pgp"), priv));
    }

    [Fact]
    public async Task EncryptFile_UsesTheVendorCipher()
    {
        var (pub, priv) = await NewPair("rcpt");
        await RunAsync($"ENCRYPT FILE '{_plain}' TO '{P("a.pgp")}' PGP_KEY '{pub}' WITH (PGP_CIPHER = 'AES128', PGP_ARMOR = OFF);");
        Assert.Equal(SymmetricKeyAlgorithmTag.Aes128, CipherOf(P("a.pgp"), priv));
        Assert.False(File.ReadAllText(P("a.pgp")).StartsWith("-----BEGIN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EncryptFile_LegacyCipherWithoutOptIn_FailsAndWritesNothing()
    {
        var (pub, _) = await NewPair("rcpt");
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            RunAsync($"ENCRYPT FILE '{_plain}' TO '{P("a.pgp")}' PGP_KEY '{pub}' WITH (PGP_CIPHER = 'TRIPLEDES');"));
        Assert.Contains("PGP_ALLOW_LEGACY", error.Message);
        Assert.False(File.Exists(P("a.pgp")));
    }

    [Fact]
    public async Task EncryptFile_LegacyCipherWithOptIn_WritesTripleDes()
    {
        var (pub, priv) = await NewPair("rcpt");
        await RunAsync($"ENCRYPT FILE '{_plain}' TO '{P("a.pgp")}' PGP_KEY '{pub}' WITH (PGP_CIPHER = 'TRIPLEDES', PGP_ALLOW_LEGACY = ON);");
        Assert.Equal(SymmetricKeyAlgorithmTag.TripleDes, CipherOf(P("a.pgp"), priv));
    }

    [Fact]
    public async Task DecryptFile_RequireIntegrity_RefusesAFileWithoutAnMdc()
    {
        var (pub, priv) = await NewPair("rcpt");
        using (var pgp = new PGP(new EncryptionKeys(new FileInfo(pub))) { SymmetricKeyAlgorithm = SymmetricKeyAlgorithmTag.Cast5 })
            await pgp.EncryptAsync(new FileInfo(_plain), new FileInfo(P("old.pgp")), armor: true, withIntegrityCheck: false);

        await RunAsync($"DECRYPT FILE '{P("old.pgp")}' TO '{P("out1.csv")}' PGP_KEY '{priv}' PASSWORD '{Pass}' WITH (PGP_REQUIRE_INTEGRITY = OFF);");
        Assert.Equal(File.ReadAllText(_plain), File.ReadAllText(P("out1.csv")));

        foreach (var options in new[] { "", " WITH (PGP_REQUIRE_INTEGRITY = ON)", " WITH (PGP_REQUIRE_INTEGRITY = @unset)" })
        {
            var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(
                $"DECLARE @unset VARCHAR(5) = NULL; DECRYPT FILE '{P("old.pgp")}' TO '{P("out2.csv")}' PGP_KEY '{priv}' PASSWORD '{Pass}'{options};"));
            Assert.Contains("no integrity check", error.Message);
            Assert.Contains("PGP_REQUIRE_INTEGRITY = OFF", error.Message);
            Assert.False(File.Exists(P("out2.csv")));
        }
    }

    [Fact]
    public async Task DecryptFile_WithAKey_SaysWhenTheFileIsNotEncrypted()
    {
        var (_, priv) = await NewPair("rcpt");
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(
            $"DECRYPT FILE '{_plain}' TO '{P("out.csv")}' PGP_KEY '{priv}' PASSWORD '{Pass}';"));
        Assert.Contains("not a PGP-encrypted file", error.Message);
        Assert.False(File.Exists(P("out.csv")));
    }

    [Fact]
    public async Task SignFile_UsesTheVendorHash()
    {
        var (_, priv) = await NewPair("signer");
        await RunAsync($"SIGN FILE '{_plain}' TO '{P("a.sig")}' PGP_KEY '{priv}' PASSWORD '{Pass}' WITH (PGP_HASH = 'SHA256');");
        using var decoder = PgpUtilities.GetDecoderStream(File.OpenRead(P("a.sig")));
        var signatures = (PgpSignatureList)new PgpObjectFactory(decoder).NextPgpObject();
        Assert.Equal(HashAlgorithmTag.Sha256, signatures[0].HashAlgorithm);
    }

    [Fact]
    public async Task CreatePgpKeyPair_AdvertisesAes256First()
    {
        var dir = P("keys");
        await RunAsync($"CREATE PGP_KEY_PAIR '{dir}' WITH (IDENTITY = 'cr01 <cr01@example.test>', PASSPHRASE = '{Pass}');");
        using var stream = PgpUtilities.GetDecoderStream(File.OpenRead(Path.Combine(dir, "public.asc")));
        var key = new PgpPublicKeyRingBundle(stream).GetKeyRings().First().GetPublicKey();
        var prefs = key.GetSignatures().First().GetHashedSubPackets().GetPreferredSymmetricAlgorithms();
        Assert.Equal((int)SymmetricKeyAlgorithmTag.Aes256, prefs[0]);
    }

    // ── Policy floor ──────────────────────────────────────────────────────────────────

    private static ExecutionPolicySnapshot Enrolled(CryptographyPolicySection section)
    {
        var doc = new OrganizationPolicyDocument { Cryptography = section };
        var policy = new EffectiveEnterprisePolicy(
            true, true, "Live", "v1", "h",
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow,
            doc, EnterprisePolicyConfiguration.Flatten(doc.ToPolicyValues()));
        return ExecutionPolicySnapshot.Capture(policy, "alice", ScriptExecutionMode.Batch, "h");
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static readonly PgpProfile LegacyProfile = PgpProfile.FromOptions(cipher: "TRIPLEDES", allowLegacy: true);

    [Fact]
    public void Policy_CryptographySection_ParsesFromTheDocumentedJson()
    {
        var doc = OrganizationPolicySchema.ParseAndValidateJson("""
            { "schemaVersion": "1.0", "cryptography": { "forbidLegacyAlgorithms": true, "requirePgpIntegrity": true } }
            """);
        Assert.True(doc.Cryptography.ForbidLegacyAlgorithms);
        Assert.True(doc.Cryptography.RequirePgpIntegrity);
        var values = doc.ToPolicyValues();
        Assert.Equal(true, values[PgpCryptoPolicy.ForbidLegacyKey]);
        Assert.Equal(true, values[PgpCryptoPolicy.RequireIntegrityKey]);
    }

    [Fact]
    public void Policy_Standalone_AllowsLegacyOutputWithTheOptIn()
    {
        var snapshot = ExecutionPolicySnapshot.Capture(EffectiveEnterprisePolicy.Standalone, "dev", ScriptExecutionMode.Batch, "h");
        Assert.True(PgpCryptoPolicy.LegacyOutputDecision(snapshot, null, "ENCRYPT FILE", LegacyProfile).IsAllowed);
        Assert.True(PgpCryptoPolicy.LegacyOutputDecision(snapshot, null, "ENCRYPT FILE", PgpProfile.Default).IsAllowed);
    }

    [Fact]
    public void Policy_EnterpriseFloor_RefusesLegacyOutput()
    {
        var snapshot = Enrolled(new CryptographyPolicySection { ForbidLegacyAlgorithms = true });
        var decision = PgpCryptoPolicy.LegacyOutputDecision(snapshot, null, "ENCRYPT FILE", LegacyProfile);
        Assert.False(decision.IsAllowed);
        Assert.Equal(PgpCryptoPolicy.ForbidLegacyKey, decision.PolicyKey);
        Assert.True(PgpCryptoPolicy.LegacyOutputDecision(snapshot, null, "ENCRYPT FILE", PgpProfile.Default).IsAllowed);
    }

    [Fact]
    public void Policy_LocalConfigFloor_RefusesLegacyOutput()
    {
        var snapshot = ExecutionPolicySnapshot.Capture(EffectiveEnterprisePolicy.Standalone, "dev", ScriptExecutionMode.Batch, "h");
        var decision = PgpCryptoPolicy.LegacyOutputDecision(snapshot, Config((PgpCryptoPolicy.ForbidLegacyKey, "true")), "ENCRYPT FILE", LegacyProfile);
        Assert.False(decision.IsAllowed);
    }

    [Fact]
    public void Policy_RequireIntegrity_ComesFromStatementEnterpriseOrConfig()
    {
        var standalone = ExecutionPolicySnapshot.Capture(EffectiveEnterprisePolicy.Standalone, "dev", ScriptExecutionMode.Batch, "h");
        Assert.False(PgpCryptoPolicy.RequireIntegrity(standalone, null, statementOption: false));
        Assert.True(PgpCryptoPolicy.RequireIntegrity(standalone, null, statementOption: true));
        Assert.True(PgpCryptoPolicy.RequireIntegrity(standalone, Config((PgpCryptoPolicy.RequireIntegrityKey, "true")), statementOption: false));
        Assert.True(PgpCryptoPolicy.RequireIntegrity(Enrolled(new CryptographyPolicySection { RequirePgpIntegrity = true }), null, statementOption: false));
    }
}
