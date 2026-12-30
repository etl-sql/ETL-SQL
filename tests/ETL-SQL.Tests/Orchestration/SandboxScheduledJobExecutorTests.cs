using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Execution;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

public sealed class SandboxScheduledJobExecutorTests : IDisposable
{
    [Fact]
    public async Task SubmittedIdentityIsSnapshottedAndBoundToTheTenant()
    {
        var provider = new CapturingProvider(new ScriptExecutionResult(true, 0));
        var executor = CreateExecutor(provider, "tenant-a");
        var identity = new ETL_SQL.Core.Governance.ExecutionIdentity
        {
            EffectiveUser = "learner",
            RealUser = "user:learner",
            TenantId = "tenant-a",
            IsAdmin = false,
            Roles = ["Publisher"],
            Groups = ["Learners"],
            Scopes = ["reports:execute"]
        };
        await executor.ExecuteAsync(Job("tenant-a"), "history-12", 1, "session-identity", false, 0, null, default, identity);
        var carried = Assert.IsType<ETL_SQL.Core.Governance.ExecutionIdentity>(provider.Request!.ExecutionIdentity);
        Assert.NotSame(identity, carried);
        Assert.Equal("learner", carried.EffectiveUser);
        Assert.True(carried.EffectiveHasRole("Publisher"));
        Assert.True(carried.EffectiveHasGroup("Learners"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => executor.ExecuteAsync(
            Job("tenant-a"), "history-13", 1, "session-foreign", false, 0, null, default, identity with { TenantId = "tenant-b" }));
    }

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"etlsql-scheduled-sandbox-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("SELECT get_job_state('cursor');")]
    [InlineData("SELECT SET_JOB_STATE('cursor', '42');")]
    [InlineData("SELECT * INTO #x FROM source WITH (WATERMARK = 'id');")]
    [Trait("CompatBreak", "0.25")]
    public async Task StatefulJobRequiresAnIdentityForItsTenant(string script)
    {
        var provider = new CapturingProvider(new ScriptExecutionResult(true, 1));
        var executor = CreateExecutor(provider, "tenant-a");
        var job = Job("tenant-a") with { Id = new JobId("job-a"), Script = script };
        var result = await executor.ExecuteAsync(job, "history-42", 1, "session-a", false, 0, null, default);
        Assert.False(result.Success);
        Assert.Contains("identity", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(provider.Request);
    }

    [Fact]
    public async Task StatelessJobCanMentionStateInTextAndComments()
    {
        var provider = new CapturingProvider(new ScriptExecutionResult(true, 1));
        var executor = CreateExecutor(provider, "tenant-a");
        var job = Job("tenant-a") with { Script = "CREATE TABLE #source (watermark INT); SELECT 1 AS id, watermark = 42 FROM #source; PRINT 'GET_JOB_STATE(''cursor'')'; -- SET_JOB_STATE('k', 'v')" };
        var result = await executor.ExecuteAsync(job, "history-42", 1, "session-a", false, 0, null, default);
        Assert.True(result.Success);
        Assert.NotNull(provider.Request);
    }

    [Fact]
    public async Task StatefulJobCannotSucceedOnProviderWithoutStateExchange()
    {
        var provider = new CapturingProvider(new ScriptExecutionResult(true, 1));
        var executor = CreateExecutor(provider, hostTenant: "tenant-a");
        var job = Job("tenant-a") with
        {
            Id = new JobId("job-a"),
            Script = "SELECT SET_JOB_STATE('cursor', '42');"
        };

        var result = await executor.ExecuteAsync(
            job, "history-42", 1, "session-a", false, 0, null, default,
            new ETL_SQL.Core.Governance.ExecutionIdentity
            {
                EffectiveUser = "learner",
                RealUser = "user:learner",
                TenantId = "tenant-a",
                IsAdmin = false
            });

        Assert.False(result.Success);
        Assert.Contains("state", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(provider.Request);
    }

    [Fact]
    public async Task JobBindingAndServerPolicyReachProviderWithImmutableArtifactAndAdmission()
    {
        var provider = new CapturingProvider(new ScriptExecutionResult(true, 19, SessionId: "session-a"));
        var executor = CreateExecutor(provider, hostTenant: "tenant-a");
        var job = Job("tenant-a");

        var result = await executor.ExecuteAsync(
            job, "history-42", 2, "session-a", true, 11,
            new Dictionary<string, string> { ["region"] = "west" }, default);

        Assert.True(result.Success);
        Assert.Equal(19, result.RowsProcessed);
        var request = Assert.IsType<SandboxWorkloadRequest>(provider.Request);
        Assert.Equal("tenant-a", request.Assignment.Tenant.Tenant.Value);
        Assert.Equal(TenantContextOrigin.HostFixed, request.Assignment.Tenant.Origin);
        Assert.Equal("history-42", request.Assignment.RunId);
        Assert.Equal("attempt-2", request.Assignment.AttemptId);
        Assert.Equal(SandboxIsolationTier.Dedicated, request.RequiredIsolationTier);
        Assert.Equal("dedicated-tenant-a", request.AdmissionPolicy.PoolId);
        Assert.StartsWith("sha256-", request.ArtifactId, StringComparison.Ordinal);
        Assert.StartsWith("sha256:", request.ArtifactHash, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(request.AdmissionId));
        Assert.True(request.ResumeFromCheckpoint);
        Assert.Equal("session-a", request.CheckpointHandle);
        Assert.Equal("west", request.VariableOverrides["region"]);
        Assert.False(Directory.Exists(provider.WorkspaceRoot));
    }

    [Fact]
    public async Task HostFixedTenantCannotBeReplacedByPersistedForeignJobBinding()
    {
        var provider = new CapturingProvider(new ScriptExecutionResult(true, 0));
        var executor = CreateExecutor(provider, hostTenant: "tenant-a");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => executor.ExecuteAsync(
            Job("tenant-b"), "history-1", 1, "session-a", false, 0, null, default));

        Assert.Null(provider.Request);
    }

    [Theory]
    [InlineData(SandboxTerminalStatus.Cancelled, true, false, true)]
    [InlineData(SandboxTerminalStatus.Ambiguous, false, true, false)]
    public async Task OutcomeTerminalStatus_CancelledAndAmbiguous_ArePreservedOnResult(
        SandboxTerminalStatus status,
        bool expectedCancelled,
        bool expectedAmbiguous,
        bool expectedRetryAllowed)
    {
        var provider = new CapturingProvider(
            new ScriptExecutionResult(false, 0, "terminal", TotalSpillReadBytes: 512, TotalSpilledBytes: 1024, CountersAvailable: false),
            status);
        var executor = CreateExecutor(provider, hostTenant: "tenant-a");

        var result = await executor.ExecuteAsync(
            Job("tenant-a"), "history-43", 1, "session-status", false, 0, null, default);

        Assert.False(result.Success);
        Assert.Equal(expectedCancelled, result.WasCancelled);
        Assert.Equal(expectedAmbiguous, result.IsAmbiguous);
        Assert.Equal(expectedRetryAllowed, result.RetryAllowed);
        Assert.False(result.CountersAvailable);
        Assert.Equal(512, result.TotalSpillReadBytes);
        Assert.Equal(1024, result.TotalSpilledBytes);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("stale")]
    [InlineData("failed")]
    [InlineData("missing")]
    [InlineData("refused")]
    public async Task StatefulRunsOnlyCommitSuccessfulCurrentResults(string mode)
    {
        Directory.CreateDirectory(_root);
        var store = new SQLiteJobHistoryStore(Path.Combine(_root, "state.db"));
        await store.InitializeAsync();
        var definition = Job("tenant-a") with { Script = "SELECT SET_JOB_STATE('cursor', '42');" };
        await store.SaveJobAsync(definition);
        var job = (await store.GetJobAsync("tenant-a", definition.Name))!;
        await store.SetJobStateAsync(job.Id, "cursor", "41");
        var provider = new CapturingProvider(new ScriptExecutionResult(mode != "failed", 1),
            mode == "failed" ? SandboxTerminalStatus.Failed : SandboxTerminalStatus.Succeeded)
        {
            Exchange = async snapshot =>
            {
                Assert.Equal("41", Assert.Single(snapshot.Entries).Value);
                if (mode == "stale") await store.SetJobStateAsync(job.Id, "cursor", "99");
                return mode == "missing" ? null : WorkerJobStateDelta.TryCreate(snapshot.BaseRevision,
                    [new("cursor", "42"), new("second", "saved")]);
            }
        };
        var executor = CreateExecutor(provider, "tenant-a", store);
        using var scope = ETL_SQL.Core.Execution.Effects.HostedExecution.Enter(job.Id, jobStateRefused: mode == "refused");
        var result = await executor.ExecuteAsync(job, "history-42", 1, "session-a", false, 0, null, default,
            new ETL_SQL.Core.Governance.ExecutionIdentity
            {
                EffectiveUser = "learner",
                RealUser = "user:learner",
                TenantId = "tenant-a",
                IsAdmin = false
            });
        if (mode == "refused") Assert.Null(provider.Request);
        else Assert.NotNull(provider.Request?.State);
        Assert.Equal(mode == "success", result.Success);
        Assert.Equal(mode switch { "success" => "42", "stale" => "99", _ => "41" }, await store.GetJobStateAsync(job.Id, "cursor"));
        Assert.Equal(mode == "success" ? "saved" : null, await store.GetJobStateAsync(job.Id, "second"));
        if (provider.Request != null) Assert.False(Directory.Exists(provider.WorkspaceRoot));

    }

    private SandboxScheduledJobExecutor CreateExecutor(CapturingProvider provider, string hostTenant, RelationalJobHistoryStore? store = null)
    {
        var workspace = new FileSystemSandboxWorkspaceProvider(
            new FileSystemSandboxWorkspaceOptions { RootPath = Path.Combine(_root, "workspaces") });
        var admissions = new FairShareSandboxAdmissionController(
            new SandboxAdmissionControllerOptions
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
        return new SandboxScheduledJobExecutor(
            new SandboxScheduledJobExecutorOptions
            {
                PolicyVersion = "policy-v1",
                BindingVersion = "binding-v1"
            },
            new SandboxTenantContextResolver(hostTenant),
            policies,
            new FileSystemImmutableSandboxArtifactStore(
                new ImmutableSandboxArtifactStoreOptions { RootPath = Path.Combine(_root, "artifacts") }),
            new SandboxExecutionCoordinator(workspace, admissions),
            provider, store);
    }

    private static JobDefinition Job(string tenant) => new(
        "job-a", "PRINT 'sandbox';", 1, "HOUR", null, null, null,
        Options: "{\"SandboxProfile\":\"dedicated\"}", TenantId: tenant);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class CapturingProvider(
        ScriptExecutionResult result,
        SandboxTerminalStatus status = SandboxTerminalStatus.Succeeded) : ISandboxExecutionProvider
    {
        public Func<WorkerJobState, Task<WorkerJobStateDelta?>>? Exchange { get; init; }
        public bool SupportsJobState => Exchange != null;
        public SandboxWorkloadRequest? Request { get; private set; }
        public string WorkspaceRoot { get; private set; } = string.Empty;

        public Task<ISandboxAttempt> PrepareAsync(
            SandboxWorkloadRequest request,
            SandboxWorkspaceAssignment workspace,
            CancellationToken cancellationToken)
        {
            Request = request;
            WorkspaceRoot = workspace.RootPath;
            return Task.FromResult<ISandboxAttempt>(new Attempt(result, status, request.State, Exchange));
        }

        private sealed class Attempt(ScriptExecutionResult result, SandboxTerminalStatus status, WorkerJobState? state, Func<WorkerJobState, Task<WorkerJobStateDelta?>>? exchange) : ISandboxAttempt
        {
            public SandboxProviderEvidence Evidence { get; } = new(
                "fake", "1", "runsc", SandboxIsolationTier.Dedicated,
                "sha256:" + new string('a', 64), "host-policy-v1");

            public async Task<SandboxExecutionOutcome> RunAsync(CancellationToken cancellationToken) =>
                new(status, status == SandboxTerminalStatus.Succeeded ? 0 : 1, result.ErrorMessage, result)
                {
                    EnvelopeRead = true,
                    StateDelta = state == null ? null : await exchange!(state)
                };

            public Task DestroyAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
