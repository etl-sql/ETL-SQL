using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// this subsystem coverage aids for the worker configuration contract. These improve classification
/// coverage only: projection is driven by the contract, so a key these miss is still absent from a
/// worker (see <c>WorkerConfigurationProjectorTests.UnclassifiedFields_InEveryLayer_AreAbsentFromTheWorker</c>).
/// </summary>
public sealed class WorkerSettingInventoryTests
{
    private static readonly string[] ScannedProjects =
    [
        "ETL-SQL.Core", "ETL-SQL.Engine", "ETL-SQL.App", "ETL-SQL.Orchestrator",
    ];

    private static readonly Regex LiteralKey = new(@"""([A-Za-z][A-Za-z0-9_]*(?::[A-Za-z0-9_]+)+)""", RegexOptions.Compiled);

    internal static IReadOnlyList<string> UnclassifiedKeys(string sourceText) =>
        LiteralKey.Matches(sourceText)
            .Select(match => match.Groups[1].Value)
            .Where(key => !IsClassifiedOrSection(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static bool IsClassifiedOrSection(string key) =>
        WorkerSettingCatalog.IsClassified(key)
        // A section read (GetSection("Engine:Adaptive")) whose fields are contract entries.
        || WorkerSettingCatalog.Entries.Keys.Any(path => path.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase));

    /// <summary>The query translator names a form of a function in the same way, such as <c>CAST:BIGINT</c> (#535).</summary>
    private static bool IsSqlForm(string file, string key) =>
        (file.EndsWith("Dialect.cs", StringComparison.Ordinal) || Path.GetFileName(file) == "QueryCompiler.cs")
        && key == key.ToUpperInvariant();

    [Theory]
    [InlineData("MssqlDialect.cs", "CAST:BIGINT", true)]
    [InlineData("MssqlDialect.cs", "Engine:NewFeature", false)]
    [InlineData("MssqlDataSource.cs", "CAST:BIGINT", false)]
    public void Scanner_SkipsOnlyTheFormsOfTheQueryTranslator(string file, string key, bool skipped) =>
        Assert.Equal(skipped, IsSqlForm(file, key));

    [Fact]
    public void Scanner_DetectsASeededUnclassifiedKey()
    {
        const string fixture = """
            var batch = configuration["Engine:BatchSize"];
            var leaked = configuration["Engine:NewFeature:ApiKey"];
            var sink = configuration.GetSection("Logging:Sinks:Remote:Password");
            """;

        Assert.Equal(["Engine:NewFeature:ApiKey", "Logging:Sinks:Remote:Password"], UnclassifiedKeys(fixture));
    }

    [Fact]
    public void EveryLiteralConfigurationKey_IsClassified()
    {
        var src = Path.Combine(ConnectionCredentialSaveCaseTests.FindRepoRoot(), "src");
        var roots = ScannedProjects
            .Concat(Directory.GetDirectories(src, "ETL-SQL.Connectors*").Select(Path.GetFileName)!)
            .Concat(Directory.GetDirectories(src, "ETL-SQL.Infrastructure*").Select(Path.GetFileName)!)
            .Select(name => Path.Combine(src, name!));

        var unclassified = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var scanned = 0;
        foreach (var file in roots.SelectMany(root => Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)))
        {
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/bin/", StringComparison.Ordinal) || normalized.Contains("/obj/", StringComparison.Ordinal))
                continue;
            scanned++;
            foreach (var key in UnclassifiedKeys(File.ReadAllText(file)).Where(key => key != "HH:mm:ss" && !IsSqlForm(file, key)))
                unclassified.Add($"{key} ({Path.GetRelativePath(src, file)})");
        }

        Assert.True(scanned > 500, $"Expected to scan the source tree; scanned {scanned} files.");
        Assert.True(unclassified.Count == 0, "Unclassified configuration keys:\n" + string.Join("\n", unclassified));
    }

    /// <summary>
    /// Runs a representative job corpus against a contract root and records every configuration key
    /// the engine reads. Keys read through sections and typed binding are invisible to the source
    /// scan; each one must still be classified.
    /// </summary>
    [Fact]
    public async Task EngineReads_DuringARepresentativeCorpus_AreAllClassified()
    {
        var projection = WorkerConfigurationProjector.Project(
            [WorkerConfigurationLayers.FromValues(WorkerSettingSources.Operator,
                [new("Engine:BatchSize", "500"), new("Security:AllowedEnvVars:0", "SYNTHETIC_CF_VAR")])],
            new WorkerAssignmentInput
            {
                Kind = WorkerAssignmentKind.HostJob,
                ParentValues = new Dictionary<string, string?> { ["Governance:Tools:RequireUseGrants"] = "true" },
            })
            .GetProjectionOrThrow();
        // A genuine contract root; the internal observer records every key a consumer asks for.
        var reads = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var configuration = WorkerContractConfiguration.Build(projection, key => reads.TryAdd(key, 0));
        Assert.True(WorkerContractConfiguration.IsContractRoot(configuration));

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<ETL_SQL.Common.ILogger>(NullLogger.Instance);
        services.AddLogging();
        ETL_SQL.Orchestrator.DependencyInjectionExtensions.AddEtlSqlEngine(services, configuration);
        await using var provider = services.BuildServiceProvider();

        var csv = Path.Combine(Path.GetTempPath(), $"etlsql_cf_corpus_{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(csv, "id,name\n1,a\n2,b\n");
        try
        {
            var evaluator = provider.GetRequiredService<Evaluator>();
            evaluator.SecurityService.UpdateFromConfiguration(configuration);
            await TestHelpers.Execute(evaluator, $"""
                DECLARE @n INT = 1;
                CREATE CONNECTION src AS FLATFILE('{csv.Replace("\\", "\\\\")}', HEADER = ON);
                SELECT id, name INTO #t FROM src;
                SELECT COUNT(*) AS c FROM #t;
                SELECT ENV('SYNTHETIC_CF_VAR') AS e;
                PRINT 'done';
                """);
        }
        finally
        {
            File.Delete(csv);
        }

        var keys = reads.Keys.ToArray();
        Assert.NotEmpty(keys);
        var unclassified = keys.Where(key => !IsClassifiedOrSection(key)).OrderBy(key => key).ToArray();
        Assert.True(unclassified.Length == 0, "Unclassified keys read by the engine:\n" + string.Join("\n", unclassified));
    }
}
