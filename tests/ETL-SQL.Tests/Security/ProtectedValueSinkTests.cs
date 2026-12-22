using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// A protected value leaves the engine only to authenticate or to be a key. Native SQL,
/// data writes and file operations refuse it without quoting it. Synthetic values only.
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class ProtectedValueSinkTests : IDisposable
{
    private const string Marker = "SYNTHMARK7";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-pvs-" + Guid.NewGuid().ToString("N"));

    public ProtectedValueSinkTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException ex) { Console.Error.WriteLine($"Temp cleanup skipped for {_dir}: {ex.Message}"); }
    }

    private string At(string name) => Path.Combine(_dir, name).Replace('\\', '/');

    private static async Task<(string Output, Exception? Error)> Run(string sql)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        Exception? error = null;
        try { await eval.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse()); }
        catch (Exception ex) { error = ex; }
        var rows = eval.LastResult is { } table
            ? string.Join("\n", table.Rows.Select(r => string.Join("|", table.ColumnNames.Select(c => Convert.ToString(r[c])))))
            : "";
        return (string.Join("\n", eval.Messages) + "\n" + rows, error);
    }

    private static void AssertRefused(string code, (string Output, Exception? Error) run)
    {
        Assert.NotNull(run.Error);
        Assert.Contains(code, run.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker, run.Output + run.Error, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The public case shows that the statement really reaches the server, so the others prove something.</summary>
    [Theory]
    [InlineData("SUBJECT @p BODY 'x'", true)]
    [InlineData("SUBJECT 'x' BODY @p", true)]
    [InlineData("SUBJECT @s BODY 'x'", false)]
    [InlineData("SUBJECT 'x' BODY @s", false)]
    [InlineData("SUBJECT 'x' BODY 'v ' || @s", false)]
    public async Task AMail_CarriesAPublicValueButNeverAProtectedOne(string content, bool isPublic)
    {
        await using var server = new ETL_SQL.Tests.Connectors.PlaintextCredentialTests.PlainSmtpServer();
        var run = await Run($"CREATE CONNECTION m AS SMTP(HOST='127.0.0.1', PORT={server.Port}); DECLARE @s SECRET = '{Marker}'; DECLARE @p STRING = 'PUBLICOK'; " +
            $"SEND EMAIL TO 'ops@example.test' FROM 'etl@example.test' {content} AT m;");
        var received = string.Join("\n", server.Commands.Concat(server.MessageLines));
        Assert.DoesNotContain(Marker, received, StringComparison.OrdinalIgnoreCase);
        if (isPublic)
        {
            Assert.Null(run.Error);
            Assert.Contains("PUBLICOK", received);
        }
        else AssertRefused(ProtectedValueException.ToDestination, run);
    }

    [Fact]
    public async Task WritingAProtectedValueToAFile_IsRefused_AndLeavesTheFileAlone()
    {
        File.WriteAllText(At("keep.csv"), "v\nbefore\n");
        var run = await Run($"CREATE CONNECTION dest AS FLATFILE(PATH='{At("keep.csv")}'); DECLARE @s SECRET = '{Marker}'; SELECT @s AS v INTO dest;");
        AssertRefused(ProtectedValueException.ToDestination, run);
        Assert.Equal("v\nbefore\n", File.ReadAllText(At("keep.csv")));
    }

    [Fact]
    public async Task WritingADerivedValueToAFile_IsRefused()
    {
        var run = await Run($"CREATE CONNECTION dest AS FLATFILE(PATH='{At("d.csv")}'); DECLARE @s SECRET = '{Marker}'; DECLARE @a STRING = @s; SELECT LOWER(@a) || 'x' AS v INTO dest;");
        AssertRefused(ProtectedValueException.ToDestination, run);
        Assert.False(File.Exists(At("d.csv")) && File.ReadAllText(At("d.csv")).Contains(Marker, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WritingAPublicValueToAFile_StillWorks()
    {
        var run = await Run($"CREATE CONNECTION dest AS FLATFILE(PATH='{At("p.csv")}'); DECLARE @s SECRET = '{Marker}'; DECLARE @p STRING = 'PUBLICOK'; SELECT @p AS v INTO dest;");
        Assert.Null(run.Error);
        Assert.Contains("PUBLICOK", File.ReadAllText(At("p.csv")));
    }

    [Fact]
    public async Task InsertingAProtectedValueIntoADeclaredTable_IsRefused() => AssertRefused(
        ProtectedValueException.ToDestination,
        await Run($"CREATE TABLE #t (v VARCHAR(50)); DECLARE @s SECRET = '{Marker}'; INSERT INTO #t (v) VALUES (@s);"));

    /// <summary>#321: temp tables refuse a protected value in either storage, and the failed statement leaves no table behind.</summary>
    [Theory]
    [InlineData("SELECT @s AS v INTO #t;")]
    [InlineData("SELECT k, g || @s AS v INTO #t FROM #n;")]
    [InlineData("SELECT DISTINCT @s AS v INTO #t FROM #n;")]
    [InlineData("SELECT k, FIRST_VALUE(@s) OVER (ORDER BY k) AS v INTO #t FROM #n;")]
    [InlineData("WITH c AS (SELECT @s AS v) SELECT v INTO #t FROM c;")]
    public async Task SelectingAProtectedValueIntoATempTable_IsRefused(string select)
    {
        foreach (var persistent in new[] { true, false })
        {
            var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            eval.IsPersistentSession = persistent;
            var sql = Rows + select;
            var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
                await eval.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse()));

            Assert.Contains(ProtectedValueException.ToDestination, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Marker, error + string.Join("\n", eval.Messages), StringComparison.OrdinalIgnoreCase);
            Assert.False(eval.Connections.ContainsKey("#t"), $"#t was left behind (persistent: {persistent}).");
        }
    }

    /// <summary>A CTE used to replace the value with the literal mask, so a write stored eight asterisks and a comparison failed.</summary>
    [Fact]
    public async Task ACte_KeepsTheProtectedValueItself()
    {
        var run = await Run($"DECLARE @s SECRET = '{Marker}'; WITH c AS (SELECT @s AS v) SELECT CASE WHEN v = '{Marker}' THEN 'SAME' ELSE 'CHANGED' END AS r FROM c;");
        Assert.Null(run.Error);
        Assert.DoesNotContain("CHANGED", run.Output);

        AssertRefused(ProtectedValueException.ToDestination, await Run(
            $"CREATE CONNECTION dest AS FLATFILE(PATH='{At("cte.csv")}'); DECLARE @s SECRET = '{Marker}'; WITH c AS (SELECT @s AS v) SELECT v INTO dest FROM c;"));
        Assert.False(File.Exists(At("cte.csv")) && File.ReadAllText(At("cte.csv")).Contains("****"));
    }

    [Fact]
    public void CastingAProtectedValue_ConvertsItAndKeepsItProtected()
    {
        Assert.Equal(ProtectedValue.Protect(42), TypeConverter.Cast(ProtectedValue.Protect("42")!, "INT"));
        var error = Assert.Throws<ProtectedValueException>(() => TypeConverter.Cast(ProtectedValue.Protect(Marker)!, "INT"));
        Assert.DoesNotContain(Marker, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ARefusedSelectInto_KeepsTheRowsATempTableAlreadyHad()
    {
        var run = await Run($"SELECT 'PUBLICOK' AS v INTO #t; DECLARE @s SECRET = '{Marker}'; " +
            "BEGIN TRY SELECT @s AS v INTO #t; END TRY BEGIN CATCH PRINT ERROR_MESSAGE(); END CATCH; SELECT v FROM #t;");
        Assert.Null(run.Error);
        Assert.Contains(ProtectedValueException.ToDestination, run.Output);
        Assert.Contains("PUBLICOK", run.Output);
        Assert.DoesNotContain(Marker, run.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("EXEC (@q);")]
    [InlineData("EXEC ('SELECT ''' || @s || ''' AS v');")]
    [InlineData("EXEC ('SELECT ''${@s}'' AS v');")]
    public async Task CodeBuiltFromAProtectedValue_IsRefusedBeforeItIsParsed(string exec) => AssertRefused(
        ProtectedValueException.AsCode,
        await Run($"DECLARE @s SECRET = '{Marker}'; DECLARE @q STRING = 'SELECT ' || @s; {exec}"));

    [Fact]
    public async Task CodeThatNamesAProtectedVariable_Runs()
    {
        var run = await Run($"DECLARE @s SECRET = '{Marker}'; EXEC ('SELECT @s AS v');");
        Assert.Null(run.Error);
        Assert.DoesNotContain(Marker, run.Output);
    }

    [Fact]
    public async Task AFileOperationOnAProtectedPath_IsRefused()
    {
        File.WriteAllText(At("a.txt"), "x");
        AssertRefused(ProtectedValueException.ToDestination, await Run($"DECLARE @s SECRET = '{At(Marker)}'; COPY FILE '{At("a.txt")}' TO @s;"));
    }

    [Fact]
    public async Task ProtectedNumbers_StillDriveLoops()
    {
        var run = await Run("DECLARE @n INT PASSWORD = 2; DECLARE @i INT = 0; WHILE @i < @n BEGIN SET @i = @i + 1; PRINT 'turn'; END");
        Assert.Null(run.Error);
        Assert.Equal(2, run.Output.Split("turn").Length - 1);
    }

    [Fact]
    public async Task AProtectedList_IsLoopedOverMasked()
    {
        var run = await Run($"DECLARE @s SECRET = '{Marker}'; DECLARE @l LIST = (SELECT @s AS v); FOREACH @x IN @l BEGIN PRINT @x; END");
        Assert.Null(run.Error);
        Assert.DoesNotContain(Marker, run.Output);
        Assert.Contains("********", run.Output);
    }

    [Fact]
    public void ASpilledProtectedValue_IsSealed_AndComesBackProtected()
    {
        string[] columns = ["a", "b"];
        using var packer = new ETL_SQL.Engine.Engines.RowPacker();
        var bytes = packer.Pack(new Row { ["a"] = ProtectedValue.Protect(Marker), ["b"] = "PUBLICOK" }, columns);

        Assert.DoesNotContain(Marker, System.Text.Encoding.UTF8.GetString(bytes) + System.Text.Encoding.Unicode.GetString(bytes));
        var row = ETL_SQL.Engine.Engines.RowPacker.Unpack(bytes, columns);
        Assert.Equal(ProtectedValue.Protect(Marker), row["a"]);
        Assert.Equal("PUBLICOK", row["b"]);
    }

    // ── Query operators over protected columns ───────────────────────────────

    private const string Rows = "CREATE TABLE #n (k INT, g VARCHAR(5)); INSERT INTO #n VALUES (1,'a'),(2,'a'),(3,'b'); DECLARE @s SECRET = 'SYNTHMARK7'; DECLARE @n INT PASSWORD = 1; ";

    [Theory]
    [InlineData("SELECT k, @s || k AS v FROM #n ORDER BY v DESC", 3)]
    [InlineData("SELECT DISTINCT @s AS v FROM #n", 1)]
    [InlineData("SELECT @s || g AS v, COUNT(*) AS c FROM #n GROUP BY @s || g", 2)]
    [InlineData("SELECT @s AS v UNION SELECT @s || 'x'", 2)]
    [InlineData("SELECT @s AS v UNION ALL SELECT 'PUBLICOK'", 2)]
    [InlineData("SELECT a.v FROM (SELECT k, @s || k AS v FROM #n) a JOIN (SELECT k, @s || k AS v FROM #n) b ON a.v = b.v", 3)]
    [InlineData("SELECT k, LAG(@s || k) OVER (ORDER BY k) AS v FROM #n", 3)]
    [InlineData("SELECT k, FIRST_VALUE(@s || k) OVER (PARTITION BY g ORDER BY k) AS v FROM #n", 3)]
    [InlineData("SELECT k, ROW_NUMBER() OVER (PARTITION BY @s || g ORDER BY k) AS r, @s AS v FROM #n", 3)]
    [InlineData("SELECT g, STRING_AGG(@s || k, ',') AS v FROM #n GROUP BY g", 2)]
    [InlineData("WITH c AS (SELECT k, @s || k AS v FROM #n) SELECT v FROM c WHERE k > 1", 2)]
    [InlineData("SELECT * FROM (VALUES (1, @s), (2, 'PUBLICOK')) t(id, v)", 2)]
    [InlineData("SELECT k, @s AS v FROM #n WHERE @s || k IN (SELECT @s || k FROM #n WHERE k < 3)", 2)]
    [InlineData("SELECT k, @s AS v FROM #n ORDER BY k LIMIT 2", 2)]
    public async Task AQueryOverProtectedValues_GivesTheRightRowsMasked(string query, int rows)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var sql = Rows + query + ";";
        await eval.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());

        Assert.Equal(rows, eval.LastResult!.Rows.Count);
        var text = string.Join("\n", eval.LastResult.Rows.Select(r => string.Join("|", eval.LastResult.ColumnNames.Select(c => Convert.ToString(r[c])))))
            + string.Join("\n", eval.Messages);
        Assert.DoesNotContain(Marker, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("********", text);
    }

    [Theory]
    [InlineData("SELECT k, SUM(@n) OVER (ORDER BY k) AS v FROM #n")]
    [InlineData("SELECT k, NTILE(@n) OVER (ORDER BY k) AS v FROM #n")]
    [InlineData("SELECT k AS v FROM #n ORDER BY k LIMIT @n")]
    [InlineData("SELECT * FROM (SELECT g, @s AS v, k FROM #n) p PIVOT (COUNT(k) FOR g IN ('a','b')) q")]
    public async Task AnOperatorThatCannotCarryProtection_FailsWithoutTheValue_OrMasks(string query)
    {
        var run = await Run(Rows + query + ";");
        Assert.DoesNotContain(Marker, run.Output + run.Error, StringComparison.OrdinalIgnoreCase);
    }

    // ── Connections: only a credential is opened ─────────────────────────────

    [Theory]
    [InlineData("CREATE CONNECTION f AS FLATFILE(@u);")]
    [InlineData("CREATE CONNECTION f AS FLATFILE(PATH=@u);")]
    [InlineData("CREATE CONNECTION f AS FLATFILE(PATH='a-' || @s || '.csv');")]
    [InlineData("CREATE CONNECTION f AS FLATFILE(PATH='x.csv'); ALTER CONNECTION f AS FLATFILE(PATH=@u);")]
    [InlineData("CREATE CONNECTION f AS POSTGRES(HOST=@u, DATABASE='d', USER='u', PASSWORD='p');")]
    [InlineData("CREATE CONNECTION f AS POSTGRES('Host=' || @u || ';Database=d');")]
    public async Task AProtectedValueOutsideACredentialField_IsRefused(string sql) => AssertRefused(
        ProtectedValueException.ToDestination,
        await Run($"DECLARE @s SECRET = '{Marker}'; DECLARE @u STRING = UPPER(@s); {sql}"));

    [Theory]
    [InlineData("CREATE CONNECTION f AS POSTGRES(HOST='h', DATABASE='d', USER='u', PASSWORD=@u);")]
    [InlineData("CREATE CONNECTION f AS POSTGRES('Host=h;Database=d;Username=u;Password=' || @u);")]
    [InlineData("CREATE CONNECTION f AS POSTGRES('postgres://u:' || @u || '@h/d');")]
    public async Task AProtectedValueInACredentialField_IsAccepted(string sql)
    {
        var run = await Run($"DECLARE @s SECRET = '{Marker}'; DECLARE @u STRING = UPPER(@s); {sql} PRINT 'created'; SELECT * FROM eng.connections;");
        Assert.DoesNotContain(ProtectedValueException.ToDestination, run.Error?.Message ?? "");
        Assert.DoesNotContain(Marker, run.Output + run.Error, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Text the script encryptor sealed is opened in any option, as before: only protected variables are restricted.</summary>
    [Theory]
    [InlineData("CREATE CONNECTION f AS FLATFILE(PATH='{0}');")]
    [InlineData("CREATE CONNECTION f AS FLATFILE('{0}');")]
    [InlineData("CREATE CONNECTION f AS FLATFILE(PATH='none.csv'); ALTER CONNECTION f AS FLATFILE(PATH='{0}');")]
    public async Task ASealedLiteralInAConnection_IsStillOpened(string sql)
    {
        File.WriteAllText(At("sealed.csv"), "v\nPUBLICOK\n");
        var sealedPath = ETL_SQL.Common.CryptoUtils.Encrypt(At("sealed.csv"), "test-password");
        var run = await Run($"USE PASSWORD = 'test-password'; {string.Format(sql, sealedPath)} SELECT * FROM f;");
        Assert.True(run.Error is null, run.Error?.Message);
        Assert.Contains("PUBLICOK", run.Output);
    }

    /// <summary>A function that returns a table gives every cell the protection of its arguments.</summary>
    [Theory]
    [InlineData("SELECT * FROM STRING_SPLIT(@s || ',b', ',');", 2)]
    [InlineData("SELECT * FROM OPENJSON('[\"' || @s || '\", \"b\"]');", 2)]
    [InlineData("SELECT * FROM OPENJSON('{\"k\": \"' || @s || '\"}');", 1)]
    [InlineData("SELECT * FROM STRING_SPLIT(@s || ',b', ',') x WHERE x.Value = 'b';", 1)]
    public async Task ATableFunctionOverAProtectedValue_GivesMaskedRows(string query, int rows)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var sql = $"DECLARE @s SECRET = '{Marker}'; {query}";
        await eval.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        Assert.Equal(rows, eval.LastResult!.Rows.Count);
        Assert.All(eval.LastResult.Rows, r => Assert.All(eval.LastResult.ColumnNames, c => Assert.Equal("********", Convert.ToString(r[c]))));
    }

    /// <summary>Column names can't be masked, so a table that takes them from protected text is refused.</summary>
    [Fact]
    public async Task ATableFunctionThatWouldNameAColumnAfterAProtectedValue_IsRefused()
    {
        var run = await Run($"DECLARE @s SECRET = '{Marker}'; SELECT * FROM OPENJSON('[{{\"' || @s || '\": 1}}]');");
        Assert.Contains(ProtectedValueException.ExpressionFailed, run.Error?.Message);
        Assert.DoesNotContain(Marker, run.Output + run.Error, StringComparison.OrdinalIgnoreCase);
    }
}
