using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// durable dispatch c4 executor restructuring for the sandbox: tenant, policy and sandbox admission before AUTH;
/// the artifact is published and the sandbox started only inside the grant; the outcome is classified by TTE, and
/// the admission is released after a proven teardown and retained otherwise.
/// </summary>
public sealed class HostedSandboxRunTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql-hosted-sandbox-{Guid.NewGuid():N}");

    public HostedSandboxRunTests() => Directory.CreateDirectory(_root);

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException ex)
        {
            System.Diagnostics.Trace.WriteLine($"Hosted-sandbox temp directory not removed: {ex.Message}");
        }
        return ValueTask.CompletedTask;
    }

    private string ArtifactRoot => Path.Combine(_root, "artifacts");

    private static async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
            DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path));
    }

    private static async Task<(string AttemptId, byte[] Script, ScriptBinding Binding)> AdmitAsync(
        DispatchTestEnvironment env, string script, params BoundArtifact[] includes)
    {
        var bytes = Encoding.UTF8.GetBytes(script);
        var binding = new ScriptBinding(ArtifactBinding.ComposeDigest(bytes, new ArtifactBinding(includes)), bytes.Length, "r1-sandbox");
        var job = await env.CreateJobAsync("sandbox-" + Guid.NewGuid().ToString("N")[..8]);
        var fence = await env.LeaseAsync(job);
        var outcome = await env.Store.AdmitAsync(new AdmitRequest(
            Guid.NewGuid().ToString("N"), "user:alice", "run-now", binding, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node);
        Assert.True(outcome.Kind == DispatchOutcomeKind.Acknowledged, outcome + " " + outcome.Error);
        return (outcome.Value!.AttemptId, bytes, binding);
    }

    private (SandboxScheduledJobExecutor Executor, FakeProvider Provider) Sandbox(
        SandboxTerminalStatus status, bool success, bool envelopeRead, bool teardownFails = false)
    {
        var provider = new FakeProvider(status, success, envelopeRead, teardownFails);
        var admissions = new FairShareSandboxAdmissionController(new SandboxAdmissionControllerOptions
        {
            PoolCapacities = new Dictionary<string, int> { ["dedicated-tenant-a"] = 1 }
        });
        var policies = new SandboxWorkloadPolicyResolver(new SandboxWorkloadPolicyCatalog
        {
            Profiles = new Dictionary<string, SandboxExecutionProfile>
            {
                ["dedicated"] = new()
                {
                    PoolId = "dedicated-tenant-a",
                    IsolationTier = SandboxIsolationTier.Dedicated,
                    Limits = new SandboxResourceLimits
                    {
                        MaxDuration = TimeSpan.FromMinutes(5),
                        MaxMemoryBytes = 1024,
                        MaxScratchBytes = 1024,
                        MaxProcesses = 2,
                        MaxCpuCores = 1,
                        MaxConnectorConcurrency = 4
                    }
                }
            },
            Tenants = new Dictionary<string, SandboxTenantAdmissionPolicy>
            {
                ["tenant-a"] = new()
                {
                    DefaultProfile = "dedicated",
                    AllowedProfiles = ["dedicated"],
                    Weight = 1,
                    MaxConcurrentAttempts = 1,
                    MaxQueuedAttempts = 2
                }
            }
        });
        var executor = new SandboxScheduledJobExecutor(
            new SandboxScheduledJobExecutorOptions { PolicyVersion = "policy-v1", BindingVersion = "binding-v1" },
            new SandboxTenantContextResolver("tenant-a"),
            policies,
            new FileSystemImmutableSandboxArtifactStore(new ImmutableSandboxArtifactStoreOptions { RootPath = ArtifactRoot }),
            new SandboxExecutionCoordinator(
                new FileSystemSandboxWorkspaceProvider(new FileSystemSandboxWorkspaceOptions { RootPath = Path.Combine(_root, "workspaces") }),
                admissions),
            provider);
        return (executor, provider);
    }

    private static readonly JobDefinition Job = new(
        "job-a", "PRINT 'stored';", 1, "HOUR", null, null, null,
        Options: "{\"SandboxProfile\":\"dedicated\"}", TenantId: "tenant-a");

    private static HostedProcessRun Run(DispatchTestEnvironment env) =>
        new(env.Store, new HostedAdmission(env.Store, env.Node, _ => null), "node-a#1");

    private static readonly HostedRunRequest Request = new("sandbox", null, null);

    private static Task<string?> AttemptTextAsync(DispatchTestEnvironment env, string column, string attemptId) =>
        env.TextAsync($"SELECT {column} FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attemptId));

    private static Task<string?> ProducerTextAsync(DispatchTestEnvironment env, string column, string attemptId) =>
        env.TextAsync($"SELECT {column} FROM producers WHERE attempt_id = @a;", ("@a", attemptId));

    /// <summary>Whether the pool's single admission slot is free: a fresh preparation gets it at once.</summary>
    private static async Task<bool> AdmissionIsFreeAsync(SandboxScheduledJobExecutor executor)
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var prepared = await executor.PrepareAsync(Job, wait.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [Fact]
    public async Task ASuccessInTheSandboxEnvelopeIsTte1AndRunsTheAdmittedText()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "CREATE DIRECTORY 'x';");
        var (executor, provider) = Sandbox(SandboxTerminalStatus.Succeeded, success: true, envelopeRead: true);

        await Run(env).RunAsync(attemptId, binding, script, new SandboxChildExecutor(executor, Job), Request);

        Assert.Equal("Succeeded", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(nameof(TerminalEvidenceClass.Tte1Success), await AttemptTextAsync(env, "terminal_reason", attemptId));
        Assert.Equal(HostedProcessRun.SandboxProducerKind, await ProducerTextAsync(env, "producer_kind", attemptId));
        Assert.Equal("Retired", await ProducerTextAsync(env, "local_state", attemptId));
        // The sandbox ran the admitted bytes, not the job's stored script.
        Assert.Equal(
            "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(script)).ToLowerInvariant(),
            provider.Request!.ArtifactHash);
        Assert.True(await AdmissionIsFreeAsync(executor));
    }

    [Fact]
    public async Task ASuccessWithoutAnEnvelopeHoldsTheAttempt()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "CREATE DIRECTORY 'x';");
        var (executor, _) = Sandbox(SandboxTerminalStatus.Succeeded, success: true, envelopeRead: false);

        await Run(env).RunAsync(attemptId, binding, script, new SandboxChildExecutor(executor, Job), Request);

        Assert.Equal("Ambiguous", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds;"));
    }

    [Theory]
    [InlineData("CREATE DIRECTORY 'x';", "Ambiguous", 1)]
    [InlineData("PRINT 1;", "Failed", 0)]
    public async Task AFailureIsHeldUnlessTheScriptIsEffectFree(string text, string phase, int holds)
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, text);
        var (executor, _) = Sandbox(SandboxTerminalStatus.Failed, success: false, envelopeRead: true);

        await Run(env).RunAsync(attemptId, binding, script, new SandboxChildExecutor(executor, Job), Request);

        Assert.Equal(phase, await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(holds, await env.CountAsync("SELECT COUNT(*) FROM holds;"));
    }

    // Staging only after AUTH: a refused admission publishes no artifact, starts no sandbox and frees the admission.
    [Fact]
    public async Task ARefusedAdmissionPublishesNothingAndReleasesTheSandboxAdmission()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, _, binding) = await AdmitAsync(env, "PRINT 1;");
        var (executor, provider) = Sandbox(SandboxTerminalStatus.Succeeded, success: true, envelopeRead: true);

        var outcome = await Run(env).RunAsync(attemptId, binding, Encoding.UTF8.GetBytes("PRINT 2;"),
            new SandboxChildExecutor(executor, Job), Request);

        Assert.NotEqual(HostedAdmissionStatus.Ran, outcome.Admission!.Status);
        Assert.Null(provider.Request);
        Assert.False(Directory.Exists(ArtifactRoot) && Directory.GetFiles(ArtifactRoot, "*", SearchOption.AllDirectories).Length > 0);
        Assert.True(await AdmissionIsFreeAsync(executor));
    }

    // Record 46a B-3: the sandbox resolves an included script in its own workspace and nothing there checks the
    // manifest, so a bound, unchanged include is still refused before AUTH: no artifact, no sandbox, admission freed.
    [Fact]
    public async Task AnIncludeIsRefusedBeforeAuthBecauseTheSandboxDoesNotEnforceTheManifest()
    {
        await using var env = await NewEnvironmentAsync();
        var included = Path.Combine(_root, "included.etlsql");
        const string includedText = "PRINT 'included';";
        File.WriteAllText(included, includedText);
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{included.Replace('\\', '/')}';",
            new BoundArtifact(Path.GetFullPath(included), ArtifactBinding.DigestOf(includedText)));
        var admission = new HostedAdmission(env.Store, env.Node, _ => null,
            (path, _) => File.Exists(path) ? new ResolvedInclude(Path.GetFullPath(path), File.ReadAllText(path)) : null);
        var (executor, provider) = Sandbox(SandboxTerminalStatus.Succeeded, success: true, envelopeRead: true);

        var outcome = await new HostedProcessRun(env.Store, admission, "node-a#1")
            .RunAsync(attemptId, binding, script, new SandboxChildExecutor(executor, Job), Request);

        Assert.Equal(HostedAdmissionStatus.UnsupportedRoute, outcome.Admission!.Status);
        Assert.Contains(outcome.Admission.Refusals, refusal => (refusal.Route, refusal.Line) == (UnsupportedRoute.IncludedScript, 1));
        Assert.Equal("ClosedUndelivered", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Null(provider.Request);
        Assert.True(await AdmissionIsFreeAsync(executor));
    }

    // A teardown that cannot prove the sandbox stopped: the attempt is held, the producer stays live and the
    // admission stays retained for reconciliation.
    [Fact]
    public async Task AnUnprovenTeardownHoldsTheAttemptAndRetainsTheAdmission()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "CREATE DIRECTORY 'x';");
        var (executor, _) = Sandbox(SandboxTerminalStatus.Succeeded, success: true, envelopeRead: true, teardownFails: true);

        await Assert.ThrowsAsync<SandboxTeardownException>(() =>
            Run(env).RunAsync(attemptId, binding, script, new SandboxChildExecutor(executor, Job), Request));

        Assert.Equal("Ambiguous", await AttemptTextAsync(env, "phase", attemptId));
        Assert.NotEqual("Retired", await ProducerTextAsync(env, "local_state", attemptId));
        Assert.False(await AdmissionIsFreeAsync(executor));
    }

    private sealed class FakeProvider(SandboxTerminalStatus status, bool success, bool envelopeRead, bool teardownFails)
        : ISandboxExecutionProvider
    {
        public SandboxWorkloadRequest? Request { get; private set; }

        public Task<ISandboxAttempt> PrepareAsync(
            SandboxWorkloadRequest request, SandboxWorkspaceAssignment workspace, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult<ISandboxAttempt>(new Attempt(status, success, envelopeRead, teardownFails));
        }

        private sealed class Attempt(SandboxTerminalStatus status, bool success, bool envelopeRead, bool teardownFails) : ISandboxAttempt
        {
            public SandboxProviderEvidence Evidence { get; } = new(
                "fake", "1", "runsc", SandboxIsolationTier.Dedicated, "sha256:" + new string('a', 64), "host-policy-v1");

            public Task<SandboxExecutionOutcome> RunAsync(CancellationToken cancellationToken) =>
                Task.FromResult(new SandboxExecutionOutcome(
                    status, success ? 0 : 1, success ? null : "boom", new ScriptExecutionResult(success, 0, success ? null : "boom"))
                {
                    EnvelopeRead = envelopeRead,
                });

            public Task DestroyAsync(CancellationToken cancellationToken) =>
                teardownFails ? throw new IOException("runtime did not confirm it stopped") : Task.CompletedTask;
        }
    }
}
