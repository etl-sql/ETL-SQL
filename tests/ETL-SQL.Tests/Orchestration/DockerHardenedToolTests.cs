using System.Text.RegularExpressions;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Handlers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// <c>EXECUTE TOOL</c> with the Hardened isolation profile on a registered gVisor or Kata runtime:
/// what the tool itself sees from inside its container (#307).
/// </summary>
[Trait("Category", "Integration")]
public sealed class DockerHardenedToolTests
{
    // Reports the kernel, user and network interfaces it can see, and how many input rows it received.
    private const string ReportSurroundings =
        """
        -c 'read kernel < /proc/sys/kernel/osrelease; printf "{\"Kernel\":\"%s\",\"UserId\":%d,\"Interfaces\":\"%s\",\"RowsIn\":%d}\n" "$kernel" "$(id -u)" "$(grep : /proc/net/dev | cut -d: -f1 | tr -d " \n")" "$(wc -l)"'
        """;

    [DockerHardenedSandboxFact]
    public async Task HardenedToolRunsOnItsOwnKernelWithoutNetworkOrRoot()
    {
        var report = await RunToolAsync("Hardened");

        Assert.NotEqual(HostKernel(), report["Kernel"]?.ToString());
        Assert.Equal("65534", report["UserId"]?.ToString());
        Assert.Equal("lo", report["Interfaces"]?.ToString());
        Assert.Equal("3", report["RowsIn"]?.ToString());
    }

    /// <summary>The control: without the profile the same tool sees the host's kernel.</summary>
    [DockerHardenedSandboxFact]
    public async Task OrdinaryToolSharesTheHostKernel()
    {
        var report = await RunToolAsync("ContainerStandard");

        Assert.Equal(HostKernel(), report["Kernel"]?.ToString());
    }

    private static async Task<Row> RunToolAsync(string profile)
    {
        var catalog = new Mock<IToolCatalogProvider>();
        catalog.Setup(c => c.ResolveAsync("surroundings", It.IsAny<ExecutionIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolDefinition("surroundings", "CONTAINER", new Dictionary<string, string>
            {
                ["COMMAND"] = "sh",
                ["ARGS"] = ReportSurroundings.Trim(),
                ["IMAGE"] = BaseImage(),
                ["ISOLATION_PROFILE"] = profile,
                ["TIMEOUT"] = "300" // includes pulling the image where it is not present yet
            }, false));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tools:Limits:HardenedContainerRuntime"] = DockerSandboxEnvironment.HardenedRuntime
        }).Build();
        var services = DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        await evaluator.Evaluate(Parse("CREATE TABLE #in (Id INT); INSERT INTO #in VALUES (1), (2), (3);"));

        // The handler fails the statement when it cannot prove that the container is gone.
        await new ExecuteToolStatementHandler(new Mock<ILogger>().Object, catalog.Object, configuration).Execute(
            new ExecuteToolStatement("surroundings", new TableReference("#in"), new TableReference("#out"),
                ExpectedSchema:
                [
                    new ExpectedSchemaColumn { ColumnName = "Kernel", DataType = "STRING" },
                    new ExpectedSchemaColumn { ColumnName = "UserId", DataType = "INT" },
                    new ExpectedSchemaColumn { ColumnName = "Interfaces", DataType = "STRING" },
                    new ExpectedSchemaColumn { ColumnName = "RowsIn", DataType = "INT" }
                ]),
            evaluator);

        var rows = new List<Row>();
        await foreach (var batch in evaluator.Connections["#out"].ReadBatches(10))
            rows.AddRange(batch.Rows);
        return Assert.Single(rows);
    }

    private static Script Parse(string sql) =>
        new ETL_SQL.Core.Parser.Parser(new ETL_SQL.Core.Parser.Lexer(sql).Tokenize(), sql).Parse();

    private static string HostKernel() => File.ReadAllText("/proc/sys/kernel/osrelease").Trim();

    /// <summary>
    /// The digest-pinned base of the sandbox worker. The worker image itself has a fixed entry point, so
    /// it cannot run another command; CI pulls every pinned Dockerfile base before this lane.
    /// </summary>
    private static string BaseImage()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ETL-SQL.slnx")))
            root = root.Parent;
        Assert.True(root is not null, $"The repository root was not found above {AppContext.BaseDirectory}.");
        var dockerfile = File.ReadAllText(Path.Combine(root!.FullName, "src", "ETL-SQL.App", "Dockerfile.sandbox"));
        var pinned = Regex.Match(dockerfile, @"^FROM (\S+@sha256:[0-9a-f]{64}) AS final\s*$", RegexOptions.Multiline);
        Assert.True(pinned.Success, "Dockerfile.sandbox no longer pins its final base image.");
        return pinned.Groups[1].Value;
    }
}
