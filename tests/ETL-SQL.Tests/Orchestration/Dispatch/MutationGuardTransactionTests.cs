using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// Transaction association (the design contract): a send carries the provider's open
    /// transaction; a failed commit makes it uncertain, and only a rollback of an open transaction clears it.
    /// </summary>
    public sealed class MutationGuardTransactionTests
    {
        private static Mock<ITransactionalDataSource> Source(object? transaction)
        {
            var source = new Mock<ITransactionalDataSource>();
            source.SetupGet(s => s.ActiveTransaction).Returns(() => transaction);
            source.Setup(s => s.WriteBatches(It.IsAny<IAsyncEnumerable<DataTable>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            return source;
        }

        private static IAsyncEnumerable<DataTable> Batches() => new[] { new DataTable() }.ToAsyncEnumerable();

        [Fact]
        public async Task AFailedCommitMakesTheTransactionsSendsUncertain()
        {
            var transaction = new object();
            var source = Source(transaction);
            source.Setup(s => s.CommitAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("connection lost"));
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                MutationGuard.Enlisted(source.Object);
                await MutationGuard.WriteBatches(source.Object, Batches());
                await Assert.ThrowsAsync<InvalidOperationException>(() => MutationGuard.CommitAsync(source.Object, CancellationToken.None));
            }

            Assert.Equal(EffectOutcome.Uncertain, Assert.Single(register.Entries()).Outcome);
        }

        [Fact]
        public async Task OnlyARollbackOfAnOpenEnlistedTransactionClearsItsSends()
        {
            var transaction = new object();
            var enlisted = Source(transaction);
            var unenlisted = Source(new object());
            var closed = Source(null);
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                MutationGuard.Enlisted(enlisted.Object);
                await MutationGuard.WriteBatches(enlisted.Object, Batches());
                await MutationGuard.WriteBatches(unenlisted.Object, Batches());
                await MutationGuard.WriteBatches(closed.Object, Batches());
                await MutationGuard.RollbackAsync(enlisted.Object, CancellationToken.None);
                await MutationGuard.RollbackAsync(unenlisted.Object, CancellationToken.None);
                await MutationGuard.RollbackAsync(closed.Object, CancellationToken.None);
            }

            Assert.Equal([EffectOutcome.RolledBack, EffectOutcome.Completed, EffectOutcome.Completed],
                register.Entries().Select(e => e.Outcome));
        }

        [Fact]
        public async Task AFailedRollbackMakesTheTransactionsSendsUncertain()
        {
            var source = Source(new object());
            source.Setup(s => s.RollbackAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("gone"));
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                MutationGuard.Enlisted(source.Object);
                await MutationGuard.WriteBatches(source.Object, Batches());
                await Assert.ThrowsAsync<InvalidOperationException>(() => MutationGuard.RollbackAsync(source.Object, CancellationToken.None));
            }

            Assert.Equal(EffectOutcome.Uncertain, Assert.Single(register.Entries()).Outcome);
        }

        [Fact]
        public async Task WithoutARegisterTheTransactionCallsRunUnchanged()
        {
            var source = Source(new object());
            MutationGuard.Enlisted(source.Object);
            await MutationGuard.CommitAsync(source.Object, CancellationToken.None);
            await MutationGuard.RollbackAsync(source.Object, CancellationToken.None);
            source.Verify(s => s.CommitAsync(CancellationToken.None), Times.Once);
            source.Verify(s => s.RollbackAsync(CancellationToken.None), Times.Once);
        }
    }
}
