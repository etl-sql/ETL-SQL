using Xunit;

namespace ETL_SQL.SqlLogicTests;

public class SltAssuranceTests
{
    [Fact]
    public void AdjacentIntegersRemainDistinct()
    {
        Assert.NotEqual(SltRunner.FormatSltValue(9007199254740992L, 'I'),
            SltRunner.FormatSltValue(9007199254740993L, 'I'));
    }

    [Theory]
    [InlineData(long.MaxValue, "9223372036854775807")]
    [InlineData(long.MinValue, "-9223372036854775808")]
    [InlineData(9007199254740993L, "9007199254740993")]
    public void IntegerBoundaries(long value, string expected)
    {
        Assert.Equal(expected, SltRunner.FormatSltValue(value, 'I'));
        Assert.Equal(expected, SltRunner.FormatSltValue((decimal)value, 'i'));
        Assert.Equal(expected, SltRunner.FormatSltValue(expected, 'I'));
    }

    [Theory]
    [InlineData("1,234")]
    [InlineData("12-")]
    [InlineData("1e-29")]
    [InlineData("79228162514264337593543950336")]
    [InlineData("0.00000000000000000000000000001")]
    [InlineData("1.00000000000000000000000000000")]
    public void RejectsInexactOrMalformedNumericText(string value)
    {
        Assert.Throws<FormatException>(() => SltRunner.FormatSltValue(value, 'I'));
        Assert.Throws<FormatException>(() => SltRunner.FormatSltValue(value, 'D'));
    }

    [Fact]
    public void ExactDecimalAndHistoricalRealHaveDifferentContracts()
    {
        Assert.Equal("9007199254740993.01230", SltRunner.FormatSltValue(9007199254740993.01230m, 'D'));
        Assert.Equal("0.00", SltRunner.FormatSltValue(-0.00m, 'D'));
        Assert.Equal("0", SltRunner.FormatSltValue(-0d, 'D'));
        Assert.Equal("9007199254740992.000", SltRunner.FormatSltValue(9007199254740993m, 'R'));
        Assert.Equal("1.234", SltRunner.FormatSltValue(1.2345m, 'r'));
        Assert.Equal("ff", SltRunner.FormatSltValue(new byte[] { 255 }, 't'));
        Assert.Throws<FormatException>(() => SltRunner.FormatSltValue(null, 'X'));
        foreach (char code in "IRD")
            Assert.Throws<FormatException>(() => SltRunner.FormatSltValue(new byte[] { 1 }, code));
    }
}
