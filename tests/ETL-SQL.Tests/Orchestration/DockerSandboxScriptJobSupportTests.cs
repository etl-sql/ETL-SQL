using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Interfaces;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Scheduling;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// Which scheduled job bodies the legacy sandbox executor runs today, on a real Standard-tier runtime. The
/// sandbox stages only the job body (as <c>/workspace/input/job.etlsql</c>), so a body that names another script
/// depends on that script being reachable from inside the container. It is not: no host script path, no relative
/// path beside the body and no bundle store reaches the container, so today only inline bodies run there and every
/// <c>RUN SCRIPT</c> target fails before it starts. These cases characterize that existing limitation; they are
/// not a contract, and a change that makes script jobs run in the sandbox is expected to replace them.
/// Standard (runc) evidence only.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DockerSandboxScriptJobSupportTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string PoolId = "sandbox-pool";
    private const string Tenant = "tenant-a";

    // Three rows, so a run that reached this script is told apart from one that did not.
    private const string TargetBody = """
        CREATE TABLE #Target (Id INT);
        INSERT INTO #Target VALUES (1), (2), (3);
        SELECT COUNT(*) AS N FROM #Target;
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql-sbjob-{Guid.NewGuid():N}");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "scripts"));
        File.WriteAllText(HostTarget, TargetBody);
        return Task.CompletedTask;
    }

    // A Windows drive path is relative to the Linux container. A Unix host
    // path is absolute and must be refused before the existence check.
    private static string HostPathRefusal => OperatingSystem.IsWindows()
        ? "Script file not found: /workspace/input/"
        : "Access is only permitted within an Approved Safe Zone";

    private string HostTarget => Path.Combine(_root, "scripts", "target.etlsql");

    [DockerStandardSandboxFact]
    public async Task SuccessfulJobStateSurvivesAFreshSandbox()
    {
        var store = new ETL_SQL.Orchestrator.Storage.SQLiteJobHistoryStore(Path.Combine(_root, "state.db"));
        await store.InitializeAsync();
        var executor = SandboxExecutor(store);
        var job = new JobDefinition(
            $"sbstate-{Guid.NewGuid():N}", """
                CREATE TABLE #source (id INT);
                INSERT INTO #source VALUES (1), (2);
                SELECT id INTO #loaded FROM #source WITH (WATERMARK = 'id', KEY = 'last_id');
                SELECT SET_JOB_STATE('cursor', '42');
                """,
            1, "HOUR", null, null, SchedulerService.ManualOnlyNextRun,
            Options: "{\"SandboxProfile\":\"standard\"}", TenantId: Tenant,
            Id: JobId.None);
        await store.SaveJobAsync(job);
        job = (await store.GetJobAsync(Tenant, job.Name))!;

        Task<ScriptExecutionResult> Run(JobDefinition definition) => executor.ExecuteAsync(
            definition, Guid.NewGuid().ToString("N"), 1, Guid.NewGuid().ToString("N"),
            false, 0, null, CancellationToken.None,
            new ETL_SQL.Core.Governance.ExecutionIdentity
            {
                EffectiveUser = "learner",
                RealUser = "user:learner",
                TenantId = Tenant,
                IsAdmin = false
            });

        var first = await Run(job);
        Assert.True(first.Success, first.ErrorMessage);
        var second = await Run(job with
        {
            Script = """
                CREATE TABLE #source (id INT);
                INSERT INTO #source VALUES (1), (2), (3);
                SELECT id INTO #loaded FROM #source WITH (WATERMARK = 'id', KEY = 'last_id');
                ASSERT (SELECT COUNT(*) FROM #loaded) = 1, 'Expected only the new row';
                DECLARE @cursor VARCHAR = COALESCE(GET_JOB_STATE('cursor'), 'missing');
                IF @cursor <> '42'
                BEGIN
                    THROW 'Previous job state was not restored';
                END;
                """
        });
        Assert.True(second.Success, second.ErrorMessage);
        Assert.Equal("3", await store.GetJobStateAsync(job.Id, "last_id"));
    }

    [DockerStandardSandboxFact]
    public async Task AnInlineBodyRuns()
    {
        var result = await RunAsync(TargetBody);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.RowsProcessed > 0, "The inline body ran and processed its rows.");
    }

    [DockerStandardSandboxFact]
    public Task AScriptJobNamingAHostPath() => DoesNotRunAsync($"RUN SCRIPT '{HostTarget}';", HostPathRefusal);

    [DockerStandardSandboxFact]
    public Task AScriptJobNamingAPosixPath() =>
        DoesNotRunAsync("RUN SCRIPT '/srv/etl/scripts/target.etlsql';", "Access is only permitted within an Approved Safe Zone");

    [DockerStandardSandboxFact]
    public Task AScriptJobNamingARelativePath() =>
        DoesNotRunAsync("RUN SCRIPT 'target.etlsql';", "Script file not found: /workspace/input/target.etlsql");

    // CREATE JOB pins a bundle target to a version (orch://name@version/path).
    [DockerStandardSandboxFact]
    public Task AScriptJobNamingAPinnedBundle() =>
        DoesNotRunAsync("RUN SCRIPT 'orch://etl@1/target.etlsql';", "was not found in bundle 'etl' version 1");

    [DockerStandardSandboxFact]
    public Task AnInlineBodyIncludingAHostScript() =>
        DoesNotRunAsync($"PRINT 'outer';\nRUN SCRIPT '{HostTarget}';", HostPathRefusal);

    private async Task DoesNotRunAsync(string body, string reason)
    {
        var result = await RunAsync(body);
        output.WriteLine($"BODY: {body}");
        output.WriteLine($"SUCCESS={result.Success} ROWS={result.RowsProcessed} RETRY={result.RetryAllowed} AMBIGUOUS={result.IsAmbiguous}");
        output.WriteLine($"ERROR: {result.ErrorMessage}");
        Assert.False(result.Success);
        Assert.Equal(0, result.RowsProcessed);
        Assert.False(result.IsAmbiguous);
        Assert.Contains(reason, result.ErrorMessage, StringComparison.Ordinal);
    }

    private async Task<ScriptExecutionResult> RunAsync(string body)
    {
        var job = new JobDefinition(
            $"sbjob-{Guid.NewGuid():N}", body, 1, "HOUR", null, null, SchedulerService.ManualOnlyNextRun,
            MaxRetries: 0, Options: "{\"SandboxProfile\":\"standard\"}", TenantId: Tenant);
        return await SandboxExecutor().ExecuteAsync(
            job, Guid.NewGuid().ToString("N"), 1, Guid.NewGuid().ToString("N"), false, 0, null, CancellationToken.None);
    }

    private SandboxScheduledJobExecutor SandboxExecutor(ETL_SQL.Orchestrator.Storage.RelationalJobHistoryStore? store = null)
    {
        var keys = Path.Combine(_root, "keys");
        Directory.CreateDirectory(keys);
        var key = Path.Combine(keys, $"{Tenant}.key");
        if (!File.Exists(key))
            File.WriteAllBytes(key, System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));

        var artifacts = new FileSystemImmutableSandboxArtifactStore(
            new ImmutableSandboxArtifactStoreOptions { RootPath = Path.Combine(_root, "artifacts") });
        var provider = new DockerSandboxExecutionProvider(new DockerSandboxExecutionOptions
        {
            Mode = DockerSandboxMode.Standard,
            Image = DockerSandboxEnvironment.Image,
            LocalImageId = DockerSandboxEnvironment.ImageId,
            Runtime = DockerSandboxEnvironment.StandardRuntime,
            HostPolicyVersion = "docker-runc-standard",
            SessionRoot = Path.Combine(_root, "sessions"),
            MachineKeyRoot = keys,
            Entrypoint = "/app/etl-sql"
        }, new ProcessSandboxCommandRunner(), artifacts);
        var policies = new SandboxWorkloadPolicyResolver(new SandboxWorkloadPolicyCatalog
        {
            Profiles = new Dictionary<string, SandboxExecutionProfile>
            {
                ["standard"] = new()
                {
                    PoolId = PoolId,
                    IsolationTier = SandboxIsolationTier.Standard,
                    Limits = new SandboxResourceLimits
                    {
                        MaxDuration = TimeSpan.FromMinutes(5),
                        MaxMemoryBytes = 512 * 1024 * 1024,
                        MaxScratchBytes = 32 * 1024 * 1024,
                        MaxProcesses = 64,
                        MaxCpuCores = 2,
                        MaxConnectorConcurrency = 8
                    }
                }
            },
            Tenants = new Dictionary<string, SandboxTenantAdmissionPolicy>
            {
                [Tenant] = new()
                {
                    DefaultProfile = "standard",
                    AllowedProfiles = ["standard"],
                    Weight = 1,
                    MaxConcurrentAttempts = 2,
                    MaxQueuedAttempts = 2
                }
            }
        });
        return new SandboxScheduledJobExecutor(
            new SandboxScheduledJobExecutorOptions { PolicyVersion = "policy-v1", BindingVersion = "binding-v1" },
            new SandboxTenantContextResolver(null),
            policies,
            artifacts,
            new SandboxExecutionCoordinator(
                new FileSystemSandboxWorkspaceProvider(
                    new FileSystemSandboxWorkspaceOptions { RootPath = Path.Combine(_root, "workspaces") }),
                new FairShareSandboxAdmissionController(new SandboxAdmissionControllerOptions
                {
                    PoolCapacities = new Dictionary<string, int>(StringComparer.Ordinal) { [PoolId] = 4 }
                })),
            provider, store);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (!Directory.Exists(_root)) return Task.CompletedTask;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }
}
