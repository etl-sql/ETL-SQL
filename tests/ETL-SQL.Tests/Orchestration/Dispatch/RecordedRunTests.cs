using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Orchestrator.Execution;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// durable dispatch c4b: an in-process hosted run records its effects in the attempt's register, which
/// is sealed only after the run's session, connections and transactions are disposed. The summary comes
/// from the executing process, never from the run's output.
/// </summary>
public sealed class RecordedRunTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql-recorded-{Guid.NewGuid():N}");

    public RecordedRunTests() => Directory.CreateDirectory(_root);

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException ex)
        {
            // Cleanup must not fail a test whose assertions already ran; leave a trace of what was left.
            System.Diagnostics.Trace.WriteLine($"Recorded-run temp directory not removed: {ex.Message}");
        }
        return ValueTask.CompletedTask;
    }

    private string Dir => _root.Replace('\\', '/');

    private ServiceProvider Services() => (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(
        ETL_SQL.TestSupport.TrustedLocalHost.Declared(new Dictionary<string, string?>
        {
            ["Orchestrator:DatabasePath"] = Path.Combine(_root, "orch.db"),
            ["Session:Root"] = Path.Combine(_root, "sessions"),
            ["Session:PersistenceDefault"] = "false",
        }));

    private static ScriptExecutorAdapter Adapter(ServiceProvider services) =>
        Assert.IsType<ScriptExecutorAdapter>(services.GetRequiredService<IScriptExecutor>());

    [Fact]
    public async Task ARecordedRunReturnsTheSealedSummaryAndKeepsNoSession()
    {
        await using var services = Services();
        var adapter = Adapter(services);
        var register = new EffectRegister();

        var result = await adapter.ExecuteRecordedAsync($"CREATE DIRECTORY '{Dir}/out';", "recorded", register,
            CancellationToken.None, "Recorded", 0, null, null);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(register.IsSealed);
        var summary = Assert.IsType<EffectRegisterSummary>(result.EffectSummary);
        Assert.Equal(register.Summary(), summary);
        // Exactly the script's one effect: the adapter's lineage bookkeeping is not counted.
        Assert.Equal(1, summary.Completed);
        Assert.Equal(EffectAmbiguity.None, EffectRegisterSummary.Assess(summary));
        Assert.Null(adapter.LastEvaluator);
        Assert.Null(MutationGuard.Current);
    }

    [Fact]
    public async Task AFailedRecordedRunIsSealedWithWhatItDidBeforeFailing()
    {
        await using var services = Services();
        var adapter = Adapter(services);
        var register = new EffectRegister();

        var result = await adapter.ExecuteRecordedAsync(
            $"CREATE DIRECTORY '{Dir}/out';\nTHROW 50001, 'stop here', 1;", "failed", register,
            CancellationToken.None, "Failed", 0, null, null);

        Assert.False(result.Success);
        Assert.True(register.IsSealed);
        var summary = Assert.IsType<EffectRegisterSummary>(result.EffectSummary);
        Assert.Equal(1, summary.Completed);
        Assert.Null(adapter.LastEvaluator);
    }

    [Fact]
    public async Task AnOpenTransactionIsRolledBackBeforeTheRegisterIsSealed()
    {
        await using var services = Services();
        var adapter = Adapter(services);
        var register = new EffectRegister();
        var database = $"{Dir}/t.db";

        var result = await adapter.ExecuteRecordedAsync($"""
            CREATE CONNECTION db AS SQLITE(DATABASE='{database}');
            EXECUTE db
            BEGIN
                CREATE TABLE t(x INTEGER);
            END
            BEGIN TRANSACTION;
            EXEC ('INSERT INTO t VALUES (1)') AT db;
            """, "open-tx", register, CancellationToken.None, "OpenTransaction", 0, null, null);

        Assert.True(result.Success, result.ErrorMessage);
        var summary = Assert.IsType<EffectRegisterSummary>(result.EffectSummary);
        Assert.Equal(1, summary.RolledBack);
        Assert.Equal(0, summary.Uncertain);
        Assert.Contains(register.Entries(), entry => entry.Outcome == EffectOutcome.RolledBack);
    }

    [Fact]
    public async Task AFailedRunsOpenTransactionIsRolledBackBeforeTheRegisterIsSealed()
    {
        await using var services = Services();
        var adapter = Adapter(services);
        var register = new EffectRegister();
        var database = $"{Dir}/t.db";

        var result = await adapter.ExecuteRecordedAsync($"""
            CREATE CONNECTION db AS SQLITE(DATABASE='{database}');
            EXECUTE db
            BEGIN
                CREATE TABLE t(x INTEGER);
            END
            BEGIN TRANSACTION;
            EXEC ('INSERT INTO t VALUES (1)') AT db;
            THROW 50001, 'stop inside the transaction', 1;
            """, "failed-tx", register, CancellationToken.None, "FailedTransaction", 0, null, null);

        Assert.False(result.Success);
        var summary = Assert.IsType<EffectRegisterSummary>(result.EffectSummary);
        Assert.Equal(1, summary.RolledBack);
        Assert.Equal(0, summary.Uncertain);
        Assert.Equal(0, summary.BegunAfterSeal);
    }

    // A script failure is caught inside the session; the adapter's own failure path (here, a host not
    // declared as a trusted domain) must seal the register as well, so the attempt has a summary.
    [Fact]
    public async Task ARecordedRunTheHostRefusesIsSealedWithNothingBegun()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(new Dictionary<string, string?>
        {
            ["Orchestrator:DatabasePath"] = Path.Combine(_root, "orch.db"),
            ["Session:Root"] = Path.Combine(_root, "sessions"),
        });
        var adapter = Adapter(services);
        var register = new EffectRegister();

        var result = await adapter.ExecuteRecordedAsync($"CREATE DIRECTORY '{Dir}/refused';", "refused", register,
            CancellationToken.None, "Refused", 0, null, null);

        Assert.False(result.Success);
        Assert.True(register.IsSealed);
        var summary = Assert.IsType<EffectRegisterSummary>(result.EffectSummary);
        Assert.Equal(0, summary.Begun + summary.Completed + summary.Uncertain);
        Assert.False(Directory.Exists(Path.Combine(_root, "refused")));
    }

    [Fact]
    public async Task AnOrdinaryRunRecordsNothingAndKeepsItsSession()
    {
        await using var services = Services();
        var adapter = Adapter(services);

        var result = await adapter.ExecuteTextAsync($"CREATE DIRECTORY '{Dir}/plain';", "plain", jobName: "Plain");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Null(result.EffectSummary);
        Assert.NotNull(adapter.LastEvaluator);
        await adapter.DisposeAsync();
    }
}
