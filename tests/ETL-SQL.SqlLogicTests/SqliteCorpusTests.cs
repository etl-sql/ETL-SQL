using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace ETL_SQL.SqlLogicTests;

public class SqliteCorpusTests
{
    [Theory]
    [InlineData("mguub", "0")]
    [InlineData("", "0")]
    [InlineData("12abc", "12")]
    [InlineData(" -7 days", "-7")]
    [InlineData("- 7", "0")]
    public void Text_prints_as_the_integer_it_starts_with(string text, string expected) =>
        Assert.Equal(expected, SqliteCorpus.TextAsInteger(text));

    [Theory]
    [InlineData("SELECT 'abc'", "0", true, true)]
    // Our own files keep the strict rule.
    [InlineData("SELECT 'abc'", "0", false, false)]
    // Text does not pass for another number, and a text column still prints the text.
    [InlineData("SELECT 'abc'", "57", true, false)]
    [InlineData("SELECT 5", "5", true, true)]
    [InlineData("SELECT 5", "0", true, false)]
    public async Task Only_an_imported_file_prints_text_as_an_integer(string sql, string expected, bool imported, bool passes)
    {
        using var runner = new SltRunner { Source = imported ? SltSource.Sqlite : SltSource.Own };
        var record = new SltRecord { Type = SltRecordType.Query, Sql = sql + " AS v", ColumnTypes = "I", ExpectedResult = expected };

        var error = await Record.ExceptionAsync(() => runner.RunTestAsync(record));

        Assert.Equal(passes, error == null);
        Assert.Equal(imported && sql.Contains('\'') ? 1 : 0, runner.TextAsIntegerQueries);
    }

    [Fact]
    public void A_file_must_use_the_format_as_often_as_recorded()
    {
        var expected = new Dictionary<string, int> { ["index/random/10/slt_good_1.test"] = 2 };

        Assert.Null(SqliteCorpus.CheckCount(expected, "index/random/10/slt_good_1.test", 2));
        Assert.Null(SqliteCorpus.CheckCount(expected, "corpus/select1.test", 0));
        Assert.Contains("records 2", SqliteCorpus.CheckCount(expected, "index/random/10/slt_good_1.test", 3));
        Assert.Contains("records 0", SqliteCorpus.CheckCount(expected, "corpus/select1.test", 1));
    }

    [Fact]
    public void Only_imported_files_are_recorded()
    {
        var root = SltTests.FindRoot()!;
        Assert.Empty(SqliteCorpus.ReadExpectedCounts(root).Keys.Except(SqliteCorpus.ReadImportedFiles(root)));
        Assert.DoesNotContain("basic.test", SqliteCorpus.ReadImportedFiles(root));
    }

    [Fact]
    public async Task The_corpus_runs_in_the_engine_and_not_in_a_connector()
    {
        using var runner = new SltRunner();
        async Task Run(string sql) => await runner.RunTestAsync(new SltRecord { Type = SltRecordType.Statement, Sql = sql });

        await Run("CREATE TABLE t (v INT)");
        await Run("INSERT INTO t VALUES (1)");
        runner.AssertRanInEngine();

        await Run("CREATE CONNECTION other AS MOCKDB();");
        Assert.Contains("other", Assert.Throws<InvalidOperationException>(runner.AssertRanInEngine).Message);
    }

    [Theory]
    [InlineData(null, "a,b,c,d,e")]
    [InlineData("1/2", "a,c,e")]
    [InlineData("2/2", "b,d")]
    public void A_part_takes_its_share_of_the_files(string? part, string expected) =>
        Assert.Equal(expected, string.Join(",", SltTests.TakePart(["a", "b", "c", "d", "e"], part)));

    [Theory]
    [InlineData("0/2")]
    [InlineData("3/2")]
    [InlineData("2")]
    public void A_wrong_part_is_refused(string part) =>
        Assert.Throws<ArgumentException>(() => SltTests.TakePart(["a"], part));
}
