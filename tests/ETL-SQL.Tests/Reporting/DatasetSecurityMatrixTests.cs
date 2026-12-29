using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using Xunit;

namespace ETL_SQL.Tests.Reporting
{
    /// <summary>
    /// Cross-cutting dataset security assertions that do not require a running portal.
    /// Authorization and lifecycle rows of the matrix remain in the portal integration tests.
    /// </summary>
    public sealed class DatasetSecurityMatrixTests : IDisposable
    {
        private readonly string _root =
            Path.Combine(Path.GetTempPath(), "etlsql_dataset_matrix_" + Guid.NewGuid().ToString("N"));

        public DatasetSecurityMatrixTests()
        {
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        [Fact]
        public async Task AtRestPassword_SameKeyRoundTrips_SwappedKeyFails()
        {
            const string atRestKey = "portal-at-rest-key-a";
            var plain = WritePlaintext();
            var encrypted = Path.Combine(_root, "at-rest.enc");
            var decrypted = Path.Combine(_root, "at-rest.dec");

            await Password(atRestKey).EncryptFileAsync(plain, encrypted);

            AssertCiphertextDiffers(plain, encrypted);
            await Password(atRestKey).DecryptFileAsync(encrypted, decrypted);
            Assert.Equal(File.ReadAllBytes(plain), File.ReadAllBytes(decrypted));

            var wrongOutput = Path.Combine(_root, "wrong-at-rest.dec");
            // FO06: a wrong key is reported by name rather than as a raw CryptographicException.
            var wrongKey = await Assert.ThrowsAsync<ExecutionException>(
                async () => await Password("portal-at-rest-key-b").DecryptFileAsync(encrypted, wrongOutput));
            Assert.Contains("password is wrong", wrongKey.Message);
            Assert.False(File.Exists(wrongOutput));
        }

        [Fact]
        public async Task PasswordTransport_RightPasswordRoundTrips_WrongPasswordFails()
        {
            const string transportPassword = "portable-transport-password";
            var plain = WritePlaintext();
            var encrypted = Path.Combine(_root, "password-export.enc");
            var decrypted = Path.Combine(_root, "password-export.dec");

            await Password(transportPassword).EncryptFileAsync(plain, encrypted);

            AssertCiphertextDiffers(plain, encrypted);
            await Password(transportPassword).DecryptFileAsync(encrypted, decrypted);
            Assert.Equal(File.ReadAllBytes(plain), File.ReadAllBytes(decrypted));

            var wrongOutput = Path.Combine(_root, "wrong-password.dec");
            var wrongPassword = await Assert.ThrowsAsync<ExecutionException>(
                async () => await Password("incorrect-transport-password").DecryptFileAsync(encrypted, wrongOutput));
            Assert.Contains("password is wrong", wrongPassword.Message);
            Assert.DoesNotContain("incorrect-transport-password", wrongPassword.Message);
            Assert.False(File.Exists(wrongOutput));
        }

        [Fact]
        public async Task KeyFileTransport_OldExportsOpen_NewOnesAreRefused_MissingAndWrongKeysFail()
        {
            var (publicKey, privateKey) = WriteRsaKeyPair("transport");
            var (_, wrongPrivateKey) = WriteRsaKeyPair("wrong");
            var plain = WritePlaintext();
            var encrypted = Path.Combine(_root, "keyfile-export.enc");
            var decrypted = Path.Combine(_root, "keyfile-export.dec");

            // #539: new exports with KEYFILE are refused; exports from before 0.24 still open.
            var refused = await Assert.ThrowsAsync<ExecutionException>(
                async () => await KeyFile(publicKey).EncryptFileAsync(plain, encrypted));
            Assert.Contains("PGP_KEY", refused.Message);
            Assert.False(File.Exists(encrypted));
            await ETL_SQL.Common.CryptoUtils.EncryptFileWithSshAsync(plain, encrypted, publicKey, overwrite: true);

            AssertCiphertextDiffers(plain, encrypted);
            await KeyFile(privateKey).DecryptFileAsync(encrypted, decrypted);
            Assert.Equal(File.ReadAllBytes(plain), File.ReadAllBytes(decrypted));

            var missingOutput = Path.Combine(_root, "missing-key.dec");
            await Assert.ThrowsAsync<FileNotFoundException>(
                async () => await KeyFile(Path.Combine(_root, "missing.pem")).DecryptFileAsync(encrypted, missingOutput));

            var wrongOutput = Path.Combine(_root, "wrong-key.dec");
            var wrongKey = await Assert.ThrowsAsync<ExecutionException>(
                async () => await KeyFile(wrongPrivateKey).DecryptFileAsync(encrypted, wrongOutput));
            Assert.Contains("private key does not match", wrongKey.Message);
            Assert.False(File.Exists(wrongOutput));
        }

        private string WritePlaintext()
        {
            var path = Path.Combine(_root, "dataset.parquet");
            File.WriteAllBytes(path, "PAR1-dataset-security-matrix-payload"u8.ToArray());
            return path;
        }

        private (string PublicKey, string PrivateKey) WriteRsaKeyPair(string name)
        {
            using var rsa = RSA.Create(2048);
            var publicPath = Path.Combine(_root, $"{name}.pub.pem");
            var privatePath = Path.Combine(_root, $"{name}.private.pem");
            File.WriteAllText(publicPath, rsa.ExportRSAPublicKeyPem());
            File.WriteAllText(privatePath, rsa.ExportRSAPrivateKeyPem());
            return (publicPath, privatePath);
        }

        private static EncryptionOptions Password(string password) =>
            new(new Dictionary<string, string>
            {
                ["ENCRYPT"] = "PASSWORD",
                ["PASSWORD"] = password
            });

        private static EncryptionOptions KeyFile(string path) =>
            new(new Dictionary<string, string>
            {
                ["ENCRYPT"] = "KEYFILE",
                ["KEYFILE"] = path
            });

        private static void AssertCiphertextDiffers(string plain, string encrypted)
        {
            Assert.True(File.Exists(encrypted));
            Assert.NotEqual(File.ReadAllBytes(plain), File.ReadAllBytes(encrypted));
        }
    }
}
