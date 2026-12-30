using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Engine.Handlers;
using Xunit;

namespace ETL_SQL.Tests.Engine;

public sealed class ResultCaptureMappingTests
{
    private static DataTable EmptyRowset()
    {
        var table = new DataTable();
        table.SetColumns(["v"]);
        return table;
    }

    [Theory]
    [InlineData("BIGQUERY")]
    [InlineData("EXCEL")]
    public void SingleResultProvidersRefuseListsBeforeExecution(string connector)
    {
        var source = new Moq.Mock<IDataSource>(Moq.MockBehavior.Strict);
        source.SetupGet(s => s.ConnectorType).Returns(connector);
        var context = new Moq.Mock<IExecutionContext>(Moq.MockBehavior.Strict);
        var error = Assert.Throws<ExecutionException>(() => NativeCapture.Validate(
            [new(new TableReference("#a"), []), new(new TableReference("#b"), [])], source.Object, context.Object));
        Assert.Contains("only one INTO target", error.Message);
    }

    [Fact]
    public void EqualCountsKeepEmptyRowsetsAndIgnoreUpdates()
    {
        var first = EmptyRowset();
        var last = EmptyRowset();
        var update = new DataTable { IsRowCount = true };
        update.SetColumns(["rows_affected"]);
        var mapped = ResultCapture.Map([first, update, new DataTable(), last], 2, "#a, #b", Assert.Fail);
        Assert.Equal([first, last], mapped);
    }

    [Fact]
    public void ExtraRowsetsKeepLastAndNameDroppedOrdinals()
    {
        var sets = Enumerable.Range(0, 5).Select(_ => EmptyRowset()).ToArray();
        var warnings = new List<string>();
        var mapped = ResultCapture.Map(sets, 3, "#a, _, #b", warnings.Add);
        Assert.Equal([sets[0], sets[1], sets[4]], mapped);
        Assert.Contains("Skipped rowsets: 3, 4.", Assert.Single(warnings));
    }

    [Fact]
    public void TooFewRowsetsReportBothCounts()
    {
        var error = Assert.Throws<ExecutionException>(() =>
            ResultCapture.Map([EmptyRowset()], 2, "#a, #b", Assert.Fail));
        Assert.Contains("2 slots", error.Message);
        Assert.Contains("1 rowset", error.Message);
    }
}
