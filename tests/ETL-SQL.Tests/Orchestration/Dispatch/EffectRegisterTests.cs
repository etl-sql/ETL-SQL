using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// The per-attempt effect register (durable dispatch, the design contract, §1.2, D-1..D-4), exercised directly.
    /// Send-site instrumentation comes later; these cases pin the register's own rules.
    /// </summary>
    public sealed class EffectRegisterTests
    {
        private static readonly object Transaction = new();

        [Fact]
        public void ARetryBeginsANewEntryAndItsLaterSuccessDoesNotClearTheEarlierOne()
        {
            var register = new EffectRegister();

            using (register.Begin(EffectKind.Http, "https://receiver.test/hook"))
            {
                // The first send times out: the scope is disposed without Complete.
            }
            using (var retry = register.Begin(EffectKind.Http, "https://receiver.test/hook"))
                retry.Complete();
            var summary = register.Seal();

            Assert.Equal(2, register.Entries().Count);
            Assert.Equal(1, summary.Uncertain);
            Assert.Equal(1, summary.Completed);
            Assert.Equal(EffectAmbiguity.Uncertain, EffectRegisterSummary.Assess(summary));
        }

        [Fact]
        public async Task CancellationAfterTheProviderReturnedLeavesTheSendUncertain()
        {
            var register = new EffectRegister();
            using var cancellation = new CancellationTokenSource();

            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            {
                using var scope = register.Begin(EffectKind.DatabaseStatement, "orders");
                await Task.Yield(); // the provider has returned
                await cancellation.CancelAsync();
                cancellation.Token.ThrowIfCancellationRequested(); // cancelled before Complete
                scope.Complete();
            });

            var entry = Assert.Single(register.Entries());
            Assert.Equal(EffectOutcome.Uncertain, entry.Outcome);
            Assert.Equal(RemoteContinuation.Unknown, entry.RemoteContinuation);
        }

        [Fact]
        public void ASendStillBegunAtSealingBecomesUncertain()
        {
            var register = new EffectRegister();
            var inFlight = register.Begin(EffectKind.CloudWrite, "bucket/key");

            var summary = register.Seal();
            inFlight.Complete(); // concluded too late to count

            Assert.Equal(1, summary.Uncertain);
            Assert.Equal(EffectOutcome.Uncertain, Assert.Single(register.Entries()).Outcome);
            Assert.Equal(EffectAmbiguity.Uncertain, EffectRegisterSummary.Assess(register.Summary()));
        }

        [Fact]
        public void AConfirmedRollbackClearsOnlyTheEntriesEnlistedInThatTransaction()
        {
            var register = new EffectRegister();
            register.Enlist("warehouse", Transaction);

            using (var enlisted = register.Begin(EffectKind.DatabaseStatement, "warehouse.orders", Transaction))
                enlisted.Complete();
            using (register.Begin(EffectKind.DatabaseStatement, "warehouse.orders", Transaction)) { }
            using (var other = register.Begin(EffectKind.DatabaseStatement, "audit.log", new object()))
                other.Complete();
            using (register.Begin(EffectKind.Http, "https://receiver.test/hook")) { }

            register.ReportRollback(Transaction, rolledBackActiveTransaction: true);
            var summary = register.Seal();

            Assert.Equal(2, summary.RolledBack);
            Assert.Equal(1, summary.Completed);
            Assert.Equal(1, summary.Uncertain);
            Assert.Equal(EffectAmbiguity.Uncertain, EffectRegisterSummary.Assess(summary));
        }

        [Fact]
        public void ARollbackWithNoActiveTransactionClearsNothing()
        {
            var register = new EffectRegister();
            register.Enlist("warehouse", Transaction);
            using (register.Begin(EffectKind.DatabaseStatement, "warehouse.orders", Transaction)) { }

            // The PostgreSQL no-op path: the rollback call succeeds but rolled back nothing.
            register.ReportRollback(Transaction, rolledBackActiveTransaction: false);
            var summary = register.Seal();

            Assert.Equal(0, summary.RolledBack);
            Assert.Equal(1, summary.Uncertain);
        }

        [Fact]
        public void ARollbackDoesNotClearASendBegunWithAnUnenlistedTransaction()
        {
            var register = new EffectRegister();
            using (register.Begin(EffectKind.DatabaseStatement, "warehouse.orders", Transaction)) { }

            register.ReportRollback(Transaction, rolledBackActiveTransaction: true);

            Assert.Equal(EffectOutcome.Uncertain, Assert.Single(register.Entries()).Outcome);
        }

        [Fact]
        public void AnUncertainCommitMakesEveryEnlistedCompletedEntryUncertain()
        {
            var register = new EffectRegister();
            register.Enlist("warehouse", Transaction);
            using (var first = register.Begin(EffectKind.DatabaseStatement, "warehouse.orders", Transaction))
                first.Complete();
            using (var unrelated = register.Begin(EffectKind.LocalFile, "out.csv"))
                unrelated.Complete();

            register.ReportCommitUncertain(Transaction);
            var summary = register.Seal();

            Assert.Equal(1, summary.Uncertain);
            Assert.Equal(1, summary.Completed);
        }

        [Fact]
        public void ParallelWritersShareOneRegisterWithoutLosingEntries()
        {
            var register = new EffectRegister();

            Parallel.For(0, 2_000, i =>
            {
                using var scope = register.Begin(EffectKind.LocalFile, $"part-{i}.csv");
                if (i % 2 == 0) scope.Complete();
            });
            var summary = register.Seal();

            Assert.Equal(2_000, register.Entries().Select(e => e.Sequence).Distinct().Count());
            Assert.Equal(1_000, summary.Completed);
            Assert.Equal(1_000, summary.Uncertain);
        }

        [Fact]
        public void ASendAfterSealingIsRefusedAndMakesTheOutcomeAmbiguous()
        {
            var register = new EffectRegister();
            using (var scope = register.Begin(EffectKind.LocalFile, "out.csv")) scope.Complete();
            Assert.Equal(EffectAmbiguity.None, EffectRegisterSummary.Assess(register.Seal()));

            Assert.Throws<EffectRegisterSealedException>(() => register.Begin(EffectKind.LocalFile, "late.csv"));

            var summary = register.Summary();
            Assert.Equal(1, summary.BegunAfterSeal);
            Assert.Equal(EffectAmbiguity.BegunAfterSeal, EffectRegisterSummary.Assess(summary));
        }

        // PO 2026-12-16: exhaustion prevents further unrecordable effects. The send past capacity is refused before
        // it starts, and the register still reports the overflow so the outcome stays unsettled and held.
        [Fact]
        public void ASendPastCapacityIsRefusedAndTheOutcomeStaysAmbiguous()
        {
            var register = new EffectRegister(capacity: 2);
            for (var i = 0; i < 2; i++)
            {
                using var scope = register.Begin(EffectKind.LocalFile, $"f{i}.csv");
                scope.Complete();
            }

            Assert.Throws<EffectRegisterCapacityExceededException>(() => register.Begin(EffectKind.LocalFile, "f2.csv"));
            Assert.Throws<EffectRegisterCapacityExceededException>(() => register.Begin(EffectKind.LocalFile, "f3.csv"));
            var summary = register.Seal();

            Assert.True(summary.Overflowed);
            Assert.Equal(2, register.Entries().Count);
            Assert.Equal(2, register.Sequence);
            Assert.Equal(EffectAmbiguity.Overflowed, EffectRegisterSummary.Assess(summary));
        }

        [Fact]
        public void OnlyASealedCompleteRegisterSettlesTheOutcome()
        {
            Assert.Equal(EffectAmbiguity.Absent, EffectRegisterSummary.Assess(null));

            var register = new EffectRegister();
            using (var scope = register.Begin(EffectKind.LocalFile, "out.csv")) scope.Complete();
            Assert.Equal(EffectAmbiguity.NotSealed, EffectRegisterSummary.Assess(register.Summary()));

            var open = new EffectRegister();
            open.Begin(EffectKind.LocalFile, "still-writing.csv");
            Assert.True(EffectRegisterSummary.Assess(open.Summary()).HasFlag(EffectAmbiguity.NotSealed));

            Assert.Equal(EffectAmbiguity.None, EffectRegisterSummary.Assess(register.Seal()));
        }

        [Theory]
        [InlineData(EffectKind.DatabaseStatement, RemoteContinuation.No)]
        [InlineData(EffectKind.LocalFile, RemoteContinuation.No)]
        [InlineData(EffectKind.LocalProcess, RemoteContinuation.No)]
        [InlineData(EffectKind.GatewayOperation, RemoteContinuation.No)]
        [InlineData(EffectKind.Http, RemoteContinuation.Unknown)]
        [InlineData(EffectKind.MessagePublish, RemoteContinuation.Unknown)]
        [InlineData(EffectKind.EmailSubmit, RemoteContinuation.Unknown)]
        [InlineData(EffectKind.CloudWrite, RemoteContinuation.Unknown)]
        [InlineData(EffectKind.RemoteFileTransfer, RemoteContinuation.Unknown)]
        public void OnlyTheFourProvingContractsCloseRemoteContinuation(EffectKind kind, RemoteContinuation expected)
        {
            var register = new EffectRegister();
            using (var scope = register.Begin(kind, "target")) scope.Complete();

            Assert.Equal(expected, EffectRegister.DefaultRemoteContinuation(kind));
            Assert.Equal(expected, Assert.Single(register.Entries()).RemoteContinuation);
            Assert.Equal(expected == RemoteContinuation.No ? 0 : 1, register.Seal().RemoteContinuationOpen);
        }

        [Fact]
        public void AnAcknowledgedHandoffKeepsItsThreeFactsIndependent()
        {
            var register = new EffectRegister();
            using (var accepted = register.Begin(EffectKind.Http, "https://receiver.test/hook"))
                accepted.Complete(handoffAcknowledged: true); // 202 Accepted
            using (var copy = register.Begin(EffectKind.CloudWrite, "server-side-copy"))
                copy.Complete(handoffAcknowledged: true, remote: RemoteContinuation.Yes);

            var entries = register.Entries();
            Assert.All(entries, e => Assert.Equal(EffectOutcome.Completed, e.Outcome));
            Assert.All(entries, e => Assert.True(e.HandoffAcknowledged));
            Assert.Equal(RemoteContinuation.Unknown, entries[0].RemoteContinuation);
            Assert.Equal(RemoteContinuation.Yes, entries[1].RemoteContinuation);
            var summary = register.Seal();
            Assert.Equal(2, summary.RemoteContinuationOpen);
            Assert.Equal(EffectAmbiguity.None, EffectRegisterSummary.Assess(summary));
        }

        [Fact]
        public void OnlyTheHostedRecordedRunCreatesARegisterAndOnlyTheAdapterAttachesOne()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ETL-SQL.slnx")))
                directory = directory.Parent;
            var root = directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
            var folder = Path.Combine(root, "src", "ETL-SQL.Core", "Execution", "Effects") + Path.DirectorySeparatorChar;
            var separator = Path.DirectorySeparatorChar;

            var sources = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
                            && !f.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
                .ToList();
            Assert.True(sources.Count > 100, "The sweep must see the product source.");

            // durable dispatch c4b: the in-process recorded run attaches the register it is given. c4 V-PATH:
            // only the dormant hosted recorded run, inside the durable dispatch perimeter and inside its AUTH delegate, creates
            // a register and calls the recorded run (DispatchDormancyTests keeps it unreachable from product code).
            var recordedRun = Path.Combine(root, "src", "ETL-SQL.Orchestrator", "Execution", "ScriptExecutorAdapter.cs");
            var hostedRun = Path.Combine(root, "src", "ETL-SQL.Orchestrator", "Storage", "Dispatch", "HostedRecordedRun.cs");
            Assert.Contains("MutationGuard.Attach(", File.ReadAllText(recordedRun), StringComparison.Ordinal);
            var hostedText = File.ReadAllText(hostedRun);
            Assert.Contains("new EffectRegister(", hostedText, StringComparison.Ordinal);
            Assert.Contains("ExecuteRecordedAsync(", hostedText, StringComparison.Ordinal);
            Assert.DoesNotContain("MutationGuard.Attach(", hostedText, StringComparison.Ordinal);

            var offenders = sources
                .Where(f => !f.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                .Where(f => File.ReadAllText(f) is var text
                            && ((text.Contains("new EffectRegister(", StringComparison.Ordinal)
                                    && !string.Equals(f, hostedRun, StringComparison.OrdinalIgnoreCase))
                                || (text.Contains("MutationGuard.Attach(", StringComparison.Ordinal)
                                    && !string.Equals(f, recordedRun, StringComparison.OrdinalIgnoreCase))
                                || (text.Contains("ExecuteRecordedAsync(", StringComparison.Ordinal)
                                    && !string.Equals(f, recordedRun, StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(f, hostedRun, StringComparison.OrdinalIgnoreCase))))
                .Select(f => Path.GetRelativePath(root, f))
                .ToList();
            Assert.Empty(offenders);
        }
    }
}
