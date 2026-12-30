using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;

namespace ETL_SQL.Portal.Tests;

[Trait("CompatBreak", "0.25")]
public class GovernanceCoverageTests
{
    private static LineageHistoryEntry Asset(string? column) =>
        new(1, DateTime.UtcNow, null, null, "sales", column, [], "SELECT", new Dictionary<string, string>(), null, 1);

    [Fact]
    public void WorkqueueUsesScopedRequirementsAndExclusions()
    {
        var policy = new WorkspacePolicyDocument
        {
            RequiredTags = [
                new() { Tag = "@business", Scopes = ["TABLE"] },
                new() { Tag = "@unit", Scopes = ["COLUMN"], Exclude = ["sales.id"] }
            ]
        };
        Assert.Equal(["unit"], StewardshipProjection.ToAsset(Asset("amount"), 30, policy).MissingTags);
        Assert.Equal(["business"], StewardshipProjection.ToAsset(Asset(null), 30, policy).MissingTags);
        Assert.Empty(StewardshipProjection.ToAsset(Asset("id"), 30, policy).MissingTags);
        Assert.NotEmpty(StewardshipProjection.ToAsset(Asset("id"), 30).MissingTags);
    }

    [Theory]
    [InlineData("cost", true, 93)]
    [InlineData("cost", false, 100)]
    [InlineData("REVENUE", true, 100)]
    [InlineData(null, true, 100)]
    public void OnlyUncoveredColumnsLosePoints(string? column, bool enabled, int expected)
    {
        var settings = new StewardshipSettings { EnableGlossaryCheck = enabled, DeductGlossary = 7, EnableMetadataCheck = false };
        var asset = StewardshipProjection.ToAsset(Asset(column), 30);
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "revenue" };
        Assert.Equal(expected, GovernanceService.Score(asset, settings, false, terms).Score);
        Assert.Equal(100, GovernanceService.Score(asset, settings, false, new HashSet<string>()).Score);
    }
}
