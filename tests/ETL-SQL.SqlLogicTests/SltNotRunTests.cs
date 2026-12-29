using Xunit;

namespace ETL_SQL.SqlLogicTests;

/// <summary>Runs in the default lane: nothing in the corpus may be left out without a reason (#348).</summary>
public class SltNotRunTests
{
    [Fact]
    public void Every_record_that_does_not_run_has_a_reason()
    {
        var root = SltTests.FindRoot()!;
        var found = new Dictionary<(string Path, string Cause), int>();
        foreach (var file in Directory.EnumerateFiles(root, "*.test", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (var (cause, count) in SltNotRun.Count(File.ReadLines(file), SltRunner.OurEngineName))
            {
                var listed = SltNotRun.Entries.FirstOrDefault(entry => entry.Cause == cause && Covers(entry.Path, path));
                var key = (listed?.Path ?? path, cause);
                found[key] = found.GetValueOrDefault(key) + count;
            }
        }

        var expected = SltNotRun.Entries.Select(entry => $"{entry.Path}, {entry.Cause}: {entry.Records}");
        var actual = found.Select(item => $"{item.Key.Path}, {item.Key.Cause}: {item.Value}");
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        Assert.All(SltNotRun.Entries, entry => Assert.NotEmpty(entry.Reason));

        static bool Covers(string entry, string path) => entry == path || entry.EndsWith('/') && path.StartsWith(entry, StringComparison.Ordinal);
    }

    /// <summary>The two lanes together run every file that is not listed.</summary>
    [Fact]
    public void Every_other_file_is_in_a_lane()
    {
        var root = SltTests.FindRoot()!;
        var all = Directory.EnumerateFiles(root, "*.test", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'));
        var lanes = SltTests.FilesOfLane(root, false).Concat(SltTests.FilesOfLane(root, true)).Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'));
        var left = all.Except(lanes).ToList();
        Assert.All(left, path => Assert.Contains(SltNotRun.Entries, entry => entry.Path == path && entry.Cause == "empty"));
    }

    [Theory]
    [InlineData("skipif etlsql|query I|onlyif mssql # comment|statement ok|query I", "skipif etlsql query, onlyif mssql statement")]
    [InlineData("onlyif etlsql|query I|skipif mysql|query I", "")]
    [InlineData("onlyif mssql|halt|statement ok", "onlyif mssql halt")]
    [InlineData("# not run: EXPLAIN|skipif etlsql|query I|query I", "EXPLAIN")]
    [InlineData("# not run: EXPLAIN|query I|skipif etlsql|query I", "EXPLAIN is a reason for a record that runs, skipif etlsql query")]
    [InlineData("halt|statement ok|query I", "after halt, after halt")]
    [InlineData("", "empty")]
    public void The_causes_are_those_of_the_parser(string lines, string expected)
    {
        var text = lines.Length == 0 ? [] : lines.Split('|');
        var causes = SltNotRun.Count(text, "etlsql").SelectMany(item => Enumerable.Repeat(item.Key, item.Value));
        Assert.Equal(expected, string.Join(", ", causes));
    }
}
