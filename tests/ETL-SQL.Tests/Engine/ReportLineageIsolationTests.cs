using ETL_SQL.App;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

public class ReportLineageIsolationTests
{
    [Fact]
    public async Task SequentialEvaluatorsStartWithIndependentLineage()
    {
        var services = DependencyInjectionSetup.BuildServiceProvider();
        await using var first = services.GetRequiredService<Evaluator>();
        first.LineageTracker.Record("regional_sales", ["orders"], "SELECT INTO", "amount", ["price"], line: 1);
        await using var second = services.GetRequiredService<Evaluator>();
        Assert.Empty(second.LineageTracker.GetFullLineage());
        Assert.Single(first.LineageTracker.GetFullLineage());
    }
}
