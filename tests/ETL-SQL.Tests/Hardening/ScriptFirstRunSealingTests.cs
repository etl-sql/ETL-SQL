using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ETL_SQL.Tests.Hardening;

/// <summary>
/// File-backed scripts are sealed on first run via SecurityService.SecureScriptForRun whenever
/// ALLOW_PLAINTEXT_SECRETS is OFF, so plaintext credentials and literal USE PASSWORD values
/// never stay on disk after execution.
/// </summary>
public sealed class ScriptFirstRunSealingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-sealrun-" + Guid.NewGuid().ToString("N"));

    public ScriptFirstRunSealingTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class StubPromptProvider(string password) : IPasswordPromptProvider
    {
        public int CallCount { get; private set; }
        public string ReadPassword(string prompt)
        {
            CallCount++;
            return password;
        }
    }

    [Fact]
    public async Task FirstRun_WithLiteralUsePassword_SealsScriptOnDiskAndRuns()
    {
        var file = Path.Combine(_dir, "job.etlsql");
        var raw = """
            USE PASSWORD = 'master-123';
            CREATE CONNECTION pg AS POSTGRES('Host=localhost;Database=app;Username=etl;Password=db-secret');
            SELECT 1 AS ok;
            """;
        await File.WriteAllTextAsync(file, raw);

        var sp = DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = sp.GetRequiredService<Evaluator>();
        evaluator.CurrentScriptPath = file;

        var script = new Parser(new Lexer(raw).Tokenize(), raw).Parse();
        await evaluator.Evaluate(script);

        var onDisk = await File.ReadAllTextAsync(file);
        Assert.DoesNotContain("master-123", onDisk, StringComparison.Ordinal);
        Assert.DoesNotContain("db-secret", onDisk, StringComparison.Ordinal);
        Assert.Contains("USE PASSWORD PROMPT;", onDisk, StringComparison.Ordinal);
        Assert.Contains("ENC:", onDisk, StringComparison.Ordinal);

        // Second run: sealed file uses USE PASSWORD PROMPT with MasterPassword supplied.
        var evaluator2 = sp.GetRequiredService<Evaluator>();
        evaluator2.CurrentScriptPath = file;
        evaluator2.MasterPassword = "master-123";
        var script2 = new Parser(new Lexer(onDisk).Tokenize(), onDisk).Parse();
        await evaluator2.Evaluate(script2);

        Assert.Equal(onDisk, await File.ReadAllTextAsync(file));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstRun_Sealing_KeepsTheFilesByteOrderMarkAndPaths(bool withBom)
    {
        var file = Path.Combine(_dir, withBom ? "bom.etlsql" : "nobom.etlsql");
        var raw = """
            USE PASSWORD = 'master-123';
            CREATE CONNECTION drop_zone AS DIRECTORY('samples/output/pickup/');
            SELECT 1 AS ok;
            """;
        await File.WriteAllTextAsync(file, raw, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: withBom));

        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.CurrentScriptPath = file;
        Assert.True(await evaluator.SealCurrentScriptIfNeededAsync(default));

        var bytes = await File.ReadAllBytesAsync(file);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        Assert.Equal(withBom, hasBom);
        var onDisk = await File.ReadAllTextAsync(file);
        Assert.Contains("USE PASSWORD PROMPT;", onDisk, StringComparison.Ordinal);
        // A directory path is not a credential: sealing leaves it readable.
        Assert.Contains("DIRECTORY('samples/output/pickup/')", onDisk, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FirstRun_WithAllowPlaintextSecretsOn_PreservesUsePassword_WhileEncryptingConnections()
    {
        var file = Path.Combine(_dir, "dev.etlsql");
        var raw = """
            USE PASSWORD = 'dev-only-password';
            CREATE CONNECTION pg AS POSTGRES('Host=localhost;Password=dev-db-pass');
            """;
        await File.WriteAllTextAsync(file, raw);

        var sp = DependencyInjectionSetup.BuildServiceProvider(new()
        {
            ["Engine:AllowPlaintextSecrets"] = "true"
        });
        var evaluator = sp.GetRequiredService<Evaluator>();
        evaluator.CurrentScriptPath = file;

        var script = new Parser(new Lexer(raw).Tokenize(), raw).Parse();
        await evaluator.Evaluate(script);

        var onDisk = await File.ReadAllTextAsync(file);
        Assert.Contains("USE PASSWORD = 'dev-only-password';", onDisk, StringComparison.Ordinal);
        Assert.Contains("ENC:", onDisk, StringComparison.Ordinal);
        Assert.DoesNotContain("dev-db-pass", onDisk, StringComparison.Ordinal);

        // With no unencrypted connection credentials, script-level SET ALLOW_PLAINTEXT_SECRETS = ON leaves disk untouched.
        var scriptOptInFile = Path.Combine(_dir, "dev-stmt.etlsql");
        var scriptOptIn = """
            SET ALLOW_PLAINTEXT_SECRETS = ON;
            USE PASSWORD = 'dev-only-password';
            """;
        await File.WriteAllTextAsync(scriptOptInFile, scriptOptIn);
        var eval2 = sp.GetRequiredService<Evaluator>();
        eval2.CurrentScriptPath = scriptOptInFile;
        await eval2.SealCurrentScriptIfNeededAsync(default);
        Assert.Equal(scriptOptIn, await File.ReadAllTextAsync(scriptOptInFile));
    }

    [Fact]
    public async Task FirstRun_WithWhatIf_DoesNotRewriteScriptOnDisk()
    {
        var file = Path.Combine(_dir, "whatif.etlsql");
        var raw = """
            USE PASSWORD = 'master-123';
            SELECT 1 AS n;
            """;
        await File.WriteAllTextAsync(file, raw);

        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.CurrentScriptPath = file;
        evaluator.IsWhatIf = true;

        var script = new Parser(new Lexer(raw).Tokenize(), raw).Parse();
        await evaluator.Evaluate(script);

        Assert.Equal(raw, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task FirstRun_WithoutLiteralUsePassword_PromptsAndSealsOnce()
    {
        var file = Path.Combine(_dir, "prompted.etlsql");
        var raw = """
            CREATE CONNECTION pg AS POSTGRES('Host=localhost;Password=secret-db');
            SELECT 1 AS n;
            """;
        await File.WriteAllTextAsync(file, raw);

        var prompt = new StubPromptProvider("prompted-pass");
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<ETL_SQL.Common.ILogger>(ETL_SQL.Common.NullLogger.Instance);
        services.AddLogging();
        services.AddEtlSqlEngine(config);
        services.AddSingleton<IPasswordPromptProvider>(prompt);
        await using var sp = services.BuildServiceProvider();

        var evaluator = sp.GetRequiredService<Evaluator>();
        evaluator.CurrentScriptPath = file;
        var script = new Parser(new Lexer(raw).Tokenize(), raw).Parse();
        await evaluator.Evaluate(script);

        Assert.Equal(1, prompt.CallCount);
        var sealedDisk = await File.ReadAllTextAsync(file);
        Assert.Contains("ENC:", sealedDisk, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-db", sealedDisk, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EngineRunner_CliSealing_RewritesScriptBeforeExecution()
    {
        var file = Path.Combine(_dir, "cli_job.etlsql");
        var raw = """
            USE PASSWORD = 'cli-pass';
            SELECT 42 AS answer;
            """;
        await File.WriteAllTextAsync(file, raw);

        var previous = Program.ServiceProvider;
        Program.ServiceProvider = DependencyInjectionSetup.BuildServiceProvider();
        try
        {
            var ctx = new CliContext
            {
                Command = "run",
                ScriptFile = new FileInfo(file),
                Password = null
            };
            var exit = await EngineRunner.Run(ctx);
            Assert.Equal(0, exit);

            var onDisk = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain("cli-pass", onDisk, StringComparison.Ordinal);
            Assert.Contains("USE PASSWORD PROMPT;", onDisk, StringComparison.Ordinal);
        }
        finally
        {
            Program.ServiceProvider = previous;
        }
    }

    [Fact]
    public async Task FirstRun_NoSaveSensitive_OverridesAllowPlaintextSecrets_AndEncrypts()
    {
        var file = Path.Combine(_dir, "nosave.etlsql");
        var raw = """
            SET ALLOW_PLAINTEXT_SECRETS = ON;
            SET NO_SAVE_SENSITIVE = ON;
            USE PASSWORD = 'dev-secret';
            DECLARE @token SENSITIVE = 'secret-tok';
            CREATE CONNECTION pg AS POSTGRES('Host=localhost;Password=db-pass');
            """;
        await File.WriteAllTextAsync(file, raw);

        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.CurrentScriptPath = file;

        Assert.True(await evaluator.SealCurrentScriptIfNeededAsync(default));

        var onDisk = await File.ReadAllTextAsync(file);
        Assert.Contains("USE PASSWORD PROMPT;", onDisk, StringComparison.Ordinal);
        Assert.Contains("DECLARE @token SENSITIVE = 'ENC:", onDisk, StringComparison.Ordinal);
        Assert.Contains("POSTGRES('ENC:", onDisk, StringComparison.Ordinal);
        foreach (var plaintext in new[] { "dev-secret", "secret-tok", "db-pass", "<secret>" })
            Assert.DoesNotContain(plaintext, onDisk, StringComparison.Ordinal);
    }

    public static TheoryData<string, string?> NoSaveSettings => new()
    {
        { "SET NO_SAVE_SENSITIVE = ON;", null },
        { "SET NO_SAVE_CONNECTION = ON;", null },
        { "", "Engine:NoSaveSensitive" },
        { "", "Engine:NoSaveConnection" },
    };

    private const string NoSaveBody = """

        DECLARE @token SENSITIVE = 'secret-tok';
        CREATE CONNECTION m AS MOCKDB(HOST='db.example.invalid', DATABASE='sales', PASSWORD='db-pass');
        PRINT 'ran';
        """;

    /// <summary>#755: a run wrote placeholders into the script, so the next run could not connect.</summary>
    [Theory]
    [MemberData(nameof(NoSaveSettings))]
    public async Task ARunWithoutAPassword_LeavesTheScriptAsItIs(string statement, string? hostSetting)
    {
        var file = Path.Combine(_dir, "job.etlsql");
        var raw = statement + NoSaveBody;
        await File.WriteAllTextAsync(file, raw);
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(hostSetting is null ? null : new() { [hostSetting] = "true" });

        for (var run = 0; run < 2; run++)
        {
            var evaluator = services.GetRequiredService<Evaluator>();
            evaluator.AllowInteractivePasswordPrompt = false;
            evaluator.CurrentScriptPath = file;
            await evaluator.Evaluate(new Parser(new Lexer(raw).Tokenize(), raw).Parse());

            Assert.Contains(evaluator.Messages, m => m.Message.Contains("ran", StringComparison.Ordinal));
            Assert.Contains(evaluator.Messages, m => m.Message.Contains("'job.etlsql' still contains plaintext credentials", StringComparison.Ordinal));
            Assert.DoesNotContain(evaluator.Messages, m => m.Message.Contains("db-pass", StringComparison.Ordinal) || m.Message.Contains("secret-tok", StringComparison.Ordinal));
            Assert.Equal(raw, await File.ReadAllTextAsync(file));
        }
    }

    /// <summary>A save replaces these values too, and a run encrypts none of them, even with a password.</summary>
    [Theory]
    [InlineData("CREATE CONNECTION m AS MOCKDB(ENCRYPT=OFF, PASSWORD='db-pass');", true)]
    [InlineData("CREATE CONNECTION m AS MOCKDB('Host=db;Password=db-pass', ENCRYPT=OFF);", true)]
    [InlineData("IF 1 = 0 COMPRESS FILE 'a.csv' TO 'a.zip' WITH (PASSWORD='db-pass');", true)]
    [InlineData("CREATE CONNECTION m AS MOCKDB(PASSWORD='SECRET:synthetic/db');", false)]
    [InlineData("CREATE CONNECTION m AS MOCKDB(PASSWORD='<secret>');", false)]
    [InlineData("CREATE CONNECTION m AS MOCKDB(PASSWORD='${pw}');", false)]
    [InlineData("-- PASSWORD='db-pass'", false)]
    public async Task ARun_WarnsAboutPlaintextThatItDoesNotEncrypt(string statement, bool warns)
    {
        foreach (var password in new[] { null, "master-123" })
        {
            var file = Path.Combine(_dir, "job.etlsql");
            var raw = "SET NO_SAVE_SENSITIVE = ON;\n" + statement + "\nPRINT 'ran';";
            await File.WriteAllTextAsync(file, raw);
            await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            var evaluator = services.GetRequiredService<Evaluator>();
            evaluator.AllowInteractivePasswordPrompt = false;
            evaluator.MasterPassword = password;
            evaluator.CurrentScriptPath = file;

            await evaluator.SealCurrentScriptIfNeededAsync(default);
            await evaluator.SealCurrentScriptIfNeededAsync(default);

            Assert.Equal(raw, await File.ReadAllTextAsync(file));
            Assert.Equal(warns ? 1 : 0, evaluator.Messages.Count(m => m.Message.Contains("still contains plaintext credentials", StringComparison.Ordinal)));
        }
    }

    /// <summary>What is sealed must be the value that the engine reads, and the script must stay valid.</summary>
    [Theory]
    [InlineData("synthetic)paren")]
    [InlineData("synthetic(paren")]
    [InlineData("synthetic'quote")]
    [InlineData("'synthetic'")]
    [InlineData("synthetic');'")]
    [InlineData("synthetic\"double")]
    [InlineData("synthetic--dash/*star")]
    public void Sealing_KeepsPasswordsWithSpecialCharacters(string password)
    {
        var literal = password.Replace("'", "''", StringComparison.Ordinal);
        var security = new SecurityService(NullLogger.Instance);

        foreach (var (statement, expected) in new[]
        {
            ($"CREATE CONNECTION c AS MSSQL(HOST='db', PASSWORD='{literal}', DATABASE='Sales');", password),
            ($"CREATE CONNECTION c AS MSSQL('Server=db;Password={literal}', DATABASE='Sales');", "Server=db;Password=" + password),
        })
        {
            var script = $"USE PASSWORD = '{literal}';\n{statement}\nSELECT 1;";

            foreach (var text in new[] { security.SecureScriptForSave(script, "script-password"), SecurityService.EncryptForPublishing(script, "script-password") })
            {
                Assert.DoesNotContain("synthetic", text, StringComparison.Ordinal);
                var connection = Assert.Single(new Parser(new Lexer(text).Tokenize(), text).Parse().Statements.OfType<CreateConnectionStatement>());
                var values = connection.Options!.Values.Append(connection.TargetExpression).OfType<LiteralExpression>().Select(l => l.Value as string);
                Assert.Equal(expected, CryptoUtils.Decrypt(Assert.Single(values, CryptoUtils.IsEncrypted)!, "script-password"));
                Assert.EndsWith("SELECT 1;", text, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>Whatever the lexer accepts before a password must not hide it.</summary>
    [Fact]
    public void Sealing_FindsAPasswordAfterAnyOtherOptions()
    {
        var random = new Random(771);
        string[] atoms = ["1", "'a'", "'it''s'", "'a)b'", "'(;'", "'--'", "[x (y]", "\"q)\"", "@v", "'/*'"];
        string[] gaps = ["", " ", " /* it's ) */ ", " -- don't ( ;\n ", "\n"];
        string Gap() => gaps[random.Next(gaps.Length)];
        string Value(int depth) => random.Next(3) switch
        {
            0 when depth < 5 => $"F({Gap()}{Value(depth + 1)},{Gap()}{Value(depth + 1)}{Gap()})",
            1 when depth < 5 => $"({Gap()}{Value(depth + 1)}{Gap()})",
            _ => atoms[random.Next(atoms.Length)],
        };
        var security = new SecurityService(NullLogger.Instance);

        for (var i = 0; i < 3000; i++)
        {
            var before = string.Concat(Enumerable.Range(0, random.Next(4)).Select(n => $"O{n}{Gap()}={Gap()}{Value(0)}{Gap()},{Gap()}"));
            string Script(string password) => $"CREATE CONNECTION c AS MSSQL({Gap()}{before}PASSWORD='{password}');\nSELECT 1;";

            var plain = Script("synthetic");
            Assert.Equal(TokenType.EOF, new Lexer(plain).Tokenize()[^1].Type);
            Assert.True(security.RequiresSavePassword(plain), plain);
            var sealedScript = Script("ENC:c3ludGhldGlj");
            Assert.False(security.RequiresSavePassword(sealedScript), sealedScript);
        }
    }

    /// <summary>An editor checks a script on every save, also one that is large and not finished.</summary>
    [Theory]
    [InlineData("(")]
    [InlineData("a''")]
    [InlineData("'x', ")]
    [InlineData("(A='x'), ")]
    [InlineData("-- it's\n")]
    public async Task Sealing_AnUnfinishedStatement_DoesNotHang(string repeated)
    {
        var script = "CREATE CONNECTION c AS MSSQL(HOST='db', " + string.Concat(Enumerable.Repeat(repeated, 5000));

        await Task.Run(() => new SecurityService(NullLogger.Instance).SecureScriptForSave(script, "script-password"))
            .WaitAsync(TimeSpan.FromSeconds(30));
    }

    private const string ConnectionDetails = "server names or other connection details";

    /// <summary>Someone can try to decrypt a value, and a server name helps an attacker too.</summary>
    [Theory]
    [InlineData("NO_SAVE_CONNECTION", "CREATE CONNECTION m AS MOCKDB(HOST='db.example.invalid', PASSWORD='SECRET:synthetic/db');", ConnectionDetails)]
    [InlineData("NO_SAVE_CONNECTION", "CREATE CONNECTION m AS MOCKDB('Host=db.example.invalid');", ConnectionDetails)]
    [InlineData("NO_SAVE_CONNECTION", "CREATE CONNECTION m AS MOCKDB(HOST='db.example.invalid', PASSWORD='ENC:c3ludGhldGlj');", "encrypted credentials and " + ConnectionDetails)]
    [InlineData("NO_SAVE_CONNECTION", "CREATE CONNECTION m AS MOCKDB(HOST='db.example.invalid', ENCRYPT=OFF, PASSWORD='db-pass');", "plaintext credentials and " + ConnectionDetails)]
    [InlineData("NO_SAVE_SENSITIVE", "CREATE CONNECTION m AS MOCKDB(HOST='db.example.invalid', PASSWORD='ENC:c3ludGhldGlj');", "encrypted credentials")]
    [InlineData("NO_SAVE_SENSITIVE", "DECLARE @k ENCRYPTED = 'ENC:c3ludGhldGlj';", "encrypted credentials")]
    [InlineData("NO_SAVE_SENSITIVE", "CREATE CONNECTION m AS MOCKDB(HOST='db.example.invalid');", null)]
    [InlineData("NO_SAVE_CONNECTION", "CREATE CONNECTION m AS MSSQL('SHARED:sales', LINEAGE_NAME='Sales');", null)]
    [InlineData("NO_SAVE_CONNECTION", "CREATE CONNECTION m AS MOCKDB('<connection>', HOST='<placeholder>', PASSWORD='<secret>', DATABASE='${db}');", null)]
    [InlineData("SHOW_PASSWORD", "CREATE CONNECTION m AS MOCKDB(HOST='db.example.invalid', PASSWORD='ENC:c3ludGhldGlj');", null)]
    public async Task ARun_NamesWhatASaveWouldReplace(string setting, string statement, string? expected)
    {
        var file = Path.Combine(_dir, "job.etlsql");
        await File.WriteAllTextAsync(file, $"SET {setting} = ON;\n{statement}");
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.MasterPassword = "master-123";
        evaluator.CurrentScriptPath = file;

        await evaluator.SealCurrentScriptIfNeededAsync(default);

        var warnings = evaluator.Messages.Where(m => m.Message.Contains("still contains", StringComparison.Ordinal)).Select(m => m.Message).ToList();
        if (expected is null) Assert.Empty(warnings);
        else Assert.StartsWith($"Warning: 'job.etlsql' still contains {expected}. ", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.DoesNotContain(warnings, w => w.Contains("db.example", StringComparison.Ordinal) || w.Contains("ENC:", StringComparison.Ordinal));
    }

    /// <summary>A job runs a temporary copy that the Orchestrator deletes. A script file that the job points to stays where it is.</summary>
    [Fact]
    public async Task AnOrchestratorJob_WarnsAboutAScriptFileButNotAboutItsOwnCopy()
    {
        var child = Path.Combine(_dir, "shared-folder.etlsql");
        await File.WriteAllTextAsync(child, "SET NO_SAVE_CONNECTION = ON;" + NoSaveBody);
        var copy = Path.Combine(_dir, "job.etlsql");
        var raw = $"SET NO_SAVE_CONNECTION = ON;\nCREATE CONNECTION own AS MOCKDB(HOST='db.example.invalid');\nRUN SCRIPT '{child}';";
        await File.WriteAllTextAsync(copy, raw);
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.IsOrchestratorWorker = true;
        evaluator.AllowInteractivePasswordPrompt = false;
        evaluator.CurrentScriptPath = copy;

        await evaluator.SealCurrentScriptIfNeededAsync(default);
        await evaluator.Evaluate(new Parser(new Lexer(raw).Tokenize(), raw).Parse());

        Assert.Contains("'shared-folder.etlsql'", Assert.Single(evaluator.Messages, m => m.Message.Contains("still contains", StringComparison.Ordinal)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(NoSaveSettings))]
    public async Task ARunWithAPassword_EncryptsInsteadOfWritingPlaceholders(string statement, string? hostSetting)
    {
        var file = Path.Combine(_dir, "job.etlsql");
        await File.WriteAllTextAsync(file, statement + NoSaveBody);
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(hostSetting is null ? null : new() { [hostSetting] = "true" });

        string? afterTheFirstRun = null;
        for (var run = 0; run < 2; run++)
        {
            var text = await File.ReadAllTextAsync(file);
            var evaluator = services.GetRequiredService<Evaluator>();
            evaluator.MasterPassword = "master-123";
            evaluator.CurrentScriptPath = file;
            await evaluator.Evaluate(new Parser(new Lexer(text).Tokenize(), text).Parse());

            Assert.Contains(evaluator.Messages, m => m.Message.Contains("ran", StringComparison.Ordinal));
            Assert.DoesNotContain(evaluator.Messages, m => m.Message.Contains("still contains plaintext", StringComparison.Ordinal));
            var onDisk = await File.ReadAllTextAsync(file);
            Assert.Contains("HOST='db.example.invalid', DATABASE='sales', PASSWORD='ENC:", onDisk, StringComparison.Ordinal);
            Assert.Contains("DECLARE @token SENSITIVE = 'ENC:", onDisk, StringComparison.Ordinal);
            Assert.Equal(afterTheFirstRun ??= onDisk, onDisk);
        }
    }
}
