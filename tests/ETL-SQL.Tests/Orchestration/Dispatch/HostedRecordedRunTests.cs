using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// durable dispatch c4 V-PATH: a hosted attempt runs in process only through <see cref="HostedRecordedRun"/>. The executor is
/// selected before AUTH and created inside the grant, the exact admitted bytes run, and the outcome is accounted from
/// the register sealed in this process.
/// </summary>
public sealed class HostedRecordedRunTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql-hosted-run-{Guid.NewGuid():N}");

    public HostedRecordedRunTests() => Directory.CreateDirectory(_root);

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
            System.Diagnostics.Trace.WriteLine($"Hosted-run temp directory not removed: {ex.Message}");
        }
        return ValueTask.CompletedTask;
    }

    private string Dir => _root.Replace('\\', '/');

    /// <summary>Reads one integer column straight from a SQLite file, outside the engine.</summary>
    private static async Task<long[]> SqliteValuesAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var values = new List<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) values.Add(reader.GetInt64(0));
        return values.ToArray();
    }

    private ServiceProvider Services() => (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(
        ETL_SQL.TestSupport.TrustedLocalHost.Declared(new Dictionary<string, string?>
        {
            ["Orchestrator:DatabasePath"] = Path.Combine(_root, "orch.db"),
            ["Session:Root"] = Path.Combine(_root, "sessions"),
            ["Session:PersistenceDefault"] = "false",
        }));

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
        var binding = new ScriptBinding(ArtifactBinding.ComposeDigest(bytes, new ArtifactBinding(includes)), bytes.Length, "r1-in-process");
        var job = await env.CreateJobAsync("v-path-" + Guid.NewGuid().ToString("N")[..8]);
        var fence = await env.LeaseAsync(job);
        var outcome = await env.Store.AdmitAsync(new AdmitRequest(
            Guid.NewGuid().ToString("N"), "user:alice", "run-now", binding, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node);
        Assert.True(outcome.Kind == DispatchOutcomeKind.Acknowledged, outcome + " " + outcome.Error);
        return (outcome.Value!.AttemptId, bytes, binding);
    }

    private static HostedRecordedRun Run(DispatchTestEnvironment env, Func<string, string?, ResolvedInclude?>? resolve = null,
        int registerCapacity = EffectRegister.DefaultCapacity) =>
        new(env.Store, new HostedAdmission(env.Store, env.Node, _ => null, resolve), "node-a#1", registerCapacity);

    /// <summary>Resolves an absolute file target the way the run does, reading its current text.</summary>
    private static ResolvedInclude? FromDisk(string target, string? includedFrom) =>
        File.Exists(target) ? new(Path.GetFullPath(target), File.ReadAllText(target)) : null;

    private string WriteScript(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static BoundArtifact Bound(string path, string text) => new(Path.GetFullPath(path), ArtifactBinding.DigestOf(text));

    private static Func<ScriptExecutorAdapter> ExecutorFrom(ServiceProvider services) =>
        () => Assert.IsType<ScriptExecutorAdapter>(services.GetRequiredService<ETL_SQL.Core.IScriptExecutor>());

    private static readonly HostedRunRequest Request = new("V-PATH", null, null);

    private static Task<string?> AttemptTextAsync(DispatchTestEnvironment env, string column, string attemptId) =>
        env.TextAsync($"SELECT {column} FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attemptId));

    private static Task<string?> ProducerTextAsync(DispatchTestEnvironment env, string column, string attemptId) =>
        env.TextAsync($"SELECT {column} FROM producers WHERE attempt_id = @a;", ("@a", attemptId));

    [Fact]
    public async Task ASettledSuccessIsRecordedAsSucceededAndItsProducerSetCloses()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var (attemptId, script, binding) = await AdmitAsync(env, $"CREATE DIRECTORY '{Dir}/made';");

        var outcome = await Run(env).RunAsync(attemptId, binding, script, ExecutorFrom(services), Request);

        Assert.Equal(HostedAdmissionStatus.Ran, outcome.Admission.Status);
        Assert.True(outcome.Admission.Value!.Success, outcome.Admission.Value.ErrorMessage);
        Assert.Equal(EffectAmbiguity.None, outcome.Ambiguity);
        Assert.True(Directory.Exists(Path.Combine(_root, "made")));
        Assert.Equal("Succeeded", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(nameof(TerminalEvidenceClass.Tte1Success), await AttemptTextAsync(env, "terminal_reason", attemptId));
        Assert.Equal(HostedRecordedRun.InProcessProducerKind, await ProducerTextAsync(env, "producer_kind", attemptId));
        Assert.Equal("Retired", await ProducerTextAsync(env, "local_state", attemptId));
        Assert.Equal("Complete", await ProducerTextAsync(env, "handoff_accounting", attemptId));
        Assert.Equal(DispatchOutcomeKind.Acknowledged, outcome.ProducerSetClosure!.Kind);
        Assert.Equal("1", await AttemptTextAsync(env, "producer_set_closed", attemptId));
    }

    [Fact]
    public async Task ASettledFailureIsAnAccountedFailureNotAHold()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var (attemptId, script, binding) = await AdmitAsync(env, $"CREATE DIRECTORY '{Dir}/made';\nTHROW 50001, 'stop here', 1;");

        var outcome = await Run(env).RunAsync(attemptId, binding, script, ExecutorFrom(services), Request);

        Assert.False(outcome.Admission.Value!.Success);
        Assert.Equal(EffectAmbiguity.None, outcome.Ambiguity);
        Assert.Equal("Failed", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(nameof(TerminalEvidenceClass.Tte4AccountedFailure), await AttemptTextAsync(env, "terminal_reason", attemptId));
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM holds;"));
    }

    [Fact]
    public async Task AnUncertainEffectHoldsTheAttemptAsAmbiguous()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var (attemptId, script, binding) = await AdmitAsync(env, $"""
            CREATE CONNECTION db AS SQLITE(DATABASE='{Dir}/t.db');
            EXECUTE db
            BEGIN
                CREATE TABLE t(x INTEGER PRIMARY KEY);
            END
            EXEC ('INSERT INTO t VALUES (1)') AT db;
            EXEC ('INSERT INTO t VALUES (1)') AT db;
            """);

        var outcome = await Run(env).RunAsync(attemptId, binding, script, ExecutorFrom(services), Request);

        Assert.False(outcome.Admission.Value!.Success);
        Assert.Equal(EffectAmbiguity.Uncertain, outcome.Ambiguity & EffectAmbiguity.Uncertain);
        Assert.Equal("Ambiguous", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds;"));
        Assert.Null(await env.TextAsync("SELECT result_sha256 FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", attemptId)));
    }

    // More sends than the register holds: the send past capacity never happens, the run is not settled, and its hold
    // says why.
    [Fact]
    public async Task ARunPastTheRegistersCapacityIsHeldAsOverflowed()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var (attemptId, script, binding) = await AdmitAsync(env, $"""
            CREATE CONNECTION db AS SQLITE(DATABASE='{Dir}/o.db');
            EXEC ('CREATE TABLE t(x INTEGER)') AT db;
            EXEC ('INSERT INTO t VALUES (1)') AT db;
            EXEC ('INSERT INTO t VALUES (2)') AT db;
            """);

        var outcome = await Run(env, registerCapacity: 2).RunAsync(attemptId, binding, script, ExecutorFrom(services), Request);

        // CREATE TABLE and the first INSERT were recorded; the second INSERT was refused before it reached the database.
        Assert.False(outcome.Admission.Value!.Success);
        Assert.Contains("effect register is full", outcome.Admission.Value.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(new long[] { 1 }, await SqliteValuesAsync(Path.Combine(Dir, "o.db"), "SELECT x FROM t ORDER BY x;"));
        Assert.Equal(EffectAmbiguity.Overflowed, outcome.Ambiguity & EffectAmbiguity.Overflowed);
        Assert.Equal("Ambiguous", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(HostedRecordedRun.OverflowReason,
            await env.TextAsync("SELECT reason_code FROM holds WHERE attempt_id = @a;", ("@a", attemptId)));
        // An overflowed register cannot account for its handoffs, so the set stays open for an operator's T10-A.
        Assert.Null(outcome.Accounting);
        Assert.NotEqual(DispatchOutcomeKind.Acknowledged, outcome.ProducerSetClosure!.Kind);
    }

    [Fact]
    public async Task AnExecutorThatFaultsAfterAuthHoldsTheAttemptAndTheFaultPropagates()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, $"CREATE DIRECTORY '{Dir}/never';");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(env).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("executor could not start"), Request));

        Assert.Equal("Ambiguous", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds;"));
        Assert.False(Directory.Exists(Path.Combine(_root, "never")));
    }

    // Record 42 TTE-2: a script that cannot have had an effect fails without a hold, whatever stopped it.
    [Fact]
    public async Task AnExecutorFaultOnAnEffectFreeScriptIsAFailureWithoutAHold()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "DECLARE @n INT = 1;\nPRINT @n;");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(env).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("executor could not start"), Request));

        Assert.Equal("Failed", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(nameof(TerminalEvidenceClass.Tte2NoEffectFailure), await AttemptTextAsync(env, "terminal_reason", attemptId));
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM holds;"));
    }

    [Fact]
    public async Task AnUnsupportedRouteNeverCreatesTheExecutor()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, "RUN SCRIPT 'other.etlsql';");

        var outcome = await Run(env).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("must not be created"), Request);

        Assert.Equal(HostedAdmissionStatus.UnsupportedRoute, outcome.Admission.Status);
        Assert.Equal(EffectAmbiguity.Absent, outcome.Ambiguity);
        Assert.Null(outcome.Terminal);
        Assert.Equal("ClosedUndelivered", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM producers;"));
    }

    [Fact]
    public async Task ASubstitutedScriptTouchesNothing()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, _, binding) = await AdmitAsync(env, $"CREATE DIRECTORY '{Dir}/bound';");
        var substituted = Encoding.UTF8.GetBytes($"CREATE DIRECTORY '{Dir}/other';");

        var outcome = await Run(env).RunAsync(attemptId, binding, substituted,
            () => throw new InvalidOperationException("must not be created"), Request);

        Assert.Equal(HostedAdmissionStatus.ScriptMismatch, outcome.Admission.Status);
        Assert.Equal("Created", await AttemptTextAsync(env, "phase", attemptId));
        Assert.False(Directory.Exists(Path.Combine(_root, "other")));
    }

    // ---- Record 46a B-1..B-3: included scripts bound into the authorization ---------------------------------

    [Fact]
    public async Task ABoundIncludeRunsAndItsEffectsAreAccounted()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var includedText = $"CREATE DIRECTORY '{Dir}/from-include';";
        var included = WriteScript("included.etlsql", includedText);
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{included.Replace('\\', '/')}';", Bound(included, includedText));

        var outcome = await Run(env, FromDisk).RunAsync(attemptId, binding, script, ExecutorFrom(services), Request);

        Assert.True(outcome.Admission.Value!.Success, outcome.Admission.Value.ErrorMessage);
        Assert.True(Directory.Exists(Path.Combine(_root, "from-include")));
        Assert.Equal(1, outcome.Admission.Value.EffectSummary!.Completed);
        Assert.Equal("Succeeded", await AttemptTextAsync(env, "phase", attemptId));
        Assert.Null(ArtifactBinding.Current);
    }

    [Fact]
    public async Task AnIncludeChangedBeforeAdmissionTouchesNothing()
    {
        await using var env = await NewEnvironmentAsync();
        var admittedText = $"CREATE DIRECTORY '{Dir}/admitted';";
        var included = WriteScript("included.etlsql", admittedText);
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{included.Replace('\\', '/')}';", Bound(included, admittedText));
        File.WriteAllText(included, $"CREATE DIRECTORY '{Dir}/substituted';");

        var outcome = await Run(env, FromDisk).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("must not be created"), Request);

        Assert.Equal(HostedAdmissionStatus.ScriptMismatch, outcome.Admission.Status);
        Assert.Equal("Created", await AttemptTextAsync(env, "phase", attemptId));
    }

    // The execution snapshot (PO direction 2026-12-16): the run executes the text admission captured. A source changed
    // after admission affects the next run, not this one, and nothing of the changed text runs.
    [Fact]
    public async Task AnIncludeChangedAfterAdmissionRunsTheAdmittedText()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var admittedText = $"CREATE DIRECTORY '{Dir}/admitted';";
        var included = WriteScript("included.etlsql", $"CREATE DIRECTORY '{Dir}/substituted';");
        // The resolver hands admission the admitted text; the file on disk has changed since.
        ResolvedInclude? Admitted(string target, string? from) => new(Path.GetFullPath(target), admittedText);
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{included.Replace('\\', '/')}';", Bound(included, admittedText));

        var outcome = await Run(env, Admitted).RunAsync(attemptId, binding, script, ExecutorFrom(services), Request);

        Assert.True(outcome.Admission.Value!.Success, outcome.Admission.Value.ErrorMessage);
        Assert.True(Directory.Exists(Path.Combine(_root, "admitted")));
        Assert.False(Directory.Exists(Path.Combine(_root, "substituted")));
        Assert.Equal(1, outcome.Admission.Value.EffectSummary!.Completed);
        Assert.Equal("Succeeded", await AttemptTextAsync(env, "phase", attemptId));
    }

    // A source removed after admission still runs from the snapshot.
    [Fact]
    public async Task AnIncludeRemovedAfterAdmissionRunsTheAdmittedText()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var includedText = $"CREATE DIRECTORY '{Dir}/from-snapshot';";
        var included = WriteScript("included.etlsql", includedText);
        ResolvedInclude? ThenRemoved(string target, string? from)
        {
            var resolved = FromDisk(target, from);
            File.Delete(included);
            return resolved;
        }
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{included.Replace('\\', '/')}';", Bound(included, includedText));

        var outcome = await Run(env, ThenRemoved).RunAsync(attemptId, binding, script, ExecutorFrom(services), Request);

        Assert.False(File.Exists(included));
        Assert.True(outcome.Admission.Value!.Success, outcome.Admission.Value.ErrorMessage);
        Assert.True(Directory.Exists(Path.Combine(_root, "from-snapshot")));
    }

    // A snapshot too large to hand to a child is refused before AUTH, never truncated.
    [Fact]
    public async Task ASnapshotPastItsSizeCapIsRefusedBeforeAuth()
    {
        await using var env = await NewEnvironmentAsync();
        var includedText = "PRINT 'x';\n-- " + new string('x', HostedAdmission.MaxSnapshotChars);
        var included = WriteScript("large.etlsql", includedText);
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{included.Replace('\\', '/')}';", Bound(included, includedText));

        var outcome = await Run(env, FromDisk).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("must not be created"), Request);

        Assert.Equal(HostedAdmissionStatus.UnsupportedRoute, outcome.Admission.Status);
        Assert.Contains(outcome.Admission.Refusals, refusal => (refusal.Route, refusal.Line) == (UnsupportedRoute.UnresolvedDependency, 1));
    }

    [Fact]
    public async Task AnIncludeReachingAnUnsupportedRouteIsRefusedOnTheLineThatIncludesIt()
    {
        await using var env = await NewEnvironmentAsync();
        var includedText = "CREATE CONNECTION k AS KAFKA(BOOTSTRAP='b:9092');\nINSERT INTO k.topic (id) VALUES (1);";
        var included = WriteScript("kafka.etlsql", includedText);
        var (attemptId, script, binding) = await AdmitAsync(env, $"PRINT 'a';\nRUN SCRIPT '{included.Replace('\\', '/')}';", Bound(included, includedText));

        var outcome = await Run(env, FromDisk).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("must not be created"), Request);

        Assert.Equal(HostedAdmissionStatus.UnsupportedRoute, outcome.Admission.Status);
        var refusal = Assert.Single(outcome.Admission.Refusals);
        Assert.Equal((UnsupportedRoute.UnsupportedConnector, 2), (refusal.Route, refusal.Line));
        Assert.Equal("ClosedUndelivered", await AttemptTextAsync(env, "phase", attemptId));
    }

    [Fact]
    public async Task AnIncludeTheHostCannotResolveIsRefused()
    {
        await using var env = await NewEnvironmentAsync();
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{Dir}/missing.etlsql';");

        var outcome = await Run(env, FromDisk).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("must not be created"), Request);

        Assert.Equal(UnsupportedRoute.UnresolvedDependency, Assert.Single(outcome.Admission.Refusals).Route);
        Assert.Equal("ClosedUndelivered", await AttemptTextAsync(env, "phase", attemptId));
    }

    [Theory]
    [InlineData("DROP PROCEDURE p;")]
    [InlineData("CREATE OR ALTER PROCEDURE p AS BEGIN PRINT 'replaced'; END;")]
    public async Task AnIncludeThatChangesACallersProcedureIsRefused(string includedText)
    {
        await using var env = await NewEnvironmentAsync();
        var included = WriteScript("changes-p.etlsql", includedText);
        var (attemptId, script, binding) = await AdmitAsync(env,
            $"CREATE PROCEDURE p AS BEGIN PRINT 'original'; END;\nRUN SCRIPT '{included.Replace('\\', '/')}';\nEXECUTE p;",
            Bound(included, includedText));

        var outcome = await Run(env, FromDisk).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("must not be created"), Request);

        var refusal = Assert.Single(outcome.Admission.Refusals);
        Assert.Equal((UnsupportedRoute.UnresolvedProcedure, 2, "p"), (refusal.Route, refusal.Line, refusal.Subject));
        Assert.Equal("ClosedUndelivered", await AttemptTextAsync(env, "phase", attemptId));
    }

    // A script included twice is checked in each including context: here only the second inclusion, through a
    // script that defines p, redefines a procedure its caller defines.
    [Fact]
    public async Task AScriptIncludedTwiceIsCheckedInEachCallersContext()
    {
        await using var env = await NewEnvironmentAsync();
        var xText = "CREATE OR ALTER PROCEDURE p AS BEGIN PRINT 'replaced'; END;";
        var x = WriteScript("x.etlsql", xText);
        var aText = $"CREATE PROCEDURE p AS BEGIN PRINT 'original'; END;\nRUN SCRIPT '{x.Replace('\\', '/')}';\nEXECUTE p;";
        var a = WriteScript("a.etlsql", aText);
        var (attemptId, script, binding) = await AdmitAsync(env,
            $"RUN SCRIPT '{x.Replace('\\', '/')}';\nRUN SCRIPT '{a.Replace('\\', '/')}';",
            Bound(x, xText), Bound(a, aText));

        var outcome = await Run(env, FromDisk).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("must not be created"), Request);

        Assert.Contains(outcome.Admission.Refusals,
            refusal => (refusal.Route, refusal.Line, refusal.Subject) == (UnsupportedRoute.UnresolvedProcedure, 2, "p"));
        Assert.Equal("ClosedUndelivered", await AttemptTextAsync(env, "phase", attemptId));
    }

    // Each level includes the next one six times: walked naively, that is 6^8 inclusions. Each distinct
    // (script, caller context) is walked once.
    [Fact]
    public async Task AFanOutIncludeGraphIsWalkedOncePerContext()
    {
        await using var env = await NewEnvironmentAsync();
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var next = "PRINT 'leaf';";
        for (var level = HostedAdmission.MaxIncludeDepth; level >= 1; level--)
        {
            var path = Path.GetFullPath(Path.Combine(_root, $"level{level}.etlsql"));
            texts[path] = next;
            next = string.Concat(Enumerable.Repeat($"RUN SCRIPT '{path.Replace('\\', '/')}';\n", 6));
        }
        var calls = 0;
        ResolvedInclude? Resolve(string target, string? from)
        {
            calls++;
            var path = Path.GetFullPath(target);
            return texts.TryGetValue(path, out var text) ? new(path, text) : null;
        }
        var (attemptId, script, binding) = await AdmitAsync(env, next,
            texts.Select(entry => new BoundArtifact(entry.Key, ArtifactBinding.DigestOf(entry.Value))).ToArray());

        // Admitted: the run reaches the executor, which this test stops.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(env, Resolve).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("stop after admission"), Request));

        Assert.True(calls <= 6 * HostedAdmission.MaxIncludeDepth, $"{calls} resolver calls");
    }

    [Fact]
    public void DifferentInclusionContextsNeverShareAVisitKey()
    {
        var comma = new HashSet<string>(["a,b"], StringComparer.OrdinalIgnoreCase);
        var pair = new HashSet<string>(["a", "b"], StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(HostedAdmission.VisitKey("x", 1, comma), HostedAdmission.VisitKey("x", 1, pair));
        Assert.NotEqual(HostedAdmission.VisitKey("x", 1, pair), HostedAdmission.VisitKey("x", 2, pair));
        Assert.NotEqual(HostedAdmission.VisitKey("x1", 1, pair), HostedAdmission.VisitKey("x", 11, pair));
        Assert.Equal(HostedAdmission.VisitKey("x", 1, new HashSet<string>(["P"])), HostedAdmission.VisitKey("x", 1, new HashSet<string>(["p"])));
    }

    // A script first walked near the top is walked again when reached deeper, so the depth cap still refuses what
    // it includes past MaxIncludeDepth.
    [Fact]
    public async Task AScriptReachedAgainDeeperStillMeetsTheDepthCap()
    {
        await using var env = await NewEnvironmentAsync();
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Add(string name, string text)
        {
            var path = Path.GetFullPath(Path.Combine(_root, name));
            texts[path] = text;
            return path.Replace('\\', '/');
        }
        var y = Add("y.etlsql", "PRINT 'y';");
        var x = Add("x.etlsql", $"RUN SCRIPT '{y}';");
        var next = x;
        for (var level = HostedAdmission.MaxIncludeDepth - 1; level >= 1; level--)
            next = Add($"c{level}.etlsql", $"RUN SCRIPT '{next}';");
        ResolvedInclude? Resolve(string target, string? from) =>
            texts.TryGetValue(Path.GetFullPath(target), out var text) ? new(Path.GetFullPath(target), text) : null;
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{x}';\nRUN SCRIPT '{next}';",
            texts.Select(entry => new BoundArtifact(entry.Key, ArtifactBinding.DigestOf(entry.Value))).ToArray());

        var outcome = await Run(env, Resolve).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("must not be created"), Request);

        Assert.Contains(outcome.Admission.Refusals,
            refusal => (refusal.Route, refusal.Line) == (UnsupportedRoute.UnresolvedDependency, 2));
    }

    [Fact]
    public async Task MoreDistinctIncludesThanTheVisitCapAreRefused()
    {
        await using var env = await NewEnvironmentAsync();
        var count = HostedAdmission.MaxIncludeVisits + 1;
        var main = string.Concat(Enumerable.Range(0, count).Select(i => $"RUN SCRIPT '{Dir}/s{i}.etlsql';\n"));
        ResolvedInclude? Resolve(string target, string? from) => new(Path.GetFullPath(target), "PRINT 'x';");
        var bound = Enumerable.Range(0, count)
            .Select(i => new BoundArtifact(Path.GetFullPath(Path.Combine(_root, $"s{i}.etlsql")), ArtifactBinding.DigestOf("PRINT 'x';")))
            .ToArray();
        var (attemptId, script, binding) = await AdmitAsync(env, main, bound);

        var outcome = await Run(env, Resolve).RunAsync(attemptId, binding, script,
            () => throw new InvalidOperationException("must not be created"), Request);

        Assert.Contains(outcome.Admission.Refusals, refusal => refusal.Route == UnsupportedRoute.UnresolvedDependency);
        Assert.Equal("ClosedUndelivered", await AttemptTextAsync(env, "phase", attemptId));
    }

    [Fact]
    public async Task ANestedIncludeIsBoundTransitively()
    {
        await using var env = await NewEnvironmentAsync();
        await using var services = Services();
        var innerText = $"CREATE DIRECTORY '{Dir}/inner';";
        var inner = WriteScript("inner.etlsql", innerText);
        var outerText = $"RUN SCRIPT '{inner.Replace('\\', '/')}';";
        var outer = WriteScript("outer.etlsql", outerText);
        var (attemptId, script, binding) = await AdmitAsync(env, $"RUN SCRIPT '{outer.Replace('\\', '/')}';",
            Bound(outer, outerText), Bound(inner, innerText));

        var outcome = await Run(env, FromDisk).RunAsync(attemptId, binding, script, ExecutorFrom(services), Request);

        Assert.True(outcome.Admission.Value!.Success, outcome.Admission.Value.ErrorMessage);
        Assert.True(Directory.Exists(Path.Combine(_root, "inner")));
    }
}
