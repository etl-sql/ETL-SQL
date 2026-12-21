using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Reporting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Reporting.ParameterProtection;

/// <summary>
/// Each condition of the admission rule on its own: a case only that condition decides, so none is
/// carried by another.
/// </summary>
public sealed class ReportParameterAdmissionRuleTests
{
    private static async Task<string[]> AdmittedNamesAsync(params (string Name, object? Value, VariableMetadata Metadata)[] variables)
    {
        await using var provider = DashboardTestHelper.BuildScopeProvider();
        var evaluator = provider.GetRequiredService<Evaluator>();
        foreach (var (name, value, metadata) in variables)
            evaluator.DeclareVariable(name, value, metadata);
        return ReportParameterExposure.Admitted(evaluator.VarContext).Select(entry => entry.Key).ToArray();
    }

    [Fact]
    public async Task AProtectedVariableIsNeverAdmittedEvenWithoutAValue()
    {
        var names = await AdmittedNamesAsync(
            ("@p", null, new VariableMetadata { IsSecret = true, IsDeclared = true }),
            ("@shown", "east", new VariableMetadata { IsDeclared = true }));
        Assert.Equal(["@shown"], names);
    }

    [Fact]
    public async Task AVariableNobodyDeclaredIsNeverAdmitted()
    {
        // Neither declared by the report nor a classified input, though nothing marks it protected.
        var names = await AdmittedNamesAsync(
            ("@set_by_host", "east", new VariableMetadata { IsDeclared = false, IsInput = false }),
            ("@shown", "west", new VariableMetadata { IsDeclared = true }));
        Assert.Equal(["@shown"], names);
    }

    [Fact]
    public async Task AnExactCopyOfAShortProtectedValueIsNotAdmitted()
    {
        var names = await AdmittedNamesAsync(
            ("@p", "pw1", new VariableMetadata { IsSensitive = true, IsDeclared = true }),
            ("@alias", "pw1", new VariableMetadata { IsDeclared = true }),
            // Too short to be matched inside another value: only an exact copy is withheld.
            ("@longer", "pw1-extended", new VariableMetadata { IsDeclared = true }));
        Assert.Equal(["@longer"], names);
    }
}
