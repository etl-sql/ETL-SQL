using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Security;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using ETL_SQL.Tests.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// What a checkpoint keeps of a protected value, and which scripts a resumed
/// run accepts. Synthetic values only.
/// </summary>
public sealed class ProtectedSessionResumeTests : IDisposable
{
    private const string Marker = "SYNTHMARK7";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-rs-" + Guid.NewGuid().ToString("N"));

    public ProtectedSessionResumeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException ex) { Console.Error.WriteLine($"Temp cleanup skipped for {_dir}: {ex.Message}"); }
    }

    private static readonly IKeyMaterialProvider Keys = new ResolvedKeyMaterialProvider("vault",
        [(new KeyMaterialDescriptor("vault", "checkpoint", "engine-host", KeyPurpose.Checkpoint, "v1"),
            Enumerable.Repeat((byte)91, 32).ToArray())]);

    private string DbPath(string session = "s1") => Path.Combine(_dir, "sessions", session, "metadata.db");

    private string Write(string name, string sql)
    {
        var path = Path.Combine(_dir, name).Replace('\\', '/');
        File.WriteAllText(path, sql);
        return path;
    }

    private (Evaluator Eval, SessionStateManager Sessions) NewRun(bool keys, string session, params (string Name, string Value)[] inputs)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        eval.SecurityService.ApprovedSafeZones.Add(_dir);
        eval.IsPersistentSession = true;
        eval.SessionId = session;
        eval.SessionRoot = Path.Combine(_dir, "sessions");
        var sessions = new SessionStateManager(ETL_SQL.Common.NullLogger.Instance, new ConfigurationBuilder().Build(), new SqliteSessionMetadataStoreFactory(keys ? Keys : null), eval.SessionRoot);
        foreach (var (name, value) in inputs)
            eval.DeclareVariable(name, value, new VariableMetadata { IsInput = true, IsDeclared = false });
        return (eval, sessions);
    }

    private async Task Start(bool keys, string sql, string session = "s1", params (string Name, string Value)[] inputs)
    {
        var (eval, sessions) = NewRun(keys, session, inputs);
        eval.PreviewLimit = 0;
        await eval.Evaluate(TestHelpers.Parse(sql));
        await sessions.SaveSession(session, eval);
        SqliteConnection.ClearAllPools();
    }

    private async Task<(string Output, string Error)> Resume(bool keys, string sql, params (string Name, string Value)[] inputs)
    {
        var (eval, error) = await ResumeRun(keys, sql, inputs);
        return (string.Join("\n", eval.Messages.Select(m => m.Message)), error);
    }

    private async Task<(Evaluator Eval, string Error)> ResumeRun(bool keys, string sql, params (string Name, string Value)[] inputs)
    {
        var (eval, sessions) = NewRun(keys, "s1", inputs);
        var error = "";
        try
        {
            var state = await sessions.LoadSession("s1");
            Assert.NotNull(state);
            await eval.LoadSessionState(state);
            eval.IsResuming = true;
            await eval.Evaluate(TestHelpers.Parse(sql));
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { error = ex.ToString(); }
        SqliteConnection.ClearAllPools();
        return (eval, error);
    }

    private const string Script =
        "DECLARE @s SECRET INPUT; DECLARE @copy STRING = @s; DECLARE @n INT = 5; step1: PRINT 'after'; PRINT @s; PRINT @copy; PRINT @n;";

    // ── What a checkpoint keeps ──────────────────────────────────────────────

    [Fact]
    public async Task WithoutAKeyProvider_AProtectedValueIsNotSavedInAnyForm()
    {
        await Start(keys: false, Script, inputs: [("@s", Marker), ("@undeclared", Marker)]);

        Assert.DoesNotContain(Marker, Encoding.UTF8.GetString(File.ReadAllBytes(DbPath())));
        var stored = Rows("SELECT name, value_json FROM variables");
        foreach (var name in new[] { "@s", "@copy", "@undeclared" })
        {
            Assert.DoesNotContain("DPAPI", stored[name]);
            Assert.DoesNotContain("MACHINE", stored[name]);
        }
        Assert.Equal("5", stored["@n"]);
    }

    [Fact]
    public async Task WithoutAKeyProvider_ResumeNeedsTheValuesAgain()
    {
        await Start(keys: false, Script, inputs: [("@s", Marker)]);

        var refused = await Resume(keys: false, Script);
        Assert.Contains("PROTECTED_VALUE_NOT_SAVED", refused.Error);
        Assert.Contains("@s", refused.Error);
        Assert.Contains("@copy", refused.Error);
        Assert.DoesNotContain("after", refused.Output);

        var resumed = await Resume(keys: false, Script, ("@s", Marker), ("@copy", Marker));
        Assert.Equal("", resumed.Error);
        Assert.Contains("after\n********\n********\n5", resumed.Output);
        Assert.DoesNotContain(Marker, resumed.Output);
    }

    [Fact]
    public async Task WithAKeyProvider_ProtectedValuesAreSealedAndComeBackProtected()
    {
        await Start(keys: true, Script, inputs: [("@s", Marker)]);
        Assert.DoesNotContain(Marker, Encoding.UTF8.GetString(File.ReadAllBytes(DbPath())));

        var resumed = await Resume(keys: true, Script);
        Assert.Equal("", resumed.Error);
        Assert.Contains("after\n********\n********\n5", resumed.Output);
    }

    [Fact]
    public async Task AValueThatIsGone_DoesNotStayInTheNextCheckpoint()
    {
        using var store = new SqliteSessionMetadataStore("s1", Path.Combine(_dir, "sessions"), "synthetic-entropy");
        await store.InitializeAsync();
        await store.SaveVariablesAsync(new Dictionary<string, object?> { ["@old"] = "SYNTHOLD" }, new Dictionary<string, VariableMetadata>());
        await store.SaveVariablesAsync(new Dictionary<string, object?> { ["@new"] = "x" }, new Dictionary<string, VariableMetadata>());
        SqliteConnection.ClearAllPools();

        Assert.DoesNotContain("@old", Rows("SELECT name, value_json FROM variables").Keys);
        Assert.DoesNotContain("SYNTHOLD", Encoding.UTF8.GetString(ReadShared(DbPath())));
    }

    [Fact]
    public async Task EndingASession_ClearsInputsNobodyClassified()
    {
        var (eval, _) = NewRun(keys: false, "s1", ("@undeclared", Marker));
        await eval.Evaluate(TestHelpers.Parse("PRINT 'x';"));
        await eval.DisposeAsync();
        Assert.Null(eval.VarContext.GetVariable("@undeclared"));
    }

    // ── Connections ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASharedConnection_StaysLockedInTheResumedRun(bool isShared)
    {
        var sql = $"CREATE CONNECTION db AS FLATFILE('{Write("a.csv", "id\n1")}');";
        var (eval, sessions) = NewRun(keys: true, "s1");
        await eval.Evaluate(TestHelpers.Parse(sql));
        if (isShared) ETL_SQL.Engine.Handlers.ConnectionDeclarations.MarkShared(eval.Connections["db"]);
        await sessions.SaveSession("s1", eval);

        var (resumed, _) = await ResumeRun(keys: true, sql);

        var change = await Record.ExceptionAsync(() => new ETL_SQL.Engine.Handlers.AlterConnectionStatementHandler(
                DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<IConnectorRegistry>(), ETL_SQL.Common.NullLogger.Instance)
            .Execute(TestHelpers.Parse($"ALTER CONNECTION db AS FLATFILE('{Write("b.csv", "id\n1")}');").Statements[0], resumed));
        Assert.Equal(isShared, change?.Message.Contains("SHARED:") == true);
    }

    private const string Target = "'Server=127.0.0.1,9;User Id=u;Connect Timeout=1;Password='";

    /// <summary>The connection each script leaves at the checkpoint holds a credential.</summary>
    public static TheoryData<string> CredentialConnections() => new()
    {
        $"CREATE CONNECTION db AS MSSQL({Target} || @s);",
        "CREATE CONNECTION db AS MSSQL(HOST = '127.0.0.1', DATABASE = 'd', USERNAME = 'u', PASSWORD = @s);",
        $"CREATE CONNECTION db AS MSSQL('Server=old;Password=x'); ALTER CONNECTION db AS MSSQL({Target} || @s);",
        $"CREATE CONNECTION db AS MSSQL('Server=old;Password=x'); DROP CONNECTION db; CREATE CONNECTION db AS MSSQL({Target} || @s);",
    };

    [Theory]
    [MemberData(nameof(CredentialConnections))]
    public async Task WithoutAKeyProvider_AConnectionIsMadeAgainFromItsOwnStatements(string create)
    {
        var sql = $"SET CONNECTION_PREVIEW_LIMIT = 0; DECLARE @s SECRET INPUT; {create} step1: PRINT 'after'; SELECT connection_name FROM eng.connections;";
        await Start(keys: false, sql, inputs: [("@s", Marker)]);

        var saved = await Saved(keys: false);
        Assert.DoesNotContain(Marker, saved.ConnectionString + string.Join(";", saved.Options.Values));
        Assert.Equal("", saved.ConnectionString);
        Assert.Empty(saved.Options);

        var (eval, error) = await ResumeRun(keys: false, sql, ("@s", Marker));
        Assert.Equal("", error);
        Assert.Contains(Marker, Assert.IsAssignableFrom<IDatabaseSource>(eval.Connections["db"]).ConnectionString);

        var refused = await Resume(keys: false, sql);
        Assert.Contains("PROTECTED_VALUE_NOT_SAVED", refused.Error);
        Assert.DoesNotContain("after", refused.Output);
    }

    [Theory]
    [InlineData("DECLARE @n INT = 1; IF @n = 1 BEGIN CREATE CONNECTION db AS MSSQL({T} || @s); END")]
    [InlineData("DECLARE @n INT = 1; CREATE CONNECTION db AS MSSQL({T} || @s); IF @n = 1 BEGIN ALTER CONNECTION db AS MSSQL({T} || @s || 'b'); END")]
    public async Task WithoutAKeyProvider_AConnectionThatCantBeMadeAgain_StopsTheRunBeforeOutput(string create)
    {
        var sql = $"DECLARE @s SECRET INPUT; {create.Replace("{T}", Target)} step1: PRINT 'after';";
        await Start(keys: false, sql, inputs: [("@s", Marker)]);

        var run = await Resume(keys: false, sql, ("@s", Marker));
        Assert.Contains("PROTECTED_VALUE_NOT_SAVED", run.Error);
        Assert.Contains("db", run.Error);
        Assert.DoesNotContain("after", run.Output);
        Assert.DoesNotContain(Marker, run.Output + run.Error);
    }

    /// <summary>Variables come back as they were at the checkpoint, which can differ from when the statement first ran.</summary>
    [Theory]
    [InlineData("REST(URL = 'http://' || REPLACE(@h, ',', ':') || '/', AUTH_TYPE = 'BEARER', TOKEN = @s, TIMEOUT_SECONDS = 1)")]
    [InlineData("MSSQL(HOST = @h, DATABASE = 'd', USERNAME = 'u', PASSWORD = @s)")]
    [InlineData("MSSQL('Server=' || @h || ';User Id=u;Connect Timeout=1;Password=' || @s)")]
    public async Task AConnectionThatWouldNowPointElsewhere_StopsTheRunWithoutBeingOpened(string settings)
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var opened = 0;
        var serving = Task.Run(async () =>
        {
            try { while (true) { using var client = await listener.AcceptTcpClientAsync(); opened++; } }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException) { return; }
        });
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var sql = $"DECLARE @s SECRET INPUT; DECLARE @h STRING = '127.0.0.1,9'; CREATE CONNECTION db AS {settings}; " +
                  $"SET @h = '127.0.0.1,{port}'; step1: PRINT 'after';";
        await Start(keys: false, sql, inputs: [("@s", Marker)]);

        var run = await Resume(keys: false, sql, ("@s", Marker));

        Assert.Contains("PROTECTED_VALUE_NOT_SAVED", run.Error);
        Assert.DoesNotContain("after", run.Output);
        listener.Stop();
        await serving;
        Assert.Equal(0, opened);
        Assert.DoesNotContain(Marker, run.Output + run.Error);
    }

    [Fact]
    public async Task WithAKeyProvider_AConnectionComesBackFromTheCheckpoint()
    {
        var sql = $"DECLARE @s SECRET INPUT; CREATE CONNECTION db AS MSSQL({Target} || @s); step1: PRINT 'after';";
        await Start(keys: true, sql, inputs: [("@s", Marker)]);
        Assert.Contains(Marker, (await Saved(keys: true)).ConnectionString);

        var (eval, error) = await ResumeRun(keys: true, sql);
        Assert.Equal("", error);
        Assert.True(eval.Connections.ContainsKey("db"));
    }

    [Fact]
    public async Task AConnectionWithoutACredential_ComesBackFromTheCheckpoint()
    {
        var sql = $"DECLARE @n INT = 1; IF @n = 1 BEGIN CREATE CONNECTION f AS DIRECTORY('{_dir.Replace('\\', '/')}'); END step1: PRINT 'after';";
        await Start(keys: false, sql);

        var (eval, error) = await ResumeRun(keys: false, sql);
        Assert.Equal("", error);
        Assert.True(eval.Connections.ContainsKey("f"));
    }

    /// <summary>A sealed literal is protected in any option, not only in one named like a credential.</summary>
    [Fact]
    public async Task WithoutAKeyProvider_ASealedOptionIsNotSaved()
    {
        var host = ETL_SQL.Common.CryptoUtils.Encrypt("synthhost7", "synthetic-password");
        var sql = $"USE PASSWORD 'synthetic-password'; CREATE CONNECTION db AS MSSQL(HOST = '{host}', DATABASE = 'd'); step1: PRINT 'after';";
        await Start(keys: false, sql);

        var saved = await Saved(keys: false);
        Assert.DoesNotContain("synthhost7", saved.ConnectionString + string.Join(";", saved.Options.Values));
    }

    [Fact]
    public async Task WithoutAKeyProvider_DockerConnectionStringsAreNotSaved()
    {
        using (var store = new SqliteSessionMetadataStore("s1", Path.Combine(_dir, "sessions"), "synthetic-entropy"))
        {
            await store.InitializeAsync();
            await store.SaveDockerStateAsync("Password=" + Marker, new Dictionary<string, string> { ["db"] = "Password=" + Marker });
            var (last, all) = await store.LoadDockerStateAsync();
            Assert.Equal("", last);
            Assert.Equal("", Assert.Single(all).Value);
        }
        SqliteConnection.ClearAllPools();
        Assert.DoesNotContain(Marker, Encoding.UTF8.GetString(ReadShared(DbPath())));

        var (eval, _) = NewRun(keys: false, "s2");
        await eval.LoadSessionState(new SessionState { LastDockerConnectionString = "", DockerConnectionStrings = { ["db"] = "" } });
        foreach (var name in new[] { "DOCKER.CONNECTION_STRING", "db.CONNECTION_STRING" })
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => eval.Evaluate(TestHelpers.Parse($"PRINT {name};")));
            Assert.Contains("PROTECTED_VALUE_NOT_SAVED", error.ToString());
        }
    }

    [Fact]
    public async Task ATableDroppedAfterACheckpoint_DoesNotComeBackOnResume()
    {
        var (eval, sessions) = NewRun(keys: false, "s1");
        await eval.Evaluate(TestHelpers.Parse(
            "CREATE TABLE #gone (Id INT, SYNTHCOLUMN STRING); INSERT INTO #gone VALUES (1, 'x'); " +
            "CREATE TABLE #kept (Id INT); INSERT INTO #kept VALUES (7);"));
        await sessions.SaveSession("s1", eval);
        await eval.Evaluate(TestHelpers.Parse("DROP TABLE #gone;"));
        await sessions.SaveSession("s1", eval);
        SqliteConnection.ClearAllPools();

        var (resumed, restoring) = NewRun(keys: false, "s1");
        await resumed.LoadSessionState((await restoring.LoadSession("s1"))!);

        Assert.DoesNotContain("#gone", resumed.Connections.Keys);
        await resumed.Evaluate(TestHelpers.Parse("SELECT Id FROM #kept;"));
        Assert.Equal("7", Assert.Single(resumed.LastResult!.Rows)["Id"]?.ToString());
        Assert.DoesNotContain("SYNTHCOLUMN", Encoding.UTF8.GetString(ReadShared(DbPath())));
    }

    /// <summary>
    /// A checkpoint written before 0.24 holds credentials sealed for the machine user, and the last Docker connection
    /// string in plaintext. They are neither used nor kept.
    /// </summary>
    [Fact]
    public async Task WithoutAKeyProvider_CredentialsInAnOlderCheckpointAreNotUsedAndLeaveWithTheNextSave()
    {
        const string entropy = "synthetic-entropy";
        var root = Path.Combine(_dir, "sessions");
        using (var store = new SqliteSessionMetadataStore("s1", root, entropy)) await store.InitializeAsync();
        SqliteConnection.ClearAllPools();
        var secret = "Server=127.0.0.1;Password=" + Marker;
        Execute(DbPath(), "INSERT INTO connections (name, info_json) VALUES ('db', '" + ETL_SQL.Common.CryptoUtils.Protect(
            $$"""{"Name":"db","Type":"MSSQL","ConnectionString":"{{secret}}","Options":{} }""", entropy) + "')");
        Execute(DbPath(), $"INSERT INTO docker_state (key, value_json) VALUES ('last_conn', '\"{secret}\"'), ('conn_strings', '"
            + ETL_SQL.Common.CryptoUtils.Protect($$"""{"db":"{{secret}}"}""", entropy) + "')");

        using (var store = new SqliteSessionMetadataStore("s1", root, entropy))
        {
            await store.InitializeAsync();
            var connection = Assert.Single(await store.LoadConnectionsAsync());
            Assert.True(connection.Withheld);
            Assert.Null(connection.BuiltBy);
            Assert.Equal("", connection.ConnectionString);
            var (last, all) = await store.LoadDockerStateAsync();
            Assert.Equal("", last);
            Assert.Equal("", Assert.Single(all).Value);

            await store.SaveConnectionsAsync([]);
            await store.SaveDockerStateAsync(null, null);
        }
        SqliteConnection.ClearAllPools();
        Assert.Empty(Rows("SELECT name, info_json FROM connections"));
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(DbPath())!))
            Assert.DoesNotContain(Marker, Encoding.UTF8.GetString(ReadShared(file)));
    }

    /// <summary>A session file as 0.23 left it: a deleted value still readable in its unused space, and one live value.</summary>
    private async Task WriteOlderSessionFileAsync()
    {
        using (var store = OlderStore()) await store.InitializeAsync();
        SqliteConnection.ClearAllPools();
        Execute(DbPath(), $$"""
            PRAGMA user_version = 0;
            PRAGMA secure_delete = OFF;
            INSERT INTO variables VALUES ('@gone', '"{{Marker}}"', '{}'), ('@n', '5', '{}');
            DELETE FROM variables WHERE name = '@gone';
            """);
        Assert.Contains(Marker, Encoding.UTF8.GetString(ReadShared(DbPath())));
    }

    private SqliteSessionMetadataStore OlderStore(ETL_SQL.Common.ILogger? logger = null) =>
        new("s1", Path.Combine(_dir, "sessions"), "synthetic-entropy", logger: logger);

    [Fact]
    public async Task OpeningAnOlderSessionFile_ClearsDeletedValuesAndKeepsTheRest()
    {
        await WriteOlderSessionFileAsync();

        using (var store = OlderStore())
        {
            await store.InitializeAsync();
            Assert.Equal(["@n"], (await store.LoadVariablesAsync()).Item1.Keys);
        }
        SqliteConnection.ClearAllPools();

        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(DbPath())!))
            Assert.DoesNotContain(Marker, Encoding.UTF8.GetString(ReadShared(file)));
    }

    [Fact]
    public async Task AnOlderSessionFileInUse_StillOpensAndIsClearedNextTime()
    {
        await WriteOlderSessionFileAsync();
        var logger = new Moq.Mock<ETL_SQL.Common.ILogger>();
        using (var reader = new SqliteConnection($"Data Source={DbPath()}"))
        {
            reader.Open();
            using var hold = reader.BeginTransaction(deferred: true);
            using var read = reader.CreateCommand();
            read.Transaction = hold;
            read.CommandText = "SELECT name FROM variables";
            using var rows = read.ExecuteReader();
            Assert.True(rows.Read());

            using var store = OlderStore(logger.Object);
            await store.InitializeAsync();
            Assert.Equal(["@n"], (await store.LoadVariablesAsync()).Item1.Keys);
        }
        SqliteConnection.ClearAllPools();
        Assert.Contains(logger.Invocations, call => call.Method.Name == "Warning");
        Assert.Contains(Marker, Encoding.UTF8.GetString(ReadShared(DbPath())));

        using (var store = OlderStore()) await store.InitializeAsync();
        SqliteConnection.ClearAllPools();
        Assert.DoesNotContain(Marker, Encoding.UTF8.GetString(ReadShared(DbPath())));
    }

    private sealed class UnavailableKeys : IKeyMaterialProvider
    {
        public ValueTask<ResolvedKeyMaterial> ResolveAsync(KeyMaterialRequest request, System.Threading.CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The key service is unavailable.");
    }

    /// <summary>A provider that fails is not a missing provider: nothing falls back to the machine key.</summary>
    [Fact]
    public async Task AKeyProviderThatFails_SavesNothingAndResumesNothing()
    {
        var root = Path.Combine(_dir, "sessions");
        using (var store = new SqliteSessionMetadataStore("s1", root, "synthetic-entropy", new UnavailableKeys()))
        {
            await store.InitializeAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => store.SaveConnectionsAsync(
                [new ETL_SQL.Core.Data.ConnectionInfo { Name = "db", Type = "MSSQL", ConnectionString = "Password=" + Marker }]));
            await Assert.ThrowsAnyAsync<Exception>(() => store.SaveDockerStateAsync("Password=" + Marker, new Dictionary<string, string> { ["db"] = Marker }));
            await Assert.ThrowsAnyAsync<Exception>(() => store.SaveVariablesAsync(
                new Dictionary<string, object?> { ["@s"] = Marker }, new Dictionary<string, VariableMetadata>()));
        }
        SqliteConnection.ClearAllPools();
        foreach (var table in new[] { "connections", "variables" }) Assert.Empty(Rows($"SELECT name, name FROM {table}"));
        Assert.Empty(Rows("SELECT key, value_json FROM docker_state"));

        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
        await Start(keys: true, $"DECLARE @s SECRET INPUT; CREATE CONNECTION db AS MSSQL({Target} || @s); step1: PRINT 'after';", inputs: [("@s", Marker)]);
        using (var store = new SqliteSessionMetadataStore("s1", root, "synthetic-entropy", new UnavailableKeys()))
        {
            await store.InitializeAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => store.LoadConnectionsAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => store.LoadVariablesAsync());
        }
    }

    /// <summary>The credential is asked for again, so access that was taken away since the interruption counts.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutAKeyProvider_ARevokedCredentialStopsTheResumedRunBeforeOutput(bool revoked)
    {
        var name = "ETLSQL_SYNTH_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        var sql = $"SET CONNECTION_PREVIEW_LIMIT = 0; CREATE CONNECTION db AS MSSQL(HOST = '127.0.0.1', DATABASE = 'd', USERNAME = 'u', PASSWORD = 'SECRET:{name}'); step1: PRINT 'after';";
        Environment.SetEnvironmentVariable(name, Marker);
        try
        {
            await Start(keys: false, sql);
            if (revoked) Environment.SetEnvironmentVariable(name, null);
            var run = await Resume(keys: false, sql);
            Assert.Equal(revoked, run.Error.Length > 0);
            Assert.Equal(!revoked, run.Output.Contains("after"));
            Assert.DoesNotContain(Marker, run.Output + run.Error);
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    private async Task<ETL_SQL.Core.Data.ConnectionInfo> Saved(bool keys)
    {
        var state = await NewRun(keys, "s1").Sessions.LoadSession("s1");
        SqliteConnection.ClearAllPools();
        return Assert.Single(state!.Connections);
    }

    // ── Which scripts a resumed run accepts ──────────────────────────────────

    [Theory]
    [InlineData("unchanged", false)]
    [InlineData("root", true)]
    [InlineData("child", true)]
    [InlineData("childMissing", true)]
    [InlineData("pinsMissing", true)]
    [InlineData("pinsEdited", true)]
    [InlineData("pinsFromAnotherSession", true)]
    public async Task Resume_AcceptsOnlyTheScriptsThatWereChecked(string change, bool refused)
    {
        foreach (var keys in new[] { false, true })
        {
            if (Directory.Exists(Path.Combine(_dir, "sessions"))) Directory.Delete(Path.Combine(_dir, "sessions"), true);
            var child = Write("c.etlsql", "PRINT 'in child';");
            var root = $"DECLARE @n INT = 5; step1: PRINT 'after'; RUN SCRIPT '{child}';";
            await Start(keys, root);

            switch (change)
            {
                case "root": root += " PRINT 'added';"; break;
                case "child": Write("c.etlsql", "PRINT 'in child'; PRINT 'added';"); break;
                case "childMissing": File.Delete(child); break;
                case "pinsMissing": Execute(DbPath(), "DELETE FROM preflight_pins"); break;
                case "pinsEdited": Execute(DbPath(), "UPDATE preflight_pins SET pins = substr(pins, 1, length(pins) - 12) || 'AAAAAAAAAAAA'"); break;
                case "pinsFromAnotherSession":
                    await Start(keys, root + " PRINT 'other';", "s2");
                    root += " PRINT 'other';";
                    Execute(DbPath(), $"ATTACH '{DbPath("s2")}' AS o; DELETE FROM preflight_pins; INSERT INTO preflight_pins SELECT * FROM o.preflight_pins; DETACH o;");
                    break;
            }

            var run = await Resume(keys, root);
            if (refused)
            {
                Assert.Contains("PREFLIGHT_PIN_MISMATCH", run.Error);
                Assert.DoesNotContain("after", run.Output);
                Assert.DoesNotContain("Resuming execution", run.Output);
            }
            else
            {
                Assert.Equal("", run.Error);
                Assert.Contains("in child", run.Output);
            }
        }
    }

    [Fact]
    public async Task Resume_WorksAfterTheFirstRunSealedTheScript()
    {
        var path = Write("root.etlsql", $"DECLARE @s SECRET = '{Marker}'; step1: PRINT 'after'; PRINT @s;");
        var (first, sessions) = NewRun(keys: true, "s1");
        first.CurrentScriptPath = path;
        first.ScriptPassword = "synthetic-seal-password";
        first.SealScriptOnFirstRun = true;
        await first.Evaluate(TestHelpers.Parse(File.ReadAllText(path)));
        await sessions.SaveSession("s1", first);
        Assert.Contains("ENC:", File.ReadAllText(path));

        var (second, again) = NewRun(keys: true, "s1");
        second.CurrentScriptPath = path;
        second.ScriptPassword = "synthetic-seal-password";
        await second.LoadSessionState((await again.LoadSession("s1"))!);
        second.IsResuming = true;
        await second.Evaluate(TestHelpers.Parse(File.ReadAllText(path)));
        Assert.Contains(second.Messages, m => m.Message == "after");
    }

    [Fact]
    public async Task Resume_ChecksAChildChosenAtRunTimeAgain()
    {
        var child = Write("c.etlsql", "DECLARE @k STRING INPUT; PRINT 'in child';");
        var root = $"DECLARE @p STRING = '{child}'; DECLARE @pub STRING = '{Marker}'; step1: PRINT 'after'; RUN SCRIPT @p WITH (@k = @pub);";
        await Start(keys: true, root);
        Write("c.etlsql", "DECLARE @k SECRET INPUT; PRINT 'in child';");

        var run = await Resume(keys: true, root);
        Assert.Contains("PROTECTION_CONFLICT", run.Error);
        Assert.DoesNotContain("in child", run.Output);
    }

    private Dictionary<string, string> Rows(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DbPath()}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new Dictionary<string, string>();
        while (reader.Read()) rows[reader.GetString(0)] = reader.GetString(1);
        return rows;
    }

    private static void Execute(string db, string sql)
    {
        using (var connection = new SqliteConnection($"Data Source={db}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
    }

    private static byte[] ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        file.CopyTo(copy);
        return copy.ToArray();
    }
}
