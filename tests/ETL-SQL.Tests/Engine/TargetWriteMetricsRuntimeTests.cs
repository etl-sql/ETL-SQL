using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// Runtime verification for issue #166 (<c>ROWS_WRITTEN</c> and <c>ROWS_QUARANTINED</c> in
/// <c>ASSERT JOB</c>) covering DESIGN-166a V-01..V-38, PO D-1..D-9, AC-1..AC-7, and negative controls.
/// </summary>
public sealed class TargetWriteMetricsRuntimeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-gh166-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // ── V-01 / AC-1: WF-002-B shape ──────────────────────────────────────────

    [Fact]
    public async Task V01_Wf002bShape_RowsWrittenMatchesTarget_RowCountPreserved()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #src (Id INT, Region VARCHAR(10));
            INSERT INTO #src (Id, Region) VALUES
                (1, 'EU'), (2, 'EU'), (3, 'EU'), (4, 'EU'),
                (5, 'EU'), (6, 'EU'), (7, 'EU'), (8, 'EU'),
                (9, 'US'), (10, 'US');
            SELECT * FROM #src;
            SELECT * FROM #src;
            SELECT Id, Region INTO #wf002b_out FROM #src WHERE Region = 'EU';
            SELECT * FROM #wf002b_out;
            ASSERT JOB wf002b_probe (
                ROW_COUNT > 8,
                ROWS_WRITTEN(#wf002b_out) = 8
            ) ON FAILURE THROW;");

        Assert.True(eval.Telemetry.RowsProcessed > 8);
    }

    // ── V-02: Primary and OUTPUT INTO counted separately ─────────────────────

    [Fact]
    public async Task V02_InsertWithOutputInto_CountsTargetsSeparately()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #dest (Id INT, Name VARCHAR(20));
            CREATE TABLE #audit (Id INT);
            INSERT INTO #dest (Id, Name)
            OUTPUT INSERTED.Id INTO #audit
            VALUES (1, 'a'), (2, 'b'), (3, 'c');
            ASSERT JOB output_split (
                ROWS_WRITTEN(#dest) = 3,
                ROWS_WRITTEN(#audit) = 3
            ) ON FAILURE THROW;");
    }

    // ── V-03 / V-04: Drop & recreate accumulates writes ──────────────────────

    [Fact]
    public async Task V04_DropAndRecreate_AccumulatesWritesInRun()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #src (Id INT);
            INSERT INTO #src (Id) VALUES (1), (2);
            SELECT Id INTO #t FROM #src;
            DROP TABLE #t;
            INSERT INTO #src (Id) VALUES (3);
            SELECT Id INTO #t FROM #src;
            ASSERT JOB accum (ROWS_WRITTEN(#t) = 5) ON FAILURE THROW;");
    }

    // ── V-05 / V-06 / V-07 / V-10 / V-38: Transactions ───────────────────────

    [Fact]
    public async Task V05_AssertInsideOpenTransaction_FailsClosedPending()
    {
        var eval = NewEvaluator();
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => Run(eval, @"
            CREATE TABLE #t (Id INT);
            BEGIN TRANSACTION;
                INSERT INTO #t (Id) VALUES (1), (2);
                ASSERT JOB pending_check (ROWS_WRITTEN(#t) = 2) ON FAILURE THROW;
            COMMIT;"));

        Assert.Contains("unevaluated:pending", ex.Message);
        Assert.Contains("open transaction", ex.Message);
        Assert.Equal(0, eval.TranCount);
    }

    [Fact]
    public async Task V06_AssertAfterCommit_PassesWithCommittedCount()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #t (Id INT);
            BEGIN TRANSACTION;
                INSERT INTO #t (Id) VALUES (1), (2), (3);
            COMMIT;
            ASSERT JOB after_commit (ROWS_WRITTEN(#t) = 3) ON FAILURE THROW;");
    }

    [Fact]
    public async Task V07_V10_Rollback_ReportsObservedZeroWithRolledBackCount()
    {
        var eval = NewEvaluator();
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => Run(eval, @"
            CREATE TABLE #t (Id INT);
            BEGIN TRANSACTION;
                BEGIN TRANSACTION;
                    INSERT INTO #t (Id) VALUES (1), (2), (3);
                COMMIT;
            ROLLBACK;
            ASSERT JOB after_rollback_zero (ROWS_WRITTEN(#t) = 0) ON FAILURE THROW;
            ASSERT JOB after_rollback (ROWS_WRITTEN(#t) > 0) ON FAILURE THROW;"));

        Assert.Contains("actual 0", ex.Message);
        Assert.Contains("3 rolled back", ex.Message);
    }

    // ── V-08: Non-transactional file write inside ROLLBACK remains committed ─

    [Fact]
    public async Task V08_NonTransactionalFileWriteInsideRollback_RemainsCommitted()
    {
        var eval = NewEvaluator();
        var csvPath = Path.Combine(_root, "v08_out.csv").Replace('\\', '/');
        await Run(eval, $@"
            CREATE CONNECTION out_file AS FLATFILE(PATH = '{csvPath}', HEADER = TRUE);
            CREATE TABLE #src (Id INT);
            INSERT INTO #src (Id) VALUES (1), (2);
            CREATE TABLE #tx_temp (Id INT);
            BEGIN TRANSACTION;
                SELECT Id INTO out_file FROM #src;
                INSERT INTO #tx_temp (Id) VALUES (1), (2);
            ROLLBACK;
            ASSERT JOB v08_check (
                ROWS_WRITTEN(out_file) = 2,
                ROWS_WRITTEN(#tx_temp) = 0
            ) ON FAILURE THROW;");
    }

    // ── V-09: Partial multi-source root commit failure ───────────────────────

    [Fact]
    public async Task V09_MultiSourceCommitFailure_FirstCommitted_SecondUnknown()
    {
        var tm = new TransactionManager();
        var outcomes = new TargetWriteOutcomes();
        tm.AttachWriteOutcomes(outcomes);

        var s1 = new FakeTransactionalSource("ds1", failCommit: false);
        var s2 = new FakeTransactionalSource("ds2", failCommit: true);
        var vars = new Dictionary<string, object?>();
        var conns = new Dictionary<string, IDataSource> { ["c1"] = s1, ["c2"] = s2 };

        await tm.BeginTransaction(vars, conns);
        await tm.EnlistDataSource(s1);
        await tm.EnlistDataSource(s2);

        var id1 = new TargetIdentity(TargetKind.Database, "script:c1:fake", "orders", "c1.orders");
        var id2 = new TargetIdentity(TargetKind.Database, "script:c2:fake", "orders", "c2.orders");

        using (var w1 = outcomes.BeginWrite(id1, WriteMetricKind.Written, s1.ActiveTransaction))
            w1.Complete(10, isEnlistedInOpenTransaction: true);
        using (var w2 = outcomes.BeginWrite(id2, WriteMetricKind.Written, s2.ActiveTransaction))
            w2.Complete(20, isEnlistedInOpenTransaction: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => tm.CommitTransaction());

        var eval1 = outcomes.Evaluate(id1, WriteMetricKind.Written, isWhatIf: false, isUnqualifiedPredicate: false);
        var eval2 = outcomes.Evaluate(id2, WriteMetricKind.Written, isWhatIf: false, isUnqualifiedPredicate: false);
        Assert.Equal(TargetEvaluationStatus.Settled, eval1.Status);
        Assert.Equal(10, eval1.Value);
        Assert.Equal(TargetEvaluationStatus.UnevaluatedUnknown, eval2.Status);
    }

    // ── V-11 / V-13: Unknown never cleared by later success ──────────────────

    [Fact]
    public async Task V11_V13_FailedWriteThenSuccessfulResend_RemainsUnknown()
    {
        var eval = NewEvaluator();
        var target = TargetIdentityResolver.Resolve(new TableReference("t", connectionName: "db"), eval, out _);
        using (var first = eval.TargetWriteOutcomes.BeginWrite(target, WriteMetricKind.Written))
            first.Fail(5, "connection lost");
        using (var retry = eval.TargetWriteOutcomes.BeginWrite(target, WriteMetricKind.Written))
            retry.Complete(5, isEnlistedInOpenTransaction: false);

        var script = new Parser(
            new Lexer("ASSERT JOB resend_check (ROWS_WRITTEN(db.t) = 5) ON FAILURE THROW;").Tokenize(),
            "ASSERT JOB resend_check (ROWS_WRITTEN(db.t) = 5) ON FAILURE THROW;").Parse();
        var ex = await Assert.ThrowsAsync<ExecutionException>(() =>
            eval.EvaluateStatement(script.Statements[0], CancellationToken.None));
        Assert.Contains("unevaluated:unknown", ex.Message);
    }

    // ── V-14: BULK INSERT MAXERRORS bisection leaves target unknown ──────────

    [Fact]
    public async Task V14_BulkInsertBisection_LeavesTargetUnknown()
    {
        var eval = NewEvaluator();
        var csvPath = Path.Combine(_root, "bisect.csv");
        await File.WriteAllTextAsync(csvPath, "Id\n1\n2\n");
        var source = new FakeFailingFirstBatchSource();
        eval.Connections["bisect_tgt"] = source;

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => Run(eval, $@"
            BULK INSERT bisect_tgt FROM '{csvPath.Replace('\\', '/')}' WITH (HEADER = TRUE, MAXERRORS = 2);
            ASSERT JOB bisect_check (ROWS_WRITTEN(bisect_tgt) > 0) ON FAILURE THROW;"));
        Assert.Contains("unevaluated:unknown", ex.Message);
    }

    // ── V-15 / V-16: Nested RUN SCRIPT and PARALLEL forks share tally ────────

    [Fact]
    public async Task V15_RunScriptChildWrites_VisibleToParentAssertJob()
    {
        var eval = NewEvaluator();
        var childPath = Path.Combine(_root, "v15_child.etlsql");
        await File.WriteAllTextAsync(childPath, @"
            CREATE TABLE #child_out (Id INT);
            INSERT INTO #child_out (Id) VALUES (10), (20);");

        await Run(eval, $@"
            RUN SCRIPT '{childPath.Replace('\\', '/')}';
            ASSERT JOB v15_parent (ROWS_WRITTEN(#child_out) = 2) ON FAILURE THROW;");
    }

    [Fact]
    public async Task V16_ParallelForks_ShareWriteOutcomeTally()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #p1 (Id INT);
            CREATE TABLE #p2 (Id INT);
            PARALLEL
            BEGIN
                INSERT INTO #p1 (Id) VALUES (1), (2);
                INSERT INTO #p2 (Id) VALUES (3), (4), (5);
            END;
            ASSERT JOB parallel_check (
                ROWS_WRITTEN(#p1) = 2,
                ROWS_WRITTEN(#p2) = 3
            ) ON FAILURE THROW;");
    }

    [Fact]
    public async Task ParallelForks_InsideRolledBackTransaction_CountAsRolledBackNotCommitted()
    {
        var eval = NewEvaluator();
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => Run(eval, @"
            CREATE TABLE #t (id INT);
            BEGIN TRANSACTION;
            PARALLEL BEGIN
                INSERT INTO #t (id) VALUES (1);
                INSERT INTO #t (id) VALUES (2);
            END;
            ROLLBACK;
            ASSERT JOB parallel_rollback_zero (ROWS_WRITTEN(#t) = 0) ON FAILURE THROW;
            ASSERT JOB parallel_rollback_fail (ROWS_WRITTEN(#t) > 0) ON FAILURE THROW;"));

        Assert.Contains("actual 0", ex.Message);
        Assert.Contains("2 rolled back", ex.Message);
        var rows = await eval.Connections["#t"].ReadBatches().ToListAsync();
        Assert.Equal(0, rows.Sum(b => b.Rows.Count));

        var commitEval = NewEvaluator();
        await Run(commitEval, @"
            CREATE TABLE #t (id INT);
            BEGIN TRANSACTION;
            PARALLEL BEGIN
                INSERT INTO #t (id) VALUES (1);
                INSERT INTO #t (id) VALUES (2);
            END;
            COMMIT;
            ASSERT JOB parallel_commit (ROWS_WRITTEN(#t) = 2) ON FAILURE THROW;");
    }

    [Fact]
    public async Task ForkEvaluate_DoesNotSealParentOpenWriteScope()
    {
        var eval = NewEvaluator();
        var target = new TargetIdentity(TargetKind.Temp, null, "#open", "#open");
        using var openScope = eval.TargetWriteOutcomes.BeginWrite(target, WriteMetricKind.Written);

        var fork = eval.Fork();
        await Run((Evaluator)fork, "SELECT 1 AS x;");
        await fork.DisposeForkAsync();

        Assert.False(eval.TargetWriteOutcomes.IsSealed);
        openScope.Complete(7);

        var evaluated = eval.TargetWriteOutcomes.Evaluate(target, WriteMetricKind.Written, false, false);
        Assert.Equal(TargetEvaluationStatus.Settled, evaluated.Status);
        Assert.Equal(7, evaluated.Value);
    }

    [Fact]
    public async Task SelectIntoNewTempTable_InsideTransactionRollback_LeavesEmptyTableAndObservedZero()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #src (id INT);
            INSERT INTO #src (id) VALUES (1), (2);
            BEGIN TRANSACTION;
            SELECT id INTO #new_tmp FROM #src;
            ROLLBACK;
            ASSERT JOB select_into_rb (ROWS_WRITTEN(#new_tmp) = 0) ON FAILURE THROW;
            SELECT id FROM #new_tmp;");

        Assert.NotNull(eval.LastResult);
        Assert.Empty(eval.LastResult!.Rows);
        var id = new TargetIdentity(TargetKind.Temp, null, "#new_tmp", "#new_tmp");
        var e = eval.TargetWriteOutcomes.Evaluate(id, WriteMetricKind.Written, false, false);
        Assert.Equal(TargetEvaluationStatus.ObservedZero, e.Status);
        Assert.Equal(2, e.RolledBackRows);
    }

    [Fact]
    public async Task DestinationReplacementRoutes_RecordRowsWritten()
    {
        var dbPath = Path.Combine(_root, "dr_routes.db");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE src (id INTEGER); INSERT INTO src VALUES (1), (2), (3);";
            cmd.ExecuteNonQuery();
        }

        var eval = NewEvaluator();
        await Run(eval, $@"
            CREATE CONNECTION db AS SQLITE(DATABASE='{dbPath.Replace('\\', '/')}');
            EXECUTE db INTO #t BEGIN SELECT id FROM src END;
            INSERT INTO #t (id) VALUES (4);
            ASSERT JOB exec_route (ROWS_WRITTEN(#t) = 4) ON FAILURE THROW;

            CREATE TABLE #a (k INT, v INT);
            CREATE TABLE #b (k INT, v INT);
            INSERT INTO #a (k, v) VALUES (1, 10), (2, 20);
            INSERT INTO #b (k, v) VALUES (1, 10), (2, 99);
            COMPARE DATASETS #a WITH #b KEY (k) INTO #diff;
            ASSERT JOB compare_route (ROWS_WRITTEN(#diff) = 1) ON FAILURE THROW;

            EXPLAIN SELECT id FROM #t INTO #plan;
            ASSERT JOB explain_route (ROWS_WRITTEN(#plan) >= 1) ON FAILURE THROW;");

        var stored = new DataTable();
        stored.SetColumns(["c"]);
        var r = stored.NewRow();
        r["c"] = 1;
        await stored.AddRowAsync(r);
        await DestinationReplacement.StoreResultAsync(eval, "#store_tbl", stored);
        var storeEval = eval.TargetWriteOutcomes.Evaluate(
            new TargetIdentity(TargetKind.Temp, null, "#store_tbl", "#store_tbl"),
            WriteMetricKind.Written, false, false);
        Assert.Equal(TargetEvaluationStatus.Settled, storeEval.Status);
        Assert.Equal(1, storeEval.Value);
    }

    [Fact]
    public void ManySequentialTransactions_FoldsSettledEntriesWithoutOpenSlotGrowth()
    {
        var outcomes = new TargetWriteOutcomes();
        var target = new TargetIdentity(TargetKind.Temp, null, "#perf", "#perf");
        const int txCount = 20_000;

        for (int i = 0; i < txCount; i++)
        {
            var tx = new object();
            using (var scope = outcomes.BeginWrite(target, WriteMetricKind.Written, tx))
                scope.Complete(1, isEnlistedInOpenTransaction: true);
            outcomes.ReportTransactionCommitted(tx);
        }

        Assert.Equal(0, outcomes.OpenSlotCount);
        var e = outcomes.Evaluate(target, WriteMetricKind.Written, false, false);
        Assert.Equal(TargetEvaluationStatus.Settled, e.Status);
        Assert.Equal(txCount, e.Value);
    }

    [Fact]
    public async Task MultiScriptSession_ResetsWriteOutcomesPerAttempt()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #t (Id INT);
            INSERT INTO #t (Id) VALUES (1), (2);
            ASSERT JOB script1 (ROWS_WRITTEN(#t) = 2) ON FAILURE THROW;");
        Assert.True(eval.TargetWriteOutcomes.IsSealed);

        await Run(eval, @"
            INSERT INTO #t (Id) VALUES (3);
            ASSERT JOB script2 (ROWS_WRITTEN(#t) = 1) ON FAILURE THROW;");
        Assert.True(eval.TargetWriteOutcomes.IsSealed);
    }

    // ── V-18 (D-5): WHAT IF dry run ──────────────────────────────────────────

    [Fact]
    public async Task V18_WhatIf_EvaluatesSupportedDryRun_AndRejectsUnsupported()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #t (Id INT);
            SET WHAT_IF ON;
            INSERT INTO #t (Id) VALUES (1), (2), (3);
            ASSERT JOB dry_ok (ROWS_WRITTEN(#t) = 3) ON FAILURE THROW;");

        Assert.Contains(eval.Messages, m => m.Message.Contains("DRY RUN PASS", StringComparison.OrdinalIgnoreCase));

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => Run(eval, @"
            CREATE TABLE #src (Id INT);
            INSERT INTO #src (Id) VALUES (1);
            SELECT Id INTO #sel_dry FROM #src;
            ASSERT JOB dry_unsup (ROWS_WRITTEN(#sel_dry) = 1) ON FAILURE THROW;"));
        Assert.Contains("DRY RUN", ex.Message);
        Assert.Contains("dry_run_unsupported", ex.Message);
    }

    // ── V-19 / V-20 / V-34 / V-35 (D-6): Quarantine attribution ──────────────

    [Fact]
    public async Task V19_QuarantineAttributedToIntendedDestination()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #src (Id INT, Age INT);
            INSERT INTO #src (Id, Age) VALUES
                (1, 20), (2, -5), (3, 30), (4, -1), (5, 40),
                (6, 50), (7, -9), (8, 60), (9, 70), (10, 80);
            SELECT Id, Age EXPECT (>= 0) ON FAILURE QUARANTINE
            INTO #dest
            FROM #src
            ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);
            ASSERT JOB q_check (
                ROWS_WRITTEN(#dest) = 7,
                ROWS_QUARANTINED(#dest) = 3
            ) ON FAILURE THROW;");
    }

    [Fact]
    public async Task V20_QuarantineZeroFailures_IsObservedZero()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #src (Id INT, Age INT);
            INSERT INTO #src (Id, Age) VALUES (1, 20), (2, 30);
            SELECT Id, Age EXPECT (>= 0) ON FAILURE QUARANTINE
            INTO #dest
            FROM #src
            ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);
            ASSERT JOB q_zero (
                ROWS_WRITTEN(#dest) = 2,
                ROWS_QUARANTINED(#dest) = 0
            ) ON FAILURE THROW;");
    }

    [Fact]
    public async Task V34_QuarantineDrainFailure_UnknownWhilePercentStillCountsRejections()
    {
        var eval = NewEvaluator();
        eval.Connections["#q"] = new FakeFailingWriteSource();

        await Assert.ThrowsAnyAsync<Exception>(() => Run(eval, @"
            CREATE TABLE #src (Id INT, Age INT);
            INSERT INTO #src (Id, Age) VALUES (1, -1), (2, 20);
            SELECT Id, Age EXPECT (>= 0) ON FAILURE QUARANTINE
            INTO #dest
            FROM #src
            ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);"));

        var script = new Parser(
            new Lexer("ASSERT JOB q_fail (ROWS_QUARANTINED(#dest) = 1) ON FAILURE THROW;").Tokenize(),
            "ASSERT JOB q_fail (ROWS_QUARANTINED(#dest) = 1) ON FAILURE THROW;").Parse();
        var ex = await Assert.ThrowsAsync<ExecutionException>(() =>
            eval.EvaluateStatement(script.Statements[0], CancellationToken.None));
        Assert.Contains("unevaluated:unknown", ex.Message);
    }

    [Fact]
    public async Task V35_TwoLoadsSharingOneQuarantineTable_KeepIntendedDestinationSeparate()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #src_a (Id INT, V INT);
            CREATE TABLE #src_b (Id INT, V INT);
            INSERT INTO #src_a (Id, V) VALUES (1, -1), (2, -2), (3, 10);
            INSERT INTO #src_b (Id, V) VALUES (1, -1), (2, 10), (3, 20), (4, 30), (5, -2), (6, -3), (7, -4), (8, -5);
            SELECT Id, V EXPECT (>= 0) ON FAILURE QUARANTINE INTO #fact_a FROM #src_a ON FAILURE QUARANTINE TO #shared_q WITH (HANDLING = SCRIPT);
            SELECT Id, V EXPECT (>= 0) ON FAILURE QUARANTINE INTO #fact_b FROM #src_b ON FAILURE QUARANTINE TO #shared_q WITH (HANDLING = SCRIPT);
            ASSERT JOB shared_q_check (
                ROWS_QUARANTINED(#fact_a) = 2,
                ROWS_QUARANTINED(#fact_b) = 5
            ) ON FAILURE THROW;");
    }

    // ── V-22 / V-23 / V-29 / V-30 / V-31 / V-32 / V-37: Identity ─────────────

    [Fact]
    public async Task V29_TypoOrUnobservedTarget_FailsClosedEvenForZero()
    {
        var eval = NewEvaluator();
        var ex = await Assert.ThrowsAsync<ExecutionException>(() =>
            Run(eval, "ASSERT JOB typo (ROWS_WRITTEN(dw.sales.fact_ordrs) = 0) ON FAILURE THROW;"));
        Assert.Contains("unevaluated:unobserved", ex.Message);
    }

    [Fact]
    public async Task V30_SelectIntoEmpty_IsObservedZero()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #src (Id INT);
            SELECT Id INTO #empty_out FROM #src;
            ASSERT JOB empty_ok (ROWS_WRITTEN(#empty_out) = 0) ON FAILURE THROW;");
    }

    [Fact]
    public async Task V31_HashPrefixIsPartOfIdentity()
    {
        var eval = NewEvaluator();
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => Run(eval, @"
            CREATE TABLE #stg (Id INT);
            INSERT INTO #stg (Id) VALUES (1), (2);
            ASSERT JOB mismatch (ROWS_WRITTEN(stg) = 2) ON FAILURE THROW;"));
        Assert.Contains("unevaluated:unobserved", ex.Message);
    }

    [Fact]
    public void V23_V32_SameTableNameAcrossConnections_AmbiguousUnqualifiedThrows()
    {
        var outcomes = new TargetWriteOutcomes();
        var pg = new TargetIdentity(TargetKind.Database, "script:pg:postgres", "dbo.orders", "pg.dbo.orders");
        var ms = new TargetIdentity(TargetKind.Database, "script:ms:mssql", "dbo.orders", "ms.dbo.orders");
        using (var s1 = outcomes.BeginWrite(pg, WriteMetricKind.Written)) s1.Complete(10);
        using (var s2 = outcomes.BeginWrite(ms, WriteMetricKind.Written)) s2.Complete(20);

        Assert.Equal(10, outcomes.Evaluate(pg, WriteMetricKind.Written, false, false).Value);
        Assert.Equal(20, outcomes.Evaluate(ms, WriteMetricKind.Written, false, false).Value);

        var bare = new TargetIdentity(TargetKind.Local, null, "orders", "orders");
        var ex = Assert.Throws<ExecutionException>(() =>
            outcomes.Evaluate(bare, WriteMetricKind.Written, false, isUnqualifiedPredicate: true, "j"));
        Assert.Contains("ambiguous", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void V37_PureIdentityResolver_DoesNotCreateUnknownTempSource()
    {
        var eval = NewEvaluator();
        var id = TargetIdentityResolver.Resolve(new TableReference("#ghost"), eval, out _);
        Assert.Equal(TargetKind.Temp, id.Kind);
        Assert.Equal("#ghost", id.ObjectName);
        Assert.False(eval.Connections.ContainsKey("#ghost"));
    }

    // ── V-24 / V-33 (D-4): MERGE inserts only, pushdown MERGE unknown ────────

    [Fact]
    public async Task V33_InEngineMerge_CountsInsertsOnly()
    {
        var eval = NewEvaluator();
        await Run(eval, @"
            CREATE TABLE #tgt (Id INT, Val INT);
            INSERT INTO #tgt (Id, Val) VALUES (1, 10), (2, 20);
            CREATE TABLE #src (Id INT, Val INT);
            INSERT INTO #src (Id, Val) VALUES (1, 11), (3, 30), (4, 40);
            MERGE INTO #tgt AS t
            USING #src AS s
            ON t.Id = s.Id
            WHEN MATCHED THEN UPDATE SET Val = s.Val
            WHEN NOT MATCHED THEN INSERT (Id, Val) VALUES (s.Id, s.Val);
            ASSERT JOB merge_check (ROWS_WRITTEN(#tgt) = 4) ON FAILURE THROW;");
        // Initial INSERT (2 rows) + MERGE inserts (2 rows) = 4; UPDATE of row 1 is NOT counted.
    }

    // ── V-25 (PO D-7): Streaming sinks deferred ──────────────────────────────

    [Fact]
    public void V25_StreamingSink_PreservesAcknowledgment_EvaluatesUnknown()
    {
        var outcomes = new TargetWriteOutcomes();
        var stream = new TargetIdentity(TargetKind.Stream, "script:hook:webhook", "hooks.example.com/ingest", "hook");
        using (var scope = outcomes.BeginWrite(stream, WriteMetricKind.Written, isStreamingSink: true))
            scope.Complete(50);

        var eval = outcomes.Evaluate(stream, WriteMetricKind.Written, isWhatIf: false, isUnqualifiedPredicate: false);
        Assert.Equal(TargetEvaluationStatus.UnevaluatedUnknown, eval.Status);
        Assert.Equal(50, eval.StreamingAcknowledgedRows);
        Assert.Contains("acknowledgment is not durable commitment", eval.DiagnosticDetail, StringComparison.OrdinalIgnoreCase);
    }

    // ── V-26 (D-8): Resumed run clears previous attempt tally ────────────────

    [Fact]
    public void V26_ResumeClear_ReportsCurrentAttemptOnly()
    {
        var outcomes = new TargetWriteOutcomes();
        var id = new TargetIdentity(TargetKind.Temp, null, "#t", "#t");
        using (var first = outcomes.BeginWrite(id, WriteMetricKind.Written)) first.Complete(600);
        outcomes.Clear();
        using (var second = outcomes.BeginWrite(id, WriteMetricKind.Written)) second.Complete(400);

        var eval = outcomes.Evaluate(id, WriteMetricKind.Written, false, false);
        Assert.Equal(TargetEvaluationStatus.Settled, eval.Status);
        Assert.Equal(400, eval.Value);
    }

    // ── V-27 / V-36 / AC-6: History persistence, replay exclusion, rolling safe

    [Fact]
    public async Task V27_V36_HistoryExcludesReplayAndFailedRuns_AndOlderProviderSkipsCleanly()
    {
        var dbPath = Path.Combine(_root, "hist.db");
        var store = new SQLiteJobHistoryStore(dbPath);
        await store.InitializeAsync();
        await store.SaveJobAsync(new JobDefinition("orders_job", "SELECT 1;", 1, "HOUR", null, null, null, true));

        var targetKey = "temp||#orders";
        foreach (var count in new[] { 100L, 102L, 98L })
        {
            var id = await store.LogJobStartAsync("orders_job");
            await store.LogJobEndAsync(id, "SUCCESS", null, rowsProcessed: count);
            await store.SaveJobTargetWriteMetricsAsync(id, [
                new TargetWriteRunMetric(targetKey, "#orders", "temp", count, 0, IsReplayRun: false)
            ]);
        }

        // Replay run (must be excluded per PO D-6b)
        var replayId = await store.LogJobStartAsync("orders_job");
        await store.LogJobEndAsync(replayId, "SUCCESS", null, rowsProcessed: 2);
        await store.SaveJobTargetWriteMetricsAsync(replayId, [
            new TargetWriteRunMetric(targetKey, "#orders", "temp", 2, 0, IsReplayRun: true)
        ]);

        // Failed run (must be excluded)
        var failId = await store.LogJobStartAsync("orders_job");
        await store.LogJobEndAsync(failId, "FAILED", "boom", rowsProcessed: 5);
        await store.SaveJobTargetWriteMetricsAsync(failId, [
            new TargetWriteRunMetric(targetKey, "#orders", "temp", 5, 0, IsReplayRun: false)
        ]);

        var provider = new JobHistoryMetricsProvider(store);
        var loaded = await provider.GetRecentTargetWriteMetricsAsync(null, "orders_job", targetKey, 10);
        Assert.Equal(3, loaded.Count);
        Assert.All(loaded, m => Assert.False(m.IsReplayRun));

        // Older orchestrator (default interface method returns empty -> insufficient history skip)
        IJobMetricsProvider older = new LegacyMetricsProvider();
        var olderLoaded = await older.GetRecentTargetWriteMetricsAsync(null, "orders_job", targetKey, 10);
        Assert.Empty(olderLoaded);
    }

    [Fact]
    public async Task V27_EndToEndHistoricalRowsWritten_EvaluatesAndExcludesReplay()
    {
        var dbPath = Path.Combine(_root, "hist_e2e.db");
        var store = new SQLiteJobHistoryStore(dbPath);
        await store.InitializeAsync();
        await store.SaveJobAsync(new JobDefinition("orders_e2e", "SELECT 1;", 1, "HOUR", null, null, null, true));

        var targetKey = "temp||#orders";
        foreach (var count in new[] { 98L, 100L, 102L })
        {
            var id = await store.LogJobStartAsync("orders_e2e");
            await store.LogJobEndAsync(id, "SUCCESS", null, rowsProcessed: count);
            await store.SaveJobTargetWriteMetricsAsync(id, [
                new TargetWriteRunMetric(targetKey, "#orders", "temp", count, 0, IsReplayRun: false)
            ]);
        }

        // Replay run (2 rows) and failed run (5 rows) must not pull down the ~100 baseline.
        var replayId = await store.LogJobStartAsync("orders_e2e");
        await store.LogJobEndAsync(replayId, "SUCCESS", null, rowsProcessed: 2);
        await store.SaveJobTargetWriteMetricsAsync(replayId, [
            new TargetWriteRunMetric(targetKey, "#orders", "temp", 2, 0, IsReplayRun: true)
        ]);
        var failId = await store.LogJobStartAsync("orders_e2e");
        await store.LogJobEndAsync(failId, "FAILED", "boom", rowsProcessed: 5);
        await store.SaveJobTargetWriteMetricsAsync(failId, [
            new TargetWriteRunMetric(targetKey, "#orders", "temp", 5, 0, IsReplayRun: false)
        ]);

        var provider = new JobHistoryMetricsProvider(store);

        var okEval = NewEvaluator();
        okEval.JobMetrics = provider;
        await Run(okEval, @"
            CREATE TABLE #orders (Id INT);
            GENERATE 100 ROWS INTO #orders AS (Id = 'SEQUENCE');
            ASSERT JOB orders_e2e (ROWS_WRITTEN(#orders) WITHIN 0.2 OF HISTORICAL) ON FAILURE THROW;");

        var driftEval = NewEvaluator();
        driftEval.JobMetrics = provider;
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => Run(driftEval, @"
            CREATE TABLE #orders (Id INT);
            GENERATE 10 ROWS INTO #orders AS (Id = 'SEQUENCE');
            ASSERT JOB orders_e2e (ROWS_WRITTEN(#orders) WITHIN 0.2 OF HISTORICAL) ON FAILURE THROW;"));
        Assert.Contains("drift", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ── V-38: Lint warning inside BEGIN TRANSACTION ──────────────────────────

    [Fact]
    public async Task V38_LintRule_WarnsWhenWriteMetricInsideTransaction()
    {
        const string sql = @"
            BEGIN TRANSACTION;
                INSERT INTO #t (Id) VALUES (1);
                ASSERT JOB inside_tx (ROWS_WRITTEN(#t) = 1);
            COMMIT;";
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        var rule = new AssertJobWriteMetricInTransactionRule();
        var findings = (await rule.AnalyzeAsync(script, new NullLintContext())).ToList();

        var finding = Assert.Single(findings);
        Assert.Equal(LintSeverity.Warning, finding.Severity);
        Assert.Contains("open transaction", finding.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ── D-9: CLI quality summary and JSON output ─────────────────────────────

    [Fact]
    public async Task D9_QualityRunReporter_EmitsTargetWritesSummaryAndJson()
    {
        var outcomes = new TargetWriteOutcomes();
        var streamTarget = new TargetIdentity(
            TargetKind.Stream,
            "script:hook:webhook",
            TargetIdentity.SanitizeStreamObject("https://user:secret@hooks.example.com/ingest?token=abc"),
            TargetIdentity.SanitizeDisplayName("https://user:secret@hooks.example.com/ingest?token=abc"));
        using (var s = outcomes.BeginWrite(streamTarget, WriteMetricKind.Written, isStreamingSink: true))
            s.Complete(12);

        var tableTarget = new TargetIdentity(TargetKind.Temp, null, "#orders", "#orders");
        using (var t = outcomes.BeginWrite(tableTarget, WriteMetricKind.Written))
            t.Complete(100);

        var evidence = QualityRunReporter.Create(
            Path.Combine(_root, "job.etlsql"), 0, "SUCCESS", 100, null, null, outcomes);

        using var writer = new StringWriter();
        QualityRunReporter.WriteSummary(writer, evidence);
        var text = writer.ToString();
        Assert.Contains("Target Write Outcomes", text);
        Assert.Contains("#orders | committed=100", text);
        Assert.DoesNotContain("token=abc", text);
        Assert.DoesNotContain("secret@", text);

        var jsonPath = Path.Combine(_root, "quality.json");
        await QualityRunReporter.WriteAsync(jsonPath, evidence);
        var json = await File.ReadAllTextAsync(jsonPath);
        Assert.Contains("\"targetWrites\"", json);
        Assert.DoesNotContain("token=abc", json);
        Assert.DoesNotContain("secret@", json);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(2, doc.RootElement.GetProperty("targetWrites").GetArrayLength());
    }

    // ── AC-7: Negative controls ──────────────────────────────────────────────

    [Fact]
    public void AC7_NegativeControls_NeverReportPendingOrUnknownAsCommitted()
    {
        var id = new TargetIdentity(TargetKind.Temp, null, "#nc", "#nc");

        // Attempted never reports settled
        var attempted = new TargetWriteOutcomes();
        using (var _ = attempted.BeginWrite(id, WriteMetricKind.Written))
        {
            var e = attempted.Evaluate(id, WriteMetricKind.Written, false, false);
            Assert.Equal(TargetEvaluationStatus.UnevaluatedPending, e.Status);
            Assert.Empty(attempted.GetSettledHistoryMetrics());
        }

        // Open-transaction Written never reports settled
        var pending = new TargetWriteOutcomes();
        var tx = new object();
        using (var s = pending.BeginWrite(id, WriteMetricKind.Written, tx))
            s.Complete(5, isEnlistedInOpenTransaction: true);
        Assert.Equal(TargetEvaluationStatus.UnevaluatedPending, pending.Evaluate(id, WriteMetricKind.Written, false, false).Status);
        Assert.Empty(pending.GetSettledHistoryMetrics());

        // Unknown never reports settled
        var unknown = new TargetWriteOutcomes();
        unknown.RecordUnknown(id, WriteMetricKind.Written, 5, "fault");
        Assert.Equal(TargetEvaluationStatus.UnevaluatedUnknown, unknown.Evaluate(id, WriteMetricKind.Written, false, false).Status);
        Assert.Empty(unknown.GetSettledHistoryMetrics());
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private Evaluator NewEvaluator()
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        eval.SessionRoot = Path.Combine(_root, "session-" + Guid.NewGuid().ToString("N"));
        eval.SecurityService.ApprovedSafeZones.Add(_root);
        return eval;
    }

    private static Task Run(Evaluator evaluator, string sql) =>
        evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());

    private sealed class LegacyMetricsProvider : IJobMetricsProvider
    {
        public Task<IReadOnlyList<JobRunMetrics>> GetRecentRunMetricsAsync(
            string? tenantId, string jobName, int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<JobRunMetrics>>(Array.Empty<JobRunMetrics>());
    }

    private sealed class NullLintContext : ILintContext
    {
        public IMetadataProvider? Metadata => null;
        public string DocumentUri => "test://gh-166.etlsql";
    }

    private sealed class FakeTransactionalSource(string name, bool failCommit) : ITransactionalDataSource
    {
        public string ConnectorType => "FAKE";
        public string Path => name;
        public Dictionary<string, string>? Options => null;
        public object? ActiveTransaction { get; private set; }
        public WriteContract Writes => new(ReplaceMethod.EmptyThenFill, ChangeMethod.Rewrite);

        public Task BeginTransactionAsync()
        {
            ActiveTransaction = new object();
            return Task.CompletedTask;
        }

        public Task CommitAsync()
        {
            if (failCommit) throw new InvalidOperationException($"Commit failed for {name}");
            ActiveTransaction = null;
            return Task.CompletedTask;
        }

        public Task RollbackAsync()
        {
            ActiveTransaction = null;
            return Task.CompletedTask;
        }

        public Task<IEnumerable<string>> GetColumnsAsync() =>
            Task.FromResult<IEnumerable<string>>([]);
        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task TruncateAsync() => Task.CompletedTask;
        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            Task.CompletedTask;
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeFailingWriteSource : IDataSource
    {
        public string ConnectorType => "FAKE";
        public string Path => "fail";
        public Dictionary<string, string>? Options => null;
        public WriteContract Writes => new(ReplaceMethod.EmptyThenFill, ChangeMethod.Rewrite);
        public Task<IEnumerable<string>> GetColumnsAsync() =>
            Task.FromResult<IEnumerable<string>>([]);
        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task TruncateAsync() => Task.CompletedTask;
        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            throw new IOException("simulated quarantine drain failure");
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeFailingFirstBatchSource : IDataSource
    {
        private bool _failedOnce;
        public string ConnectorType => "FAKE";
        public string Path => "bisect";
        public Dictionary<string, string>? Options => null;
        public WriteContract Writes => new(ReplaceMethod.EmptyThenFill, ChangeMethod.Rewrite);
        public Task<IEnumerable<string>> GetColumnsAsync() =>
            Task.FromResult<IEnumerable<string>>(["Id"]);
        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task TruncateAsync() => Task.CompletedTask;
        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false)
        {
            if (!_failedOnce)
            {
                _failedOnce = true;
                throw new IOException("simulated batch failure triggering bisection");
            }
            return Task.CompletedTask;
        }
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
