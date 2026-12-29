using System.Text.RegularExpressions;
using ETL_SQL.Core.Data;
using Xunit;

namespace ETL_SQL.SqlLogicTests;

/// <summary>Runs in the default lane: a CAST or a table column in an SLT file uses each type of the catalog (#348).</summary>
public class SltTypeCoverageTests
{
    [Fact]
    public void Every_type_is_in_an_slt_file()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(SltTests.FindRoot()!, "*.test", SearchOption.TopDirectoryOnly))
            foreach (var line in File.ReadLines(file))
                if (!line.StartsWith('#'))
                    foreach (Match type in Regex.Matches(line, @"(?:\bAS\s+|[(,]\s*\w+\s+)([A-Za-z][A-Za-z0-9]*)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                        used.Add(type.Groups[1].Value);

        Assert.Equal("", string.Join(", ", TypeCatalog.All.SelectMany(type => type.OtherNames.Prepend(type.Name)).Where(name => !used.Contains(name))));
    }
}
