using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #188, PD-9: statements that empty their destination with a DELETE of their own and then write it
/// (GENERATE, GENERATE CALENDAR, COMPARE DATASETS, EXEC ... INTO, EXECUTE ... INTO) are refused when the
/// destination is a persistent SQLite table, WHAT_IF included, before the table is touched and, for the
/// INTO routes, before the native statement is sent.
///
/// <para>Oracle: the SQLite file read on a separate read-only connection. <c>sentinel</c> holds one row
/// and has a child row under ON DELETE CASCADE, so an emptying would show in both tables; <c>marker</c>
/// is written only by the native statement an INTO route would send.</para>
/// </summary>
public sealed class SqlitePersistentReplacementRouteTests
{
    private const string Rule = "ETLSQL-SQLITE-PROFILE-PersistentDestination";

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithDb(Func<Evaluator, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-gh188r-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "r.db");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var c = connection.CreateCommand();
                c.CommandText = """
                    CREATE TABLE sentinel(id INTEGER PRIMARY KEY, v TEXT); INSERT INTO sentinel VALUES (99, 's');
                    CREATE TABLE child(id INTEGER, sid INTEGER REFERENCES sentinel(id) ON DELETE CASCADE); INSERT INTO child VALUES (1, 99);
                    CREATE TABLE marker(x INTEGER);
                    """;
                c.ExecuteNonQuery();
            }
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            var db = path.Replace('\\', '/');
            await evaluator.Evaluate(Parse(
                $"CREATE CONNECTION db AS SQLITE(DATABASE='{db}');\nCREATE CONNECTION dbt AS SQLITE(DATABASE='{db}', TABLE='sentinel');"));
            await test(evaluator, path);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string State(string path)
    {
        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var c = connection.CreateCommand();
        c.CommandText = "SELECT (SELECT group_concat(x) FROM (SELECT id || '|' || v AS x FROM sentinel ORDER BY id)) || ';' || (SELECT count(*) FROM child) || ';' || (SELECT count(*) FROM marker)";
        return Convert.ToString(c.ExecuteScalar()) ?? "";
    }

    private const string Unchanged = "99|s;1;0";

    private const string Setup = "SELECT 1 AS id, 'a' AS v INTO #a;\nSELECT 1 AS id, 'b' AS v INTO #b;\n";

    public static TheoryData<string> Refused => new()
    {
        "GENERATE 3 ROWS INTO db.sentinel AS (id = 'SEQUENCE(1,1)', v = 'RANDOM(4)');",
        "GENERATE 3 ROWS INTO dbt AS (id = 'SEQUENCE(1,1)', v = 'RANDOM(4)');",
        "GENERATE CALENDAR FROM '2026-01-01' TO '2026-01-03' INTO db.sentinel;",
        Setup + "COMPARE DATASETS #a WITH #b KEY (id) INTO db.sentinel;",
        "EXEC ('INSERT INTO marker VALUES (1); SELECT 7 AS id, ''n'' AS v;') AT db INTO dbt;",
        "EXECUTE db INTO dbt BEGIN INSERT INTO marker VALUES (1); SELECT 7 AS id, 'n' AS v; END;",
        "EXEC ('INSERT INTO marker VALUES (1); SELECT 7 AS id, ''n'' AS v;') AT db INTO db.t;",
        "EXECUTE db INTO db.t BEGIN INSERT INTO marker VALUES (1); SELECT 7 AS id, 'n' AS v; END;",
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task PersistentSqliteDestination_IsRefusedBeforeAnyEffect(string script) => await WithDb(async (ev, path) =>
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(script)));
        Assert.Contains(Rule, error?.Message ?? "", StringComparison.Ordinal);
        Assert.Contains("does not replace the rows of a SQLite table", error!.Message, StringComparison.Ordinal);
        Assert.Equal(Unchanged, State(path));
    });

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task PersistentSqliteDestination_IsRefusedUnderWhatIf(string script) => await WithDb(async (ev, path) =>
    {
        // The temp inputs are built before the preview starts: under WHAT_IF a SELECT INTO no longer creates its
        // destination (#234 C-5), so the route would stop at the missing input before reaching the refusal.
        var routeOnly = script.StartsWith(Setup, StringComparison.Ordinal) ? script[Setup.Length..] : script;
        if (routeOnly.Length != script.Length) await ev.Evaluate(Parse(Setup));
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse("SET WHAT_IF ON;\n" + routeOnly)));
        Assert.Contains(Rule, error?.Message ?? "", StringComparison.Ordinal);
        Assert.Equal(Unchanged, State(path));
    });

    [Fact]
    public async Task InsideATransaction_IsRefusedAndTheTableIsUnchanged() => await WithDb(async (ev, path) =>
    {
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(
            "BEGIN TRANSACTION;\nGENERATE 3 ROWS INTO db.sentinel AS (id = 'SEQUENCE(1,1)', v = 'RANDOM(4)');\nCOMMIT;")));
        Assert.Contains(Rule, error?.Message ?? "", StringComparison.Ordinal);
        Assert.Equal(Unchanged, State(path));
    });

    [Fact]
    public async Task TemporaryDestinations_AndAppend_AreUnchanged() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse(Setup
            + "GENERATE 3 ROWS INTO #g AS (id = 'SEQUENCE(1,1)', v = 'RANDOM(4)');\n"
            + "GENERATE CALENDAR FROM '2026-01-01' TO '2026-01-03' INTO #c;\n"
            + "COMPARE DATASETS #a WITH #b KEY (id) INTO #d;\n"
            + "EXEC ('SELECT 7 AS id, ''n'' AS v;') AT db INTO #e;\n"
            + "EXECUTE db INTO #f BEGIN SELECT 8 AS id, 'm' AS v; END;\n"
            + "INSERT INTO db.sentinel (id, v) SELECT id, v FROM #e;\n"
            + "INSERT INTO db.sentinel (id, v) SELECT id, v FROM #f;"));
        await ev.Evaluate(Parse("SELECT COUNT(*) AS n FROM #g;"));
        Assert.Equal(3m, Convert.ToDecimal(ev.LastResult!.Rows[0]["n"]));
        await ev.Evaluate(Parse("SELECT COUNT(*) AS n FROM #c;"));
        Assert.Equal(3m, Convert.ToDecimal(ev.LastResult!.Rows[0]["n"]));
        await ev.Evaluate(Parse("SELECT COUNT(*) AS n FROM #d;"));
        Assert.Equal(1m, Convert.ToDecimal(ev.LastResult!.Rows[0]["n"]));
        Assert.Equal("7|n,8|m,99|s;1;0", State(path));
    });

    [Fact]
    public async Task NativeExecute_WithoutInto_IsUnchanged() => await WithDb(async (ev, path) =>
    {
        await ev.Evaluate(Parse("EXECUTE db BEGIN INSERT INTO marker VALUES (1); END;\nEXEC ('INSERT INTO marker VALUES (2)') AT db;"));
        Assert.Equal("99|s;1;2", State(path));
    });

    [Fact]
    public async Task OtherPersistentDestination_IsNotRefused() => await WithDb(async (ev, path) =>
    {
        var csv = Path.Combine(Path.GetDirectoryName(path)!, "g.csv").Replace('\\', '/');
        File.WriteAllText(csv, "id,v\n1,x\n");
        await ev.Evaluate(Parse($"CREATE CONNECTION f AS FLATFILE(PATH='{csv}');\nGENERATE 2 ROWS INTO f AS (id = 'SEQUENCE(5,1)', v = 'RANDOM(3)');"));
        Assert.StartsWith("id,v", File.ReadAllText(csv), StringComparison.Ordinal);
        Assert.Equal(3, File.ReadAllLines(csv).Count(l => l.Length > 0));
        Assert.Equal(Unchanged, State(path));
    });
}
