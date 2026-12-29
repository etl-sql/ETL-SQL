using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// PV05 tests: comments and string literals are never sealed, rewritten, or scrubbed by save or
/// first-run transforms; the linter warns on credential-shaped plaintext in comments instead.
/// Synthetic values only.
/// </summary>
public sealed class CommentSealingAndLintTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-pv05-" + Guid.NewGuid().ToString("N"));

    public CommentSealingAndLintTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void SecureScriptForSave_LeavesCommentedConnectionsAndUsePasswordUntouched()
    {
        var service = new SecurityService(NullLogger.Instance);
        var sql = """
            -- USE PASSWORD = 'synthetic-line-pass';
            /* USE PASSWORD = 'synthetic-block-pass';
               CREATE CONNECTION old_db AS POSTGRES('Host=db;Password=synthetic-block-db');
               CREATE CONNECTION src_db AS POSTGRES(HOST='...', DATABASE='...', USER='...', PASSWORD='...');
            */
            -- CREATE CONNECTION old_api AS REST(API_KEY='synthetic-line-key');
            SELECT 1 AS ok;
            """;

        Assert.False(service.RequiresSavePassword(sql));
        Assert.False(service.NeedsEncryption(sql));
        Assert.Null(service.ExtractLiteralUsePassword(sql));
        Assert.Equal(sql, service.SanitizeUsePasswordForSave(sql));
        Assert.Equal(sql, service.SecureScriptForSave(sql, "synthetic-seal-pass"));
    }

    [Fact]
    public void SecureScriptForSave_ConnectionEncryptionOn_IgnoresCommentedConnections()
    {
        var service = new SecurityService(NullLogger.Instance);
        var sql = """
            SET CONNECTION_ENCRYPTION ON;
            /* CREATE CONNECTION commented_db AS POSTGRES(HOST='db', PASSWORD='synthetic-ignored'); */
            SELECT 1 AS ok;
            """;

        Assert.False(service.RequiresSavePassword(sql));
        Assert.Equal(sql, service.SecureScriptForSave(sql, "synthetic-seal-pass"));
    }

    [Fact]
    public void SecureScriptForSave_NoSaveSensitive_PreservesCommentsAndDynamicSqlQuoting()
    {
        var service = new SecurityService(NullLogger.Instance);
        var sql = """
            SET NO_SAVE_SENSITIVE ON;
            -- API_KEY = 'synthetic-comment-key'
            /* Password=synthetic-comment-cs; CLIENT_SECRET = 'synthetic-comment-cs2' */
            DECLARE @dyn VARCHAR(300) = 'CREATE CONNECTION c AS REST(API_KEY = ''synthetic-dyn-key'', PASSWORD = ''synthetic-dyn-pw'')';
            CREATE CONNECTION live_api AS REST(API_KEY = 'synthetic-live-key', CLIENT_SECRET = 'synthetic-live-cs');
            DECLARE @tok ENCRYPTED = 'synthetic-live-tok';
            """;

        var secured = service.SecureScriptForSave(sql, "");

        // Comments remain untouched.
        Assert.Contains("-- API_KEY = 'synthetic-comment-key'", secured, StringComparison.Ordinal);
        Assert.Contains("Password=synthetic-comment-cs; CLIENT_SECRET = 'synthetic-comment-cs2'", secured, StringComparison.Ordinal);

        // Dynamic SQL string literal stays intact and keeps valid doubled quotes.
        Assert.Contains("'CREATE CONNECTION c AS REST(API_KEY = ''synthetic-dyn-key'', PASSWORD = ''synthetic-dyn-pw'')'", secured, StringComparison.Ordinal);

        // Active credentials are scrubbed.
        Assert.Contains("API_KEY = '<secret>'", secured, StringComparison.Ordinal);
        Assert.Contains("CLIENT_SECRET = '<secret>'", secured, StringComparison.Ordinal);
        Assert.Contains("DECLARE @tok ENCRYPTED = '<secret>'", secured, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-live-key", secured, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-live-cs", secured, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-live-tok", secured, StringComparison.Ordinal);

        // Resulting script still parses cleanly with zero diagnostics.
        var parsed = new Parser(new Lexer(secured).Tokenize(), secured).Parse();
        Assert.Empty(parsed.Diagnostics);
    }

    [Fact]
    public void SecureScriptForSave_NoSaveConnection_LeavesCommentedConnectionsUntouched()
    {
        var service = new SecurityService(NullLogger.Instance);
        var sql = """
            SET NO_SAVE_CONNECTION ON;
            -- CREATE CONNECTION old_db AS POSTGRES(HOST='db', PASSWORD='synthetic-comment-pw');
            CREATE CONNECTION live_db AS POSTGRES(HOST='live', PASSWORD='synthetic-live-pw');
            """;

        var secured = service.SecureScriptForSave(sql, "");

        Assert.Contains("-- CREATE CONNECTION old_db AS POSTGRES(HOST='db', PASSWORD='synthetic-comment-pw');", secured, StringComparison.Ordinal);
        Assert.Contains("HOST='<placeholder>'", secured, StringComparison.Ordinal);
        Assert.Contains("PASSWORD='<placeholder>'", secured, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-live-pw", secured, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FirstRun_SpecCompilerCommentPlaceholder_RunsUnattendedWithoutModifyingFile()
    {
        var file = Path.Combine(_dir, "spec_header.etlsql");
        var sql = """
            /*
            CREATE CONNECTION src_db AS POSTGRES(HOST='...', DATABASE='...', USER='...', PASSWORD='...');
            */
            PRINT 'spec-ok';
            """;
        await File.WriteAllTextAsync(file, sql);

        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<ETL_SQL.Common.ILogger>(NullLogger.Instance);
        services.AddLogging();
        services.AddEtlSqlEngine(config);
        services.AddSingleton<IPasswordPromptProvider>(NonInteractivePasswordPromptProvider.Instance);
        await using var sp = services.BuildServiceProvider();

        var eval = sp.GetRequiredService<Evaluator>();
        eval.CurrentScriptPath = file;
        await eval.Evaluate(TestHelpers.Parse(sql));

        Assert.Contains(eval.Messages, m => m.Message.Contains("spec-ok", StringComparison.Ordinal));
        Assert.Equal(sql, await File.ReadAllTextAsync(file));
    }

    [Theory]
    [InlineData("-- CREATE CONNECTION c AS MSSQL(PASSWORD='synthetic-warn-01');\nSELECT 1;", "synthetic-warn-01", 1)]
    [InlineData("/* USE PASSWORD = 'synthetic-warn-02'; */\nSELECT 1;", "synthetic-warn-02", 1)]
    [InlineData("-- DECLARE @tok ENCRYPTED = 'synthetic-warn-03';\nSELECT 1;", "synthetic-warn-03", 1)]
    [InlineData("-- postgres://etl:synthetic-warn-04@db:5432/app\nSELECT 1;", "synthetic-warn-04", 1)]
    [InlineData("-- API_KEY = 'synthetic-warn-05'\nSELECT 1;", "synthetic-warn-05", 1)]
    [InlineData("SELECT 1;\n/*\n  Server=db;Password=synthetic-warn-06;\n*/", "synthetic-warn-06", 3)]
    public async Task CommentCredentialRule_WarnsOnCredentialShapedTextInCommentsWithoutEchoingValue(
        string sql, string syntheticSecret, int expectedLine)
    {
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        var linter = LinterFactory.CreateWithAllRules();
        var results = await linter.AnalyzeAsync(script, new DefaultLintContext());

        var warnings = results.Where(r => r.RuleName == "CommentCredential").ToList();
        Assert.NotEmpty(warnings);
        Assert.All(warnings, w =>
        {
            Assert.Equal(LintSeverity.Warning, w.Severity);
            Assert.Equal(CommentCredentialRule.DiagnosticCode, w.Code);
            Assert.DoesNotContain(syntheticSecret, w.Message, StringComparison.Ordinal);
        });
        Assert.Contains(warnings, w => w.LineNumber == expectedLine);
    }

    [Theory]
    [InlineData("/* CREATE CONNECTION src_db AS POSTGRES(HOST='...', DATABASE='...', USER='...', PASSWORD='...'); */\nSELECT 1;")]
    [InlineData("-- CREATE CONNECTION c AS MSSQL(PASSWORD='ENC:AQIDBAUGBwg=');\nSELECT 1;")]
    [InlineData("-- CREATE CONNECTION c AS MSSQL(PASSWORD='SECRET:vault/db');\nSELECT 1;")]
    [InlineData("-- CREATE CONNECTION c AS MSSQL(PASSWORD='SHARED:db');\nSELECT 1;")]
    [InlineData("-- CREATE CONNECTION c AS MSSQL(PASSWORD='${@pw}');\nSELECT 1;")]
    [InlineData("-- CREATE CONNECTION c AS MSSQL(PASSWORD='<secret>');\nSELECT 1;")]
    [InlineData("-- PASSWORD = '***'\nSELECT 1;")]
    [InlineData("DECLARE @s VARCHAR(100) = '-- PASSWORD = ''synthetic-in-string''';\nSELECT @s;")]
    public async Task CommentCredentialRule_DoesNotWarnOnSafePlaceholdersReferencesOrStringLiterals(string sql)
    {
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        var rule = new CommentCredentialRule();
        var warnings = (await rule.AnalyzeAsync(script, new DefaultLintContext())).ToList();

        Assert.Empty(warnings);
    }

    [Fact]
    public async Task CommentCredentialRule_ProducesZeroWarningsOnAllSpecFixtureFiles()
    {
        var specsDir = Path.Combine(ConnectionCredentialSaveCaseTests.FindRepoRoot(), "testdata", "Specs");
        var specFiles = Directory.GetFiles(specsDir, "*.etlsql", SearchOption.AllDirectories);
        Assert.NotEmpty(specFiles);

        var rule = new CommentCredentialRule();
        foreach (var file in specFiles)
        {
            var sql = await File.ReadAllTextAsync(file);
            var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
            var warnings = (await rule.AnalyzeAsync(script, new DefaultLintContext())).ToList();
            Assert.True(warnings.Count == 0, $"Unexpected CommentCredential warning in {Path.GetFileName(file)}: {string.Join("; ", warnings.Select(w => w.Message))}");
        }
    }
}
