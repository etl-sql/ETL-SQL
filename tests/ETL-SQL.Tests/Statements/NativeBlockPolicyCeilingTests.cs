using System.Runtime.CompilerServices;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Orchestrator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>
/// NT04 tests: signed organization policy can cap Engine:MaxNativeBlockTimeoutSeconds and
/// Engine:MaxNativeBlockRetries, with the lower of local and policy winning before any SQL is sent.
/// </summary>
public sealed class NativeBlockPolicyCeilingTests : IDisposable
{
    public void Dispose() => EnterprisePolicyRuntime.SetCurrent(EffectiveEnterprisePolicy.Standalone);

    private sealed class SpyDatabaseSource : IDatabaseSource
    {
        public int ExecuteCalls { get; private set; }
        public RawSqlExecutionOptions? LastOptions { get; private set; }

        public string ConnectionString => "spy://local";
        public string Dialect => "SQLITE";
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect => TestDialects.Of(Dialect);
        public bool SupportsSqlPushdown => true;
        public string Path => "";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "SQLITE";
        public object? Snapshot() => null;
        public void Restore(object? state) { }
        public IDataSource WithTable(string tableName) => this;
        public Task<string> GetVersionAsync() => Task.FromResult("1.0");
        public HashSet<string> GetSupportedFunctions() => [];
        public Task<IEnumerable<string>> GetViewsAsync() => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetTablesAsync() => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult(Enumerable.Empty<string>());
        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => AsyncEnumerable.Empty<DataTable>();
        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => Task.CompletedTask;
        public Task<bool> ExistsAsync() => Task.FromResult(true);
        public Task<bool> DeleteAsync() => Task.FromResult(false);
        public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
            ExecuteRawSql(sql, parameters, new RawSqlExecutionOptions(), CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            RawSqlExecutionOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ExecuteCalls++;
            LastOptions = options;
            var dt = new DataTable { ResultSetIndex = 0 };
            dt.SetColumns(["ok"]);
            var row = dt.NewRow();
            row[0] = 1m;
            await dt.AddRowAsync(row);
            yield return dt;
        }
    }

    private static Evaluator CreateEvaluator(Dictionary<string, string?>? localSettings = null)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(localSettings ?? [])
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<ETL_SQL.Common.ILogger>(NullLogger.Instance);
        services.AddLogging();
        services.AddEtlSqlEngine(config);
        return services.BuildServiceProvider().GetRequiredService<Evaluator>();
    }

    private static EffectiveEnterprisePolicy EnrolledPolicy(int? maxTimeoutSeconds = null, int? maxRetries = null)
    {
        var doc = new OrganizationPolicyDocument
        {
            Execution = new ExecutionPolicySection
            {
                MaxNativeBlockTimeoutSeconds = maxTimeoutSeconds,
                MaxNativeBlockRetries = maxRetries,
            }
        };
        return new EffectiveEnterprisePolicy(
            true, true, "Live", "v1", "hash",
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow,
            doc, EnterprisePolicyConfiguration.Flatten(doc.ToPolicyValues()));
    }

    [Fact]
    public void PolicySchema_ExecutionSection_ParsesAndValidatesNativeBlockCeilings()
    {
        var doc = OrganizationPolicySchema.ParseAndValidateJson("""
            {
              "schemaVersion": "1.0",
              "execution": {
                "maxNativeBlockTimeoutSeconds": 120,
                "maxNativeBlockRetries": 1
              }
            }
            """);

        Assert.Equal(120, doc.Execution.MaxNativeBlockTimeoutSeconds);
        Assert.Equal(1, doc.Execution.MaxNativeBlockRetries);

        var values = doc.ToPolicyValues();
        Assert.Equal(120, values["Engine:MaxNativeBlockTimeoutSeconds"]);
        Assert.Equal(1, values["Engine:MaxNativeBlockRetries"]);

        // Zero retries is valid (disables opt-in retry).
        var zeroRetries = OrganizationPolicySchema.Validate(new OrganizationPolicyDocument
        {
            Execution = new ExecutionPolicySection { MaxNativeBlockRetries = 0 }
        });
        Assert.True(zeroRetries.IsValid);

        // Non-positive timeout or negative retries are invalid.
        var badTimeout = OrganizationPolicySchema.Validate(new OrganizationPolicyDocument
        {
            Execution = new ExecutionPolicySection { MaxNativeBlockTimeoutSeconds = 0 }
        });
        Assert.False(badTimeout.IsValid);

        var badRetries = OrganizationPolicySchema.Validate(new OrganizationPolicyDocument
        {
            Execution = new ExecutionPolicySection { MaxNativeBlockRetries = -1 }
        });
        Assert.False(badRetries.IsValid);
    }

    [Fact]
    public void GovernancePolicyRegistry_RegistersNativeBlockCeilings()
    {
        var registry = GovernancePolicyRegistry.CreateDefault();

        var timeoutDef = registry.GetRequired("Engine:MaxNativeBlockTimeoutSeconds");
        Assert.Equal(GovernancePolicyScope.Execution, timeoutDef.Scope);
        Assert.Equal(GovernancePolicyClassification.Constrained, timeoutDef.Classification);
        Assert.Equal(GovernancePolicyValueKind.Integer, timeoutDef.ValueKind);
        Assert.Equal(3600, timeoutDef.DefaultValue);
        Assert.Equal(1, timeoutDef.MinimumValue);

        var retriesDef = registry.GetRequired("Engine:MaxNativeBlockRetries");
        Assert.Equal(GovernancePolicyScope.Execution, retriesDef.Scope);
        Assert.Equal(GovernancePolicyClassification.Constrained, retriesDef.Classification);
        Assert.Equal(GovernancePolicyValueKind.Integer, retriesDef.ValueKind);
        Assert.Equal(3, retriesDef.DefaultValue);
        Assert.Equal(0, retriesDef.MinimumValue);
    }

    [Fact]
    public async Task PolicyTimeoutCeilingBelowLocal_RefusesBlockBeforeAnySqlIsSent()
    {
        EnterprisePolicyRuntime.SetCurrent(EnrolledPolicy(maxTimeoutSeconds: 30));

        var eval = CreateEvaluator(new Dictionary<string, string?>
        {
            ["Engine:MaxNativeBlockTimeoutSeconds"] = "600"
        });
        var spy = new SpyDatabaseSource();
        eval.Connections["db"] = spy;

        var ex = await Assert.ThrowsAsync<OperationPolicyDeniedException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXECUTE db INTO #out OPTION (TIMEOUT_SECONDS = 60) BEGIN
                SELECT 1;
            END;
            """)));

        Assert.Equal("Engine:MaxNativeBlockTimeoutSeconds", ex.Decision.PolicyKey);
        Assert.Contains("30", ex.Message);
        Assert.Equal(0, spy.ExecuteCalls);
    }

    [Fact]
    public async Task PolicyRetryCeilingBelowLocal_RefusesExecAtBeforeAnySqlIsSent()
    {
        EnterprisePolicyRuntime.SetCurrent(EnrolledPolicy(maxRetries: 1));

        var eval = CreateEvaluator(new Dictionary<string, string?>
        {
            ["Engine:MaxNativeBlockRetries"] = "5"
        });
        var spy = new SpyDatabaseSource();
        eval.Connections["db"] = spy;

        var ex = await Assert.ThrowsAsync<OperationPolicyDeniedException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXEC ('SELECT 1') AT db INTO #out OPTION (RETRY = 2);
            """)));

        Assert.Equal("Engine:MaxNativeBlockRetries", ex.Decision.PolicyKey);
        Assert.Contains("1", ex.Message);
        Assert.Equal(0, spy.ExecuteCalls);
    }

    [Fact]
    public async Task PolicyZeroRetries_DisablesOptInRetryButAllowsZero()
    {
        EnterprisePolicyRuntime.SetCurrent(EnrolledPolicy(maxRetries: 0));

        var eval = CreateEvaluator();
        var spy = new SpyDatabaseSource();
        eval.Connections["db"] = spy;

        await Assert.ThrowsAsync<OperationPolicyDeniedException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXECUTE db INTO #out OPTION (RETRY = 1) BEGIN
                SELECT 1;
            END;
            """)));
        Assert.Equal(0, spy.ExecuteCalls);

        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE db INTO #out OPTION (RETRY = 0) BEGIN
                SELECT 1;
            END;
            """));
        Assert.Equal(1, spy.ExecuteCalls);
    }

    [Fact]
    public async Task LocalCeilingBelowPolicy_LowerLocalCeilingStillWins()
    {
        EnterprisePolicyRuntime.SetCurrent(EnrolledPolicy(maxTimeoutSeconds: 300, maxRetries: 3));

        var eval = CreateEvaluator(new Dictionary<string, string?>
        {
            ["Engine:MaxNativeBlockTimeoutSeconds"] = "20",
            ["Engine:MaxNativeBlockRetries"] = "1"
        });
        var spy = new SpyDatabaseSource();
        eval.Connections["db"] = spy;

        var timeoutEx = await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXECUTE db INTO #out OPTION (TIMEOUT_SECONDS = 45) BEGIN
                SELECT 1;
            END;
            """)));
        Assert.Contains("Engine:MaxNativeBlockTimeoutSeconds", timeoutEx.Message);
        Assert.Equal(0, spy.ExecuteCalls);

        var retryEx = await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXECUTE db INTO #out OPTION (RETRY = 2) BEGIN
                SELECT 1;
            END;
            """)));
        Assert.Contains("Engine:MaxNativeBlockRetries", retryEx.Message);
        Assert.Equal(0, spy.ExecuteCalls);
    }

    [Fact]
    public async Task WithinBothCeilings_ExecutesAndPropagatesTimeout()
    {
        EnterprisePolicyRuntime.SetCurrent(EnrolledPolicy(maxTimeoutSeconds: 45, maxRetries: 2));

        var eval = CreateEvaluator(new Dictionary<string, string?>
        {
            ["Engine:MaxNativeBlockTimeoutSeconds"] = "120",
            ["Engine:MaxNativeBlockRetries"] = "3"
        });
        var spy = new SpyDatabaseSource();
        eval.Connections["db"] = spy;

        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE db INTO #out OPTION (TIMEOUT_SECONDS = 45, RETRY = 2) BEGIN
                SELECT 1;
            END;
            """));

        Assert.Equal(1, spy.ExecuteCalls);
        Assert.Equal(45, spy.LastOptions?.TimeoutSeconds);
    }
}
