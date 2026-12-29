using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// V-PATH: every product source that constructs, registers, implements or resolves a script executor
/// (<c>IScriptExecutor</c>, <c>ExecutionSession</c>, <c>DashboardService</c>, the recorded run) is classified. A new
/// site fails this test until it is placed in a class, so no execution path reaches a hosted attempt unseen.
/// <list type="bullet">
/// <item><b>DD:</b> reached only through <c>HostedAdmission</c>, inside its AUTH delegate.</item>
/// <item><b>Standalone:</b> runs a script the local user chose, outside hosted dispatch. Unchanged by DD.</item>
/// <item><b>Legacy hosted:</b> the hosted paths of today. DD is dormant, so they still run; each must be routed through
/// <c>HostedAdmission</c> or disabled before DD activation. This list is the activation
/// inventory: activation is refused while it is non-empty.</item>
/// <item><b>Executor:</b> the executor implementation itself, and the type it builds its session in.</item>
/// </list>
/// </summary>
public sealed class ExecutionPathSweepTests
{
    private enum PathClass { Dd, Standalone, LegacyHosted, Executor }

    private static readonly string[] Markers =
    [
        "IScriptExecutor", "new ExecutionSession(", "new DashboardService(", "ExecuteRecordedAsync(",
    ];

    private static readonly Dictionary<string, PathClass> Sites = new(StringComparer.OrdinalIgnoreCase)
    {
        // DD
        [@"src\ETL-SQL.Orchestrator\Storage\Dispatch\HostedRecordedRun.cs"] = PathClass.Dd,

        // Executor implementations and the interface's own definition
        [@"src\ETL-SQL.Core\Interfaces\IScriptExecutor.cs"] = PathClass.Executor,
        [@"src\ETL-SQL.Orchestrator\Execution\ScriptExecutorAdapter.cs"] = PathClass.Executor,
        [@"src\ETL-SQL.Orchestrator\Execution\ProcessJobExecutor.cs"] = PathClass.Executor,

        // Standalone: the local user's own runs
        [@"src\ETL-SQL.TUI\App\TuiDependencyInjectionSetup.cs"] = PathClass.Standalone,
        [@"src\ETL-SQL.TUI\UI\SimpleUi.cs"] = PathClass.Standalone,
        [@"src\ETL-SQL.WorkstationEditor\WorkstationPreviewService.cs"] = PathClass.Standalone,
        [@"src\ETL-SQL.WorkstationEditor\WorkstationRunService.cs"] = PathClass.Standalone,
        [@"src\ETL-SQL.ReportPlayer\Program.cs"] = PathClass.Standalone,

        // Legacy hosted: routed or disabled before activation
        [@"src\ETL-SQL.App\App\WarmJobRunner.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Orchestrator\DependencyInjectionExtensions.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Orchestrator\Channels\InProcessJobChannel.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Orchestrator\Scheduling\SchedulerService.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Orchestrator\Scheduling\NotificationDispatchService.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Orchestrator.Service\JobApiEndpoints.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Orchestrator.Service\Program.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Portal\Program.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Portal\Controllers\DataQualityController.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Portal\Services\PortalDesignerPreviewService.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Portal\Services\PortalDesignerRunService.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Portal\Services\SessionCache.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.Portal\Services\SubscriptionDeliveryService.cs"] = PathClass.LegacyHosted,
        [@"src\ETL-SQL.ReportHosting\DashboardServiceFactory.cs"] = PathClass.LegacyHosted,
    };

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ETL-SQL.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string Normalize(string relative) => relative.Replace('/', '\\');

    private static Dictionary<string, string> SitesInSource(string root)
    {
        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
                        && !f.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
            .Select(f => (Path: f, Text: File.ReadAllText(f)))
            .Where(f => Markers.Any(marker => f.Text.Contains(marker, StringComparison.Ordinal)))
            .ToDictionary(f => Normalize(Path.GetRelativePath(root, f.Path)), f => f.Text, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void EverySourceThatReachesAScriptExecutorIsClassified()
    {
        var found = SitesInSource(RepositoryRoot());
        Assert.True(found.Count > 10, "The sweep must see the product source.");

        var unclassified = found.Keys.Where(site => !Sites.ContainsKey(site)).Order().ToList();
        Assert.True(unclassified.Count == 0,
            "Classify each new execution path (V-PATH): " + string.Join(", ", unclassified));
        var stale = Sites.Keys.Where(site => !found.ContainsKey(site)).Order().ToList();
        Assert.True(stale.Count == 0, "Remove classified sites that no longer reach an executor: " + string.Join(", ", stale));
    }

    [Fact]
    public void TheDdPathRunsOnlyInsideHostedAdmission()
    {
        var found = SitesInSource(RepositoryRoot());
        foreach (var site in Sites.Where(s => s.Value == PathClass.Dd).Select(s => s.Key))
        {
            var text = found[site];
            var admission = text.IndexOf("admission.RunAsync(", StringComparison.Ordinal);
            var run = text.IndexOf("ExecuteRecordedAsync(", StringComparison.Ordinal);
            Assert.True(admission >= 0 && run > admission, $"{site} must run the script inside HostedAdmission's delegate.");
        }
    }

    [Fact]
    public void OnlyTheDdPathCallsTheRecordedRun()
    {
        var callers = SitesInSource(RepositoryRoot())
            .Where(site => site.Value.Contains("ExecuteRecordedAsync(", StringComparison.Ordinal))
            .Select(site => site.Key)
            .Where(site => !Sites.TryGetValue(site, out var kind) || kind is not (PathClass.Dd or PathClass.Executor))
            .ToList();
        Assert.Empty(callers);
    }
}
