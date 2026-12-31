using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting.Grammar;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

[Trait("CompatBreak", "0.25")]
public class SqlNamingTests
{
    [Theory]
    [InlineData("SET BATCHSIZE = 50;", "SET BATCH_SIZE")]
    [InlineData("SET BATCH_SIZE = 50;", "SET BATCH_SIZE")]
    [InlineData("SET SET_CUBE_LIMIT = 4;", "SET MAX_GROUPING_SETS")]
    [InlineData("CREATE SSH_KEY_PAIR('keys/a', 2048);", "CREATE SSH KEY PAIR")]
    [InlineData("CREATE PGP_KEY_PAIR('keys/b');", "CREATE PGP KEY PAIR")]
    [InlineData("CREATE SSH KEY PAIR 'keys/a' WITH (BITS = 2048);", "CREATE SSH KEY PAIR")]
    [InlineData("CREATE PGP KEY PAIR 'keys/b' WITH (IDENTITY = 'Example');", "CREATE PGP KEY PAIR")]
    [InlineData("CREATE SSH KEY PAIR('keys/a');", "CREATE SSH KEY PAIR")]
    [InlineData("CREATE PGP KEY PAIR('keys/b');", "CREATE PGP KEY PAIR")]
    [InlineData("CREATE SSH_KEY_PAIR 'keys/a' WITH (BITS = 3072);", "CREATE SSH KEY PAIR")]
    [InlineData("CREATE PGP_KEY_PAIR 'keys/b' WITH (IDENTITY = 'Test');", "CREATE PGP KEY PAIR")]
    public void PreferredSpellingRoundTrips(string sql, string prefix)
    {
        var parsed = TestHelpers.Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        var formatted = Assert.Single(parsed.Statements).ToSql();
        Assert.StartsWith(prefix, formatted);
        var reparsed = TestHelpers.Parse(formatted);
        Assert.Empty(reparsed.Diagnostics);
        Assert.Equal(formatted, Assert.Single(reparsed.Statements).ToSql());
    }

    [Theory]
    [InlineData("CREATE SSH KEY 'keys/a';")]
    [InlineData("CREATE PGP PAIR 'keys/b';")]
    [InlineData("CREATE PGP_KEYPAIR 'keys/b';")]
    [InlineData("CREATE SSH_KEYPAIR 'keys/a';")]
    [InlineData("DELETE DIRECTORY CONTENTS;")]
    [InlineData("DELETE DIRECTORY CONTENTS")]
    [InlineData("DELETE DIRECTORY CONTENTS 'data' AT remote;")]
    [InlineData("SET BATCH_SIZE = ;")]
    public void IncompleteOrUnsupportedFormsFail(string sql) =>
        Assert.NotEmpty(TestHelpers.Parse(sql).Diagnostics);

    // The grammar of the editor compares word by word, so a name of several words needs one step for each.
    [Theory]
    [InlineData("CREATE SSH KEY PAIR 'keys/a' WITH (BITS = 2048);")]
    [InlineData("CREATE PGP KEY PAIR 'keys/b' WITH (IDENTITY = 'Example');")]
    [InlineData("CREATE SSH_KEY_PAIR 'keys/a' WITH (BITS = 2048);")]
    [InlineData("CREATE PGP_KEY_PAIR 'keys/b' WITH (IDENTITY = 'Example');")]
    [InlineData("DELETE DIRECTORY CONTENTS 'data' WITH (RECURSIVE = ON);")]
    [InlineData("DELETE DIRECTORY_CONTENTS 'data' WITH (RECURSIVE = ON);")]
    [InlineData("DELETE DIRECTORY 'data';")]
    [InlineData("SET BATCH_SIZE = 50;")]
    [InlineData("SET BATCHSIZE = 50;")]
    public void TheEditorGrammarAcceptsBothSpellings(string sql) =>
        Assert.True(DefaultGrammar.Build().ValidateSequence(new Lexer(sql).Tokenize(), out var error), error);

    [Fact]
    public void HelpPrefixStillParses()
    {
        var script = TestHelpers.Parse("HELP CREATE SSH;");
        Assert.Empty(script.Diagnostics);
        Assert.Single(script.Statements);
    }

    [Fact]
    public void QuotedContentsIsStillADirectoryPath()
    {
        var sql = "DELETE DIRECTORY 'CONTENTS';";
        var parsed = TestHelpers.Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(sql, Assert.Single(parsed.Statements).ToSql());
    }

    [Fact]
    public async Task SessionBatchSizeSharesOnlyItsSessionAlias()
    {
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await TestHelpers.Execute(ev, "SET BATCH_SIZE = 45;");
        Assert.Equal(45, ev.BatchSize);
        await TestHelpers.Execute(ev, "SET BATCHSIZE = 12;");
        Assert.Equal(12, ev.BatchSize);
    }

    [Fact]
    public void NamesRemainUsableAsColumns() =>
        Assert.Single(TestHelpers.Parse("SELECT batch_size, ssh, pgp, pair FROM #data;").Statements);

    [Theory]
    [InlineData("CUBE(a)")]
    [InlineData("ROLLUP(a)")]
    [InlineData("GROUPING SETS ((a), ())")]
    public async Task BothSettingsControlTheSameLimit(string grouping)
    {
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        Assert.Equal(1024, ev.MaxGroupingSets);
        await TestHelpers.Execute(ev, "CREATE TABLE #t (a INT); INSERT INTO #t VALUES (1);");
        foreach (var setting in new[] { "MAX_GROUPING_SETS", "SET_CUBE_LIMIT" })
        {
            var query = $"SELECT a, COUNT(*) FROM #t GROUP BY {grouping};";
            await TestHelpers.Execute(ev, $"SET {setting} = 2;");
            Assert.Equal(2, ev.MaxGroupingSets);
            await TestHelpers.Execute(ev, query);
            Assert.Equal(2, ev.LastResult!.Rows.Count);
            await TestHelpers.Execute(ev, $"SET {setting} = 1;");
            Assert.Equal(1, ev.MaxGroupingSets);
            var error = await Assert.ThrowsAsync<ExecutionException>(() => TestHelpers.Execute(ev, query));
            Assert.Contains("maximum grouping sets limit", error.Message);
        }
    }
}
