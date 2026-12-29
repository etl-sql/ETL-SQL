using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Dual-database (SQLite and PostgreSQL) conformance tests for the explicit operator migration
/// sequence M-0 (preflight) through M-5 (legacy credential retirement).
/// </summary>
public abstract partial class DispatchAuthorityConformanceTests
{
    [Fact]
    public async Task MigrationM0ToM5_EnforcesPreflightSuspensionAndAuditedRetirement()
    {
        await using var env = await NewEnvironmentAsync();
        var root = Directory.CreateTempSubdirectory("etlsql-m0m5-").FullName;
        try
        {
            var runRoot = Directory.CreateDirectory(Path.Combine(root, "run")).FullName;
            var quarantineRoot = Directory.CreateDirectory(Path.Combine(root, "quar")).FullName;
            var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions
            {
                DatabasePath = Path.Combine(root, "outbox", "events.db")
            });
            var store = new DispatchAuthorityStore(
                env.Provider, new FixedStepSchedule(), env.Hooks.Build(),
                coldRunRoot: runRoot, coldNodeId: env.Node.NodeId)
            {
                ActivityPolicy = HoldOperations.Policy
            };
            var options = new ColdCutoverOptions
            {
                Enabled = true,
                NodeId = env.Node.NodeId,
                RunRoot = runRoot,
                QuarantineRoot = quarantineRoot,
            };
            await env.ExecAsync("UPDATE orchestrator_store_compat SET activation_level = 'AS-0', dispatch_suspended = 0 WHERE id = 1;");

            var migration = new ColdCutoverMigrationService(store, options);
            Func<CancellationToken, Task<bool>> live = _ => Task.FromResult(true);
            Func<CancellationToken, Task<bool>> none = _ => Task.FromResult(false);

            // M-0 refuses when a live worker is detected.
            var blockedM0 = await migration.PreflightM0Async([env.NodeAuthority], live);
            Assert.False(blockedM0.Ready);
            Assert.True(blockedM0.LiveWorkersDetected);
            Assert.NotEmpty(blockedM0.Problems);

            // M-0 succeeds with zero live workers, schema v2, and 20 classified tables.
            var readyM0 = await migration.PreflightM0Async([env.NodeAuthority], none);
            Assert.True(readyM0.Ready, string.Join("; ", readyM0.Problems));
            Assert.Equal(2, readyM0.SchemaVersion);
            Assert.Equal(20, readyM0.ClassifiedTableCount);
            Assert.Equal(1, readyM0.VerifiedNodeCount);

            // M-5 MUST refuse before M-4 opens job starts.
            var retiredCalls = 0;
            Refused(await migration.RetireLegacyCredentialsM5Async(
                "operator:alice", "too early", "op-m5-early", _ => { retiredCalls++; return Task.CompletedTask; }),
                DispatchCodes.WrongTarget);
            Assert.Equal(0, retiredCalls);

            // M-1..M-3 transitions AS-0 -> suspended AS-1 -> suspended AS-2.
            var m13 = await migration.BeginTransitionM1ToM3Async(
                "operator:alice", "cutover drill", [env.NodeAuthority], outbox, none);
            Assert.True(m13.Completed);
            Assert.True(m13.RemainedSuspended);
            Assert.Equal(ActivationLevels.As2, m13.FinalLevel);

            // M-5 still refuses while AS-2 remains suspended.
            Refused(await migration.RetireLegacyCredentialsM5Async(
                "operator:alice", "still suspended", "op-m5-susp", _ => { retiredCalls++; return Task.CompletedTask; }),
                DispatchCodes.WrongTarget);
            Assert.Equal(0, retiredCalls);

            // M-4 opens job starts as a separate audited action.
            Ack(await migration.OpenStartsM4Async(
                "operator:alice", "open starts after verification", "op-m4-open", [env.NodeAuthority], outbox, none));

            // M-5 retires legacy credentials and writes an audited disposition.
            Ack(await migration.RetireLegacyCredentialsM5Async(
                "operator:alice", "retire legacy runner keys", "op-m5-retire", _ => { retiredCalls++; return Task.CompletedTask; }));
            Assert.Equal(1, retiredCalls);
            Assert.Equal(1, await env.CountAsync(
                "SELECT COUNT(*) FROM reconciliation_dispositions WHERE op_id = 'op-m5-retire';"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
