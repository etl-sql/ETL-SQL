using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #180 (FND-013b): engine progress messages are plain text with a color. The logger and every
/// front end print them as text, so Spectre-style tags such as <c>[yellow]…[/]</c> reached the console
/// and the logs literally.
/// </summary>
public class EngineLogMarkupTests
{
    private const string Inputs =
        "SELECT 1 AS id, 'a' AS v INTO #l;\nINSERT INTO #l VALUES (2, 'b'), (3, 'c');\n" +
        "SELECT 1 AS id, 'x' AS w INTO #r;\nINSERT INTO #r VALUES (2, 'y'), (3, 'z');\n";

    [Theory]
    [InlineData("SET JOIN_SPILL_THRESHOLD = 1;\nSELECT l.id, r.w INTO #out FROM #l l JOIN #r r ON l.id = r.id;", "ExternalJoinEngine")]
    [InlineData("SET WINDOW_SPILL_THRESHOLD = 1;\nSELECT id, ROW_NUMBER() OVER (ORDER BY id) AS rn INTO #out FROM #l;", "window functions")]
    public async Task SpillMessagesArePlainTextWithAColor(string statement, string engine)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        eval.RedirectOutput = true;

        await eval.Evaluate(new Lexer(Inputs + statement).TokenizeToScript());

        var spill = eval.Messages.Where(m => m.Message.Contains("HYPER-SCALE", StringComparison.Ordinal)).ToList();
        var message = Assert.Single(spill, m => m.Message.Contains(engine, StringComparison.Ordinal));
        Assert.Equal(ConsoleColor.Yellow, message.Color);
        Assert.All(spill, m =>
        {
            Assert.DoesNotContain("[yellow]", m.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("[/]", m.Message, StringComparison.Ordinal);
        });
    }
}
