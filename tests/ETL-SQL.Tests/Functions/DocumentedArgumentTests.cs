using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Functions;

/// <summary>
/// Functions that ignored an argument that their page describes (#406 to #409). The SQL logic tests
/// date_function_coverage and text_and_document_functions check the values.
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class DocumentedArgumentTests
{
    [Theory]
    [InlineData("DATEPART(NONSENSE, '2026-05-17')", "DATEPART does not know the date part 'NONSENSE'")]
    [InlineData("DATENAME(NONSENSE, '2026-05-17')", "DATENAME does not know the date part 'NONSENSE'")]
    [InlineData("DATEADD(DAYS, 1, '2026-05-17')", "DATEADD does not know the date part 'DAYS'")]
    [InlineData("DATEDIFF(NONSENSE, '2026-05-17', '2026-05-18')", "DATEDIFF does not know the date part 'NONSENSE'")]
    [InlineData("DATE_TRUNC(MILLISECOND, '2026-05-17')", "DATE_TRUNC does not know the date part 'MILLISECOND'")]
    [InlineData("DATE_PART(EPOCH, '2026-05-17')", "DATE_PART does not know the date part 'EPOCH'")]
    [InlineData("JSON_OBJECT('a', 1, 'b')", "the last name has no value")]
    [InlineData("JSON_OBJECT('a', 1, NULL, 2)", "name 2 is NULL")]
    [InlineData("REGEXP_INSTR('abc', 'b', 1, 1, 2)", "it must be 0")]
    [InlineData("STRING_ESCAPE('a', 'yaml')", "does not know the type 'yaml'")]
    [InlineData("XMLELEMENT('e', 'no attributes', 'x')", "not a list of attributes")]
    public async Task A_wrong_argument_is_refused(string call, string expected)
    {
        var error = await Assert.ThrowsAsync<ExecutionException>(() => ValueOf(call));
        Assert.Contains(expected, error.Message);
    }

    [Theory]
    [InlineData("DATEPART(WEEK, '2026-01-01')", "1")]
    [InlineData("DATEPART(WEEKDAY, '2026-05-17')", "1")]
    [InlineData("JSON_MODIFY('{\"a\":1,\"b\":2}', '$.b', NULL)", "{\"a\":1}")]
    [InlineData("JSON_MODIFY('{\"a\":[1,2]}', '$.a[0]', NULL)", "{\"a\":[null,2]}")]
    [InlineData("STRING_ESCAPE('é<\"', 'json')", "é<\\\"")]
    [InlineData("REGEXP_INSTR('xab', 'ab', 1, 1, 1)", "4")]
    // #408: regular expressions match case, and i ignores it.
    [InlineData("REGEXP_INSTR('aAb', 'A')", "2")]
    [InlineData("REGEXP_INSTR('aAb', 'A', 1, 1, 0, 'i')", "1")]
    [InlineData("REGEXP_COUNT('aAb', 'A')", "1")]
    [InlineData("REGEXP_COUNT('aAb', 'A', 1, 'i')", "2")]
    [InlineData("REGEXP_SUBSTR('aAb', '[A-Z]')", "A")]
    [InlineData("REGEXP_SUBSTR('aAb', '[A-Z]', 1, 1, 'i')", "a")]
    [InlineData("REGEXP_REPLACE('aAb', '[A-Z]', '-')", "a-b")]
    [InlineData("REGEXP_REPLACE('aAb', '[A-Z]', '-', 1, 0, 'i')", "---")]
    [InlineData("REGEXP_REPLACE('aAb', '(?i)A', '-')", "--b")]
    [InlineData("(SELECT COUNT(*) FROM REGEXP_MATCHES('aAb', '[A-Z]'))", "1")]
    [InlineData("(SELECT COUNT(*) FROM REGEXP_SPLIT_TO_TABLE('1x2X3', 'X'))", "2")]
    [InlineData("XMLELEMENT('e', XMLATTRIBUTES('k', 'a\"<b'), 'x')", "<e k=\"a&quot;&lt;b\">x</e>")]
    [InlineData("XMLELEMENT(NULL, 'x')", null)]
    public async Task The_result_is_what_the_page_says(string call, string? expected) =>
        Assert.Equal(expected, TypeConverter.ToInvariantText(await ValueOf(call)));

    private static async Task<object?> ValueOf(string call)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer($"SELECT {call} AS v;").TokenizeToScript());
        return Assert.Single(evaluator.LastResult!.Rows)["v"];
    }
}
