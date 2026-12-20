using Xunit;

namespace ETL_SQL.Tests.Scale;

public sealed class SpillValueCheckTests
{
    [Fact]
    public void ChangedFinalValueWithSameGroupAndCountFails()
    {
        var check = new SpillValueCheck(20);
        for (int i = 0; i < 19; i++)
            check.Add(i % 10, i + 1);

        Assert.Throws<InvalidDataException>(() => check.Add(9, 10));
    }

    [Fact]
    public void RequiresCompleteCoverageInAnyOrder()
    {
        var check = new SpillValueCheck(2);
        check.Add(1, 2);
        Assert.Throws<InvalidDataException>(() => check.Finish());
        Assert.Throws<InvalidDataException>(() => check.Add(1, 1));
        check.Add(0, 1);
        Assert.Equal(3L, check.Finish());
    }
}
