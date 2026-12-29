using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Formatting;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Statement text in diagnostics never shows a literal on its way to a target that
/// is, or may be, protected; the variable views describe the value they show. Synthetic values only.
/// </summary>
public sealed class ProtectedStatementTextTests
{
    private const string Marker = "SYNTHMARK7";

    [Theory]
    [InlineData("RUN SCRIPT 'c.etlsql' WITH (@k = 'SYNTHMARK7')")]
    [InlineData("RUN SCRIPT 'c.etlsql' WITH (@k = 'a' || 'SYNTHMARK7')")]
    [InlineData("RUN SCRIPT 'c.etlsql' WITH (@k = UPPER('SYNTHMARK7'))")]
    [InlineData("EXEC ('DECLARE @k SECRET = ''SYNTHMARK7''')")]
    [InlineData("CREATE SETS !s BEGIN @known = 'SYNTHMARK7' END")]
    public void ALiteralBoundToAPossiblyProtectedTarget_IsMasked(string sql)
    {
        var text = StatementDiagnosticFormatter.Format(TestHelpers.Parse(sql + ";").Statements.Single(), name => name == "@known");
        Assert.DoesNotContain(Marker, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("********", text);
    }

    [Theory]
    [InlineData("EXECUTE p @k = 'SYNTHMARK7'")]
    [InlineData("EXECUTE p 'SYNTHMARK7'")]
    public void AProcedureArgument_IsNotShown(string sql) => Assert.DoesNotContain(
        Marker, StatementDiagnosticFormatter.Format(TestHelpers.Parse(sql + ";").Statements.Single()), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void NamesAndVariablesInTheStatement_StayReadable()
    {
        var text = StatementDiagnosticFormatter.Format(TestHelpers.Parse("RUN SCRIPT 'c.etlsql' WITH (@k = @source);").Statements.Single());
        Assert.Contains("c.etlsql", text);
        Assert.Contains("@k = @source", text);
    }

    [Theory]
    [InlineData("SELECT * FROM eng.variables", "variable_name", "value", "is_sensitive")]
    public async Task VariableViews_ReportAnAliasAsSensitive(string query, string name, string value, string sensitive)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await eval.Evaluate(TestHelpers.Parse($"DECLARE @s SECRET = '{Marker}'; DECLARE @alias STRING = @s; DECLARE @open STRING = 'PUBLICOK'; {query};"));

        var rows = eval.LastResult!.Rows.ToDictionary(r => Convert.ToString(r[name])!, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("********", Convert.ToString(rows["@alias"][value]));
        Assert.True((bool)rows["@alias"][sensitive]!);
        Assert.Equal("********", Convert.ToString(rows["@s"][value]));
        Assert.Equal("PUBLICOK", Convert.ToString(rows["@open"][value]));
        Assert.False((bool)rows["@open"][sensitive]!);
    }

    [Fact]
    public async Task TheVariablesPacket_NamesTheRealTypeOfAProtectedValue()
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await eval.Evaluate(TestHelpers.Parse("DECLARE @s INT PASSWORD = 42;"));

        var row = EngineRunner.BuildVariablesPayload(eval.VarContext.GetVariablesWithMetadata()).Single(v => v.Name == "@s");
        Assert.StartsWith("Int", row.Type);
        Assert.Equal("********", row.Value);
    }
}
