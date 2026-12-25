using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>XMLTABLE reports XML that it cannot read (#439). The SQL logic tests check its values.</summary>
public class XmlTableTests
{
    [Theory]
    [InlineData("XMLTABLE('<r><i>', '/r/i')", "XMLTABLE")]
    [InlineData("XMLTABLE('<r><i>', '/r/i' COLUMNS (n INT PATH '.'))", "XMLTABLE")]
    [InlineData("XMLTABLE('<r/>', '/r/[' COLUMNS (n INT PATH '.'))", "row path")]
    [InlineData("XMLTABLE('<r><i/></r>', '/r/i' COLUMNS (n INT PATH '['))", "'n'")]
    [Trait("CompatBreak", "0.24")]
    public async Task XmlOrAPathThatCannotBeReadIsAnError(string table, string text) =>
        Assert.Contains(text, await QueryResultText.ErrorAsync($"SELECT * FROM {table};"));
}
