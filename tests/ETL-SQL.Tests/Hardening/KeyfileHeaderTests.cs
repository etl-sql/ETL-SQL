using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using Xunit;

namespace ETL_SQL.Tests.Hardening;

/// <summary>
/// A KEYFILE-encrypted file states the length of its wrapped key. That length came straight from the
/// file and was allocated before any check, so a crafted header asked for up to 2 GB (TODO CR06). It
/// must equal the RSA key's size, and anything else fails before allocation.
/// </summary>
public sealed class KeyfileHeaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "etlsql_cr06_" + Guid.NewGuid().ToString("N"));

    public KeyfileHeaderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(0x10000)]
    [InlineData(383)]
    public async Task AWrappedKeyLengthOtherThanTheKeySize_FailsBeforeAllocating(int length)
    {
        using var rsa = RSA.Create(3072);
        var pub = Path.Combine(_root, "k.pub");
        var priv = Path.Combine(_root, "k");
        File.WriteAllText(pub, rsa.ExportSubjectPublicKeyInfoPem());
        File.WriteAllText(priv, rsa.ExportPkcs8PrivateKeyPem());
        var plain = Path.Combine(_root, "p.txt");
        File.WriteAllText(plain, "a");
        var enc = Path.Combine(_root, "p.enc");
        await CryptoUtils.EncryptFileWithSshAsync(plain, enc, pub, overwrite: true);

        var bytes = File.ReadAllBytes(enc);
        BitConverter.GetBytes(length).CopyTo(bytes, "ETLSQLSSH2".Length);
        File.WriteAllBytes(enc, bytes);

        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            CryptoUtils.DecryptFileWithSshAsync(enc, Path.Combine(_root, "out.txt"), priv, overwrite: true));
        Assert.Contains("format", error.Message, StringComparison.OrdinalIgnoreCase);

        using var stream = File.OpenRead(enc);
        Assert.Throws<ExecutionException>(() => CryptoUtils.DecryptStreamWithSsh(stream, priv).Dispose());
    }
}
