using ETL_SQL.Tests.Engine;

namespace ETL_SQL.Tests.Functions;

/// <summary>An emoji is one character (#388), and LIKE and PATINDEX (#390).</summary>
public class CharacterTests
{
    [Theory]
    [InlineData("LEN('a😀b')", "3")]
    [InlineData("CHAR_LENGTH('😀')", "1")]
    [InlineData("OCTET_LENGTH('😀')", "4")]
    [InlineData("REVERSE('a😀b😁')", "😁b😀a")]
    [InlineData("SUBSTRING('😀ab', 2, 1)", "a")]
    [InlineData("SUBSTRING('x😀ab', 2, 2)", "😀a")]
    [InlineData("SUBSTRING('x😀ab' FROM 2 FOR 1)", "😀")]
    [InlineData("SUBSTRING('abc', 0, 2)", "a")]
    [InlineData("SUBSTRING('abc', 2, 2147483647)", "bc")]
    [InlineData("SUBSTRING('abc', 9, 2)", "")]
    [InlineData("SUBSTR('ab😀c', -2)", "😀c")]
    [InlineData("LEFT('😀😁a', 1)", "😀")]
    [InlineData("RIGHT('a😀😁', 1)", "😁")]
    [InlineData("RIGHT('ab', 5)", "ab")]
    [InlineData("CHARINDEX('b', '😀b')", "2")]
    [InlineData("INSTR('😀b', 'b')", "2")]
    [InlineData("INSTR('😀b', 'x')", "0")]
    [InlineData("POSITION('b' IN '😀b')", "2")]
    [InlineData("STUFF('a😀b', 2, 1, 'x')", "axb")]
    [InlineData("STUFF('ab', 9, 1, 'x')", "abx")]
    [InlineData("OVERLAY('a😀bc' PLACING '😁x' FROM 2)", "a😁xc")]
    [InlineData("LPAD('😀', 3, '😁a')", "😁a😀")]
    [InlineData("RPAD('ab', 5, 'xy')", "abxyx")]
    [InlineData("LPAD('😀😁', 1)", "😀")]
    [InlineData("TRANSLATE('a😀', '😀a', 'xy')", "yx")]
    [InlineData("TRIM('😀' FROM '😀😁😀')", "😁")]
    [InlineData("TRIM('' FROM ' a ')", " a ")]
    [InlineData("UNICODE('😀')", "128512")]
    [InlineData("CHAR(128512)", "😀")]
    [InlineData("MASK_EMAIL('😀ab😁@x.com')", "😀***😁@x.com")]
    [InlineData("CAST('😀😁a' AS VARCHAR(2))", "😀😁")]
    public async Task An_emoji_is_one_character(string call, string expected) =>
        Assert.Equal("r: " + expected, await QueryResultText.RunAsync($"SELECT {call} AS r;"));

    [Theory]
    [InlineData("REGEXP_SUBSTR('a😀b', '.', 2)", "😀")]
    [InlineData("REGEXP_REPLACE('a😀b', '.', 'x')", "xxx")]
    [InlineData("REGEXP_REPLACE('a😀b😁', '[😀]', '')", "ab😁")]
    [InlineData("REGEXP_REPLACE('a😀b😁🚀', '[😀-😎]', '')", "ab🚀")]
    [InlineData("REGEXP_REPLACE('a😀b🚀', '[😀-🚀b]', '')", "a")]
    [InlineData("REGEXP_REPLACE('a😀b😁', '[^a-z]', '-')", "a-b-")]
    [InlineData("REGEXP_REPLACE('a😀b😁', '[^😀]', '-')", "-😀--")]
    [InlineData("REGEXP_REPLACE('a😀b', '\\W', '-')", "a-b")]
    [InlineData("REGEXP_REPLACE('😀.]', '[].]', '-')", "😀--")]
    [InlineData("REGEXP_REPLACE('a.😀', '\\.', '-')", "a-😀")]
    [InlineData("REGEXP_REPLACE('😀😀b', '😀+', 'x')", "xb")]
    [InlineData("REGEXP_COUNT('😀😁', '.')", "2")]
    [InlineData("REGEXP_INSTR('😀ab', 'b')", "3")]
    [InlineData("REGEXP_INSTR('😀bab', 'b', 3)", "4")]
    public async Task A_pattern_never_takes_half_an_emoji(string call, string expected) =>
        Assert.Equal("r: " + expected, await QueryResultText.RunAsync($"SELECT {call} AS r;"));

    [Fact]
    public async Task A_column_counts_characters() =>
        await QueryResultText.AssertEverywhereAsync("CREATE TABLE #t (s VARCHAR(2)); INSERT INTO #t VALUES ('😀😁'); "
            + "BEGIN TRY INSERT INTO #t VALUES ('😀😁a'); END TRY BEGIN CATCH PRINT 'refused'; END CATCH; SELECT s, LEN(s) AS n FROM #t;", "s,n: 😀😁,2");

    [Theory]
    [InlineData(55357)]
    [InlineData(-1)]
    [InlineData(1114112)]
    public async Task Char_refuses_a_code_without_a_character(int code) =>
        Assert.Contains("there is no character with this code", await QueryResultText.ErrorAsync($"SELECT CHAR({code}) AS r;"));

    [Theory]
    [InlineData("'%c%', 'abcd'", "3")]
    [InlineData("'%@%.%', 'user@example.com'", "5")]
    [InlineData("'%d', 'abcd'", "4")]
    [InlineData("'%b', 'abcb'", "4")]
    [InlineData("'a%', 'abcd'", "1")]
    [InlineData("'b%', 'abcd'", "0")]
    [InlineData("'%x%', 'abcd'", "0")]
    [InlineData("'%', 'abcd'", "1")]
    [InlineData("'%C_%', '😀bcd'", "3")]
    [InlineData("'%[%', 'a[b'", "2")]
    public async Task Patindex_gives_the_position(string arguments, string expected) =>
        Assert.Equal("r: " + expected, await QueryResultText.RunAsync($"SELECT PATINDEX({arguments}) AS r;"));

    [Fact]
    public async Task Patindex_follows_case_sensitive() =>
        Assert.Equal("r: 0", await QueryResultText.RunAsync("SET CASE_SENSITIVE ON; SELECT PATINDEX('%C%', 'abcd') AS r;"));

    [Theory]
    [InlineData("'ab' || CHAR(10) || 'cd' LIKE 'ab%cd'", true)]
    [InlineData("'a' || CHAR(10) || 'c' LIKE 'a_c'", true)]
    [InlineData("'abc' || CHAR(10) LIKE 'a_c'", false)]
    [InlineData("'😀' LIKE '_'", true)]
    [InlineData("'😀' LIKE '__'", false)]
    [InlineData("'a😀b' LIKE '%_b'", true)]
    [InlineData("'ABC' LIKE 'a%C'", true)]
    [InlineData("'abcabd' LIKE '%ab_'", true)]
    [InlineData("'abcabd' LIKE 'a%b%d%'", true)]
    [InlineData("'abc' LIKE 'a%d'", false)]
    [InlineData("'' LIKE '%%'", true)]
    [InlineData("'' LIKE '_'", false)]
    [InlineData("'a[b' LIKE 'a[_'", true)]
    [InlineData("'50%' LIKE '%!%' ESCAPE '!'", true)]
    [InlineData("'50x' LIKE '50!%' ESCAPE '!'", false)]
    [InlineData("'a_b' LIKE 'a!_b' ESCAPE '!'", true)]
    [InlineData("'axb' LIKE 'a!_b' ESCAPE '!'", false)]
    [InlineData("REPLICATE('a', 3000) LIKE '%a%a%a%a%a%a%a%a%a%b'", false)]
    public async Task Like_matches_the_whole_text(string condition, bool expected) =>
        Assert.Equal("r: " + expected, await QueryResultText.RunAsync($"SELECT {condition} AS r;"));

    /// <summary>#395</summary>
    [Theory]
    [InlineData("'ABC' LIKE 'a%'", "False", "True")]
    [InlineData("'ABC' LIKE 'abc'", "False", "True")]
    [InlineData("'ABC' LIKE '%bc'", "False", "True")]
    [InlineData("'ABC' LIKE '%b%'", "False", "True")]
    [InlineData("'ABC' LIKE 'a_c'", "False", "True")]
    [InlineData("'ABC' LIKE 'A_C'", "True", "True")]
    [InlineData("'ABC' NOT LIKE 'a%'", "True", "False")]
    [InlineData("'ABC' ILIKE 'a%'", "True", "True")]
    [InlineData("'ABC' ILIKE 'a_c'", "True", "True")]
    [InlineData("CHARINDEX('b', 'ABC')", "0", "2")]
    [InlineData("INSTR('ABC', 'b')", "0", "2")]
    [InlineData("POSITION('b' IN 'ABC')", "0", "2")]
    public async Task Text_searches_follow_case_sensitive(string expression, string on, string off)
    {
        Assert.Equal("r: " + on, await QueryResultText.RunAsync($"SET CASE_SENSITIVE ON; SELECT {expression} AS r;"));
        Assert.Equal("r: " + off, await QueryResultText.RunAsync($"SELECT {expression} AS r;"));
    }

    [Fact]
    public async Task Escape_needs_one_character() =>
        Assert.Contains("ESCAPE needs one character", await QueryResultText.ErrorAsync("SELECT 'a' LIKE 'a_' ESCAPE '!!' AS r;"));
}
