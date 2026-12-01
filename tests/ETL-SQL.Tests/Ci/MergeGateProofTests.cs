using Xunit;

namespace ETL_SQL.Tests.Ci;

/// <summary>
/// RG01/RG02 proof only. This PR must never merge: the deliberately failing test sits outside the
/// smoke filters, so only the engine regression lane catches it, and the required Merge Gate must
/// then block the PR.
/// </summary>
public sealed class MergeGateProofTests
{
    [Fact]
    public void DeliberateFailureOutsideTheSmokeFilters() =>
        Assert.Fail("RG02 proof: this failure must block the PR through the required Merge Gate.");
}
