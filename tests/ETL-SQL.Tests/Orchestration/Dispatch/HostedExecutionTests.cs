using System;
using System.IO;
using ETL_SQL.Core.Execution.Effects;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// PO RG10: unattended hosted runs are marked, so statement-level retries can require positive evidence of no effect.
/// </summary>
public sealed class HostedExecutionTests
{
    [Fact]
    public void AnEnteredScopeMarksTheFlowAndRestoresItOnDispose()
    {
        Assert.False(HostedExecution.IsActive);
        using (HostedExecution.Enter())
        {
            Assert.True(HostedExecution.IsActive);
            using (HostedExecution.Enter()) Assert.True(HostedExecution.IsActive);
            Assert.True(HostedExecution.IsActive);
        }
        Assert.False(HostedExecution.IsActive);
    }

    /// <summary>#605: only the run of a job has that job's state, not a notification that is sent in its flow.</summary>
    [Fact]
    public void TheScopeOfAJobCarriesItsIdentityAndAnotherRunInsideItDoesNot()
    {
        var job = ETL_SQL.Core.Data.JobId.New();
        using (HostedExecution.Enter(job))
        {
            Assert.Equal(job, HostedExecution.CurrentJob);
            using (HostedExecution.Enter()) Assert.False(HostedExecution.CurrentJob.IsAssigned);
            Assert.Equal(job, HostedExecution.CurrentJob);
        }
        Assert.False(HostedExecution.CurrentJob.IsAssigned);
    }

    /// <summary>Every unattended hosted caller of a legacy executor, and the sandbox child's environment.</summary>
    [Theory]
    [InlineData(@"src\ETL-SQL.Orchestrator\Scheduling\SchedulerService.cs", "HostedExecution.Enter(job.Id, jobStateRefused)")]
    [InlineData(@"src\ETL-SQL.Orchestrator\Scheduling\NotificationDispatchService.cs", "HostedExecution.Enter()")]
    [InlineData(@"src\ETL-SQL.Orchestrator.Service\JobApiEndpoints.cs", "HostedExecution.Enter()")]
    [InlineData(@"src\ETL-SQL.Portal\Services\SubscriptionDeliveryService.cs", "HostedExecution.Enter()")]
    [InlineData(@"src\ETL-SQL.Orchestrator\Execution\DockerSandboxExecutionProvider.cs", "HostedExecution.HostedRunEnvironmentName + \"=1\"")]
    public void EachUnattendedHostedCallerMarksItsRun(string file, string marker)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ETL-SQL.slnx")))
            directory = directory.Parent;
        var root = directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        var text = File.ReadAllText(Path.Combine(root, file.Replace('\\', Path.DirectorySeparatorChar)));
        Assert.Contains(marker, text, StringComparison.Ordinal);
    }
}
