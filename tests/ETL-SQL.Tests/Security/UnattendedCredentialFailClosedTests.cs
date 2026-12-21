using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.ReportHosting;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Parity tests for PV04: the engine (SecurityService) and VS Code (savePolicy.ts) read the same
/// connection-credential fixture so the two cannot drift.
/// </summary>
public sealed class ConnectionCredentialSaveCaseTests
{
    public static IEnumerable<object[]> ConnectionCredentialSaveCases()
    {
        var root = FindRepoRoot();
        var json = File.ReadAllText(Path.Combine(root, "tests", "fixtures", "connection-credential-save-cases.json"));
        using var doc = JsonDocument.Parse(json);
        foreach (var item in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            yield return
            [
                item.GetProperty("name").GetString()!,
                item.GetProperty("text").GetString()!,
                item.GetProperty("requiresPassword").GetBoolean()
            ];
        }
    }

    [Theory]
    [MemberData(nameof(ConnectionCredentialSaveCases))]
    public void SecurityService_RequiresSavePassword_MatchesSharedConnectionFixture(
        string name, string text, bool requiresPassword)
    {
        var service = new SecurityService(NullLogger.Instance);
        Assert.True(requiresPassword == service.RequiresSavePassword(text), name);

        if (requiresPassword)
        {
            var encrypted = service.EncryptScript(text, "synthetic-seal-pass");
            Assert.Contains("ENC:", encrypted, StringComparison.Ordinal);
            Assert.False(service.NeedsEncryption(encrypted), $"Encrypted output still needed encryption for: {name}");
        }
    }

    internal static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "ETL-SQL.slnx")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }
}

/// <summary>
/// PV04 unattended-run matrix: CLI with redirected input, Orchestrator ProcessJobExecutor,
/// read-only sandbox script, DashboardService, and unsaved inline runs.
/// Synthetic values only.
/// </summary>
public sealed class UnattendedCredentialFailClosedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-pv04-" + Guid.NewGuid().ToString("N"));

    private const string PlaintextConnectionScript =
        "CREATE CONNECTION m AS MOCKDB('synthetic-opaque-conn');\nPRINT 'ran';";

    private const string PlaintextConnectionOptionScript =
        "CREATE CONNECTION m AS MOCKDB(PASSWORD='synthetic-opt-pw');\nPRINT 'ran';";

    private const string PlaintextProtectedDeclareScript =
        "DECLARE @tok ENCRYPTED = 'synthetic-decl-pw';\nPRINT 'ran';";

    private const string RuntimeValueConnectionScript =
        "DECLARE @pw VARCHAR(64) INPUT;\nCREATE CONNECTION m AS MOCKDB(PASSWORD=@pw);\nPRINT 'ran';";

    private const string EncryptOffConnectionScript =
        "CREATE CONNECTION m AS MOCKDB(ENCRYPT=OFF, PASSWORD='synthetic-optout');\nPRINT 'ran';";

    private const string NoSaveSensitiveConnectionScript =
        "SET NO_SAVE_SENSITIVE ON;\nCREATE CONNECTION m AS MOCKDB(PASSWORD='synthetic-nosave');\nPRINT 'ran';";

    private const string NoSaveConnectionScript =
        "SET NO_SAVE_CONNECTION ON;\nCREATE CONNECTION m AS MOCKDB(PASSWORD='synthetic-noconn');\nPRINT 'ran';";

    public UnattendedCredentialFailClosedTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_dir)) return;
        foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
        }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class CountingInteractivePrompt(string answer) : IPasswordPromptProvider
    {
        public int Calls { get; private set; }
        public string ReadPassword(string prompt)
        {
            Calls++;
            return answer;
        }
    }

    private static ServiceProvider BuildServices(
        IPasswordPromptProvider? prompt = null,
        Dictionary<string, string?>? settings = null,
        ISecretProvider? secretProvider = null)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? [])
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<ETL_SQL.Common.ILogger>(NullLogger.Instance);
        services.AddLogging();
        services.AddEtlSqlEngine(config);
        if (prompt is not null)
            services.AddSingleton<IPasswordPromptProvider>(prompt);
        if (secretProvider is not null)
            services.AddSingleton<ISecretProvider>(secretProvider);
        return services.BuildServiceProvider();
    }

    private sealed class SyntheticSecretProvider : ISecretProvider
    {
        public string ProviderName => "SyntheticTest";
        public Task<SecretResolutionResult> ResolveAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SecretResolutionResult(name, "synthetic-resolved-secret", ProviderName));
    }

    private static string ResolveCliExecutablePath()
    {
        var exeName = OperatingSystem.IsWindows() ? "ETL-SQL.exe" : "ETL-SQL";
        var local = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(local))
            return local;

        var repoRoot = ConnectionCredentialSaveCaseTests.FindRepoRoot();
        var candidate = Directory.EnumerateFiles(
                Path.Combine(repoRoot, "src", "ETL-SQL.App", "bin"),
                exeName,
                SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        Assert.NotNull(candidate);
        return candidate!;
    }

    // ── 1. Read-only / sandbox host matrix ───────────────────────────────────

    [Theory]
    [InlineData("plaintext-connection", PlaintextConnectionScript, "synthetic-opaque-conn")]
    [InlineData("plaintext-connection-option", PlaintextConnectionOptionScript, "synthetic-opt-pw")]
    [InlineData("plaintext-protected-declare", PlaintextProtectedDeclareScript, "synthetic-decl-pw")]
    public async Task ReadOnlySandboxFile_UnattendedPlaintext_FailsClosedBeforeRunning(
        string caseName, string script, string syntheticSecret)
    {
        var file = Path.Combine(_dir, $"{caseName}.etlsql");
        await File.WriteAllTextAsync(file, script);
        File.SetAttributes(file, FileAttributes.ReadOnly);

        await using var sp = BuildServices(prompt: NonInteractivePasswordPromptProvider.Instance);
        var eval = sp.GetRequiredService<Evaluator>();
        eval.CurrentScriptPath = file;

        var ex = await Assert.ThrowsAsync<ExecutionException>(
            () => eval.Evaluate(TestHelpers.Parse(script)));

        Assert.Contains("ETL_SQL_MASTER_PASSWORD", ex.Message);
        Assert.Contains("Engine:AllowPlaintextSecrets", ex.Message);
        Assert.DoesNotContain(syntheticSecret, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(eval.Messages, m => m.Message.Contains("ran", StringComparison.Ordinal));
        Assert.Equal(script, await File.ReadAllTextAsync(file));
    }

    [Theory]
    [InlineData("allow-plaintext", PlaintextConnectionOptionScript, true, false)]
    [InlineData("encrypt-off", EncryptOffConnectionScript, false, false)]
    [InlineData("no-save-sensitive", NoSaveSensitiveConnectionScript, false, false)]
    [InlineData("no-save-connection", NoSaveConnectionScript, false, false)]
    [InlineData("runtime-value", RuntimeValueConnectionScript, false, true)]
    public async Task ReadOnlySandboxFile_OptOutsAndRuntimeValues_RunWithoutWriting(
        string caseName, string script, bool hostAllowsPlaintext, bool injectRuntimeVar)
    {
        var file = Path.Combine(_dir, $"ro-{caseName}.etlsql");
        await File.WriteAllTextAsync(file, script);
        File.SetAttributes(file, FileAttributes.ReadOnly);

        var settings = hostAllowsPlaintext
            ? new Dictionary<string, string?> { ["Engine:AllowPlaintextSecrets"] = "true" }
            : null;
        await using var sp = BuildServices(
            prompt: NonInteractivePasswordPromptProvider.Instance,
            settings: settings);
        var eval = sp.GetRequiredService<Evaluator>();
        eval.CurrentScriptPath = file;
        if (injectRuntimeVar)
            eval.VarContext.DeclareVariable("@pw", "synthetic-runtime-pw", new VariableMetadata { IsInput = true });

        await eval.Evaluate(TestHelpers.Parse(script));

        Assert.Contains(eval.Messages, m => m.Message.Contains("ran", StringComparison.Ordinal));
        Assert.Equal(script, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task ReadOnlySandboxFile_SecretAndEncReferences_RunWithoutWriting()
    {
        var secretScript = "CREATE CONNECTION m AS MOCKDB(PASSWORD='SECRET:synthetic/db');\nPRINT 'ran';";
        var secretFile = Path.Combine(_dir, "ro-secret-ref.etlsql");
        await File.WriteAllTextAsync(secretFile, secretScript);
        File.SetAttributes(secretFile, FileAttributes.ReadOnly);

        await using var sp = BuildServices(
            prompt: NonInteractivePasswordPromptProvider.Instance,
            secretProvider: new SyntheticSecretProvider());
        var eval = sp.GetRequiredService<Evaluator>();
        eval.CurrentScriptPath = secretFile;
        await eval.Evaluate(TestHelpers.Parse(secretScript));
        Assert.Contains(eval.Messages, m => m.Message.Contains("ran", StringComparison.Ordinal));

        var encrypted = CryptoUtils.Encrypt("synthetic-sealed", "synthetic-master-pw");
        var encScript = $"CREATE CONNECTION m AS MOCKDB(PASSWORD='{encrypted}');\nPRINT 'ran';";
        var encFile = Path.Combine(_dir, "ro-enc-ref.etlsql");
        await File.WriteAllTextAsync(encFile, encScript);
        File.SetAttributes(encFile, FileAttributes.ReadOnly);

        var eval2 = sp.GetRequiredService<Evaluator>();
        eval2.CurrentScriptPath = encFile;
        eval2.MasterPassword = "synthetic-master-pw";
        await eval2.Evaluate(TestHelpers.Parse(encScript));
        Assert.Contains(eval2.Messages, m => m.Message.Contains("ran", StringComparison.Ordinal));
    }

    // ── 2. DashboardService (report host, never prompts console) ─────────────

    [Theory]
    [InlineData("plaintext-conn", PlaintextConnectionOptionScript)]
    [InlineData("plaintext-declare", PlaintextProtectedDeclareScript)]
    public async Task DashboardService_UnattendedPlaintext_FailsClosedAndNeverPrompts(
        string caseName, string body)
    {
        var reportPath = Path.Combine(_dir, $"dash-{caseName}.rptsql");
        var report = body + "\nSELECT 1 AS ok;";
        await File.WriteAllTextAsync(reportPath, report);

        // Even if an interactive prompt were registered in DI, DashboardService sets
        // AllowInteractivePasswordPrompt = false and must never invoke it.
        var prompt = new CountingInteractivePrompt("should-never-be-called");
        await using var sp = BuildServices(prompt: prompt);
        await using var dashboard = new DashboardService(reportPath, sp.GetRequiredService<IServiceScopeFactory>());

        var manifest = await dashboard.GetManifestAsync();
        Assert.NotNull(manifest.Error);
        Assert.Contains("ETL_SQL_MASTER_PASSWORD", manifest.Error);
        Assert.Equal(0, prompt.Calls);
        Assert.Equal(report, await File.ReadAllTextAsync(reportPath));
    }

    [Theory]
    [InlineData("allow-plaintext", PlaintextConnectionOptionScript, true)]
    [InlineData("encrypt-off", EncryptOffConnectionScript, false)]
    [InlineData("no-save-sensitive", NoSaveSensitiveConnectionScript, false)]
    [InlineData("no-save-connection", NoSaveConnectionScript, false)]
    public async Task DashboardService_OptOuts_BuildManifestWithoutPrompting(
        string caseName, string body, bool hostAllowsPlaintext)
    {
        var reportPath = Path.Combine(_dir, $"dash-ok-{caseName}.rptsql");
        var report = body + "\nSELECT 1 AS ok;";
        await File.WriteAllTextAsync(reportPath, report);

        var prompt = new CountingInteractivePrompt("should-never-be-called");
        var settings = hostAllowsPlaintext
            ? new Dictionary<string, string?> { ["Engine:AllowPlaintextSecrets"] = "true" }
            : null;
        await using var sp = BuildServices(prompt: prompt, settings: settings);
        await using var dashboard = new DashboardService(reportPath, sp.GetRequiredService<IServiceScopeFactory>());

        var manifest = await dashboard.GetManifestAsync();
        Assert.NotNull(manifest);
        Assert.Null(manifest.Error);
        Assert.Equal(0, prompt.Calls);
    }

    // ── 3. Unsaved / inline one-off runs never seal or prompt ────────────────

    [Theory]
    [InlineData(PlaintextConnectionScript)]
    [InlineData(PlaintextConnectionOptionScript)]
    [InlineData(PlaintextProtectedDeclareScript)]
    public async Task UnsavedInlineRun_NeverSealsOrPrompts(string script)
    {
        var prompt = new CountingInteractivePrompt("should-never-be-called");
        await using var sp = BuildServices(prompt: prompt);
        var eval = sp.GetRequiredService<Evaluator>();
        Assert.Null(eval.CurrentScriptPath);

        await eval.Evaluate(TestHelpers.Parse(script));

        Assert.Contains(eval.Messages, m => m.Message.Contains("ran", StringComparison.Ordinal));
        Assert.Equal(0, prompt.Calls);
    }

    // ── 4. CLI redirected stdin (real subprocess) ────────────────────────────

    [Theory]
    [InlineData("cli-conn", PlaintextConnectionOptionScript, false, false)]
    [InlineData("cli-decl", PlaintextProtectedDeclareScript, false, false)]
    [InlineData("cli-encrypt-off", EncryptOffConnectionScript, true, false)]
    [InlineData("cli-nosave", NoSaveSensitiveConnectionScript, true, false)]
    [InlineData("cli-allow-plaintext", PlaintextConnectionOptionScript, true, true)]
    public async Task CliRedirectedStdin_FollowsOneFailClosedRule(
        string caseName, string script, bool expectSuccess, bool allowPlaintextEnv)
    {
        var file = Path.Combine(_dir, $"{caseName}.etlsql");
        await File.WriteAllTextAsync(file, script);

        var psi = new ProcessStartInfo(ResolveCliExecutablePath())
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add(file);
        psi.Environment.Remove("ETL_SQL_MASTER_PASSWORD");
        psi.Environment["Engine__AllowPlaintextSecrets"] = allowPlaintextEnv ? "true" : "false";

        using var proc = Process.Start(psi)!;
        proc.StandardInput.Close();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await proc.WaitForExitAsync(cts.Token);
        var combined = (await stdoutTask) + "\n" + (await stderrTask);

        if (expectSuccess)
        {
            Assert.True(proc.ExitCode == 0, $"Expected exit 0 for {caseName}, got {proc.ExitCode}:\n{combined}");
        }
        else
        {
            Assert.NotEqual(0, proc.ExitCode);
            Assert.Contains("ETL_SQL_MASTER_PASSWORD", combined);
            Assert.Equal(script, await File.ReadAllTextAsync(file));
        }
    }

    // ── 5. Orchestrator ProcessJobExecutor (temp job.etlsql) ─────────────────

    [Theory]
    [InlineData("orch-conn", PlaintextConnectionOptionScript, false)]
    [InlineData("orch-decl", PlaintextProtectedDeclareScript, false)]
    [InlineData("orch-encrypt-off", EncryptOffConnectionScript, true)]
    [InlineData("orch-nosave", NoSaveSensitiveConnectionScript, true)]
    [InlineData("orch-noconn", NoSaveConnectionScript, true)]
    public async Task ProcessJobExecutor_TempJobScript_FollowsOneFailClosedRule(
        string caseName, string script, bool expectSuccess)
    {
        var previousMaster = Environment.GetEnvironmentVariable("ETL_SQL_MASTER_PASSWORD");
        Environment.SetEnvironmentVariable("ETL_SQL_MASTER_PASSWORD", null);
        try
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Session:Root"] = Path.Combine(_dir, "orch-sessions"),
                    ["Engine:AllowPlaintextSecrets"] = "false"
                })
                .Build();
            var tracker = new ChildProcessTracker(
                new Mock<ILogger<ChildProcessTracker>>().Object,
                Path.Combine(_dir, $"pids-{caseName}.json"));
            var executor = new ProcessJobExecutor(
                Options.Create(new ProcessJobExecutorOptions
                {
                    ExecutablePath = ResolveCliExecutablePath(),
                    TimeoutSeconds = 30,
                    UseWarmRunner = false
                }),
                tracker,
                new Mock<ILogger<ProcessJobExecutor>>().Object,
                cfg);

            var result = await executor.ExecuteTextAsync(script, sessionId: null, cancellationToken: CancellationToken.None, jobName: $"pv04-{caseName}");

            if (expectSuccess)
            {
                Assert.True(result.Success, $"Expected success for {caseName}, got: {result.ErrorMessage}");
            }
            else
            {
                Assert.False(result.Success, $"Expected fail-closed for {caseName}");
                Assert.Contains("ETL_SQL_MASTER_PASSWORD", result.ErrorMessage ?? string.Empty);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("ETL_SQL_MASTER_PASSWORD", previousMaster);
        }
    }
}
