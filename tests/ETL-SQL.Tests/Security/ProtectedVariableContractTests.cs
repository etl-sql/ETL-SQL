using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine;
using ETL_SQL.Services;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security
{
    /// <summary>
    /// ENCRYPTED is the one protected variable type; SECRET, SENSITIVE and the PASSWORD modifier
    /// are aliases. A protected literal is sealed to ENC: in the saved script, decrypted when the
    /// DECLARE runs, masked on display, and cleared when the session ends (v0.24.0).
    /// </summary>
    [Trait("CompatBreak", "0.24")]
    public class ProtectedVariableContractTests
    {
        private const string Password = "synthetic-script-password";

        private static Evaluator NewEval() =>
            DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        private static SecurityService NewSecurity() => new(NullLogger.Instance);

        private static string SealedLiteral(string secured, string variable)
        {
            var m = Regex.Match(secured, $@"DECLARE {Regex.Escape(variable)}\b[^=]*=\s*'(ENC:[A-Za-z0-9+/=]+)'");
            Assert.True(m.Success, $"{variable} was not sealed:\n{secured}");
            return m.Groups[1].Value;
        }

        [Theory]
        [InlineData("DECLARE @v ENCRYPTED = 'synthetic-a1';")]
        [InlineData("DECLARE @v SECRET = 'synthetic-a1';")]
        [InlineData("DECLARE @v SENSITIVE = 'synthetic-a1';")]
        [InlineData("DECLARE @v sensitive REQUIRED = 'synthetic-a1';")]
        [InlineData("DECLARE @v VARCHAR(50) PASSWORD = 'synthetic-a1';")]
        [InlineData("DECLARE @v ENCRYPTED = 'synthetic-a1' INPUT;")]
        public void Save_SealsEveryProtectedAlias(string script)
        {
            // Old: the literal stayed plaintext in the saved file.
            var secured = NewSecurity().SecureScriptForSave(script, Password);

            Assert.DoesNotContain("synthetic-a1", secured);
            Assert.Equal("synthetic-a1", CryptoUtils.Decrypt(SealedLiteral(secured, "@v"), Password));
        }

        [Fact]
        public void Save_SealsTheRuntimeValueOfAnEscapedLiteral()
        {
            var secured = NewSecurity().SecureScriptForSave("DECLARE @v ENCRYPTED = 'it''s-synthetic';", Password);
            Assert.Equal("it's-synthetic", CryptoUtils.Decrypt(SealedLiteral(secured, "@v"), Password));
        }

        [Theory]
        [InlineData("DECLARE @v VARCHAR = 'plain-synthetic';")]
        [InlineData("DECLARE @v ENCRYPTED = 'a-synthetic' + @suffix;")]
        [InlineData("DECLARE @v ENCRYPTED = 'SECRET:managed_name';")]
        [InlineData("DECLARE @v ENCRYPTED = 'prefix-${@x}';")]
        [InlineData("DECLARE @sql VARCHAR = 'DECLARE @v ENCRYPTED = ''inside-dynamic-sql''';")]
        public void Save_LeavesOtherDeclarationsAlone(string script)
        {
            var service = NewSecurity();
            Assert.Equal(script, service.SecureScriptForSave(script, Password));
            Assert.False(service.RequiresSavePassword(script));
        }

        [Fact]
        public void Save_DoesNotSealTwice()
        {
            var service = NewSecurity();
            var once = service.SecureScriptForSave("DECLARE @v SECRET = 'synthetic-b2';", Password);
            Assert.Equal(once, service.SecureScriptForSave(once, Password));
            Assert.False(service.RequiresSavePassword(once));
        }

        [Fact]
        public void Save_PlaintextProtectedLiteralRequiresAPassword()
        {
            var outcome = NewSecurity().TrySealScriptForSave("DECLARE @v SENSITIVE = 'synthetic-c3';");
            Assert.True(outcome.RequiresPassword);
        }

        [Theory]
        [InlineData("DECLARE @v SECRET = 'synthetic-d4';")]
        [InlineData("DECLARE @v SENSITIVE REQUIRED = 'synthetic-d4';")]
        [InlineData("DECLARE @v ENCRYPTED INPUT = 'synthetic-d4';")]
        public void NoSaveSensitive_ScrubsEveryProtectedAlias(string declare)
        {
            // Old: SECRET was scrubbed only because "SECRET = '...'" looked like a connection
            // option, and a modifier before '=' stopped the scrub entirely.
            var secured = NewSecurity().SecureScriptForSave("SET NO_SAVE_SENSITIVE ON;\n" + declare, Password);

            Assert.DoesNotContain("synthetic-d4", secured);
            Assert.Contains("'<secret>'", secured);
        }

        [Theory]
        [InlineData("ENCRYPTED")]
        [InlineData("SECRET")]
        [InlineData("SENSITIVE")]
        public async Task SealedValue_IsDecryptedWhenDeclared(string type)
        {
            // Old: a protected variable kept the ENC: text, so a comparison saw ciphertext.
            var eval = NewEval();
            eval.ScriptPassword = Password;
            var sealedValue = CryptoUtils.Encrypt("synthetic-e5", Password);

            await eval.Evaluate(TestHelpers.Parse(
                $"DECLARE @v {type} = '{sealedValue}';\n" +
                "PRINT @v;\n" +
                "SELECT CASE WHEN @v = 'synthetic-e5' THEN 1 ELSE 0 END AS matches;"));

            Assert.Equal(1, Convert.ToInt32(ProtectedValue.Reveal(eval.LastResult!.Rows.Single()["matches"], RevealCapability.Computation)));
            Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("synthetic-e5", StringComparison.Ordinal));
        }

        [Fact]
        public async Task SealedValue_SetOnAProtectedVariable_IsDecrypted()
        {
            var eval = NewEval();
            eval.ScriptPassword = Password;
            var sealedValue = CryptoUtils.Encrypt("synthetic-f6", Password);

            await eval.Evaluate(TestHelpers.Parse(
                $"DECLARE @v ENCRYPTED;\nSET @v = '{sealedValue}';\nSELECT @v AS v;"));

            Assert.Equal(ProtectedValue.Protect("synthetic-f6"), eval.LastResult!.Rows.Single()["v"]);
        }

        [Fact]
        public async Task SealedValue_WithTheWrongPassword_NamesTheVariable()
        {
            var eval = NewEval();
            eval.ScriptPassword = "not-the-sealing-password";
            var sealedValue = CryptoUtils.Encrypt("synthetic-g7", Password);

            var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
                eval.Evaluate(TestHelpers.Parse($"DECLARE @apiKey SECRET = '{sealedValue}';")));

            var message = ex is ExecutionException ? ex.Message : ex.InnerException?.Message ?? ex.Message;
            Assert.Contains("@apiKey", message);
            Assert.Contains("USE PASSWORD", message);
        }

        [Fact]
        public async Task ProtectedValue_SurvivesANestedRun()
        {
            // Old: every Evaluate call purged SECRET values on exit, including the nested Evaluate
            // that RUN SCRIPT makes, so a child script returning wiped the caller's SECRET.
            var eval = NewEval();
            await eval.Evaluate(TestHelpers.Parse("DECLARE @s SECRET = 'synthetic-h8';"));
            await eval.Evaluate(TestHelpers.Parse("DECLARE @child INT = 1;"));

            Assert.Equal(ProtectedValue.Protect("synthetic-h8"), eval.VarContext.GetVariable("@s"));
        }

        [Fact]
        public async Task ProtectedValues_AreClearedWhenTheSessionEnds()
        {
            var eval = NewEval();
            await eval.Evaluate(TestHelpers.Parse(
                "DECLARE @e ENCRYPTED = 'synthetic-i9';\nDECLARE @s SENSITIVE = 'synthetic-i9';\nDECLARE @plain VARCHAR = 'kept';"));

            await eval.DisposeAsync();

            Assert.Null(eval.VarContext.GetVariable("@e"));
            Assert.Null(eval.VarContext.GetVariable("@s"));
            Assert.Equal("kept", eval.VarContext.GetVariable("@plain"));
        }
    }
}
