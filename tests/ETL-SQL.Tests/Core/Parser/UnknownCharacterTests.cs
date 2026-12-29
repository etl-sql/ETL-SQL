using ETL_SQL.Core;
using Xunit;

namespace ETL_SQL.Tests.Core;

/// <summary>#416: the lexer removed a character that it did not know, so <c>SELECT x | y</c> was <c>x</c> with the name <c>y</c>.</summary>
public class UnknownCharacterTests
{
    private static Script Parse(string script) => new Parser(new Lexer(script).Tokenize(), script).Parse();

    [Trait("CompatBreak", "0.24")]
    [Theory]
    [InlineData("SELECT x | y FROM #t;", "'|'", "BITOR")]
    [InlineData("SELECT x & y FROM #t;", "'&'", "BITAND")]
    [InlineData("SELECT x &y FROM #t;", "'&'", "BITAND")]
    [InlineData("SELECT x ^ y FROM #t;", "'^'", "BITXOR")]
    [InlineData("SELECT ~x FROM #t;", "'~'", "BITNOT")]
    [InlineData("SELECT x \\ y FROM #t;", "'\\'", null)]
    [InlineData("SELECT x } FROM #t;", "'}'", null)]
    [InlineData("SELECT {x} FROM #t;", "'{'", null)]
    [InlineData("SELECT `x` FROM #t;", "'`'", "[name]")]
    [InlineData("SELECT x FROM #t WHERE s = ’a’;", "'’'", "single quote")]
    [InlineData("SELECT x FROM «TableName»;", "'«'", "placeholder")]
    [InlineData("SELECT x FROM #t }", "'}'", null)]
    [InlineData("} SELECT x FROM #t;", "'}'", null)]
    [InlineData("INSERT INTO #t (x | y) VALUES (1);", "'|'", "BITOR")]
    [InlineData("SELECT x FROM 😀 #t;", "'😀'", null)]
    public void An_unknown_character_is_a_syntax_error_with_its_place(string script, string character, string? advice)
    {
        var error = Parse(script).Diagnostics.First();

        Assert.Contains($"{character} is not part of the language", error.Message);
        if (advice != null) Assert.Contains(advice, error.Message);
        Assert.Equal(script.IndexOf(character.Trim('\''), StringComparison.Ordinal) + 1, error.Column);
    }

    [Theory]
    [InlineData("\uFEFFSELECT 1 AS x;")]
    [InlineData("SELECT\u200B 1\u00A0AS x;\u0000")]
    [InlineData("SELECT '| & ^ } ` ’' AS x, [a|b] FROM #t; -- | }")]
    [InlineData("SELECT a || b, c ?? d FROM #t;")]
    public void Invisible_characters_and_text_are_accepted(string script) => Assert.Empty(Parse(script).Diagnostics);
}
