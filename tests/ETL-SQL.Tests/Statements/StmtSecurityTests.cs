using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.MockDb;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements.Statements
{
    public class SecurityStatementTests
    {
        private Evaluator CreateEvaluator()
        {
            // Use the shared service provider from TestSetup
            var eval = Program.ServiceProvider.GetRequiredService<Evaluator>();

            // Reset state between tests (SecurityService is a singleton)
            eval.SecurityService.MasterPassword = null;
            eval.ScriptPassword = null;
            eval.AllowPlaintextSecrets = false;
            eval.NoSaveSensitive = false;
            eval.NoSaveConnection = false;
            eval.ConnectionEncryption = false;

            return eval;
        }

        [Fact]
        [Trait("Category", "Smoke.Security")]
        public async Task TestUsePassword_SetsContext()
        {
            var eval = CreateEvaluator();
            var sql = "USE PASSWORD = 'secret_key';";

            var script = TestHelpers.Parse(sql);
            await eval.Evaluate(script);

            Assert.Equal("secret_key", eval.ScriptPassword);
        }

        [Theory]
        [Trait("CompatBreak", "0.24")]
        [InlineData("SET SHOW_PASSWORD = ON;")]
        [InlineData("SET SHOW_PASSWORD ON;")]
        [InlineData("SET SHOW_SECRETS = ON;")]
        [InlineData("SET SHOW_SECRETS ON;")]
        public async Task SetShowSecretsOn_IsRejectedWhileParsing(string sql)
        {
            // The parser records ON as an error and recovers; the engine then refuses the script.
            var script = TestHelpers.Parse(sql);
            Assert.Contains(script.Diagnostics, d =>
                d.Severity == ETL_SQL.Core.Common.DiagnosticSeverity.Error
                && d.Message.Contains("removed in v0.24.0", System.StringComparison.Ordinal));
            await Assert.ThrowsAsync<ExecutionException>(() => CreateEvaluator().Evaluate(script));
        }

        [Fact]
        [Trait("CompatBreak", "0.24")]
        public async Task SetShowSecretsOn_StopsTheScriptBeforeAnyEarlierStatementRuns()
        {
            var eval = CreateEvaluator();
            // The whole script is parsed first, and the engine refuses a script with any parse error
            // before its first statement, so the variable assigned ahead of ON is never set.
            var script = TestHelpers.Parse(
                "DECLARE @before VARCHAR(40) = 'synthetic-before-show-secrets';\nSET SHOW_SECRETS ON;\nSELECT 1 AS after_on;");
            Assert.Contains(script.Diagnostics, d => d.Severity == ETL_SQL.Core.Common.DiagnosticSeverity.Error);
            await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(script));
            Assert.False(eval.VarContext.CurrentVariables.ContainsKey("@before"));
            await eval.Evaluate(TestHelpers.Parse("SET SHOW_SECRETS OFF;"));
        }

        [Fact]
        public async Task TestSetAllowPlaintextSecrets_EnforcesGovernancePolicy()
        {
            var eval = CreateEvaluator();

            var scriptOn = TestHelpers.Parse("SET ALLOW_PLAINTEXT_SECRETS = ON;");
            var ex = await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(scriptOn));
            Assert.Contains("Engine:AllowPlaintextSecrets", ex.Message);
            Assert.False(eval.AllowPlaintextSecrets);

            var scriptOff = TestHelpers.Parse("SET ALLOW_PLAINTEXT_SECRETS OFF;");
            await eval.Evaluate(scriptOff);
            Assert.False(eval.AllowPlaintextSecrets);
        }

        [Fact]
        public async Task TestSavePolicySettings_SetContext()
        {
            var eval = CreateEvaluator();

            await eval.Evaluate(TestHelpers.Parse(@"
                SET NO_SAVE_SENSITIVE = ON;
                SET NO_SAVE_CONNECTION = ON;
                SET CONNECTION_ENCRYPTION = ON;
            "));

            Assert.True(eval.NoSaveSensitive);
            Assert.True(eval.NoSaveConnection);
            Assert.True(eval.ConnectionEncryption);

            await eval.Evaluate(TestHelpers.Parse(@"
                SET NO_SAVE_SENSITIVE OFF;
                SET NO_SAVE_CONNECTION OFF;
                SET CONNECTION_ENCRYPTION OFF;
            "));

            Assert.False(eval.NoSaveSensitive);
            Assert.False(eval.NoSaveConnection);
            Assert.False(eval.ConnectionEncryption);
        }

        [Fact]
        public void TestUsePassword_ToSql_Masking()
        {
            var stmt = new UsePasswordStatement("my_pass");

            Assert.Equal("USE PASSWORD = '********';", stmt.ToSql(true));
            Assert.Equal("USE PASSWORD = 'my_pass';", stmt.ToSql(false));
        }

        [Fact]
        public void TestUsePassword_Parse_WithAndWithoutEquals()
        {
            var scriptWithEquals = TestHelpers.Parse("USE PASSWORD = 'pass1';");
            var stmtWithEquals = Assert.IsType<UsePasswordStatement>(Assert.Single(scriptWithEquals.Statements));
            Assert.Equal("pass1", stmtWithEquals.Password);

            var scriptWithoutEquals = TestHelpers.Parse("USE PASSWORD 'pass2';");
            var stmtWithoutEquals = Assert.IsType<UsePasswordStatement>(Assert.Single(scriptWithoutEquals.Statements));
            Assert.Equal("pass2", stmtWithoutEquals.Password);
        }

        [Fact]
        [Trait("Category", "Smoke.Security")]
        public async Task TestCreateConnection_DecryptsWithScriptPassword()
        {
            var eval = CreateEvaluator();
            var plain = "Server=myServer;Database=myDb;";
            var pass = "script_pass";
            var enc = CryptoUtils.Encrypt(plain, pass);

            // We need to ensure MOCKDB is registered, which it should be in TestSetup/DependencyInjectionSetup
            var sql = $@"
                USE PASSWORD = '{pass}';
                CREATE CONNECTION test_security_conn AS MOCKDB('{enc}');
            ";

            var script = TestHelpers.Parse(sql);
            await eval.Evaluate(script);

            Assert.True(eval.Connections.ContainsKey("test_security_conn"));
            var ds = eval.Connections["test_security_conn"];
            Assert.NotNull(ds);

            // Cast to MockSqlDataSource to verify the decrypted connection string
            var mockDs = Assert.IsType<MockSqlDataSource>(ds);
            Assert.Equal(plain, mockDs.ConnectionString);
        }

        [Fact]
        public async Task TestCreateConnection_FailsWithWrongPassword()
        {
            var eval = CreateEvaluator();
            var plain = "Server=myServer;Database=myDb;";
            var enc = CryptoUtils.Encrypt(plain, "right_pass");

            var sql = $@"
                USE PASSWORD = 'wrong_pass';
                CREATE CONNECTION test_fail_conn AS MOCKDB('{enc}');
            ";

            var script = TestHelpers.Parse(sql);
            var ex = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() => eval.Evaluate(script));
            Assert.Contains("Failed to decrypt", ex.Message);
        }

        [Fact]
        [Trait("Category", "Smoke.Security")]
        public async Task ResolvePath_StripsWindowsCopyAsPathQuotes()
        {
            // Windows "Copy as path" wraps paths in double-quotes: "C:\tmp\file.csv"
            // When pasted into a connection string the quotes must be silently stripped.
            var eval = ETL_SQL.App.DependencyInjectionSetup.BuildServiceProvider()
                           .GetRequiredService<Evaluator>();
            eval.SecurityService.IsTestMode = true;

            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"qp_{System.Guid.NewGuid():N}.csv");
            string quotedPath = $"\"{path}\""; // simulate Windows Copy-as-Path

            // ResolvePath should strip the surrounding quotes and return the bare path
            string resolved = eval.ResolvePath(quotedPath);
            Assert.Equal(path, resolved);
        }

        [Fact]
        public void ResolvePath_UsesWorkingDirectory_WhenCurrentScriptPathIsOrchestratorBundleUri()
        {
            var eval = ETL_SQL.App.DependencyInjectionSetup.BuildServiceProvider()
                           .GetRequiredService<Evaluator>();
            eval.SecurityService.IsTestMode = true;

            var workingDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"orch_{System.Guid.NewGuid():N}");
            eval.WorkingDirectory = workingDirectory;
            eval.CurrentScriptPath = "orch://manufacturing-integration@1/generate_manufacturing.etlsql";

            var resolved = eval.ResolvePath(System.IO.Path.Combine("relative", "output.csv"));

            Assert.Equal(
                System.IO.Path.GetFullPath(System.IO.Path.Combine(workingDirectory, "relative", "output.csv")),
                resolved);
        }
    }
}
