using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.Connectors;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// An <c>SSL_MODE</c> the driver does not know used to be dropped, so the connection ran with the
/// driver default: opportunistic TLS with no certificate check (TODO CR04). Measured before the fix:
/// <c>SSL_MODE = 'verify-full'</c> and <c>'VerifyFul'</c> both built a connection string with no SSL
/// Mode at all.
/// </summary>
[Trait("Connector", "MULTIPLE")]
[Trait("CertificationClass", "MetadataOnly")]
[Trait("CompatBreak", "0.24.0")]
public sealed class SslModeOptionTests
{
    private static string Build(string provider, string? sslMode)
    {
        var props = new Dictionary<string, string> { ["SERVER"] = "db.example.test", ["DATABASE"] = "d", ["USER"] = "u" };
        if (sslMode != null) props["SSL_MODE"] = sslMode;
        return DatabaseConnectionStringBuilder.Build(provider, props);
    }

    [Theory]
    [InlineData("POSTGRES", "VerifyFul", "Disable, Allow, Prefer, Require, VerifyCA, VerifyFull")]
    [InlineData("POSTGRES", "5", "VerifyFull")]
    [InlineData("POSTGRES", "Require,VerifyFull", "VerifyFull")]
    [InlineData("MYSQL", "Requird", "VerifyFull")]
    [InlineData("MYSQL", "1", "VerifyFull")]
    public void UnknownSslMode_Throws_ListingTheValidValues(string provider, string value, string listed)
    {
        var error = Assert.Throws<ExecutionException>(() => Build(provider, value));
        Assert.Contains("SSL_MODE", error.Message);
        Assert.Contains($"'{value}'", error.Message);
        Assert.Contains(listed, error.Message);
    }

    [Theory]
    [InlineData("POSTGRES", "VerifyFull", "VerifyFull")]
    [InlineData("POSTGRES", "verify-full", "VerifyFull")]
    [InlineData("POSTGRES", "VERIFY_FULL", "VerifyFull")]
    [InlineData("POSTGRES", "require", "Require")]
    [InlineData("MYSQL", "Required", "Required")]
    [InlineData("MYSQL", "verify_ca", "VerifyCA")]
    public void KnownSslMode_IsApplied(string provider, string value, string expected)
    {
        Assert.Contains($"SSL Mode={expected}", Build(provider, value), System.StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("POSTGRES")]
    [InlineData("MYSQL")]
    public void AbsentSslMode_KeepsTheDriverDefault(string provider)
    {
        Assert.DoesNotContain("SSL Mode", Build(provider, null), System.StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<List<LintResult>> Lint(string sql)
    {
        var linter = new Linter();
        linter.AddRule(new ConnectionTransportSecurityRule());
        var script = new Parser(new Lexer(sql).Tokenize()).Parse();
        return (await linter.AnalyzeAsync(script, new DefaultLintContext())).ToList();
    }

    [Theory]
    [InlineData("POSTGRES", "Disable")]
    [InlineData("POSTGRES", "Allow")]
    [InlineData("POSTGRES", "Prefer")]
    [InlineData("MYSQL", "None")]
    [InlineData("MYSQL", "Disabled")]
    [InlineData("MYSQL", "Preferred")]
    public async Task Linter_NotesSslModesThatDoNotVerifyTheServer(string provider, string value)
    {
        var results = await Lint($"CREATE CONNECTION db AS {provider}(SERVER='h', SSL_MODE='{value}');");
        var result = Assert.Single(results);
        Assert.Equal(LintSeverity.Info, result.Severity);
        Assert.Contains("SSL_MODE", result.Message);
    }

    [Theory]
    [InlineData("POSTGRES", "VerifyFull")]
    [InlineData("POSTGRES", "Require")]
    [InlineData("MYSQL", "VerifyCA")]
    public async Task Linter_IsQuietForModesThatRequireTls(string provider, string value)
    {
        Assert.Empty(await Lint($"CREATE CONNECTION db AS {provider}(SERVER='h', SSL_MODE='{value}');"));
    }

    [Fact]
    public async Task Linter_ReportsAnUnknownSslModeAsAnError()
    {
        var result = Assert.Single(await Lint("CREATE CONNECTION db AS POSTGRES(SERVER='h', SSL_MODE='VerifyFul');"));
        Assert.Equal(LintSeverity.Error, result.Severity);
    }
}
