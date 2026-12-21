using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// The wrapper at the mutation interfaces (the design contract): a send is begun
    /// immediately before the call, completed on return, uncertain on any failure after it began, and
    /// nothing at all without an attached register.
    /// </summary>
    public sealed class MutationGuardTests
    {
        /// <summary>A destination that is neither local nor declared; it records what it saw.</summary>
        private class ExternalSink : IDataSource
        {
            public Exception? Failure { get; init; }
            public int EntriesSeenAtSend { get; private set; } = -1;
            public List<DataTable> Written { get; } = [];

            public virtual async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false)
            {
                EntriesSeenAtSend = MutationGuard.Current?.Entries().Count ?? 0;
                if (Failure is not null) throw Failure;
                await foreach (var batch in batches) Written.Add(batch);
            }

            public Task TruncateAsync() => Failure is null ? Task.CompletedTask : throw Failure;
            public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => AsyncEnumerable.Empty<DataTable>();
            public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult(Enumerable.Empty<string>());
            public object? Snapshot() => null;
            public void Restore(object? snapshot) { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public IDataSource WithTable(string tableName) => this;
            public string Path => "synthetic";
            public Dictionary<string, string>? Options => null;
            public string ConnectorType => "SYNTHETIC";
        }

        /// <summary>A facade that passes its writes to another source, as a decorator does.</summary>
        private sealed class Facade(IDataSource inner) : ExternalSink
        {
            public override Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
                MutationGuard.WriteBatches(inner, batches, append);
        }

        private sealed class DeclaredSink : ExternalSink, IEffectKindDeclaring
        {
            public EffectKind WriteEffectKind => EffectKind.GatewayOperation;
        }

        private static IAsyncEnumerable<DataTable> One() => new[] { new DataTable() }.ToAsyncEnumerable();

        [Fact]
        public async Task WithNoRegisterAttachedASendRunsUnchangedAndNothingIsRecorded()
        {
            var sink = new ExternalSink();
            Assert.Null(MutationGuard.Current);
            await MutationGuard.WriteBatches(sink, One());
            Assert.Single(sink.Written);
            Assert.Equal(0, sink.EntriesSeenAtSend);
        }

        [Fact]
        public async Task ASendIsBegunBeforeTheCallAndCompletedOnReturn()
        {
            var register = new EffectRegister();
            var sink = new ExternalSink();
            using (MutationGuard.Attach(register))
                await MutationGuard.WriteBatches(sink, One());

            Assert.Equal(1, sink.EntriesSeenAtSend);
            var entry = Assert.Single(register.Entries());
            Assert.Equal(EffectOutcome.Completed, entry.Outcome);
            Assert.Equal(EffectKind.Unclassified, entry.Kind);
            Assert.Equal(nameof(ExternalSink), entry.Target);
            Assert.Equal(RemoteContinuation.Unknown, entry.RemoteContinuation);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AFailureOrCancellationAfterTheSendBeganLeavesItUncertain(bool cancelled)
        {
            var register = new EffectRegister();
            Exception failure = cancelled ? new OperationCanceledException() : new InvalidOperationException("synthetic");
            var sink = new ExternalSink { Failure = failure };
            using (MutationGuard.Attach(register))
            {
                await Assert.ThrowsAnyAsync<Exception>(() => MutationGuard.WriteBatches(sink, One()));
                await Assert.ThrowsAnyAsync<Exception>(() => MutationGuard.TruncateAsync(sink));
            }

            Assert.All(register.Entries(), entry => Assert.Equal(EffectOutcome.Uncertain, entry.Outcome));
            Assert.Equal(2, register.Entries().Count);
        }

        [Fact]
        public async Task AWriteToAStoreTheEngineOwnsIsNotAnEffect()
        {
            var register = new EffectRegister();
            await using var table = new InMemoryDataSource();
            using (MutationGuard.Attach(register))
            {
                await MutationGuard.WriteBatches(table, One());
                await MutationGuard.TruncateAsync(table);
            }
            Assert.Empty(register.Entries());
        }

        [Fact]
        public async Task ADeclaredKindIsRecordedAsDeclared()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
                await MutationGuard.WriteBatches(new DeclaredSink(), One());
            Assert.Equal(EffectKind.GatewayOperation, Assert.Single(register.Entries()).Kind);
        }

        [Fact]
        public async Task ASendInsideAnotherGuardedSendRecordsOnlyTheOuterOne()
        {
            var register = new EffectRegister();
            var inner = new ExternalSink();
            using (MutationGuard.Attach(register))
                await MutationGuard.WriteBatches(new Facade(inner), One());

            Assert.Single(inner.Written);
            Assert.Single(register.Entries());
        }

        [Fact]
        public async Task AnAttachedRegisterReachesWorkTheFlowStartsAndIsRestoredAfterwards()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
                await Task.Run(() => MutationGuard.WriteBatches(new ExternalSink(), One()));
            Assert.Null(MutationGuard.Current);
            Assert.Single(register.Entries());
        }

        private static async IAsyncEnumerable<DataTable> Results(int count, Exception? failAfter = null)
        {
            for (var i = 0; i < count; i++)
            {
                await Task.Yield();
                yield return new DataTable();
            }
            if (failAfter is not null) throw failAfter;
        }

        [Fact]
        public async Task AStatementIsBegunBeforeItIsSentAndCompletesWhenItsResultsAreRead()
        {
            var register = new EffectRegister();
            var seenAtSend = -1;
            await using var source = new SqliteLikeSource();
            using (MutationGuard.Attach(register))
            {
                await foreach (var _ in MutationGuard.Statement(source, () =>
                {
                    seenAtSend = register.Entries().Count;
                    return Results(2);
                })) { }
            }

            Assert.Equal(1, seenAtSend);
            var entry = Assert.Single(register.Entries());
            Assert.Equal(EffectKind.DatabaseStatement, entry.Kind);
            Assert.Equal(EffectOutcome.Completed, entry.Outcome);
        }

        [Fact]
        public async Task AStatementWhoseResultsFailOrStopEarlyIsUncertain()
        {
            var register = new EffectRegister();
            await using var source = new SqliteLikeSource();
            using (MutationGuard.Attach(register))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                {
                    await foreach (var _ in MutationGuard.Statement(source, () => Results(1, new InvalidOperationException("synthetic")))) { }
                });
                await foreach (var _ in MutationGuard.Statement(source, () => Results(3)))
                    break;
            }

            Assert.Equal(2, register.Entries().Count);
            Assert.All(register.Entries(), entry => Assert.Equal(EffectOutcome.Uncertain, entry.Outcome));
        }

        /// <summary>A database source for the statement cases; its own members are never called.</summary>
        private sealed class SqliteLikeSource : ExternalSink, IDatabaseSource
        {
            public Task<string> GetVersionAsync() => Task.FromResult("0");
            public HashSet<string> GetSupportedFunctions() => [];
            public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
                AsyncEnumerable.Empty<DataTable>();
            public string ConnectionString => "";
            public string Dialect => "sqlite";
            public bool SupportsSqlPushdown => false;
            public Task<IEnumerable<string>> GetViewsAsync() => Task.FromResult(Enumerable.Empty<string>());
            public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => Task.FromResult(Enumerable.Empty<string>());
        }

        // ── Through the engine ─────────────────────────────────────────────

        private static async Task<EffectRegister> RunAsync(string script)
        {
            var directory = Path.Combine(Path.GetTempPath(), "etl-guard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var provider = DependencyInjectionSetup.BuildServiceProvider();
                await using var lifetime = provider as IAsyncDisposable;
                var evaluator = provider.GetRequiredService<Evaluator>();
                var sql = script.Replace("{db}", Path.Combine(directory, "t.db").Replace('\\', '/'), StringComparison.Ordinal);
                var register = new EffectRegister();
                using (MutationGuard.Attach(register))
                    await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
                return register;
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                Directory.Delete(directory, recursive: true);
            }
        }

        private const string Setup = """
            CREATE CONNECTION db AS SQLITE(DATABASE = '{db}');
            EXECUTE db BEGIN CREATE TABLE t (id INTEGER NOT NULL, name TEXT) END
            """;

        [Fact]
        public async Task EngineWritesToAConnectionAreRecordedAndTempTablesAreNot()
        {
            var register = await RunAsync(Setup + """

                SELECT 1 AS id, 'a' AS name INTO #local;
                INSERT INTO db.t SELECT id, name FROM #local;
                TRUNCATE TABLE db.t;
                """);

            var entries = register.Entries();
            Assert.NotEmpty(entries);
            Assert.All(entries, entry =>
            {
                Assert.Equal(EffectKind.DatabaseStatement, entry.Kind);
                Assert.Equal(EffectOutcome.Completed, entry.Outcome);
                Assert.DoesNotContain("t.db", entry.Target, StringComparison.OrdinalIgnoreCase);
            });
            // The native block, the insert and the truncate; the temp table adds nothing.
            Assert.True(entries.Count >= 3, $"{entries.Count} entries");
        }

        [Fact]
        public async Task ACaughtFailureLeavesTheWriteUncertainThoughTheScriptSucceeds()
        {
            var register = await RunAsync(Setup + """

                SELECT CAST(NULL AS INT) AS id, 'a' AS name INTO #bad;
                BEGIN TRY
                    INSERT INTO db.t SELECT id, name FROM #bad;
                END TRY
                BEGIN CATCH
                    PRINT 'handled';
                END CATCH
                """);

            Assert.Contains(register.Entries(), entry => entry.Outcome == EffectOutcome.Uncertain);
            Assert.Equal(EffectAmbiguity.Uncertain, EffectRegisterSummary.Assess(register.Seal()) & EffectAmbiguity.Uncertain);
        }
    }
}
