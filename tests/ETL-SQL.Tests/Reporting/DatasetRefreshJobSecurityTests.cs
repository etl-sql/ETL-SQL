using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Reporting
{
    /// <summary>
    /// Scheduled refresh jobs must remain parseable and must never persist source credentials or the
    /// portal at-rest key. ENCRYPT = PORTAL remains covered as the runtime secret-resolution mechanism
    /// for any persisted connector definition that needs it.
    /// </summary>
    public class DatasetRefreshJobSecurityTests
    {
        private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize()).Parse();

        [Fact]
        public async Task EncryptPortal_ResolvesEnvKey_RoundTripsWithPassword()
        {
            const string key = "cG9ydGFsLWF0LXJlc3Qta2V5LXBvcnRhbA==";
            var prev = Environment.GetEnvironmentVariable(EncryptionOptions.PortalAtRestKeyEnvVar);
            var dir = Path.Combine(Path.GetTempPath(), "etlsql_portalenc_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            try
            {
                Environment.SetEnvironmentVariable(EncryptionOptions.PortalAtRestKeyEnvVar, key);

                var plain = Path.Combine(dir, "plain.bin");
                File.WriteAllText(plain, "hello dataset at-rest");
                var encrypted = Path.Combine(dir, "enc.bin");
                var decrypted = Path.Combine(dir, "dec.bin");

                // Encrypt with ENCRYPT=PORTAL (key from env), decrypt with ENCRYPT=PASSWORD + the same key.
                await new EncryptionOptions(new Dictionary<string, string> { ["ENCRYPT"] = "PORTAL" }).EncryptFileAsync(plain, encrypted);
                await new EncryptionOptions(new Dictionary<string, string> { ["ENCRYPT"] = "PASSWORD", ["PASSWORD"] = key }).DecryptFileAsync(encrypted, decrypted);

                Assert.Equal(File.ReadAllText(plain), File.ReadAllText(decrypted));
            }
            finally
            {
                Environment.SetEnvironmentVariable(EncryptionOptions.PortalAtRestKeyEnvVar, prev);
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void EncryptPortal_EnvUnset_Throws()
        {
            var prev = Environment.GetEnvironmentVariable(EncryptionOptions.PortalAtRestKeyEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(EncryptionOptions.PortalAtRestKeyEnvVar, null);
                Assert.Throws<ExecutionException>(() =>
                    new EncryptionOptions(new Dictionary<string, string> { ["ENCRYPT"] = "PORTAL" }));
            }
            finally
            {
                Environment.SetEnvironmentVariable(EncryptionOptions.PortalAtRestKeyEnvVar, prev);
            }
        }

        [Fact]
        public void RefreshEvery_IsRejectedWithTheNormalizedReplacement()
        {
            var script = Parse(
                "CREATE DATASET &sales TTL = '1h' REFRESH EVERY '1m' AS (SELECT 1 AS v);");

            var diagnostic = Assert.Single(script.Diagnostics);
            Assert.Contains("CREATE SCHEDULE", diagnostic.Message, StringComparison.Ordinal);
            Assert.Contains("FOR REPORT", diagnostic.Message, StringComparison.Ordinal);
        }
    }
}
