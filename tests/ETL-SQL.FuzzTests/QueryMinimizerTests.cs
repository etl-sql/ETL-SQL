using System;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.FuzzTests
{
    public class QueryMinimizerTests
    {
        [Fact]
        public void Minimize_StopsWhenNothingGetsSmaller()
        {
            var calls = 0;

            // Replacing a 1 with a new 1 used to count as progress, so the loop never ended.
            var minimized = QueryMinimizer.Minimize(new Lexer("SELECT 1 + UPPER ( 1 ) ;").Tokenize(), tokens =>
                ++calls <= 500
                    ? tokens.Exists(t => t.Type == TokenType.PLUS)
                    : throw new InvalidOperationException("The minimizer is not making progress."));

            Assert.True(minimized.Count <= 4, QueryMinimizer.Render(minimized));
        }
    }
}
