using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>GitHub #260: the comparison that decides whether a table changed since a statement read it.</summary>
public sealed class RewriteBaselineTests
{
    private static RewriteBaseline Of(params object?[][] rows) => Of(["a", "b"], rows);

    private static RewriteBaseline Of(string[] columns, params object?[][] rows)
    {
        var baseline = new RewriteBaseline();
        foreach (var row in rows)
        {
            var batch = new DataTable();
            batch.SetColumns(columns);
            batch.Rows.Add(new Row(batch.Schema, row));
            baseline.Add(batch);
        }
        return baseline;
    }

    [Fact]
    public void TheOrderOfRowsDoesNotMatter_ButTheirNumberDoes()
    {
        Assert.True(Of([1, "x"], [2, "y"]).Matches(Of([2, "y"], [1, "x"])));
        Assert.False(Of([1, "x"]).Matches(Of([1, "x"], [1, "x"])));
        Assert.False(Of([1, "x"], [2, "y"]).Matches(Of([1, "y"], [2, "x"])));
        Assert.True(Of().Matches(Of()));
        Assert.False(Of(["a", "b"], [1, null]).Matches(Of(["a", "c"], [1, null])));
    }

    public static TheoryData<object?, object?> Different => new()
    {
        { null, "" },
        { "1", 1 },
        { 1.10m, 1.11m },
        { 0.1 + 0.2, 0.3 },
        { new DateTime(2026, 12, 23, 1, 2, 3).AddTicks(1), new DateTime(2026, 12, 23, 1, 2, 3) },
        { new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 23, 2, 0, 0, TimeSpan.FromHours(1)) },
        { new TimeSpan(1), new TimeSpan(2) },
        { new byte[] { 1, 2 }, new byte[] { 1, 3 } },
        { new[] { "a", "bc" }, new[] { "ab", "c" } },
        { new Dictionary<string, object?> { ["k"] = 1 }, new Dictionary<string, object?> { ["k"] = 2 } },
        { new Plain { Value = 1 }, new Plain { Value = 2 } },
    };

    [Theory]
    [MemberData(nameof(Different))]
    public void AnyDifferentValueIsNoticed(object? one, object? other)
    {
        Assert.True(Of([1, one]).Matches(Of([1, one])));
        Assert.False(Of([1, one]).Matches(Of([1, other])));
    }

    [Fact]
    public void AValueCannotMoveToTheNextColumnUnnoticed() =>
        Assert.False(Of(["a", "b"], ["ab", "c"]).Matches(Of(["a", "b"], ["a", "bc"])));

    public sealed class Plain { public int Value { get; set; } }
}
