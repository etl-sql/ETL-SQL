using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.CredentialAdmission;

public class ChildEnvironmentTests
{
    [Fact]
    public async Task RootsAndSchedulerAreAbsentAcrossTwoGenerations()
    {
        var roots = WorkerSettingCatalog.Entries.Keys.Concat(WorkerSettingCatalog.Excluded.Select(x => x.Path))
            .Concat(WorkerConfigurationBoundary.PrivilegedServicePaths)
            .Concat(WorkerConfigurationBoundary.AuthorizedWorkerPaths)
            .Select(path => path.Split(':')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in "Engine Security Governance Tools Connectors Session Orchestration Logging Portal Orchestrator SaaS SecurityEvents Audit ConnectionStrings Secrets Smtp Sftp AzureBlob".Split(' '))
            Assert.Contains(name, roots);
        var start = new ProcessStartInfo("node") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var root in roots)
        {
            start.Environment[root] = "probe";
            start.Environment[root.ToLowerInvariant() + "__Marker"] = "probe";
            start.Environment[root.ToUpperInvariant() + ":Marker"] = "probe";
        }
        foreach (var key in new[] { "ETLSQL_QUEUE_WAIT_MS", "Governance__Secrets__VaultBearerToken", "Connectors__Sftp__Password",
            ProcessCallerIdentityEnvelope.EnvRequired, ProcessCallerIdentityEnvelope.EnvFile, ProcessCallerIdentityEnvelope.EnvJobId })
            start.Environment[key] = "probe";
        start.Environment["PROBE_OK"] = "yes";
        ProcessJobExecutor.RemoveInheritedParentSecrets(start);
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add("""
            const check = "console.log(process.env.PROBE_OK, Object.values(process.env).includes('probe'))";
            console.log(process.env.PROBE_OK, Object.values(process.env).includes('probe'));
            process.stdout.write(require('child_process').execFileSync(process.execPath, ['-e', check]));
            """);
        using var child = Process.Start(start)!;
        var output = await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync();
        Assert.Equal(0, child.ExitCode);
        Assert.Equal("yes false\nyes false", output.Trim().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void OnlyHostSettingsTheEnvironmentMaySupplyAreProjected()
    {
        foreach (var entry in WorkerSettingCatalog.Entries.Values)
        {
            var expected = entry.Scope == WorkerSettingScope.Host && entry.Sources.HasFlag(WorkerSettingSources.Environment);
            Assert.Equal(expected, WorkerEnvironment.IsEnvironmentHostSetting(entry.Path));
            Assert.Equal(expected, WorkerEnvironment.IsEnvironmentHostSetting(entry.Path + ":3"));
        }
        foreach (var excluded in WorkerSettingCatalog.Excluded)
            Assert.False(WorkerEnvironment.IsEnvironmentHostSetting(excluded.Path));
        Assert.False(WorkerEnvironment.IsEnvironmentHostSetting("Engine:NotAContractSetting"));
        Assert.False(WorkerEnvironment.IsEnvironmentHostSetting("Session:Root"));
    }

    [Fact]
    public void OnlyEligibleServiceSettingsAreProjected()
    {
        var names = new[] { "Session__Root", "Governance__Secrets__OsStoreRoot", "Engine__NotAContractSetting",
            "Portal__SubscriptionRetryDelaySeconds" };
        var saved = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("Session__Root", @"C:\ambient-sessions");
            Environment.SetEnvironmentVariable("Governance__Secrets__OsStoreRoot", @"C:\ambient-store");
            Environment.SetEnvironmentVariable("Engine__NotAContractSetting", "ambient");
            Environment.SetEnvironmentVariable("Portal__SubscriptionRetryDelaySeconds", "7");
            var projected = WorkerEnvironment.Project();
            Assert.False(projected.ContainsKey("Session__Root"));
            Assert.False(projected.ContainsKey("Governance__Secrets__OsStoreRoot"));
            Assert.False(projected.ContainsKey("Engine__NotAContractSetting"));
            Assert.Equal("7", projected["Portal__SubscriptionRetryDelaySeconds"]);
        }
        finally
        {
            foreach (var (name, value) in saved)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public void QueueWaitIsNeverReadFromTheEnvironment()
    {
        var directory = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !System.IO.File.Exists(System.IO.Path.Combine(directory.FullName, "ETL-SQL.slnx")))
            directory = directory.Parent;
        var root = directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        var separator = System.IO.Path.DirectorySeparatorChar;
        var sources = System.IO.Directory.EnumerateFiles(System.IO.Path.Combine(root, "src"), "*.cs", System.IO.SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
                        && !f.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
            .ToList();
        Assert.True(sources.Count > 100, "The sweep must see the product source.");

        // The one remaining mention is the strip list, which removes an inherited copy.
        var mentions = sources
            .SelectMany(f => System.IO.File.ReadAllLines(f).Select(line => (File: f, Line: line.Trim())))
            .Where(x => x.Line.Contains("ETLSQL_QUEUE_WAIT_MS", StringComparison.Ordinal))
            .Select(x => $"{System.IO.Path.GetFileName(x.File)}: {x.Line}")
            .ToList();
        Assert.Equal(["ProcessJobExecutor.cs: \"ETLSQL_QUEUE_WAIT_MS\","], mentions);
    }
}
