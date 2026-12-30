using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// #605: job state belongs to the script that was started. Whatever that script calls, a later run finds the state
/// of an earlier one, and the state is saved only when the whole run ends without an error.
/// </summary>
[Trait("CompatBreak", "0.25")]
public sealed class JobStateScopeTests : IDisposable
{
    private const string Source = "CREATE TABLE #s (id INT, ts INT); INSERT INTO #s VALUES (1, 10), (2, 20), (3, 30);";
    private const string Load = "SELECT id, ts INTO #o FROM #s WITH (WATERMARK = 'ts', KEY = 'k');";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etl-job-state-" + Guid.NewGuid().ToString("N"));

    public JobStateScopeTests() => Directory.CreateDirectory(Path.Combine(_dir, "in"));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string At(string name) => Path.Combine(_dir, name);

    [Fact]
    public async Task StateDirectoryIsNotAnAbsentFile()
    {
        Write("a.etlsql", "SELECT GET_JOB_STATE('k') AS v;");
        Directory.CreateDirectory(At("a.etlsql.etlstate.json"));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync("a.etlsql"));
        Assert.Contains("could not be read", error.ToString());
    }

    [Fact]
    public async Task SavingReplacesTheFileOnlyAfterWritingTheNewState()
    {
        const string old = "{\"k\":\"old\"}";
        const string file = "a.etlsql.etlstate.json";
        Write("a.etlsql", "SELECT SET_JOB_STATE('k', 'new');");
        Write(file, old);
        if (OperatingSystem.IsWindows())
        {
            // Allow in-place writes, but deny replacement while the file is open.
            using var locked = File.Open(At(file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync("a.etlsql"));
            Assert.Contains("could not be saved", error.Message);
            Assert.Equal(old, await File.ReadAllTextAsync(At(file)));
            Assert.Equal(2, Directory.GetFiles(_dir).Length);
        }

        await RunAsync("a.etlsql");
        Assert.Contains("\"new\"", await File.ReadAllTextAsync(At(file)));
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    private void Write(string name, string sql) => File.WriteAllText(At(name), sql);

    /// <summary>Runs a script file as a new process would: with a new evaluator.</summary>
    private async Task<Evaluator> RunAsync(string name, string? blockedPath = null)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        if (blockedPath is not null) evaluator.SecurityService.AdditionalBlockedPaths.Add(blockedPath);
        evaluator.CurrentScriptPath = At(name);
        var sql = File.ReadAllText(At(name));
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return evaluator;
    }

    private static async Task<int> CountAsync(Evaluator evaluator, string table)
    {
        var count = 0;
        await foreach (var batch in evaluator.Connections[table].ReadBatches(1000)) count += batch.Rows.Count;
        return count;
    }

    [Fact]
    public async Task EachFullScriptNameHasIndependentState()
    {
        foreach (var name in new[] { "job.sql", "job.etlsql", "job", "job.v2.sql" })
        {
            Write(name, Source + Load);
            Assert.Equal(3, await CountAsync(await RunAsync(name), "#o"));
            Assert.Equal(0, await CountAsync(await RunAsync(name), "#o"));
        }
    }

    [Fact]
    public async Task LegacyStateRequiresExplicitMigration()
    {
        Write("job.sql", Source + Load);
        Write("job.etlstate", """{"k":"20"}""");
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync("job.sql"));
        Assert.Contains("job.sql.etlstate.json", error.ToString());
        File.Move(At("job.etlstate"), At("job.sql.etlstate.json"));
        Assert.Equal(1, await CountAsync(await RunAsync("job.sql"), "#o"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("k")]
    [InlineData("K")]
    public async Task EmptyOrReassignedKeysFailBeforeSaving(string key)
    {
        Write("a.sql", Source + Load + Source.Replace("#s", "#b")
            + Load.Replace("#s", "#b").Replace("#o", "#p").Replace("'k'", $"'{key}'"));
        await Assert.ThrowsAsync<ExecutionException>(() => RunAsync("a.sql"));
        Assert.Empty(Saved("a.sql"));
    }

    [Fact]
    public async Task KeyCasingIsIgnoredByDefault()
    {
        Write("a.sql", Source + Load.Replace("'k'", "'K'"));
        await RunAsync("a.sql");
        Write("a.sql", Source + Load);
        Assert.Equal(0, await CountAsync(await RunAsync("a.sql"), "#o"));
    }

    [Fact]
    public async Task CaseSensitiveKeysStaySeparateAndConflictsFailByDefault()
    {
        Write("a.sql.etlstate.json", """{"K":"30","k":"10"}""");
        Write("a.sql", Source + Load);
        await Assert.ThrowsAsync<ExecutionException>(() => RunAsync("a.sql"));
        Write("a.sql", "SET CASE_SENSITIVE ON; " + Source + Load);
        Assert.Equal(2, await CountAsync(await RunAsync("a.sql"), "#o"));
        Assert.Equal(2, Saved("a.sql").Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidNumericWatermarkFailsWithoutUpdatingState(bool saved)
    {
        const string content = """{"k":"abc"}""";
        if (saved) Write("a.sql.etlstate.json", content);
        Write("a.sql", Source + (saved ? Load : Load.Replace("KEY = 'k'", "INITIAL = 'xyz'")));
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync("a.sql"));
        Assert.Contains("WATERMARK", error.Message);
        Assert.Contains("ts", error.Message);
        if (saved) Assert.Equal(content, File.ReadAllText(At("a.sql.etlstate.json")));
        else Assert.Empty(Saved("a.sql"));
    }

    private Dictionary<string, string> Saved(string script)
    {
        var file = At(script) + ".etlstate.json";
        return File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file))! : [];
    }

    [Theory]
    [InlineData(Load)]
    [InlineData(Load + " RETURN;")]
    [InlineData("PARALLEL BEGIN BEGIN " + Load + " END; SELECT 1; END")]
    [InlineData("PARALLEL FOR @i = 1 TO 1 BEGIN " + Load + " END")]
    public async Task TheSecondRunLoadsOnlyNewRows(string load)
    {
        Write("a.etlsql", Source + load);

        await RunAsync("a.etlsql");
        Assert.Equal("30", Saved("a.etlsql")["k"]);

        Assert.Equal(0, await CountAsync(await RunAsync("a.etlsql"), "#o"));
    }

    [Theory]
    [InlineData("RUN SCRIPT 'in/child.etlsql';")]
    [InlineData("PARALLEL BEGIN RUN SCRIPT 'in/child.etlsql'; SELECT 1; END")]
    public async Task AWatermarkInACalledScriptBelongsToTheScriptThatWasStarted(string call)
    {
        Write("in/child.etlsql", Source + Load);
        Write("a.etlsql", call);

        await RunAsync("a.etlsql");
        Assert.Equal("30", Saved("a.etlsql")["k"]);
        Assert.Empty(Saved("in/child.etlsql"));

        Assert.Equal(0, await CountAsync(await RunAsync("a.etlsql"), "#o"));
    }

    [Fact]
    public async Task ACalledScriptReadsTheStateOfTheScriptThatWasStarted()
    {
        Write("in/child.etlsql", "SELECT COALESCE(GET_JOB_STATE('n'), 'none') AS v INTO #v; SELECT SET_JOB_STATE('n', '7');");
        Write("a.etlsql", "RUN SCRIPT 'in/child.etlsql'; SELECT GET_JOB_STATE('n') AS outer_value;");

        await RunAsync("a.etlsql");
        var second = await RunAsync("a.etlsql");

        await foreach (var batch in second.Connections["#v"].ReadBatches(10))
            Assert.Equal("7", Assert.Single(batch.Rows)["v"]);
        Assert.Equal("7", Assert.Single(second.LastResult!.Rows)["outer_value"]);
    }

    /// <summary>
    /// The file access rules hold for a state file too. The run fails: without its mark it would load every row again.
    /// </summary>
    [Theory]
    [InlineData("a.etlsql", Source + Load, "a.etlsql.etlstate.json")]
    [InlineData("a.etlsql", "SELECT GET_JOB_STATE('k') AS v;", "a.etlsql.etlstate.json")]
    [InlineData("in/child.etlsql", Source + Load, "in/child.etlsql.etlstate.json")]
    public async Task AStateFileThatThePolicyRefusesIsNotRead(string script, string sql, string stateFile)
    {
        Write(script, sql);
        if (script != "a.etlsql") Write("a.etlsql", $"RUN SCRIPT '{script}';");
        const string saved = "{\"k\":\"15\"}";
        Write(stateFile, saved);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync("a.etlsql", At(stateFile)));

        Assert.Contains("administrator-blocked path", error.ToString());
        Assert.Equal(saved, File.ReadAllText(At(stateFile)));
    }

    /// <summary>
    /// Saving first reads what the file already holds, under the same rules. The run must not end as a success: the next
    /// one starts from the old state.
    /// </summary>
    [Fact]
    public async Task AStateFileThatThePolicyRefusesIsNotMergedOrReplaced()
    {
        Write("a.etlsql", "SELECT SET_JOB_STATE('n', '7');");
        const string saved = "{\"k\":\"15\"}";
        Write("a.etlsql.etlstate.json", saved);

        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync("a.etlsql", At("a.etlsql.etlstate.json")));

        Assert.Contains("could not be saved", error.Message);
        Assert.Contains("administrator-blocked path", error.ToString());
        Assert.Equal(saved, File.ReadAllText(At("a.etlsql.etlstate.json")));
    }

    /// <summary>Without its mark the run would load every row again, and end as a success each time.</summary>
    [Theory]
    [InlineData(Source + Load, "null")]
    [InlineData(Source + Load, "{\"k\": broken")]
    [InlineData("SELECT GET_JOB_STATE('k') AS v;", "{\"k\": broken")]
    [InlineData("PARALLEL BEGIN BEGIN " + Load + " END; SELECT 1; END", "")]
    public async Task ADamagedStateFileStopsTheRun(string sql, string content)
    {
        Write("a.etlsql", sql.Contains("#s (id", StringComparison.Ordinal) ? sql : Source + sql);
        Write("a.etlsql.etlstate.json", content);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync("a.etlsql"));

        Assert.Contains("could not be read", error.ToString());
        Assert.Contains("a.etlsql.etlstate.json", error.ToString());
        Assert.Equal(content, File.ReadAllText(At("a.etlsql.etlstate.json")));
    }

    /// <summary>A folder with the name of the state file can't be written on any system, also not by an administrator.</summary>
    [Fact]
    public async Task ARunThatCannotSaveItsStateFails()
    {
        Write("a.etlsql", "SELECT SET_JOB_STATE('k', 'new');");
        Directory.CreateDirectory(At("a.etlsql.etlstate.json"));

        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync("a.etlsql"));

        Assert.Contains("could not be saved", error.Message);
        Assert.Contains("a.etlsql.etlstate.json", error.Message);
    }

    /// <summary>
    /// A worker or a sandbox without a job runs a temporary copy of the script. A file next to it would be gone after the
    /// run, and the sandbox can't write it at all (#613), so such a run must not fail for it.
    /// </summary>
    [Fact]
    public async Task AChildProcessWithoutAJobSavesNothingAndDoesNotFail()
    {
        Write("a.etlsql", Source + Load);
        var before = Environment.GetEnvironmentVariable(HostedExecution.HostedRunEnvironmentName);
        Environment.SetEnvironmentVariable(HostedExecution.HostedRunEnvironmentName, "1");
        try
        {
            Assert.Equal(3, await CountAsync(await RunAsync("a.etlsql"), "#o"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(HostedExecution.HostedRunEnvironmentName, before);
        }

        Assert.False(File.Exists(At("a.etlsql.etlstate.json")));
    }

    /// <summary>Before #605 a called script read its own file, so a mark that is only there still counts.</summary>
    [Fact]
    public async Task AMarkThatOnlyTheCalledScriptHasIsStillUsed()
    {
        Write("in/child.etlsql", Source + Load);
        await RunAsync("in/child.etlsql");
        Write("a.etlsql", "RUN SCRIPT 'in/child.etlsql';");

        Assert.Equal(0, await CountAsync(await RunAsync("a.etlsql"), "#o"));
    }

    /// <summary>A report runs its own script. The mark must not be saved before the caller has ended.</summary>
    [Fact]
    public async Task AnExportedReportDoesNotSaveTheStateOfItsCaller()
    {
        Write("in/r.rptsql", "SELECT 1 AS id INTO #u;");
        var export = $"EXPORT REPORT '{At("in/r.rptsql")}' FORMAT MARKDOWN TO '{At("r.md")}';";

        Write("a.etlsql", Source + Load + export + "SELECT 1/0;");
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync("a.etlsql"));
        Assert.Empty(Saved("in/r.rptsql"));
        Assert.Empty(Saved("a.etlsql"));

        Write("a.etlsql", Source + Load + export);
        await RunAsync("a.etlsql");
        Assert.Empty(Saved("in/r.rptsql"));
        Assert.Equal("30", Saved("a.etlsql")["k"]);
    }

    [Theory]
    [InlineData("PARALLEL BEGIN BEGIN " + Load + " END; SELECT 1; END SELECT 1/0;")]
    [InlineData("BEGIN TRANSACTION; PARALLEL BEGIN BEGIN " + Load + " END; SELECT 1; END ROLLBACK;")]
    [InlineData("BEGIN TRANSACTION; " + Load + " RETURN;")]
    [InlineData("BEGIN TRY PARALLEL BEGIN BEGIN " + Load + " END; SELECT 1; END THROW 50001, 'x', 1; END TRY BEGIN CATCH PRINT 'x'; END CATCH")]
    public async Task ARunWhoseRowsDoNotStaySavesNoMark(string body)
    {
        Write("a.etlsql", Source + body);
        try
        {
            await RunAsync("a.etlsql");
        }
        catch (Exception ex) when (ex.Message.Contains("ivide by zero", StringComparison.Ordinal))
        {
            Assert.EndsWith("SELECT 1/0;", body);
        }

        Assert.Empty(Saved("a.etlsql"));
    }

    /// <summary>The lower mark reads some rows again; the higher one would skip rows that one branch never read.</summary>
    [Fact]
    public async Task TwoBranchesWithOneKeyKeepTheLowerMark()
    {
        Write("a.etlsql", """
            CREATE TABLE #s (id INT, ts INT); INSERT INTO #s VALUES (1, 9), (2, 10);
            PARALLEL
            BEGIN
                BEGIN SELECT id, ts INTO #o1 FROM #s WITH (WATERMARK = 'ts', KEY = 'k') WHERE id = 1; END;
                BEGIN SELECT id, ts INTO #o2 FROM #s WITH (WATERMARK = 'ts', KEY = 'k') WHERE id = 2; END;
            END
            """);
        await RunAsync("a.etlsql");
        Assert.Equal("9", Saved("a.etlsql")["k"]);
    }

    [Fact]
    public async Task ABranchContinuesFromAMarkOfTheSameRun()
    {
        Write("a.etlsql", Source + Load + """
            INSERT INTO #s VALUES (4, 40);
            PARALLEL BEGIN BEGIN SELECT id, ts INTO #o2 FROM #s WITH (WATERMARK = 'ts', KEY = 'k'); END; SELECT 1; END
            """);
        var run = await RunAsync("a.etlsql");
        Assert.Equal(1, await CountAsync(run, "#o2"));
        Assert.Equal("40", Saved("a.etlsql")["k"]);
    }

    /// <summary>An interactive session keeps its evaluator, so a failed script must not leave its marks to the next one.</summary>
    [Fact]
    public async Task AFailedScriptDoesNotLeaveItsStateToTheNextScriptOfTheSession()
    {
        Write("a.etlsql", "SELECT SET_JOB_STATE('n', '1'); SELECT 1/0;");
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.CurrentScriptPath = At("a.etlsql");
        await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(new Lexer("SELECT SET_JOB_STATE('n', '1'); SELECT 1/0;").TokenizeToScript()));
        await evaluator.Evaluate(new Lexer("SELECT SET_JOB_STATE('m', '2');").TokenizeToScript());

        Assert.Equal(["m"], Saved("a.etlsql").Keys);
    }
}
