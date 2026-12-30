using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using Xunit;

namespace ETL_SQL.Tests.Core;

/// <summary>A column keeps the type it was declared with (#634).</summary>
public sealed class DeclaredTypeTests
{
    [Theory]
    [InlineData("decimal(10, 2)", "DECIMAL(10,2)")]
    [InlineData("NUMERIC(5)", "NUMERIC(5,0)")]
    [InlineData("varchar(50)", "VARCHAR(50)")]
    [InlineData("VARCHAR(MAX)", "VARCHAR")]
    [InlineData("INT(5,+)", "INT")]
    [InlineData("datetime2(3)", "DATETIME2(3)")]
    public void ADeclarationHasOneSpelling(string written, string text) => Assert.Equal(text, DeclaredType.Of(written)!.Text);

    [Theory]
    [InlineData("ANY")]
    [InlineData("UNKNOWN")]
    [InlineData("NOT_A_TYPE")]
    [InlineData("")]
    [InlineData(null)]
    public void ANameThatIsNoTypeDeclaresNothing(string? name) => Assert.Null(DeclaredType.Of(name));

    public static TheoryData<string, object?, bool> Values() => new()
    {
        { "INT", 1, true }, { "INT", 1L, false }, { "INT", null, true },
        { "DECIMAL(5,2)", 123.45m, true }, { "DECIMAL(5,2)", 123.456m, false }, { "DECIMAL(5,2)", 1234m, false }, { "DECIMAL(5,2)", -999.99m, true },
        { "DECIMAL(2,2)", 0.25m, true }, { "DECIMAL(2,2)", 1m, false }, { "DECIMAL", 1.23456m, true },
        { "VARCHAR(3)", "abc", true }, { "VARCHAR(3)", "abcd", false }, { "VARCHAR", "abcd", true },
        { "TIME(0)", new TimeSpan(1, 2, 3), true }, { "TIME(0)", TimeSpan.FromMilliseconds(5), false }, { "TIME(3)", TimeSpan.FromMilliseconds(5), true },
        { "DATE", new DateOnly(2026, 1, 2), true }, { "DATE", new DateTime(2026, 1, 2), true }, { "DATE", new DateTime(2026, 1, 2, 3, 0, 0), false },
        { "VARBINARY(2)", new byte[] { 1, 2, 3 }, false },
    };

    [Theory]
    [MemberData(nameof(Values))]
    public void ATypeKnowsItsValues(string type, object? value, bool holds) => Assert.Equal(holds, DeclaredType.Of(type)!.Holds(value));

    [Fact]
    public void TwoTypesHaveACommonOneOnlyIfTheyAreTheSame()
    {
        Assert.Equal("DECIMAL(10,2)", DeclaredType.Common(DeclaredType.Of("DECIMAL(10,2)"), DeclaredType.Of("decimal(10, 2)"))?.Text);
        Assert.Null(DeclaredType.Common(DeclaredType.Of("DECIMAL(10,2)"), DeclaredType.Of("DECIMAL(12,2)")));
        Assert.Null(DeclaredType.Common(null, null));
    }

    [Fact]
    public void AColumnKeepsItsTypeWhenTheOthersChange()
    {
        var table = Typed(("a", "INT"), ("b", "DECIMAL(10,2)"), ("c", "VARCHAR(5)"), ("d", "DATE"));
        table.Rows.Add(new Row(table.Schema, [1, 2.5m, "x", new DateOnly(2026, 1, 1)]));

        table.RemoveColumn("a");
        table.RenameColumn("b", "amount");
        table.AddColumn("e");
        Assert.Equal(["DECIMAL(10,2)", "VARCHAR(5)", "DATE", "-"], Types(table));

        Assert.Equal(["DECIMAL(10,2)", "VARCHAR(5)", "DATE", "-"], Types(table.WithColumnNames(["w", "x", "y", "z"])));

        table.RemoveColumns(["c", "e"]);
        Assert.Equal(["DECIMAL(10,2)", "DATE"], Types(table));
    }

    [Fact]
    public async Task ATableGivesItsDeclaredTypesWithItsRows()
    {
        ColumnDefinition[] columns = [new("id", "INT", false), new("amount", "DECIMAL(10,2)", false), new("anything", "ANY", false)];
        var rows = new InMemoryDataSource();
        rows.SetSchema(columns);
        await using var byColumn = new AppendOnlyColumnDataSource(columns[..2]);

        await rows.WriteBatches(One(Untyped(["id", "amount", "anything"], [1, 2.50m, "x"])), append: true);
        await byColumn.WriteBatches(One(Untyped(["id", "amount"], [1, 2.50m])), append: true);

        Assert.Equal(["INT", "DECIMAL(10,2)", "-"], Types((await rows.ReadBatches(10).ToListAsync()).Single()));
        Assert.Equal(["INT", "DECIMAL(10,2)"], Types((await byColumn.ReadBatches(10).ToListAsync()).Single()));
    }

    [Fact]
    public async Task ATableWithoutDeclarationsKeepsTheTypesOfItsRows()
    {
        var table = new InMemoryDataSource();
        var batch = Typed(("a", "DECIMAL(10,2)"), ("b", "VARCHAR(5)"));
        batch.Rows.Add(new Row(batch.Schema, [2.5m, "x"]));
        await table.WriteBatches(One(batch), append: true);
        table.RenameColumn("a", "amount");

        Assert.Equal("UNKNOWN", table.Schema["amount"].DataType);
        Assert.Equal(["DECIMAL(10,2)", "VARCHAR(5)"], Types((await table.ReadBatches(10).ToListAsync()).Single()));
        Assert.Equal("DECIMAL(10,2)", table.CreateEmptyCopy().DeclaredTypeOf("amount")?.Text);
    }

    [Fact]
    public async Task ATypeThatIsNoLongerTrueIsDropped()
    {
        var table = new InMemoryDataSource();
        var batch = Typed(("a", "DECIMAL(10,2)"), ("b", "VARCHAR(5)"));
        batch.Rows.Add(new Row(batch.Schema, [2.5m, "x"]));
        await table.WriteBatches(One(batch), append: true);
        await table.WriteBatches(One(Untyped(["a", "b"], [2.555m, "y"])), append: true);

        var read = await table.ReadBatches(10).ToListAsync();
        Assert.All(read, part => Assert.Equal(["-", "VARCHAR(5)"], Types(part)));
        Assert.Equal([2.5m, 2.555m], read.SelectMany(part => part.Rows).Select(row => row["a"]));
    }

    private static DataTable Typed(params (string Name, string Type)[] columns)
    {
        var table = new DataTable();
        table.SetColumns(columns.Select(column => column.Name));
        for (var i = 0; i < columns.Length; i++) table.Schema.SetType(i, DeclaredType.Of(columns[i].Type));
        return table;
    }

    private static DataTable Untyped(string[] names, object?[] values)
    {
        var table = new DataTable();
        table.SetColumns(names);
        table.Rows.Add(new Row(table.Schema, values));
        return table;
    }

    /// <summary>A dash is a column without a declared type.</summary>
    private static string[] Types(DataTable table) =>
        Enumerable.Range(0, table.Schema.ColumnCount).Select(i => table.Schema.TypeAt(i)?.Text ?? "-").ToArray();

    private static async IAsyncEnumerable<DataTable> One(DataTable table)
    {
        yield return table;
        await Task.CompletedTask;
    }
}
