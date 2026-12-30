using ETL_SQL.Core.Parser;

namespace ETL_SQL.Tests.Core.Parsing;

public class StatementHintTests
{
    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("CREATE", "HELP CREATE")]
    [InlineData("CREATE TABEL", "HELP CREATE")]
    [InlineData("CREATE OR ALTER TABEL", "HELP CREATE")]
    [InlineData("ALTER", "HELP ALTER")]
    [InlineData("ALTER SHEDULE", "HELP ALTER")]
    [InlineData("DROP", "HELP DROP")]
    [InlineData("DROP VEIW", "HELP DROP")]
    [InlineData("SET BATCHSIZ 10", "HELP SET")]
    [InlineData("DECOMPRESS_DIRECTORY", "DECOMPRESS DIRECTORY")]
    public void InvalidStatementSuggestsSupportedSyntax(string sql, string hint)
    {
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.Empty(script.Statements);
        var error = Assert.Single(script.Diagnostics);
        Assert.Contains(hint, error.Message);
        if (sql.StartsWith("CREATE OR ALTER")) Assert.DoesNotContain("TABLE", error.Message);
    }

    [Theory]
    [InlineData("SET @count = 1;")]
    [InlineData("SET @item.amount = 2;")]
    public void VariableAssignmentsStillParse(string sql)
    {
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.Empty(script.Diagnostics);
        Assert.Single(script.Statements);
    }
}
