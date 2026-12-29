using ETL_SQL.Connectors.MySql;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>A MySQL warning is always logged, so it must not carry a value from the data (#218).</summary>
public sealed class MySqlWarningTextTests
{
    [Theory]
    [InlineData("Truncated incorrect INTEGER value: '12abc'", "Truncated incorrect INTEGER value: '***'")]
    [InlineData("Incorrect date value: '1 Main St' for column 'born' at row 3", "Incorrect date value: '***' for column 'born' at row 3")]
    [InlineData("Duplicate entry 'a@b.org' for key 'people.email'", "Duplicate entry '***' for key 'people.email'")]
    [InlineData("Incorrect date value: 'it's O'Neil' for column 'born' at row 1", "Incorrect date value: '***' for column 'born' at row 1")]
    [InlineData("Incorrect value: 'x' for column 'y' z' for column 'born' at row 1", "Incorrect value: '***' for column 'born' at row 1")]
    [InlineData("Data truncated for column 'born' at row 2", "Data truncated for column 'born' at row 2")]
    [InlineData("Truncated value: 'cut off", "Truncated value: '***'")]
    [InlineData("Division by 0", "Division by 0")]
    [InlineData("Row 'a' and 'b' skipped", "Row '***'")]
    [InlineData("Truncated value: 'it's cut off", "Truncated value: '***'")]
    public void Values_are_masked_and_names_stay(string message, string expected) =>
        Assert.Equal(expected, ServerWarnings.WithoutValues(message));
}
