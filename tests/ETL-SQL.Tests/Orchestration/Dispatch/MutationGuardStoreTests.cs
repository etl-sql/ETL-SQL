using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Engine.Handlers;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// durable dispatch: the dataset staged write records its commit (the rename) and, when a commit is not
    /// completed, the restore, but not its staging or backup files; dataset registry and job store
    /// changes are database statements begun before the call.
    /// </summary>
    public sealed class MutationGuardStoreTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "etl-guard-dataset-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }

        [Fact]
        public void ACompletedDatasetCommitIsOneEntryAfterTheDirectoryAndLeavesNoStaging()
        {
            var destination = Path.Combine(_root, "sales", "data.parquet");
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            using (var transaction = DatasetFileTransaction.Create(destination, "CREATE DATASET"))
            {
                File.WriteAllText(transaction.StagingPath, "new");
                transaction.Commit();
                transaction.Complete();
            }

            var entries = register.Entries();
            Assert.Equal(2, entries.Count); // the destination directory, then the commit
            Assert.All(entries, entry =>
            {
                Assert.Equal(EffectKind.LocalFile, entry.Kind);
                Assert.Equal("CREATE DATASET", entry.Target);
                Assert.Equal(EffectOutcome.Completed, entry.Outcome);
            });
            Assert.Equal("new", File.ReadAllText(destination));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(destination)!));
        }

        [Fact]
        public void ACommitThatIsNotCompletedIsRestoredAndTheRestoreIsAnEntry()
        {
            var destination = Path.Combine(_root, "data.parquet");
            Directory.CreateDirectory(_root);
            File.WriteAllText(destination, "old");
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            using (var transaction = DatasetFileTransaction.Create(destination, "REFRESH DATASET"))
            {
                File.WriteAllText(transaction.StagingPath, "new");
                transaction.Commit();
                // The registry update failed: Complete is never called.
            }

            var entries = register.Entries();
            Assert.Equal(2, entries.Count); // the commit, then the restore
            Assert.All(entries, entry => Assert.Equal(EffectOutcome.Completed, entry.Outcome));
            Assert.Equal("old", File.ReadAllText(destination));
        }

        [Fact]
        public void ACommitRefusedBeforeTheRenameRecordsNothing()
        {
            var destination = Path.Combine(_root, "data.parquet");
            Directory.CreateDirectory(_root);
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            using (var transaction = DatasetFileTransaction.Create(destination, "EXPORT DATASET"))
            {
                // Nothing was staged.
                Assert.Throws<InvalidDataException>(transaction.Commit);
            }

            Assert.Empty(register.Entries());
        }

        [Fact]
        public async Task RegistryAndJobStoreChangesAreDatabaseStatementsBegunBeforeTheCall()
        {
            var register = new EffectRegister();
            var seenAtSend = new System.Collections.Generic.List<int>();
            var registry = new Mock<IDatasetRegistry>();
            registry.Setup(r => r.RegisterOrUpdate(It.IsAny<DatasetMetadata>()))
                .Callback(() => seenAtSend.Add(register.Entries().Count)).ReturnsAsync(42);
            registry.Setup(r => r.Delete("d")).Callback(() => seenAtSend.Add(register.Entries().Count)).Returns(Task.CompletedTask);
            var store = new Mock<IJobHistoryStore>();
            store.Setup(s => s.DeleteJobAsync(It.IsAny<JobId>())).ThrowsAsync(new IOException("database is locked"));

            using (MutationGuard.Attach(register))
            {
                Assert.Equal(42, await MutationGuard.RegisterDatasetAsync(registry.Object, new DatasetMetadata()));
                await MutationGuard.DeleteDatasetAsync(registry.Object, "d");
                await Assert.ThrowsAsync<IOException>(() => MutationGuard.DeleteJobAsync(store.Object, new JobId("j")));
            }

            Assert.Equal([1, 2], seenAtSend);
            var entries = register.Entries();
            Assert.Equal(3, entries.Count);
            Assert.All(entries, entry => Assert.Equal(EffectKind.DatabaseStatement, entry.Kind));
            Assert.Equal([EffectOutcome.Completed, EffectOutcome.Completed, EffectOutcome.Uncertain], entries.Select(e => e.Outcome));
        }

        [Fact]
        public async Task WithNoRegisterAttachedAStoreChangeRunsUnchanged()
        {
            var store = new Mock<IJobHistoryStore>();
            store.Setup(s => s.SaveJobAsync(It.IsAny<JobDefinition>())).Returns(Task.CompletedTask).Verifiable();
            await MutationGuard.SaveJobAsync(store.Object, null!);
            store.Verify();
            Assert.Null(MutationGuard.Current);
        }
    }
}
