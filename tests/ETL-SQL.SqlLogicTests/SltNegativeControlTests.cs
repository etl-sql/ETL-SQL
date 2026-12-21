using Xunit;

namespace ETL_SQL.SqlLogicTests;

public class SltNegativeControlTests
{
    [Theory]
    [InlineData("nc_temp_table_window_mismatch.test", "Expected '999', got '2'")]
    [InlineData("nc_binary_join_mismatch.test", "Expected 'WRONG_LABEL', got 'match_0102'")]
    public async Task PreservedFixturesDetectWrongValues(string fixture, string mismatch)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
            "fixtures", "negative-controls", "slt-d", fixture));
        using var runner = new SltRunner();
        var records = SltParser.ParseFile(path).ToArray();
        foreach (var record in records[..^1]) await runner.RunTestAsync(record);
        var failure = await Assert.ThrowsAsync<Exception>(() => runner.RunTestAsync(records[^1]));
        Assert.Contains(mismatch, failure.Message);
    }
}
