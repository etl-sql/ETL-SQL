using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Formatting;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator;
using ETL_SQL.Services;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// The PV01 corrections from the independent review (Gemini, 2026-12-03): diagnostics, the
/// VS Code save rule, RUN SCRIPT OUTPUT, comments, unattended first-run sealing, the linter,
/// the ENC: prefix and protection metadata. Every value is synthetic.
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class ProtectedVariableReviewCorrectionTests : IDisposable
{
    private const string Password = "synthetic-script-password";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-pv01-" + Guid.NewGuid().ToString("N"));

    public ProtectedVariableReviewCorrectionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException ex) { Console.Error.WriteLine($"Temp cleanup skipped for {_dir}: {ex.Message}"); }
    }

    private static Evaluator NewEval() =>
        DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

    /// <summary>An engine whose logger and password prompt the test controls.</summary>
    private static ServiceProvider Services(ILogger? logger = null, IPasswordPromptProvider? prompt = null,
        Dictionary<string, string?>? settings = null)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings ?? new()).Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<ILogger>(logger ?? NullLogger.Instance);
        services.AddLogging();
        services.AddEtlSqlEngine(config);
        if (prompt != null) services.AddSingleton(prompt);
        return services.BuildServiceProvider();
    }

    private sealed class StubPrompt(string answer) : IPasswordPromptProvider
    {
        public int Calls { get; private set; }
        public string ReadPassword(string prompt) { Calls++; return answer; }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = new();
        public void Log(LogLevel level, string message, Exception? ex = null) { lock (Messages) Messages.Add(message); }
        public string? SessionId { get; set; }
        public bool IsDebugEnabled => true;
        public bool IsVerboseEnabled => true;
        public bool IsVerbose { get; set; }
        public bool SuppressConsole { get; set; }
        public bool IsJsonMode { get; set; }
        public event Action<string, string?, ConsoleColor>? OnMessage { add { } remove { } }
    }

    private static string Dump(DataTable? table) => table is null ? "" : string.Join("\n",
        table.Rows.Select(row => string.Join(" | ", table.ColumnNames.Select(c => Convert.ToString(row[c])))));

    private static void AssertNoSynthetic(string text, params string[] values)
    {
        foreach (var value in values) Assert.DoesNotContain(value, text, StringComparison.Ordinal);
    }

    // ── Finding 1: diagnostics ───────────────────────────────────────────────────────────────

    /// <summary>Every protected form, a SET to a protected variable, and USE PASSWORD.</summary>
    private static readonly string ProtectedStatements = string.Join("\n",
        "DECLARE @e ENCRYPTED = 'synthetic-leak-01';",
        "DECLARE @s SECRET = 'synthetic-leak-02';",
        "DECLARE @n SENSITIVE = 'synthetic-leak-03';",
        "DECLARE @p VARCHAR(50) PASSWORD = 'synthetic-leak-04';",
        "DECLARE @r ENCRYPTED REQUIRED = 'synthetic-leak-05';",
        "DECLARE @plainName ENCRYPTED;",
        "SET @plainName = 'synthetic-leak-06';",
        "SET @e = 'synthetic-leak-07';");

    private static readonly string[] LeakValues =
        ["synthetic-leak-01", "synthetic-leak-02", "synthetic-leak-03", "synthetic-leak-04",
         "synthetic-leak-05", "synthetic-leak-06", "synthetic-leak-07", "synthetic-leak-08"];

    [Theory]
    [InlineData("DECLARE @v ENCRYPTED = 'synthetic-f1';")]
    [InlineData("DECLARE @v SECRET = 'synthetic-f1';")]
    [InlineData("DECLARE @v SENSITIVE = 'synthetic-f1';")]
    [InlineData("DECLARE @v VARCHAR(50) PASSWORD = 'synthetic-f1';")]
    [InlineData("DECLARE @v VARCHAR(50) PASSWORD REQUIRED = 'synthetic-f1';")]
    [InlineData("USE PASSWORD = 'synthetic-f1';")]
    public void DiagnosticText_MasksProtectedValues(string sql)
    {
        // Old: ToSql() wrote "DECLARE @v VARCHAR(50) = '...' PASSWORD;", which no secret pattern matched.
        var text = StatementDiagnosticFormatter.Format(TestHelpers.Parse(sql).Statements.Single());
        AssertNoSynthetic(text, "synthetic-f1");
        Assert.Contains(StatementDiagnosticFormatter.MaskedLiteral, text);
    }

    [Fact]
    public void DiagnosticText_MasksASetOnlyWhenTheTargetIsProtected()
    {
        var set = TestHelpers.Parse("SET @plainName = 'synthetic-f1b';").Statements.Single();

        AssertNoSynthetic(StatementDiagnosticFormatter.Format(set, name => name == "@plainName"), "synthetic-f1b");
        Assert.Contains("synthetic-f1b", StatementDiagnosticFormatter.Format(set, _ => false));
    }

    [Fact]
    public void DiagnosticText_KeepsStatementsTheDeveloperWroteToShowAValue()
    {
        // Explicit output is the developer's choice: no taint tracking through expressions.
        var select = TestHelpers.Parse("SELECT 'synthetic-visible' + @e AS shown;").Statements.Single();
        Assert.Contains("synthetic-visible", StatementDiagnosticFormatter.Format(select, _ => true));
    }

    [Fact]
    public async Task Profile_ShowProfileAndEngProfile_DoNotHoldProtectedValues()
    {
        var eval = NewEval();
        await eval.Evaluate(TestHelpers.Parse(
            "SET PROFILE ON;\n" + ProtectedStatements + "\nUSE PASSWORD = 'synthetic-leak-08';\nSELECT 1 AS ok;"));

        Assert.NotEmpty(eval.Telemetry.ProfileMetrics);
        // The source every surface reads: SHOW PROFILE, eng.profile, --json/--perf, REPL JSON, TUI panel and clipboard.
        AssertNoSynthetic(string.Join("\n", eval.Telemetry.ProfileMetrics.Select(m => m.Sql)), LeakValues);

        // SHOW PROFILE is retired in the parser; its handler still renders the same metrics.
        await eval.Evaluate(new Script { Statements = [new ShowProfileStatement()] });
        AssertNoSynthetic(Dump(eval.LastResult), LeakValues);

        await eval.Evaluate(TestHelpers.Parse("SELECT * FROM eng.profile;"));
        var engProfile = Dump(eval.LastResult);
        Assert.Contains("DECLARE @e ENCRYPTED", engProfile);
        AssertNoSynthetic(engProfile, LeakValues);
    }

    [Fact]
    public async Task VerboseLog_DoesNotHoldProtectedValues()
    {
        var logger = new CapturingLogger();
        await using var sp = Services(logger);
        var eval = sp.GetRequiredService<Evaluator>();
        eval.IsVerbose = true;

        await eval.Evaluate(TestHelpers.Parse(ProtectedStatements + "\nUSE PASSWORD = 'synthetic-leak-08';"));

        var log = string.Join("\n", logger.Messages);
        Assert.Contains("DECLARE @p VARCHAR(50)", log);
        AssertNoSynthetic(log, LeakValues);
    }

    [Fact]
    public async Task CliJsonAndPerfPackets_DoNotHoldProtectedValues()
    {
        var file = Path.Combine(_dir, "perf.etlsql");
        await File.WriteAllTextAsync(file, "SET PROFILE ON;\n" + ProtectedStatements + "\nSELECT 1 AS ok;");

        var previous = Program.ServiceProvider;
        var previousOut = Console.Out;
        var captured = new StringWriter();
        Program.ServiceProvider = DependencyInjectionSetup.BuildServiceProvider();
        try
        {
            Console.SetOut(captured);
            var exit = await EngineRunner.Run(new CliContext
            {
                Command = "run",
                ScriptFile = new FileInfo(file),
                Password = Password,
                IsJsonMode = true,
                IsPerfMode = true
            });
            Assert.Equal(0, exit);
        }
        finally
        {
            Console.SetOut(previousOut);
            Program.ServiceProvider = previous;
        }

        var output = captured.ToString();
        Assert.Contains("\"type\":\"performance\"", output);
        Assert.Contains("DECLARE @e ENCRYPTED", output);
        AssertNoSynthetic(output, LeakValues);
    }

    // ── Finding 2 (engine side of the shared cases) and Finding 4: comments ───────────────────

    public static IEnumerable<object[]> SaveCases()
    {
        var root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "ETL-SQL.slnx"))) root = Path.GetDirectoryName(root);
        var json = File.ReadAllText(Path.Combine(root!, "tests", "fixtures", "protected-declaration-save-cases.json"));
        foreach (var c in JsonDocument.Parse(json).RootElement.GetProperty("cases").EnumerateArray())
            yield return [c.GetProperty("name").GetString()!, c.GetProperty("text").GetString()!, c.GetProperty("requiresPassword").GetBoolean()];
    }

    [Theory]
    [MemberData(nameof(SaveCases))]
    public void SaveCases_AgreeWithTheVsCodeSavePolicy(string name, string text, bool requiresPassword)
    {
        // savePolicy.test.ts asserts the same expectation for each case.
        Assert.True(requiresPassword == new SecurityService(NullLogger.Instance).RequiresSavePassword(text), name);
    }

    [Theory]
    [InlineData("-- DECLARE @k ENCRYPTED = 'synthetic-comment';\nSELECT 1;")]
    [InlineData("/* DECLARE @k SECRET = 'synthetic-comment'; */\nSELECT 1;")]
    [InlineData("/*\n  DECLARE @k VARCHAR(20) PASSWORD = 'synthetic-comment';\n*/\nSELECT 1;")]
    public void CommentedDeclaration_IsNotPromptedForOrRewritten(string script)
    {
        var service = new SecurityService(NullLogger.Instance);

        Assert.False(service.RequiresSavePassword(script));
        Assert.Equal(script, service.SecureScriptForSave(script, Password));
    }

    [Fact]
    public void CommentedDeclaration_NextToARealOne_OnlyTheRealOneIsSealed()
    {
        var script = "-- DECLARE @k ENCRYPTED = 'synthetic-comment';\nDECLARE @k ENCRYPTED = 'synthetic-real'; -- don't print it";
        var secured = new SecurityService(NullLogger.Instance).SecureScriptForSave(script, Password);

        Assert.StartsWith("-- DECLARE @k ENCRYPTED = 'synthetic-comment';\nDECLARE @k ENCRYPTED = 'ENC:", secured);
        Assert.EndsWith("'; -- don't print it", secured);
        AssertNoSynthetic(secured, "synthetic-real");
    }

    // ── Finding 3: RUN SCRIPT OUTPUT ─────────────────────────────────────────────────────────

    private string Child(string name, string body)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, body);
        return path.Replace("\\", "/");
    }

    [Fact]
    public async Task ExplicitOutput_IntoAnUndeclaredCallerVariable_IsRejectedBeforeTheChildRuns()
    {
        // WITH evaluates @captured in the caller first, so an undeclared target never receives a
        // value; an implicit OUTPUT is the path that creates a caller variable (tested below).
        var child = Child("child-explicit.etlsql", "DECLARE @out ENCRYPTED OUTPUT = 'synthetic-out-01';\nPRINT 'child ran';");
        var eval = NewEval();
        eval.SealScriptOnFirstRun = false;

        var ex = await Assert.ThrowsAsync<ExecutionException>(() =>
            eval.Evaluate(TestHelpers.Parse($"RUN SCRIPT '{child}' WITH (@out = @captured OUTPUT);")));

        Assert.Contains("@captured", ex.Message);
        Assert.False(eval.VarContext.ContainsVariable("@captured"));
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("child ran", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImplicitOutput_CreatesAProtectedCallerVariableWithTheChildsType()
    {
        var child = Child("child-create.etlsql", "DECLARE @created ENCRYPTED OUTPUT = 'synthetic-out-01';");
        var eval = NewEval();
        eval.SealScriptOnFirstRun = false;

        await eval.Evaluate(TestHelpers.Parse($"RUN SCRIPT '{child}';\nPRINT @created;"));

        Assert.True(eval.VarContext.TryGetVariableMetadata("@created", out var meta) && meta.IsProtected);
        Assert.Equal("ENCRYPTED", meta!.DataType);
        Assert.Equal(ProtectedValue.Protect("synthetic-out-01"), eval.VarContext.GetVariable("@created"));
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("synthetic-out-01", StringComparison.Ordinal));

        await eval.Evaluate(TestHelpers.Parse("SELECT variable_name, value FROM eng.variables;"));
        AssertNoSynthetic(Dump(eval.LastResult), "synthetic-out-01");
    }

    [Fact]
    public async Task ExplicitOutput_IntoAPlainCallerVariable_UpgradesItAndKeepsItsType()
    {
        var child = Child("child-upgrade.etlsql", "DECLARE @out SECRET OUTPUT = 'synthetic-out-02';");
        var eval = NewEval();
        eval.SealScriptOnFirstRun = false;

        await eval.Evaluate(TestHelpers.Parse(
            $"DECLARE @captured VARCHAR(100) = 'before';\nRUN SCRIPT '{child}' WITH (@out = @captured OUTPUT);\nPRINT @captured;"));

        Assert.True(eval.VarContext.TryGetVariableMetadata("@captured", out var meta) && meta.IsProtected);
        Assert.Equal("VARCHAR(100)", meta!.DataType);
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("synthetic-out-02", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImplicitOutput_StaysProtected_AndPlainOutputStaysPlain()
    {
        var child = Child("child-implicit.etlsql",
            "DECLARE @token VARCHAR(40) PASSWORD OUTPUT = 'synthetic-out-03';\nDECLARE @count INT OUTPUT = 3;");
        var eval = NewEval();
        eval.SealScriptOnFirstRun = false;

        await eval.Evaluate(TestHelpers.Parse($"RUN SCRIPT '{child}';\nPRINT @token;\nPRINT @count;"));

        Assert.True(eval.VarContext.TryGetVariableMetadata("@token", out var token) && token.IsProtected);
        Assert.True(eval.VarContext.TryGetVariableMetadata("@count", out var count) && !count.IsProtected);
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("synthetic-out-03", StringComparison.Ordinal));
        Assert.Contains(eval.Messages, m => m.Message.Trim() == "3");
    }

    [Fact]
    public async Task UndeclaredChildParameter_DoesNotProtectTheCallerVariable()
    {
        // The handler marks every passed parameter sensitive inside the child; only a child's own
        // protected declaration carries protection back.
        var child = Child("child-plain.etlsql", "SET @x = @x + 1;");
        var eval = NewEval();
        eval.SealScriptOnFirstRun = false;

        await eval.Evaluate(TestHelpers.Parse($"DECLARE @n INT = 1;\nRUN SCRIPT '{child}' WITH (@x = @n OUTPUT);"));

        Assert.True(eval.VarContext.TryGetVariableMetadata("@n", out var meta) && !meta.IsProtected);
    }

    [Fact]
    public async Task NestedOutput_IsProtectedAtEveryLevel_AndClearedAtSessionEnd()
    {
        var grandchild = Child("grandchild.etlsql", "DECLARE @deep SENSITIVE OUTPUT = 'synthetic-out-04';");
        // The child receives a protected value into a plain variable, then hands it on through a
        // plain OUTPUT: protection follows the value at each explicit mapping.
        var child = Child("child-nested.etlsql",
            $"DECLARE @mid VARCHAR(100) OUTPUT;\nRUN SCRIPT '{grandchild}' WITH (@deep = @mid OUTPUT);\nPRINT @mid;");
        var eval = NewEval();
        eval.SealScriptOnFirstRun = false;

        await eval.Evaluate(TestHelpers.Parse(
            $"DECLARE @top VARCHAR(100);\nRUN SCRIPT '{child}' WITH (@mid = @top OUTPUT);\nPRINT @top;"));

        Assert.True(eval.VarContext.TryGetVariableMetadata("@top", out var meta) && meta.IsProtected);
        Assert.Equal(ProtectedValue.Protect("synthetic-out-04"), eval.VarContext.GetVariable("@top"));
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("synthetic-out-04", StringComparison.Ordinal));

        await eval.DisposeAsync();
        Assert.Null(eval.VarContext.GetVariable("@top"));
    }

    [Fact]
    public async Task ExplicitOutput_IsProtectedInACheckpoint()
    {
        var child = Child("child-checkpoint.etlsql", "DECLARE @out ENCRYPTED OUTPUT = 'synthetic-out-05';");
        var eval = NewEval();
        eval.SealScriptOnFirstRun = false;
        await eval.Evaluate(TestHelpers.Parse($"DECLARE @captured VARCHAR(100);\nRUN SCRIPT '{child}' WITH (@out = @captured OUTPUT);"));

        var root = Path.Combine(_dir, "sessions");
        using (var store = new SqliteSessionMetadataStore("s1", root, "test-entropy"))
        {
            await store.InitializeAsync();
            var scopes = Assert.IsType<ETL_SQL.Engine.Services.VariableScopeManager>(eval.VarContext);
            var (vars, meta) = scopes.GetGlobalState();
            await store.SaveVariablesAsync(vars, meta);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var raw = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(root, "s1", "metadata.db")));
        AssertNoSynthetic(raw, "synthetic-out-05");
    }

    // ── Legacy checkpoints ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task LegacyPlaintextCheckpointRow_Loads_AndIsNotSavedAgain()
    {
        var root = Path.Combine(_dir, "legacy");
        var dbPath = Path.Combine(root, "s1", "metadata.db");
        using var store = new SqliteSessionMetadataStore("s1", root, "test-entropy");
        await store.InitializeAsync();

        // Rows as a checkpoint written before PV01 left them: protected metadata, plain JSON value.
        var legacyMeta = JsonSerializer.Serialize(new VariableMetadata { IsSensitive = true, IsDeclared = true });
        await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            foreach (var (name, value) in new[] { ("@legacy", "synthetic-legacy"), ("@gone", "synthetic-stale") })
            {
                var insert = conn.CreateCommand();
                insert.CommandText = "INSERT INTO variables (name, value_json, metadata_json) VALUES ($n, $v, $m)";
                insert.Parameters.AddWithValue("$n", name);
                insert.Parameters.AddWithValue("$v", JsonSerializer.Serialize(value));
                insert.Parameters.AddWithValue("$m", legacyMeta);
                await insert.ExecuteNonQueryAsync();
            }
        }

        var (vars, meta) = await store.LoadVariablesAsync();
        Assert.Equal("synthetic-legacy", vars["@legacy"]);
        Assert.True(meta["@legacy"].IsProtected);

        // The next checkpoint saves the variables still live: only @legacy.
        await store.SaveVariablesAsync(
            new Dictionary<string, object?> { ["@legacy"] = vars["@legacy"] },
            new Dictionary<string, VariableMetadata> { ["@legacy"] = meta["@legacy"] });

        (vars, _) = await store.LoadVariablesAsync();
        Assert.Same(WithheldValue.Instance, vars["@legacy"]);

        await using var check = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
        await check.OpenAsync();
        async Task<string> Stored(string name)
        {
            var select = check.CreateCommand();
            select.CommandText = "SELECT value_json FROM variables WHERE name = $n";
            select.Parameters.AddWithValue("$n", name);
            return (string)(await select.ExecuteScalarAsync())!;
        }
        Assert.DoesNotContain("synthetic-legacy", await Stored("@legacy"), StringComparison.Ordinal);
        // A checkpoint holds only the variables that exist, so the old plaintext row is gone too.
        Assert.DoesNotContain("@gone", vars.Keys);
    }

    // ── Finding 5: unattended first-run sealing ──────────────────────────────────────────────

    private const string UnattendedScript = "DECLARE @k ENCRYPTED = 'synthetic-unattended';\nPRINT 'ran';\nSELECT 1 AS ok;";

    [Fact]
    public async Task FirstRun_WithNoPasswordAvailable_FailsClosedBeforeRunning()
    {
        // Old: the script ran and the plaintext stayed on disk with no warning.
        var file = Path.Combine(_dir, "unattended.etlsql");
        await File.WriteAllTextAsync(file, UnattendedScript);
        var prompt = new StubPrompt("");
        await using var sp = Services(prompt: prompt);
        var eval = sp.GetRequiredService<Evaluator>();
        eval.CurrentScriptPath = file;

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse(UnattendedScript)));

        Assert.Contains("ETL_SQL_MASTER_PASSWORD", ex.Message);
        Assert.Contains("Engine:AllowPlaintextSecrets", ex.Message);
        AssertNoSynthetic(ex.Message, "synthetic-unattended");
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("ran", StringComparison.Ordinal));
        Assert.Equal(UnattendedScript, await File.ReadAllTextAsync(file));
        Assert.Equal(1, prompt.Calls);
    }

    [Fact]
    public async Task FirstRun_WithAPassword_SealsOnDiskAndRuns()
    {
        var file = Path.Combine(_dir, "attended.etlsql");
        await File.WriteAllTextAsync(file, UnattendedScript);
        await using var sp = Services(prompt: new StubPrompt(""));
        var eval = sp.GetRequiredService<Evaluator>();
        eval.CurrentScriptPath = file;
        eval.ScriptPassword = Password;

        await eval.Evaluate(TestHelpers.Parse(UnattendedScript));

        var onDisk = await File.ReadAllTextAsync(file);
        AssertNoSynthetic(onDisk, "synthetic-unattended");
        Assert.Contains("ENC:", onDisk);
        Assert.Equal(ProtectedValue.Protect("synthetic-unattended"), eval.VarContext.GetVariable("@k"));

        // The sealed file runs unattended with the password, and fails with the wrong one.
        var rerun = sp.GetRequiredService<Evaluator>();
        rerun.CurrentScriptPath = file;
        rerun.ScriptPassword = Password;
        await rerun.Evaluate(TestHelpers.Parse(onDisk));
        Assert.Equal(ProtectedValue.Protect("synthetic-unattended"), rerun.VarContext.GetVariable("@k"));

        var wrong = sp.GetRequiredService<Evaluator>();
        wrong.CurrentScriptPath = file;
        wrong.ScriptPassword = "not-the-sealing-password";
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => wrong.Evaluate(TestHelpers.Parse(onDisk)));
        Assert.Contains("@k", ex is ExecutionException ? ex.Message : ex.InnerException?.Message ?? ex.Message);
        Assert.Equal(onDisk, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task FirstRun_WithALiteralUsePassword_Seals()
    {
        var file = Path.Combine(_dir, "literal.etlsql");
        var script = "USE PASSWORD = 'synthetic-literal-pass';\n" + UnattendedScript;
        await File.WriteAllTextAsync(file, script);
        await using var sp = Services(prompt: new StubPrompt(""));
        var eval = sp.GetRequiredService<Evaluator>();
        eval.CurrentScriptPath = file;

        await eval.Evaluate(TestHelpers.Parse(script));

        AssertNoSynthetic(await File.ReadAllTextAsync(file), "synthetic-unattended", "synthetic-literal-pass");
    }

    [Theory]
    [InlineData("", true, true)]       // host setting Engine:AllowPlaintextSecrets
    [InlineData("SET NO_SAVE_SENSITIVE ON;\n", false, false)]
    public async Task FirstRun_ExplicitSaveOptions_StillRunWithoutAPassword(string option, bool hostAllowsPlaintext, bool plaintextStays)
    {
        // The default governance policy forbids SET ALLOW_PLAINTEXT_SECRETS ON inside a script, so
        // the plaintext opt-in that works on a default install is the host setting.
        var file = Path.Combine(_dir, "optin.etlsql");
        var script = option + UnattendedScript;
        await File.WriteAllTextAsync(file, script);
        await using var sp = Services(prompt: new StubPrompt(""),
            settings: hostAllowsPlaintext ? new() { ["Engine:AllowPlaintextSecrets"] = "true" } : null);
        var eval = sp.GetRequiredService<Evaluator>();
        eval.CurrentScriptPath = file;

        await eval.Evaluate(TestHelpers.Parse(script));

        Assert.Contains(eval.Messages, m => m.Message.Contains("ran", StringComparison.Ordinal));
        Assert.Equal(plaintextStays, (await File.ReadAllTextAsync(file)).Contains("synthetic-unattended", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FirstRun_ValueSuppliedAtRunTime_NeedsNoPassword()
    {
        // An external value is not in the file, so there is nothing to seal.
        var file = Path.Combine(_dir, "external.etlsql");
        const string script = "DECLARE @k ENCRYPTED INPUT;\nPRINT @k;";
        await File.WriteAllTextAsync(file, script);
        await using var sp = Services(prompt: new StubPrompt(""));
        var eval = sp.GetRequiredService<Evaluator>();
        eval.CurrentScriptPath = file;
        eval.VarContext.DeclareVariable("@k", "synthetic-external", new VariableMetadata { IsInput = true });

        await eval.Evaluate(TestHelpers.Parse(script));

        Assert.Equal(ProtectedValue.Protect("synthetic-external"), eval.VarContext.GetVariable("@k"));
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("synthetic-external", StringComparison.Ordinal));
        Assert.Equal(script, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task InjectedSealedValue_ForAnEncryptedInput_IsDecrypted()
    {
        var eval = NewEval();
        eval.ScriptPassword = Password;
        eval.VarContext.DeclareVariable("@k", CryptoUtils.Encrypt("synthetic-injected", Password), new VariableMetadata { IsInput = true });

        await eval.Evaluate(TestHelpers.Parse("DECLARE @k ENCRYPTED INPUT;\nPRINT @k;"));

        Assert.Equal(ProtectedValue.Protect("synthetic-injected"), eval.VarContext.GetVariable("@k"));
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("synthetic-injected", StringComparison.Ordinal));
    }

    // ── Password ordering ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UsePassword_BeforeTheDeclaration_Decrypts_AfterIt_NamesTheVariable()
    {
        var sealedValue = CryptoUtils.Encrypt("synthetic-order", Password);

        var before = NewEval();
        await before.Evaluate(TestHelpers.Parse($"USE PASSWORD = '{Password}';\nDECLARE @k ENCRYPTED = '{sealedValue}';"));
        Assert.Equal(ProtectedValue.Protect("synthetic-order"), before.VarContext.GetVariable("@k"));

        var after = NewEval();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => after.Evaluate(TestHelpers.Parse(
            $"DECLARE @k ENCRYPTED = '{sealedValue}';\nUSE PASSWORD = '{Password}';")));
        var message = ex is ExecutionException ? ex.Message : ex.InnerException?.Message ?? ex.Message;
        Assert.Contains("@k", message);
        Assert.Contains("USE PASSWORD", message);
    }

    // ── SET SHOW_SECRETS was removed in v0.24.0: masking holds for all four protected forms ──

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task EngVariables_MasksEveryProtectedForm_AndShowSecretsCannotRevealThem()
    {
        var eval = NewEval();
        await eval.Evaluate(TestHelpers.Parse(string.Join("\n",
            "DECLARE @e ENCRYPTED = 'synthetic-show-e';",
            "DECLARE @s SECRET = 'synthetic-show-s';",
            "DECLARE @n SENSITIVE = 'synthetic-show-n';",
            "DECLARE @p VARCHAR(30) PASSWORD = 'synthetic-show-p';",
            "SELECT variable_name, value FROM eng.variables;")));
        AssertNoSynthetic(Dump(eval.LastResult), "synthetic-show-e", "synthetic-show-s", "synthetic-show-n", "synthetic-show-p");

        // The parser records ON as an error and recovers; the engine refuses any script with a
        // parse error before its first statement, so nothing in it runs.
        var withOn = TestHelpers.Parse("SET SHOW_SECRETS ON;\nSELECT variable_name, value FROM eng.variables;");
        Assert.Contains(withOn.Diagnostics, d => d.Severity == ETL_SQL.Core.Common.DiagnosticSeverity.Error
            && d.Message.Contains("removed in v0.24.0", StringComparison.Ordinal));
        await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(withOn));

        await eval.Evaluate(TestHelpers.Parse("SET SHOW_SECRETS OFF;\nSELECT variable_name, value FROM eng.variables;"));
        AssertNoSynthetic(Dump(eval.LastResult), "synthetic-show-e", "synthetic-show-s", "synthetic-show-n", "synthetic-show-p");
    }

    // ── Finding 6: the linter keeps a declared-protected variable protected after SET ────────

    [Theory]
    [InlineData("ENCRYPTED")]
    [InlineData("SECRET")]
    [InlineData("SENSITIVE")]
    [InlineData("VARCHAR(50) PASSWORD")]
    public async Task CredentialLeak_StillWarnsAfterAProtectedVariableIsReassigned(string type)
    {
        // Old: SET @v = 'literal' reset @v to not sensitive, so the PRINT below raised nothing.
        var linter = new Linter();
        linter.AddRule(new CredentialLeakRule());
        var script = TestHelpers.Parse($"DECLARE @v {type};\nSET @v = 'synthetic-lint';\nBEGIN\n  SET @v = 'synthetic-lint-2';\nEND\nPRINT 'val=' + @v;");

        var results = (await linter.AnalyzeAsync(script, new DefaultLintContext())).ToList();

        Assert.Contains(results, r => r.RuleName == "CredentialLeak" && r.Message.Contains("@v"));
    }

    [Fact]
    public async Task CredentialLeak_ATaintedPlainVariable_IsCleanAfterAPlainAssignment()
    {
        var linter = new Linter();
        linter.AddRule(new CredentialLeakRule());
        var script = TestHelpers.Parse(
            "DECLARE @k ENCRYPTED = 'ENC:AQID';\nDECLARE @copy VARCHAR(50);\nSET @copy = @k;\nSET @copy = 'plain';\nPRINT @copy;");

        var results = (await linter.AnalyzeAsync(script, new DefaultLintContext())).ToList();

        Assert.DoesNotContain(results, r => r.RuleName == "CredentialLeak");
    }

    // ── Finding 7: ENC: prefix ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task LowerCasePrefix_IsLeftBySealing_AndDecryptedWhenDeclared()
    {
        // Old: sealing treated "enc:" as sealed, but DECLARE and decryption only knew "ENC:".
        var lower = "enc:" + CryptoUtils.Encrypt("synthetic-lower", Password)["ENC:".Length..];
        var script = $"DECLARE @k ENCRYPTED = '{lower}';";
        var service = new SecurityService(NullLogger.Instance);
        Assert.False(service.RequiresSavePassword(script));
        Assert.Equal(script, service.SecureScriptForSave(script, Password));

        var eval = NewEval();
        eval.ScriptPassword = Password;
        await eval.Evaluate(TestHelpers.Parse(script));
        Assert.Equal(ProtectedValue.Protect("synthetic-lower"), eval.VarContext.GetVariable("@k"));
        Assert.True(CryptoUtils.IsEncrypted(lower));
    }

    // ── Finding 8: protection metadata ───────────────────────────────────────────────────────

    [Fact]
    public async Task SetOnAVariableMarkedOnlyAsSecret_DecryptsAndMasks()
    {
        // Old: SET read IsSensitive alone, so metadata built with IsSecret only kept the ENC: text.
        var eval = NewEval();
        eval.ScriptPassword = Password;
        eval.VarContext.DeclareVariable("@k", null, new VariableMetadata { IsSecret = true, IsDeclared = true });

        await eval.Evaluate(TestHelpers.Parse($"SET @k = '{CryptoUtils.Encrypt("synthetic-meta", Password)}';\nPRINT @k;"));

        Assert.Equal(ProtectedValue.Protect("synthetic-meta"), eval.VarContext.GetVariable("@k"));
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("synthetic-meta", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeclarationBuiltWithAProtectedTypeOnly_IsProtected()
    {
        var declare = new DeclareStatement("@k", "ENCRYPTED", new LiteralExpression("synthetic-built", ETL_SQL.Core.Parser.TokenType.STRING_LITERAL));
        Assert.True(declare.IsProtected);

        var eval = NewEval();
        await eval.Evaluate(new Script { Statements = [declare, TestHelpers.Parse("PRINT @k;").Statements.Single()] });

        Assert.True(eval.VarContext.TryGetVariableMetadata("@k", out var meta) && meta.IsProtected);
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("synthetic-built", StringComparison.Ordinal));
    }
}
