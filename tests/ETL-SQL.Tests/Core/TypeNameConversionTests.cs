using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using Xunit;

namespace ETL_SQL.Tests.Core;

/// <summary>CAST to DATEONLY, TIMESPAN and BYTEA returned the value unchanged (#461).</summary>
public sealed class TypeNameConversionTests
{
    [Fact]
    public void EachNameOfTheCatalog_HasAConversion() =>
        Assert.Equal("", string.Join(", ", TypeCatalog.All.SelectMany(type => type.OtherNames.Prepend(type.Name)).Where(name => !TypeConverter.IsRegistered(name))));

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("2026-13-40", "DATEONLY")]
    [InlineData("abc", "TIMESPAN")]
    [InlineData("x!", "BYTEA")]
    public void Cast_RefusesAValueOfAnotherType(string value, string type) =>
        Assert.Throws<ExecutionException>(() => TypeConverter.Cast(value, type));

    [Fact]
    public void Cast_Converts()
    {
        Assert.Equal(new DateOnly(2026, 1, 2), TypeConverter.Cast("2026-01-02", "DATEONLY"));
        Assert.Equal(new TimeSpan(1, 2, 0), TypeConverter.Cast("01:02", "TIMESPAN"));
        Assert.Equal(new byte[] { 1, 2 }, TypeConverter.Cast("AQI=", "BYTEA"));
    }
}
