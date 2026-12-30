using System.Reflection;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>What <see cref="ConnectorContractTests"/> needs from a connector: a table with the text columns a and b.</summary>
public interface IContractFixture
{
    string Connector { get; }

    /// <summary>The table, or null if the connection itself is the destination, as it is for a file.</summary>
    string? Table { get; }

    IDataSource Connect(IExecutionContext context, int? port = null);

    /// <summary>Leaves only the rows ('7','keep') and ('8','keep'). Column a accepts no duplicates if the system can enforce that.</summary>
    Task SeedAsync();

    /// <summary>The rows as "7:keep,8:keep", read in another session, and without ETL-SQL where possible.</summary>
    Task<string> RowsAsync();

    /// <summary>"insert" adds ('9','other'), "update" sets b to 'other' in row 8 and "delete" removes row 8, all in another session.</summary>
    Task OtherSessionAsync(string change);

    bool RefusesDuplicates => true;

    /// <summary>Leaves an empty table with the text column a and a column v of a type that <see cref="TypeAnswer.StoredAs"/> names.</summary>
    Task CreateTypeTableAsync(string storedAs) => SeedAsync();

    /// <summary>What the column keeps of a value, where <see cref="TypeAnswer.Keeps"/> says that it isn't everything.</summary>
    object? WhatIsKept(object? value) => value;

    private static readonly Lazy<IConnectorRegistry> Registry = new(() =>
        DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<IConnectorRegistry>());

    static IDataSource Create(string connector, IExecutionContext context, string target, Dictionary<string, string>? options = null) =>
        Registry.Value.GetConnector(connector)!.CreateDataSource(context, target, options);
}

/// <summary>
/// GitHub #343: what a connector declares in its <see cref="WriteContract"/> is what happens. A new connector gets all of
/// this from one <see cref="IContractFixture"/>.
/// </summary>
public abstract class ConnectorContractTests(IContractFixture fixture)
{
    protected const string Kept = "7:keep,8:keep";
    private string Target => fixture.Table == null ? "db" : $"db.{fixture.Table}";

    /// <summary>A statement is refused, with nothing changed, exactly if the connector declares that.</summary>
    [Fact]
    public virtual async Task WhatItDeclares_IsWhatHappens()
    {
        var contract = Contract();
        bool Refuses(WriteAction action) => contract.Change == ChangeMethod.NotSupported
            || contract.Notices.Any(n => n.Level == NoticeLevel.Refused && n.Action.HasFlag(action));

        foreach (var (statement, refused, expected) in new[]
        {
            ($"SELECT a, 'new' AS b INTO {Target} FROM #s;", contract.Replace == ReplaceMethod.NotSupported, "7:new"),
            ($"UPDATE {Target} SET b = 'new' WHERE a = '7';", Refuses(WriteAction.UpdateAndDelete), "7:new,8:keep"),
            ($"DELETE FROM {Target} WHERE a = '7';", Refuses(WriteAction.UpdateAndDelete), "8:keep"),
            ($"MERGE INTO {Target} AS t USING #s AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';", Refuses(WriteAction.Merge), "7:new,8:keep")
        })
        {
            await fixture.SeedAsync();
            var error = await Run("CREATE TABLE #s (a VARCHAR(20)); INSERT INTO #s VALUES ('7');\n" + statement);
            Assert.True(refused == error is not null, $"{statement} declared refused: {refused}, error: {error}");
            var rows = await fixture.RowsAsync();
            Assert.True((refused ? Kept : expected) == rows, $"{statement} left {rows}");
        }
    }

    /// <summary>#633: the connector says how many rows arrived, for rows that are added and for rows that replace the others.</summary>
    [Fact]
    public virtual async Task TheRowsItConfirms_AreTheRowsThatArrived()
    {
        async Task<WriteResult> Write(bool append)
        {
            await fixture.SeedAsync();
            await using var ev = Evaluator();
            return await Destination(ev).WriteAsync(
                new[] { ScriptedSource.Batch("1", "new"), ScriptedSource.Batch("2", "new") }.ToAsyncEnumerable(), append, CancellationToken.None);
        }

        Assert.Equal(new WriteResult(2), await Write(append: true));
        Assert.Equal("1:new,2:new," + Kept, await fixture.RowsAsync());
        if (Contract().Replace == ReplaceMethod.NotSupported) return;
        Assert.Equal(new WriteResult(2), await Write(append: false));
        Assert.Equal("1:new,2:new", await fixture.RowsAsync());
    }

    /// <summary>#636: what a connector says about each type is true, also for the largest and smallest values.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public virtual async Task EveryTypeComesBackTheSame_OrIsRefused()
    {
        var wrong = new List<string>();
        foreach (var (name, answer) in Contract().Types)
        {
            // DECIMAL(p, s) has the size that the table's owner chose.
            var column = answer.StoredAs.Replace("(p, s)", "(28, 10)");
            var values = TypeLimits.Of(name).Where(value => column == answer.StoredAs || DeclaredType.Of(column)!.Holds(value)).ToArray();
            await fixture.CreateTypeTableAsync(column);
            // A type that is checked can refuse a value, so each one gets its own statement.
            var loads = answer.Fit is TypeFit.Exact or TypeFit.Converted ? [values] : values.Select(value => new[] { value }).ToArray();
            var number = 100;
            foreach (var load in loads)
            {
                var first = number;
                var error = await Run($"INSERT INTO {Target} SELECT a, v FROM scripted;", new TypedSource(name, load.Select(value => ($"{number++}", value)).ToList()));
                if (error != null)
                {
                    var allowed = answer.Fit == TypeFit.Refused || answer.Fit == TypeFit.Checked && $"{error}".Contains("VALUE_NOT_STORABLE");
                    if (!allowed) wrong.Add($"{name}: {error.Message}");
                    continue;
                }
                if (answer.Fit == TypeFit.Refused) wrong.Add($"{name}: declared as refused, but it was written");

                await using var ev = Evaluator();
                var v = answer.Fit == TypeFit.Exact ? "v" : (answer.Back ?? $"CAST(... AS {name})").Replace("...", "v");
                var sql = $"SELECT a, v INTO #back FROM {Target};\nSELECT a, {v} AS v FROM #back;"; // the engine makes the CAST, not the database
                if (await ReplaceTestRun.RunAsync(ev, sql) is { } unreadable)
                {
                    wrong.Add($"{name}: could not be read: {unreadable.Message}");
                    continue;
                }
                var found = ev.LastResult!.Rows.ToDictionary(row => $"{row["a"]}", row => row["v"]);
                for (var i = 0; i < load.Length; i++)
                {
                    var key = $"{first + i}";
                    if (!found.TryGetValue(key, out var value)) wrong.Add($"{name}: the row for {TypeLimits.Text(load[i])} is missing");
                    else if (!TypeLimits.Same(answer.Keeps == null ? load[i] : fixture.WhatIsKept(load[i]), value)) wrong.Add($"{name}: {TypeLimits.Text(load[i])} came back as {TypeLimits.Text(value)}");
                }
            }
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>#619: an error says what was wrong and where. It never shows a value from the data, also not if the server's own message does.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public virtual async Task AnError_NeverShowsAValue()
    {
        const string value = "Zq7Secret";
        var errors = new List<string>();
        async Task Try(string what, string sql)
        {
            if (await Run(sql) is { } error) errors.Add($"{what}: {error}");
        }

        await fixture.SeedAsync();
        await Try("two rows with the same key", $"INSERT INTO {Target} (a, b) VALUES ('{value}', 'x'), ('{value}', 'y');");
        await Try("a row", $"INSERT INTO {Target} (a, b) VALUES ('{value}', 'x');");
        await Try("a key that exists", $"INSERT INTO {Target} (a, b) VALUES ('{value}', 'y');");
        await Try("an update to a key that exists", $"UPDATE {Target} SET a = '{value}' WHERE a = '7';");
        await Try("a long text", $"INSERT INTO {Target} (a, b) VALUES ('1', '{string.Concat(Enumerable.Repeat(value, 1000))}');");
        if (fixture.Table != null && fixture.Connector is not ("MONGODB" or "NEO4J"))
        {
            await Try("a native duplicate", $"EXECUTE db BEGIN INSERT INTO {fixture.Table} SELECT a, b FROM {fixture.Table} END;");
            await Try("a native conversion", $"EXECUTE db BEGIN SELECT CAST(a AS DECIMAL(5)) AS n FROM {fixture.Table} END;");
        }
        foreach (var type in new[] { "INT", "FLOAT", "DATE", "TIME", "DATETIME", "UNIQUEIDENTIFIER", "VARBINARY" })
        {
            await fixture.CreateTypeTableAsync(Contract().Types[type].StoredAs.Replace("(p, s)", "(28, 10)"));
            await Try($"a text for {type}", $"INSERT INTO {Target} (a, v) VALUES ('1', '{value}');");
        }

        var shown = errors.Where(error => error.Contains("Zq7", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(shown.Count == 0, string.Join("\n", shown));
    }

    /// <summary>#633: what the connector says before the write is true for an ordinary table: nothing stands in the way.</summary>
    [Fact]
    public virtual async Task TheCheckBeforeAWrite_ChangesNothing_AndAcceptsAnOrdinaryTable()
    {
        await fixture.SeedAsync();
        await using var ev = Evaluator();
        foreach (var action in new[] { WriteAction.Add, WriteAction.Replace, WriteAction.UpdateAndDelete, WriteAction.Merge })
            Assert.Empty(await Destination(ev).CheckAsync(new WritePlan(action), CancellationToken.None));
        Assert.Equal(Kept, await fixture.RowsAsync());
    }

    [Fact]
    public virtual async Task AReplacementThatFails_LeavesThePreviousRows()
    {
        if (!KeepsRowsOnFailure()) return;
        var sources = new List<ScriptedSource> { new(0, fail: true), new(3, fail: true) }; // before the first row, and after several batches
        if (fixture.RefusesDuplicates) sources.Add(new(3, fail: false, lastValue: "x", lastKey: "1")); // the system refuses the last row
        foreach (var source in sources)
        {
            await fixture.SeedAsync();
            Assert.NotNull(await Run($"SELECT a, b INTO {Target} FROM scripted;", source));
            Assert.Equal(Kept, await fixture.RowsAsync());
        }
    }

    [Fact]
    public virtual async Task ACancelledReplacement_LeavesThePreviousRows()
    {
        if (!KeepsRowsOnFailure()) return;
        await fixture.SeedAsync();
        await using var ev = Evaluator();
        using var cts = new CancellationTokenSource();
        async IAsyncEnumerable<DataTable> CancelAfterOne()
        {
            yield return ScriptedSource.Batch("1", "new");
            await cts.CancelAsync();
            yield return ScriptedSource.Batch("2", "new");
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Destination(ev).WriteBatches(CancelAfterOne(), append: false, cts.Token));
        Assert.Equal(Kept, await fixture.RowsAsync());
    }

    [Fact]
    public virtual async Task AReplacement_CanReadWhatItReplaces_AndCanBeEmpty()
    {
        if (!KeepsRowsOnFailure()) return;
        await fixture.SeedAsync();
        Assert.Null(await Run($"SELECT a, 'new' AS b INTO {Target} FROM {Target};"));
        Assert.Equal("7:new,8:new", await fixture.RowsAsync());
        Assert.Null(await Run($"SELECT a, b INTO {Target} FROM {Target} WHERE a = 'none';"));
        Assert.Equal("", await fixture.RowsAsync());
    }

    [Fact]
    public virtual async Task AFailedReplacementInATransaction_NeverLosesTheRows()
    {
        if (!KeepsRowsOnFailure()) return;
        await fixture.SeedAsync();
        // COMMIT may be refused, but the previous rows stay either way.
        await Run($"BEGIN TRANSACTION;\nBEGIN TRY\nSELECT a, b INTO {Target} FROM scripted;\nEND TRY\nBEGIN CATCH\nPRINT 'caught';\nEND CATCH;\nCOMMIT;",
            fixture.RefusesDuplicates ? new ScriptedSource(3, fail: false, lastValue: "x", lastKey: "1") : new(3, fail: true));
        Assert.Equal(Kept, await fixture.RowsAsync());
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public virtual async Task ACheckedRewrite_NeverUndoesAnotherSessionsChange()
    {
        await using var ev = Evaluator();
        if (Contract().Change is not (ChangeMethod.CheckedRewrite or ChangeMethod.ByRow) || await ChangesByRowAsync(ev)) return;
        await RewriteTest.KeepsTheOtherSessionsChangeAsync(Target, () => fixture.Connect(ev), fixture.SeedAsync, fixture.RowsAsync,
            "insert", "update", "delete", fixture.OtherSessionAsync);
    }

    [Fact]
    [Trait("CompatBreak", "0.25")]
    public virtual async Task ARowChange_StopsOnlyIfAnotherSessionChangedTheSameRow()
    {
        await using var ev = Evaluator();
        if (!await ChangesByRowAsync(ev)) return;
        await RowChangeTest.StopsOnlyForItsOwnRowsAsync(Target, () => fixture.Connect(ev), fixture.SeedAsync, fixture.RowsAsync, fixture.OtherSessionAsync);
    }

    /// <summary>All of a statement's changes are made, or none: here the system refuses the last one.</summary>
    [Fact]
    public virtual async Task RowChangesThatFailPartWay_LeaveEveryRow()
    {
        await using var ev = Evaluator();
        if (!fixture.RefusesDuplicates || !await ChangesByRowAsync(ev)) return;
        await fixture.SeedAsync();
        Assert.NotNull(await Run(
            $"CREATE TABLE #s (a VARCHAR(20), b VARCHAR(20)); INSERT INTO #s VALUES ('8', 'x'), ('1', 'x'), ('2', 'x');\n"
            + $"MERGE INTO {Target} AS t USING #s AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new' WHEN NOT MATCHED THEN INSERT (a, b) VALUES ('1', s.b);"));
        Assert.Equal(Kept, await fixture.RowsAsync());
    }

    /// <summary>One MERGE that updates, deletes and inserts, also a row with the key that it deletes.</summary>
    [Fact]
    public virtual async Task AMerge_UpdatesDeletesAndInserts()
    {
        if (Contract().Change is not (ChangeMethod.ByRow or ChangeMethod.CheckedRewrite)) return;
        await fixture.SeedAsync();
        Assert.Null(await Run(
            $"CREATE TABLE #s (k VARCHAR(20), a VARCHAR(20)); INSERT INTO #s VALUES ('7', '7'), ('none', '8');\n"
            + $"MERGE INTO {Target} AS t USING #s AS s ON t.a = s.k WHEN MATCHED THEN UPDATE SET b = 'new' "
            + "WHEN NOT MATCHED THEN INSERT (a, b) VALUES (s.a, 'added') WHEN NOT MATCHED BY SOURCE THEN DELETE;"));
        Assert.Equal("7:new,8:added", await fixture.RowsAsync());
    }

    [Fact]
    public virtual async Task AConnectionLostWhileTheRowsArePublished_ReportsAnUnknownOutcome_AndIsNotRetried()
    {
        if (fixture is not ICommitTarget server) return;
        foreach (var serverGetsIt in new[] { true, false })
        {
            await fixture.SeedAsync();
            await using var proxy = new CommitCuttingProxy(server, forwardCommit: serverGetsIt);
            await using var ev = Evaluator(port: proxy.Port);
            var error = await Assert.ThrowsAsync<ExecutionException>(() =>
                Destination(ev).WriteBatches(new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), append: false));
            Assert.Contains("unknown", error.Message);
            Assert.Equal(TransientFailureKind.None, error.TransientKind);
            Assert.Equal(1, proxy.Commits);
            Assert.Equal(serverGetsIt ? "1:new" : Kept, await fixture.RowsAsync());
        }
    }

    /// <summary>The commit of a row change is cut too. A driver may ask the server again, if that is safe there.</summary>
    [Fact]
    public virtual async Task AConnectionLostWhileRowChangesAreCommitted_NeverClaimsAWrongOutcome()
    {
        await using var direct = Evaluator();
        if (fixture is not ICommitTarget server || !await ChangesByRowAsync(direct)) return;
        foreach (var serverGetsIt in new[] { true, false })
        {
            await fixture.SeedAsync();
            await using var proxy = new CommitCuttingProxy(server, forwardCommit: serverGetsIt);
            var error = await ReplaceTestRun.RunAsync(Evaluator(port: proxy.Port), // A MERGE, because the database itself may run an UPDATE.
                $"SELECT '7' AS a INTO #s;\nMERGE INTO {Target} AS t USING #s AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';");
            Assert.NotEqual(0, proxy.Commits);
            if (error != null) Assert.Contains("unknown", error.Message);
            Assert.Equal(error == null || serverGetsIt ? "7:new,8:keep" : Kept, await fixture.RowsAsync());
        }
    }

    private async Task<bool> ChangesByRowAsync(Evaluator ev)
    {
        await fixture.SeedAsync();
        return Contract().Change == ChangeMethod.ByRow && await ((IRowChanges)Destination(ev)).CanChangeByRowAsync(CancellationToken.None);
    }

    private bool KeepsRowsOnFailure() => Contract().Replace is ReplaceMethod.Staged or ReplaceMethod.Transaction;

    private WriteContract Contract() => fixture.Connect(ETL_SQL.Core.Common.SystemExecutionContext.Instance).Writes;

    private IDataSource Destination(Evaluator ev) => fixture.Table == null ? ev.Connections["db"] : ev.Connections["db"].WithTable(fixture.Table);

    protected Evaluator Evaluator(IDataSource? source = null, int? port = null)
    {
        var ev = ReplaceTestRun.Evaluator(source);
        ev.Connections["db"] = fixture.Connect(ev, port);
        return ev;
    }

    private Task<Exception?> Run(string sql, IDataSource? source = null) => ReplaceTestRun.RunAsync(Evaluator(source), sql);
}

/// <summary>Every connector that replaces or changes data takes part in the suite, or has a reason not to.</summary>
[Trait("Category", "Integration")]
public class ConnectorContractCoverageTests
{
    private static readonly Dictionary<string, string> Excused = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MOCKDB"] = "it is a test double that keeps its rows in memory",
    };

    [Fact]
    public async Task EveryConnectorThatRewritesData_IsCovered()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var writable = services.GetServices<IConnector>()
            .Where(c => c.DescribeWrites(new Dictionary<string, string>()) is var w
                && (w.Replace is not (ReplaceMethod.NotSupported or ReplaceMethod.Sends) || w.Change != ChangeMethod.NotSupported))
            .Select(c => c.Name);
        var covered = Assembly.GetExecutingAssembly().GetTypes()
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(ConnectorContractTests)))
            .Select(t => ((IContractFixture)Activator.CreateInstance(t.GetConstructors().Single().GetParameters().Single().ParameterType)!).Connector)
            .Distinct() // MongoDB has a single server and a replica set
            .Concat(Excused.Keys);
        Assert.Equal(writable.Order(StringComparer.Ordinal), covered.Order(StringComparer.Ordinal));
    }
}

/// <summary>A file in its own folder. A file has no other sessions and no rule against duplicates.</summary>
public abstract class FileContractFixture(string connector, string extension, bool trims = false) : IContractFixture, IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.GetFullPath($"xar_{Guid.NewGuid():N}")).FullName;
    private string File => Path.Combine(_root, "d." + extension);

    public string Connector => connector;
    public string? Table => null;
    public bool RefusesDuplicates => false;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    public IDataSource Connect(IExecutionContext context, int? port = null) =>
        IContractFixture.Create(connector, context, File, trims
            ? new(StringComparer.OrdinalIgnoreCase) { ["PATH"] = File, ["TRIM"] = "OFF" }
            : new(StringComparer.OrdinalIgnoreCase) { ["PATH"] = File });

    public virtual object? WhatIsKept(object? value) => value;

    public Task CreateTypeTableAsync(string storedAs)
    {
        System.IO.File.Delete(File);
        return Task.CompletedTask;
    }

    public async Task SeedAsync()
    {
        System.IO.File.Delete(File);
        await Query("CREATE TABLE #old (a VARCHAR(20), b VARCHAR(20)); INSERT INTO #old VALUES ('7', 'keep'), ('8', 'keep'); INSERT INTO db SELECT a, b FROM #old;");
    }

    /// <summary>Read by the connector itself, on a new connection. An empty JSON or XML file has no columns to name.</summary>
    public async Task<string> RowsAsync() =>
        string.Join(",", (await Query("SELECT * FROM db;"))!.Rows.Select(r => $"{r["a"]}:{r["b"]}").Order(StringComparer.Ordinal));

    public Task OtherSessionAsync(string change) => throw new NotSupportedException();

    private async Task<DataTable?> Query(string sql)
    {
        await using var ev = ReplaceTestRun.Evaluator(null);
        ev.Connections["db"] = Connect(ev);
        await ev.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return ev.LastResult;
    }
}

public sealed class FlatFileContractFixture() : FileContractFixture("FLATFILE", "csv", trims: true)
{
    public override object? WhatIsKept(object? value) => value is string text && string.IsNullOrWhiteSpace(text) ? null : value;
}

public sealed class JsonContractFixture() : FileContractFixture("JSON", "json", trims: true);
public sealed class XmlContractFixture() : FileContractFixture("XML", "xml", trims: true);
public sealed class ExcelContractFixture() : FileContractFixture("EXCEL", "xlsx")
{
    public override object? WhatIsKept(object? value) => value switch
    {
        decimal number => (decimal)(double)number, // 15 digits
        DateTime moment => moment.AddTicks(-(moment.Ticks % TimeSpan.TicksPerMillisecond)),
        "" => null,
        string text => text.Replace("\r\n", "\n"),
        _ => value
    };
}

public sealed class AvroContractFixture() : FileContractFixture("AVRO", "avro");
public sealed class ParquetContractFixture() : FileContractFixture("PARQUET", "parquet");

public sealed class FlatFileContractTests(FlatFileContractFixture f) : ConnectorContractTests(f), IClassFixture<FlatFileContractFixture>;
public sealed class JsonContractTests(JsonContractFixture f) : ConnectorContractTests(f), IClassFixture<JsonContractFixture>;
public sealed class XmlContractTests(XmlContractFixture f) : ConnectorContractTests(f), IClassFixture<XmlContractFixture>;
public sealed class ExcelContractTests(ExcelContractFixture f) : ConnectorContractTests(f), IClassFixture<ExcelContractFixture>;
public sealed class AvroContractTests(AvroContractFixture f) : ConnectorContractTests(f), IClassFixture<AvroContractFixture>;
public sealed class ParquetContractTests(ParquetContractFixture f) : ConnectorContractTests(f), IClassFixture<ParquetContractFixture>;

public sealed class SqliteContractFixture : IContractFixture, IDisposable
{
    private readonly string _file = Path.GetFullPath($"xar_{Guid.NewGuid():N}.db");
    public string Connector => "SQLITE";
    public string? Table => "d";
    public IDataSource Connect(IExecutionContext context, int? port = null) => IContractFixture.Create("SQLITE", context, $"Data Source={_file}");
    public Task SeedAsync() => Query("DROP TABLE IF EXISTS d; CREATE TABLE d (a TEXT PRIMARY KEY, b TEXT); INSERT INTO d VALUES ('7','keep'),('8','keep')");
    public Task CreateTypeTableAsync(string storedAs) => Query($"DROP TABLE IF EXISTS d; CREATE TABLE d (a TEXT, v {storedAs})");
    public Task<string> RowsAsync() => Query("SELECT COALESCE(GROUP_CONCAT(a || ':' || b), '') FROM (SELECT a, b FROM d ORDER BY a)");
    public Task OtherSessionAsync(string change) => throw new NotSupportedException();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    internal async Task<string> Query(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_file};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return $"{await command.ExecuteScalarAsync()}";
    }
}

public sealed class SqliteContractTests(SqliteContractFixture f) : ConnectorContractTests(f), IClassFixture<SqliteContractFixture>
{
    /// <summary>#633: a trigger can leave a row out, and SQLite reports no error then.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task ARowThatATriggerLeavesOut_FailsTheStatement_AndNothingIsSaved()
    {
        await f.SeedAsync();
        await f.Query("CREATE TRIGGER skips BEFORE INSERT ON d WHEN NEW.a = '2' BEGIN SELECT RAISE(IGNORE); END");
        await using var ev = ReplaceTestRun.Evaluator(null);
        var error = await Assert.ThrowsAsync<ExecutionException>(() => f.Connect(ev).WithTable("d").WriteBatches(
            new[] { ScriptedSource.Batch("1", "new"), ScriptedSource.Batch("2", "new") }.ToAsyncEnumerable(), append: true));
        Assert.Contains("SQLITE [ROWS_NOT_CONFIRMED]: 2 rows were sent, and the system confirmed 1", error.Message);
        Assert.Equal("7:keep,8:keep", await f.RowsAsync());
    }

    /// <summary>SQLite does not count the rows that a view's triggers write, so nothing can be confirmed.</summary>
    [Fact]
    public async Task AViewWithATrigger_CanStillBeWritten()
    {
        await f.SeedAsync();
        await f.Query("DROP VIEW IF EXISTS v; CREATE VIEW v AS SELECT a, b FROM d; CREATE TRIGGER into_d INSTEAD OF INSERT ON v BEGIN INSERT INTO d VALUES (NEW.a, NEW.b); END");
        await using var ev = ReplaceTestRun.Evaluator(null);
        Assert.Equal(WriteResult.NotStated, await f.Connect(ev).WithTable("v").WriteAsync(
            new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), append: true, CancellationToken.None));
        Assert.Equal("1:new,7:keep,8:keep", await f.RowsAsync());
    }
}
