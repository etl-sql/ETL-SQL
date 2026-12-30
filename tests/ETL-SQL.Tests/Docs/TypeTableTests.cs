using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Docs;

/// <summary>
/// GitHub #636: the tables of stored types in the type mapping page come from what the connectors declare, and
/// <c>ConnectorContractTests</c> checks that on the real systems. After a change, run this test with
/// <c>ETLSQL_REGEN_TYPE_TABLE=1</c> to write the page again.
/// </summary>
[Trait("Category", "Docs")]
public sealed class TypeTableTests
{
    private const string Begin = "<!-- BEGIN GENERATED: stored types (TypeTableTests) -->";
    private const string End = "<!-- END GENERATED: stored types -->";

    /// <summary>These don't answer yet. Remove a name when its connector does.</summary>
    private static readonly string[] NoAnswerYet =
    [
        "AVRO", "BIGQUERY", "EXCEL", "FLATFILE", "JSON", "MOCKDB", "PARQUET", "SNOWFLAKE", "XML"
    ];

    [Fact]
    public async Task EveryConnectorThatStoresRows_SaysHowItHoldsEachType() =>
        Assert.Equal(NoAnswerYet, (await ConnectorsAsync()).Where(c => c.Contract.Types.Count == 0).Select(c => c.Name));

    [Fact]
    public async Task ThePage_ShowsWhatTheConnectorsDeclare()
    {
        var page = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "reference", "connectors", "type-mapping.md"));
        var text = File.ReadAllText(page).ReplaceLineEndings("\n");
        var start = text.IndexOf(Begin, StringComparison.Ordinal) + Begin.Length;
        var end = text.IndexOf(End, StringComparison.Ordinal);
        Assert.True(start >= Begin.Length && end > start, $"{page} has no generated part.");

        var expected = Tables(await ConnectorsAsync());
        if (Environment.GetEnvironmentVariable("ETLSQL_REGEN_TYPE_TABLE") == "1")
            File.WriteAllText(page, text[..start] + expected + text[end..]);
        else
            Assert.Equal(expected, text[start..end]);
    }

    private static string Tables(List<(string Name, WriteContract Contract)> connectors)
    {
        var text = new StringBuilder("\n");
        foreach (var (name, contract) in connectors.Where(c => c.Contract.Types.Count > 0))
        {
            text.Append($"\n### `{name}`\n\n| ETL-SQL type | Stored as | Comes back as |\n| :--- | :--- | :--- |\n");
            foreach (var type in TypeCatalog.All)
            {
                var answer = contract.Types[type.Name];
                var instead = answer.Instead is { } other ? $" To avoid that, use `CAST(... AS {other})`." : "";
                var keeps = answer.Keeps is { } kept ? ", " + kept : "";
                text.Append($"| `{type.Name}` | {(answer.Fit == TypeFit.Refused ? "Not stored" : $"`{answer.StoredAs}`")} | ").Append(answer.Fit switch
                {
                    TypeFit.Exact => "The same value and type" + keeps,
                    TypeFit.Converted => $"The {(keeps == "" ? "same value" : "value")}{keeps}. Read it with `{answer.Back ?? $"CAST(... AS {type.Name})"}`",
                    TypeFit.Checked => $"The same value. Read it with `CAST(... AS {type.Name})`. A value that would change stops the statement.{instead}",
                    _ => $"The statement stops before it changes anything.{instead}"
                }).Append(" |\n");
            }
        }
        return text.Append('\n').ToString();
    }

    private static async Task<List<(string Name, WriteContract Contract)>> ConnectorsAsync()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        return services.GetServices<IConnector>()
            .Select(connector => (connector.Name, Contract: connector.DescribeWrites(new Dictionary<string, string>())))
            .Where(c => c.Contract.Replace is not (ReplaceMethod.NotSupported or ReplaceMethod.Sends) || c.Contract.Change != ChangeMethod.NotSupported || c.Contract.Native != NativeChanges.None)
            .OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
    }
}
