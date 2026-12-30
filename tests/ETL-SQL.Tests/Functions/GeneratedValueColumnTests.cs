using ETL_SQL.App;
using ETL_SQL.Core.Parser;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Functions;

public class GeneratedValueColumnTests
{
    [Theory]
    [InlineData("DUAL", "dummy")]
    [InlineData("OPENJSON('[1,2]')", "key,value,type")]
    [InlineData("OPENJSON('[]')", "key,value,type")]
    [InlineData("JSON_TABLE('[1,2]', '$')", "value")]
    [InlineData("XMLTABLE('<items><item>a</item></items>', '/items/item')", "value")]
    [InlineData("JSON_TABLE('[{\"MixedKey\":1}]', '$')", "MixedKey")]
    public async Task GeneratedNamesPreserveSourceProperties(string source, string names)
    {
        var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<ETL_SQL.Engine.Evaluator>();
        var sql = $"SELECT * INTO #result FROM {source};";
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.Empty(script.Diagnostics);
        await ev.Evaluate(script);
        Assert.Equal(names.Split(','), await ev.Connections["#result"].GetColumnsAsync());
    }

    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("STRING_SPLIT('ab,cd', ',')", 2)]
    [InlineData("REGEXP_SPLIT_TO_TABLE('ab,cd', ',')", 2)]
    [InlineData("NGRAMS('abc', 2)", 2)]
    [InlineData("NGRAMS('a', 2)", 0)]
    [InlineData("NGRAM_TOKENS('cat')", 3)]
    [InlineData("UNNEST([1,2])", 2)]
    [InlineData("FLATTEN([[1, 2], [3, 4]])", 4)]
    [InlineData("STRING_SPLIT(NULL, ',')", 0)]
    [InlineData("USER_GROUPS()", 0)]
    [InlineData("USER_ROLES()", 0)]
    public async Task StarMaterializesOnlyValue(string call, int count)
    {
        var services = DependencyInjectionSetup.BuildServiceProvider();
        var ev = services.GetRequiredService<ETL_SQL.Engine.Evaluator>();
        var sql = $"SELECT * INTO #result FROM {call};";
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.Empty(script.Diagnostics);
        await ev.Evaluate(script);
        var table = ev.Connections["#result"];
        Assert.Equal("value", Assert.Single(await table.GetColumnsAsync()));
        var batches = await table.ReadBatches().ToListAsync();
        Assert.Equal(count, batches.Sum(b => b.Rows.Count));
        foreach (var row in batches.SelectMany(b => b.Rows))
            Assert.Equal("value", Assert.Single(row.Columns.Keys));
    }
}
