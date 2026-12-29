using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>#539: the new file connection options that hold a secret are masked and checked like PASSWORD.</summary>
public sealed class FileEncryptionSecretTests
{
    [Theory]
    [InlineData("SIGNING_PASSWORD = 'top-secret-539'")]
    [InlineData("{\"SIGNING_PASSWORD\": \"top-secret-539\"}")]
    public void SigningPassword_IsMaskedInText(string text) =>
        Assert.DoesNotContain("top-secret-539", SecretRedactor.Redact("ENCRYPT FILE 'a' PGP_KEY 'k' " + text));

    [Fact]
    public void SigningPassword_TakesASecretReference() =>
        Assert.Contains("SIGNING_PASSWORD", SecretResolvableFields.CredentialKeys);

    [Theory]
    [InlineData("PASSPHRASE")]
    [InlineData("SIGNING_PASSWORD")]
    public async Task ConnectionProperty_DoesNotReturnThePassphrase(string option)
    {
        var folder = Directory.CreateTempSubdirectory("etlsql-539s-").FullName;
        try
        {
            var (key, file) = (Path.Combine(folder, "k.asc"), Path.Combine(folder, "a.csv"));
            File.WriteAllText(key, "stub");
            var sql = $"""
                CREATE CONNECTION c AS FLATFILE('{file}', ENCRYPT = ON, PGP_KEY = '{key}', SIGNING_KEY = '{key}', {option} = 'top-secret-539');
                SELECT CONNECTION_PROPERTY('c', '{option}') AS v;
                """;
            var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
            Assert.Equal("********", evaluator.LastResult!.Rows.Single()["v"]?.ToString());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("ENCRYPT = ON, PGP_KEY = 'k.asc'", 0, 0)]
    [InlineData("ENCRYPT = ON", 1, 0)]
    [InlineData("ENCRYPT = ON, PGP_KEY = 'k.asc', PASSPHRASE = 'plain'", 0, 1)]
    [InlineData("ENCRYPT = ON, PGP_KEY = 'k.asc', SIGNING_KEY = 's.asc', SIGNING_PASSWORD = 'plain'", 0, 1)]
    [InlineData("ENCRYPT = ON, PGP_KEY = 'k.asc', PASSPHRASE = 'SECRET:pgp'", 0, 0)]
    public async Task Lint_KnowsThePgpOptions(string options, int errors, int warnings)
    {
        var script = new Parser(new Lexer($"CREATE CONNECTION c AS FLATFILE('a.csv', {options});").Tokenize()).Parse();
        var found = (await new ConnectionEncryptionRule().AnalyzeAsync(script, Mock.Of<ILintContext>())).ToList();
        Assert.Equal(errors, found.Count(r => r.Severity == LintSeverity.Error));
        Assert.Equal(warnings, found.Count(r => r.Severity == LintSeverity.Warning));
    }
}
