using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.Core.Common;
using ETL_SQL.Tests.Core;
using Xunit;

namespace ETL_SQL.Tests.Analysis;

public sealed class DynamicScriptProtectionRuleTests
{
    [Theory]
    [InlineData("DECLARE @p STRING = 'c.etlsql'; DECLARE @v STRING INPUT; RUN SCRIPT @p WITH (@k = @v);", "@v")]
    [InlineData("DECLARE @p STRING = 'c.etlsql'; DECLARE @v STRING INPUT; IF 1 = 1 BEGIN RUN SCRIPT @p WITH (@k = 'a' + @v); END", "@v")]
    [InlineData("DECLARE @p STRING = 'c.etlsql'; DECLARE @v SECRET INPUT; RUN SCRIPT @p WITH (@k = @v);", null)]
    [InlineData("DECLARE @v STRING INPUT; RUN SCRIPT 'c.etlsql' WITH (@k = @v);", null)]
    [InlineData("DECLARE @p STRING = 'c.etlsql'; RUN SCRIPT @p WITH (@k = 5);", null)]
    public async Task SuggestsProtectingAPublicVariableGivenToAScriptChosenAtRunTime(string sql, string? variable)
    {
        var found = (await new DynamicScriptProtectionRule().AnalyzeAsync(TestHelpers.Parse(sql), new DefaultLintContext())).ToList();
        if (variable is null)
        {
            Assert.Empty(found);
            return;
        }
        var result = Assert.Single(found);
        Assert.Equal(LintSeverity.Info, result.Severity);
        Assert.Contains(variable, result.Message);
        Assert.Contains("Declare the source protected in the caller before passing it to a dynamically selected script.", result.Message);
        // Only the engine's refusal carries its code, so a log search for it finds runs that were stopped.
        Assert.DoesNotContain("PROTECTION_CONFLICT", result.Message);
        Assert.Equal(result.Message, SecretRedactor.Redact(result.Message));
    }
}
