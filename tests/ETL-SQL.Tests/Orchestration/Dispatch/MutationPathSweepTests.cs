using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// V-PATH-EFFECT: product code reaches the mutation interfaces only through
    /// <c>MutationGuard</c>. A direct call to a write, truncate, column write or procedure call fails
    /// here; so does a native statement sent outside <c>MutationGuard.Statement</c>, unless it is a
    /// read listed below with its reason. The sweep is lexical: it sees calls on a named instance.
    /// durable dispatch adds file operations: outside the connectors that implement it, a mutating
    /// <c>IRemoteFileSystem</c> call goes through <c>MutationGuard</c>, and each script file operation
    /// handler keeps its listed number of guarded local file sends.
    /// </summary>
    public sealed class MutationPathSweepTests
    {
        private static readonly Regex Call = new(
            @"(?<![\w.])([a-z_]\w*!?)\.(WriteBatches|WriteOwnedBatches|WriteColumnBatches|TruncateAsync|ExecuteRawSql|ExecuteProcedureAsync)\(",
            RegexOptions.Compiled);

        private static readonly Regex GuardedStatement = new(
            @"MutationGuard\.Statement\(\s*[a-z_]\w*\s*,\s*\(\)\s*=>\s*$", RegexOptions.Compiled);

        /// <summary>
        /// A mutating remote file call on any receiver. The connectors that implement
        /// <c>IRemoteFileSystem</c> are the send itself and are not swept for it.
        /// </summary>
        private static readonly Regex RemoteFileCall = new(
            @"(?<!MutationGuard)\.(UploadFileAsync|DownloadFileAsync|DeleteFileAsync|RenameFileAsync|CopyFileAsync|CreateDirectoryAsync|DeleteDirectoryAsync|RenameDirectoryAsync)\s*\(",
            RegexOptions.Compiled);

        private static readonly Regex LocalFileSend = new(@"MutationGuard\.LocalFile(?:Async)?\(", RegexOptions.Compiled);

        /// <summary>
        /// A local file change: the filesystem primitives, and the authorizer, archive, crypto and
        /// directory services that the handlers call to change files. Matched in code only, with string
        /// literals and comments blanked.
        /// </summary>
        private static readonly Regex LocalMutation = new(
            @"\b(?:File\.(?:Write\w*|Append\w*|Delete|Move|Copy|Create|Replace|OpenWrite|SetAttributes)"
            + @"|Directory\.(?:CreateDirectory|Delete|Move)"
            + @"|\w+\.(?:DeleteValidatedFile|DeleteValidatedDirectory|MoveValidatedFile|MoveValidatedDirectory|OpenValidatedWrite"
            + @"|CopyDirectory|DeleteDirectoryContents|EncryptDirectory|DecryptDirectory)"
            + @"|SafeArchiveService\.(?:Compress\w*|ExtractArchive)"
            + @"|CryptoUtils\.(?:Encrypt\w*|Decrypt\w*|Sign\w*))\s*\(|\bnew\s+FileStream\s*\(",
            RegexOptions.Compiled);

        /// <summary>The rules for one script file operation handler.</summary>
        /// <param name="GuardedSends">The exact number of <c>MutationGuard.LocalFile*</c> calls.</param>
        /// <param name="Unguarded">Local file changes allowed outside a guard, by call text, with their exact count and reason.</param>
        /// <param name="Guard">For a connector whose sends funnel through one guarded method: what counts as a guard there.</param>
        private sealed record FileHandlerRules(int GuardedSends, IReadOnlyDictionary<string, (int Count, string Reason)> Unguarded,
            string? Guard = null);

        private static readonly Dictionary<string, (int Count, string Reason)> NoneUnguarded = new(StringComparer.Ordinal);

        /// <summary>
        /// Script file operation handlers (route FILE-OPS). Every local file change in them must sit inside
        /// the arguments of a <c>MutationGuard.LocalFile*</c> call, unless it is listed as unguarded with a
        /// reason; each unguarded site is reported by line. The guarded-send count is pinned as well.
        /// </summary>
        private static readonly Dictionary<string, FileHandlerRules> FileHandlers = new(StringComparer.Ordinal)
        {
            ["ETL-SQL.Engine/Handlers/FileOperationStatementHandler.cs"] = new(19, new Dictionary<string, (int, string)>(StringComparer.Ordinal)
            {
                ["Directory.CreateDirectory("] = (1, "creates the engine temp root that stages a cross-connection remote copy; not an effect"),
                ["File.Delete("] = (1, "removes the engine temp file of a cross-connection remote copy; not an effect"),
            }),
            ["ETL-SQL.Engine/Handlers/DirectoryOperationStatementHandler.cs"] = new(10, NoneUnguarded),
            ["ETL-SQL.Engine/Handlers/SyncDirectoryStatementHandler.cs"] = new(9, NoneUnguarded),
            ["ETL-SQL.Engine/Handlers/FileTransferStatementHandler.cs"] = new(4, NoneUnguarded),
            // durable dispatch: dataset staged writes (route DATASET).
            ["ETL-SQL.Engine/Handlers/DatasetFileTransaction.cs"] = new(3, new Dictionary<string, (int, string)>(StringComparer.Ordinal)
            {
                ["File.Move("] = (1, "RestoreBackup, called only inside the guarded commit"),
                ["File.Delete("] = (1, "SafeDelete: staging and backup cleanup, or inside the guarded restore"),
            }),
            ["ETL-SQL.Engine/Handlers/DatasetTransport.cs"] = new(0, new Dictionary<string, (int, string)>(StringComparer.Ordinal)
            {
                ["Directory.Delete("] = (1, "removes the engine temp directory of the plaintext re-encryption copy; not an effect"),
            }),
            // durable dispatch: report objects, subscriptions and lineage export files (route REPORT-OBJECT).
            ["ETL-SQL.Engine/Handlers/AlterPortalSubscriptionHandler.cs"] = new(1, NoneUnguarded),
            ["ETL-SQL.Engine/Handlers/AlterReportObjectStatementHandler.cs"] = new(1, NoneUnguarded),
            ["ETL-SQL.Engine/Handlers/CreatePortalSubscriptionHandler.cs"] = new(2, NoneUnguarded),
            ["ETL-SQL.Engine/Handlers/CreateTemplateStatementHandler.cs"] = new(2, NoneUnguarded),
            ["ETL-SQL.Engine/Handlers/CreateThemeStatementHandler.cs"] = new(2, NoneUnguarded),
            ["ETL-SQL.Engine/Handlers/DropReportObjectStatementHandler.cs"] = new(2, NoneUnguarded),
            ["ETL-SQL.Engine/Handlers/LineageStatementHandler.cs"] = new(3, NoneUnguarded),
        };

        /// <summary>
        /// durable dispatch: the send primitives of the effect route inventory (http, messaging, document,
        /// object-store), as made inside a connector. The guard call itself is not a send.
        /// </summary>
        private static readonly Regex ConnectorSend = new(
            @"(?<!MutationGuard)\.(?:SendAsync|PostAsync|PutAsync|PatchAsync|DeleteAsync|PostAsJsonAsync|PutAsJsonAsync"
            + @"|ProduceAsync|Produce|SendMessageAsync|PublishAsync|BasicPublish"
            + @"|AggregateAsync|DropCollectionAsync|InsertManyAsync|InsertOneAsync|BulkWriteAsync|ReplaceOneAsync|UpdateOneAsync|UpdateManyAsync|DeleteOneAsync|DeleteManyAsync"
            + @"|UploadAsync|StartCopyFromUriAsync|DeleteIfExistsAsync|PutObjectAsync|CopyObjectAsync|DeleteObjectAsync|UploadObjectAsync"
            + @"|CreateQueryJobAsync|InsertRowsAsync)\s*\(",
            RegexOptions.Compiled);

        private static readonly Regex ConnectorGuard = new(@"MutationGuard\.Send(?:Async)?\s*\(", RegexOptions.Compiled);

        /// <summary>
        /// durable dispatch: connectors that record their own sends (<c>IRecordsOwnSends</c>). Every send primitive
        /// in them sits inside the arguments of a <c>MutationGuard.Send*</c> call, or is listed with its
        /// count and reason; the number of guards is pinned.
        /// </summary>
        private static readonly Dictionary<string, FileHandlerRules> ConnectorSends = new(StringComparer.Ordinal)
        {
            ["ETL-SQL.Connectors.Messaging/Webhook/WebhookDataSource.cs"] = new(1, NoneUnguarded),
            ["ETL-SQL.Connectors/Rest/RestDataSource.cs"] = new(1, NoneUnguarded),
            ["ETL-SQL.Connectors.Messaging/Email/SmtpDataSource.cs"] = new(1, NoneUnguarded),
            ["ETL-SQL.Connectors.Messaging/Kafka/KafkaDataSource.cs"] = new(1, NoneUnguarded),
            ["ETL-SQL.Connectors.Databases/Mongodb/MongodbDataSource.cs"] = new(4, NoneUnguarded),
            ["ETL-SQL.Connectors.Databases/BigQuery/BigQueryDataSource.cs"] = new(2, NoneUnguarded),
            ["ETL-SQL.Connectors/Portal/PortalDataSource.cs"] = new(3, new Dictionary<string, (int, string)>(StringComparer.Ordinal)
            {
                [".PostAsJsonAsync("] = (1, "the login request: a credential exchange, not an effect"),
            }),
            // Every request funnels through SendHttpAsync, which guards it: 38 calls, the definition, and its one guard.
            ["ETL-SQL.Connectors/Orchestrator/OrchestratorDataSource.cs"] = new(40, NoneUnguarded,
                @"(?:MutationGuard\.Send(?:Async)?|SendHttpAsync)\s*\("),
            ["ETL-SQL.Connectors/Orchestrator/OrchestratorAssertionExchange.cs"] = new(0, new Dictionary<string, (int, string)>(StringComparer.Ordinal)
            {
                [".SendAsync("] = (1, "the Portal token to Orchestrator assertion exchange: a credential exchange, not an effect"),
                [".PostAsJsonAsync("] = (1, "the Portal login of the assertion exchange: a credential exchange, not an effect"),
            }),
        };

        /// <summary>
        /// the retry and bisect sites of the design contract S-20 and the inventory,
        /// each gated on the register. The count of gates per file is pinned, so a removed gate fails.
        /// Assessed and left ungated: ConnectorRetryPolicy (connection open, before any send; BigQuery's
        /// job-ID contract) and WorkerSettingCatalog (settings only).
        /// </summary>
        private static readonly Regex RetryGate = new(@"MutationGuard\.(?:MayRetry|MayBisect)\b", RegexOptions.Compiled);

        private static readonly Dictionary<string, int> RetryGates = new(StringComparer.Ordinal)
        {
            ["ETL-SQL.Engine/Handlers/NativeBlockOptionResolver.cs"] = 1,
            ["ETL-SQL.Engine/Handlers/BulkInsertStatementHandler.cs"] = 1,
            ["ETL-SQL.Connectors.Messaging/Webhook/WebhookDataSource.cs"] = 1,
            // Two read loops (status and exception), and the write loop's MayResend.
            ["ETL-SQL.Connectors/Rest/RestDataSource.cs"] = 5,
        };

        [Fact]
        public void EveryRetrySiteIsGatedOnTheRegister()
        {
            var root = Path.Combine(FindRepoRoot(), "src");
            var findings = RetryGates
                .Select(gate => (gate.Key, Expected: gate.Value, Found: RetryGate.Matches(File.ReadAllText(Path.Combine(root, gate.Key))).Count))
                .Where(gate => gate.Found != gate.Expected)
                .Select(gate => $"{gate.Key}: {gate.Found} retry gate(s) found, {gate.Expected} listed")
                .ToList();
            Assert.True(findings.Count == 0, string.Join(Environment.NewLine, findings));
        }

        /// <summary>the evaluator reports each atomic statement's position once.</summary>
        [Fact]
        public void TheEvaluatorReportsEachStatementsPosition()
        {
            var evaluator = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "ETL-SQL.Engine", "Evaluator.cs"));
            Assert.Single(Regex.Matches(evaluator, @"MutationGuard\.AtStatement\(statement\)"));
        }

        /// <summary>
        /// in the engine, a commit or rollback of a transactional source goes
        /// through MutationGuard, and a transaction begun is reported enlisted by the next statement.
        /// </summary>
        private static readonly Regex TransactionEnd = new(@"(?<!MutationGuard)\.(?:CommitAsync|RollbackAsync)\s*\(", RegexOptions.Compiled);

        private static readonly Regex UnreportedBegin = new(@"\.BeginTransactionAsync\s*\([^;]*\);(?!\s*MutationGuard\.Enlisted\s*\()", RegexOptions.Compiled);

        /// <summary>
        /// a process launch in the effect route inventory's roots. A launch is guarded when the
        /// statement before it begins a <c>LocalProcess</c> entry.
        /// </summary>
        private static readonly Regex ProcessLaunch = new(
            @"(?<guard>MutationGuard\.Begin\(\s*EffectKind\.LocalProcess[^;]*;\s*)?(?:\bProcess\.Start\s*\(|\b\w*(?:process|stat)\.Start\(\))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly string[] ProcessRoots = ["ETL-SQL.Engine/", "ETL-SQL.Core/", "ETL-SQL.Connectors", "ETL-SQL.Gateway/"];

        /// <summary>each process launch in the roots, guarded or listed with its reason (route TOOL-PROCESS, HOSTED).</summary>
        private static readonly Dictionary<string, (int Guarded, int Unguarded, string Reason)> ProcessLaunches = new(StringComparer.Ordinal)
        {
            ["ETL-SQL.Engine/Handlers/ExecuteToolStatementHandler.cs"] = (1, 1,
                "the tool launch is guarded; the other runs docker to remove the engine's own tool container, which is cleanup"),
            ["ETL-SQL.Engine/Handlers/ToolProcess.cs"] = (0, 1, "IToolProcess.Start itself: reached only through the guarded launch"),
            ["ETL-SQL.Core/Governance/ToolCatalog.cs"] = (0, 1, "/usr/bin/stat reads a catalog file's owner: read-only"),
            ["ETL-SQL.Core/Governance/NativeToolArtifact.cs"] = (0, 1, "/usr/bin/stat reads the artifact's owner and link count: read-only"),
            ["ETL-SQL.Core/Hosted/LoopbackPkceAuthenticator.cs"] = (0, 1, "opens the browser for an interactive sign-in: not an effect of a run (route HOSTED, submission only)"),
        };

        /// <summary>
        /// durable dispatch: a change to the dataset registry or the job store made by engine code outside
        /// <c>MutationGuard</c>. The registry and store implementations (Portal, Orchestrator, the
        /// observability decorator) are the send itself and are outside the engine.
        /// </summary>
        private static readonly Regex StoreChange = new(
            @"(?<!MutationGuard)\.(SaveJobAsync|TrySaveJobAsync|DeleteJobAsync|TryDeleteJobAsync|RegisterOrUpdate|SetStale|RegisterRefreshJobAsync)\s*\("
            + @"|\b\w*[Rr]egistry\w*\.(Delete)\s*\(",
            RegexOptions.Compiled);

        /// <summary>Native statements that only read, by file, with their exact count.</summary>
        private static readonly Dictionary<string, (int Count, string Reason)> ReadOnlyStatements = new(StringComparer.Ordinal)
        {
            ["ETL-SQL.Engine/Handlers/ForeachStatementHandler.cs"] = (2, "a compiled SELECT cursor over the loop source"),
            ["ETL-SQL.Engine/Services/PushdownEngine.cs"] = (2, "a compiled SELECT pushed down to its connection"),
        };

        [Fact]
        public void EveryMutationInterfaceCallGoesThroughTheGuard()
        {
            var findings = Scan(Path.Combine(FindRepoRoot(), "src"), ReadOnlyStatements, FileHandlers, ConnectorSends, ProcessLaunches);
            Assert.True(findings.Count == 0, "Unguarded mutation path (V-PATH-EFFECT):\n" + string.Join("\n", findings));
        }

        [Fact]
        public void EveryListedReadHasAReason()
        {
            Assert.All(ReadOnlyStatements, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Value.Reason), entry.Key));
            Assert.All(FileHandlers.SelectMany(h => h.Value.Unguarded), entry => Assert.False(string.IsNullOrWhiteSpace(entry.Value.Reason), entry.Key));
        }

        /// <summary>Negative control: direct calls are reported, guarded ones are not, and a listed read that changes count is reported.</summary>
        [Fact]
        public void ADirectMutationCallIsDetected()
        {
            var temp = Path.Combine(Path.GetTempPath(), "etlsql-mutation-sweep-" + Guid.NewGuid().ToString("N"));
            try
            {
                var file = Path.Combine(temp, "ETL-SQL.Engine", "Handlers", "Injected.cs");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, """
                    class Injected
                    {
                        async System.Threading.Tasks.Task M(dynamic destination, dynamic db, dynamic sink)
                        {
                            await MutationGuard.WriteBatches(destination, null);
                            await foreach (var _ in MutationGuard.Statement(db, () => db.ExecuteRawSql("DELETE FROM t"))) { }
                            await destination.WriteBatches(null);
                            await destination.TruncateAsync();
                            await foreach (var _ in db.ExecuteRawSql("DELETE FROM t")) { }
                            await sink.WriteColumnBatches(null);
                        }
                    }
                    """);
                var listed = new Dictionary<string, (int, string)>(StringComparer.Ordinal)
                {
                    ["ETL-SQL.Engine/Handlers/Listed.cs"] = (2, "synthetic"),
                };
                File.WriteAllText(Path.Combine(temp, "ETL-SQL.Engine", "Handlers", "Listed.cs"),
                    "class L { void M(dynamic db) { db.ExecuteRawSql(\"SELECT 1\"); } }");

                var findings = Scan(temp, listed, new Dictionary<string, FileHandlerRules>(StringComparer.Ordinal));
                Assert.Equal(5, findings.Count);
                Assert.Contains(findings, f => f.Contains("Injected.cs:7 WriteBatches", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("Injected.cs:8 TruncateAsync", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("Injected.cs:9 ExecuteRawSql", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("Injected.cs:10 WriteColumnBatches", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("Listed.cs: 1 read", StringComparison.Ordinal));
            }
            finally
            {
                Directory.Delete(temp, recursive: true);
            }
        }

        /// <summary>
        /// Negative control for file operations: an unguarded remote call is reported outside a connector
        /// and not inside one, a guarded one is not, a handler whose guarded local sends change count is
        /// reported, and so is each local file change outside a guard that is not listed with its count.
        /// A change named only in a string or a comment is not a site.
        /// </summary>
        [Fact]
        public void AnUnguardedFileOperationIsDetected()
        {
            var temp = Path.Combine(Path.GetTempPath(), "etlsql-file-sweep-" + Guid.NewGuid().ToString("N"));
            try
            {
                var handler = Path.Combine(temp, "ETL-SQL.Engine", "Handlers", "InjectedFileHandler.cs");
                Directory.CreateDirectory(Path.GetDirectoryName(handler)!);
                File.WriteAllText(handler, """
                    class InjectedFileHandler
                    {
                        async System.Threading.Tasks.Task M(dynamic remoteFs, dynamic operand)
                        {
                            await MutationGuard.UploadFileAsync(remoteFs, "a", "b", true);
                            MutationGuard.LocalFile("DELETE FILE", () => System.IO.File.Delete("a"));
                            await operand.RemoteFs!.DeleteFileAsync("a");
                            await remoteFs.CopyFileAsync("a", "b");
                            System.IO.Directory.CreateDirectory("staging");
                            authorizer.MoveValidatedFile(context, a, b, true);
                            await MutationGuard.LocalFileAsync("COPY FILE", async () =>
                            {
                                await using var s = new FileStream("a", FileMode.Create);
                                Log($"File.Delete( {(1 + 2)} )");
                            });
                            // File.Delete("a") in a comment
                            await _store.SaveJobAsync(job);
                            await datasetRegistry.Delete("d");
                            await MutationGuard.SaveJobAsync(_store, job);
                        }
                    }
                    """);
                var connector = Path.Combine(temp, "ETL-SQL.Connectors.Remote", "InjectedConnector.cs");
                Directory.CreateDirectory(Path.GetDirectoryName(connector)!);
                File.WriteAllText(connector, "class C { async System.Threading.Tasks.Task M(dynamic client) { await client.UploadFileAsync(null, \"p\"); } }");

                var rules = new FileHandlerRules(3, new Dictionary<string, (int, string)>(StringComparer.Ordinal)
                {
                    ["Directory.CreateDirectory("] = (2, "synthetic"),
                });
                var findings = Scan(temp, new Dictionary<string, (int, string)>(StringComparer.Ordinal),
                    new Dictionary<string, FileHandlerRules>(StringComparer.Ordinal) { ["ETL-SQL.Engine/Handlers/InjectedFileHandler.cs"] = rules });
                Assert.Equal(7, findings.Count);
                Assert.Contains(findings, f => f.Contains("InjectedFileHandler.cs:17 SaveJobAsync is a store change", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("InjectedFileHandler.cs:18 Delete is a store change", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("InjectedFileHandler.cs:7 DeleteFileAsync", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("InjectedFileHandler.cs:8 CopyFileAsync", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("InjectedFileHandler.cs: 2 guarded send(s) found, 3 listed", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("InjectedFileHandler.cs:10 authorizer.MoveValidatedFile( is a local file change outside MutationGuard.LocalFile", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("InjectedFileHandler.cs: 1 unguarded Directory.CreateDirectory( found, 2 listed", StringComparison.Ordinal));
            }
            finally
            {
                Directory.Delete(temp, recursive: true);
            }
        }

        /// <summary>
        /// Negative control for connector sends: a send inside <c>MutationGuard.SendAsync</c> is
        /// not reported, a bare one is, and so is a guard count that differs from the list.
        /// </summary>
        [Fact]
        public void AnUnguardedConnectorSendIsDetected()
        {
            var temp = Path.Combine(Path.GetTempPath(), "etlsql-send-sweep-" + Guid.NewGuid().ToString("N"));
            try
            {
                var connector = Path.Combine(temp, "ETL-SQL.Connectors.Messaging", "InjectedSink.cs");
                Directory.CreateDirectory(Path.GetDirectoryName(connector)!);
                File.WriteAllText(connector, """
                    class InjectedSink
                    {
                        async System.Threading.Tasks.Task M(dynamic http, dynamic producer, dynamic request)
                        {
                            await MutationGuard.SendAsync(EffectKind.Http, this, () => http.SendAsync(request), MutationGuard.HttpConclusion);
                            await http.PostAsync("u", null);
                            await producer.ProduceAsync("topic", request);
                        }
                    }
                    """);
                var findings = Scan(temp, new Dictionary<string, (int, string)>(StringComparer.Ordinal),
                    new Dictionary<string, FileHandlerRules>(StringComparer.Ordinal),
                    new Dictionary<string, FileHandlerRules>(StringComparer.Ordinal) { ["ETL-SQL.Connectors.Messaging/InjectedSink.cs"] = new(2, NoneUnguarded) });
                Assert.Equal(3, findings.Count);
                Assert.Contains(findings, f => f.Contains("InjectedSink.cs:6 .PostAsync( is a connector send outside MutationGuard.Send", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("InjectedSink.cs:7 .ProduceAsync( is a connector send", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains("InjectedSink.cs: 1 guarded send(s) found, 2 listed", StringComparison.Ordinal));

                // an unlisted launch is reported, and a listed file's guarded and unguarded counts are pinned.
                var tool = Path.Combine(temp, "ETL-SQL.Engine", "InjectedTool.cs");
                Directory.CreateDirectory(Path.GetDirectoryName(tool)!);
                File.WriteAllText(tool, """
                    class InjectedTool
                    {
                        void M(dynamic process)
                        {
                            var effect = MutationGuard.Begin(EffectKind.LocalProcess, "EXECUTE TOOL");
                            process.Start();
                            System.Diagnostics.Process.Start("cmd");
                        }

                        async System.Threading.Tasks.Task T(dynamic tds)
                        {
                            await tds.BeginTransactionAsync(default);
                            await tds.CommitAsync(default);
                            await MutationGuard.RollbackAsync(tds, default);
                        }
                    }
                    """);
                var launches = Scan(temp, new Dictionary<string, (int, string)>(StringComparer.Ordinal),
                    new Dictionary<string, FileHandlerRules>(StringComparer.Ordinal), null,
                    new Dictionary<string, (int, int, string)>(StringComparer.Ordinal) { ["ETL-SQL.Engine/InjectedTool.cs"] = (1, 0, "synthetic") });
                Assert.Contains(launches, f => f.Contains("InjectedTool.cs: 1 guarded and 1 unguarded process launch(es) found, 1 and 0 listed", StringComparison.Ordinal));
                var unlisted = Scan(temp, new Dictionary<string, (int, string)>(StringComparer.Ordinal),
                    new Dictionary<string, FileHandlerRules>(StringComparer.Ordinal), null,
                    new Dictionary<string, (int, int, string)>(StringComparer.Ordinal));
                Assert.Equal(2, unlisted.Count(f => f.Contains("InjectedTool.cs:", StringComparison.Ordinal) && f.Contains("process launch is not listed", StringComparison.Ordinal)));

                // an unreported begin and a bare commit are reported; a guarded rollback is not.
                Assert.Contains(unlisted, f => f.Contains("InjectedTool.cs:12 BeginTransactionAsync is not followed by MutationGuard.Enlisted", StringComparison.Ordinal));
                Assert.Contains(unlisted, f => f.Contains("InjectedTool.cs:13 .CommitAsync( ends a transaction outside MutationGuard", StringComparison.Ordinal));
                Assert.DoesNotContain(unlisted, f => f.Contains("InjectedTool.cs:14", StringComparison.Ordinal));
            }
            finally
            {
                Directory.Delete(temp, recursive: true);
            }
        }

        private static List<string> Scan(string sourceRoot, IReadOnlyDictionary<string, (int Count, string Reason)> readOnly,
            IReadOnlyDictionary<string, FileHandlerRules> fileHandlers, IReadOnlyDictionary<string, FileHandlerRules>? connectorSends = null,
            IReadOnlyDictionary<string, (int Guarded, int Unguarded, string Reason)>? processLaunches = null)
        {
            processLaunches ??= new Dictionary<string, (int, int, string)>(StringComparer.Ordinal);
            connectorSends ??= new Dictionary<string, FileHandlerRules>(StringComparer.Ordinal);
            var launches = new Dictionary<string, (int Guarded, int Unguarded)>(StringComparer.Ordinal);
            var separator = Path.DirectorySeparatorChar;
            var findings = new List<string>();
            var reads = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
            {
                if (path.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
                    || path.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
                    || path.Contains($"{separator}Execution{separator}Effects{separator}", StringComparison.Ordinal))
                    continue;
                var relative = Path.GetRelativePath(sourceRoot, path).Replace('\\', '/');
                var text = File.ReadAllText(path);
                foreach (Match match in Call.Matches(text))
                {
                    var method = match.Groups[2].Value;
                    if (method == "ExecuteRawSql")
                    {
                        if (GuardedStatement.IsMatch(text[..match.Index]))
                            continue;
                        if (readOnly.ContainsKey(relative))
                        {
                            reads[relative] = reads.GetValueOrDefault(relative) + 1;
                            continue;
                        }
                    }
                    var line = text.AsSpan(0, match.Index).Count('\n') + 1;
                    findings.Add($"{relative}:{line} {method} on '{match.Groups[1].Value}' is not reached through MutationGuard");
                }

                if (relative.StartsWith("ETL-SQL.Engine/", StringComparison.Ordinal))
                {
                    foreach (Match match in TransactionEnd.Matches(text))
                    {
                        var line = text.AsSpan(0, match.Index).Count('\n') + 1;
                        findings.Add($"{relative}:{line} {match.Value.Trim()} ends a transaction outside MutationGuard");
                    }
                    foreach (Match match in UnreportedBegin.Matches(text))
                    {
                        var line = text.AsSpan(0, match.Index).Count('\n') + 1;
                        findings.Add($"{relative}:{line} BeginTransactionAsync is not followed by MutationGuard.Enlisted");
                    }
                }

                if (ProcessRoots.Any(root => relative.StartsWith(root, StringComparison.Ordinal)))
                {
                    foreach (Match match in ProcessLaunch.Matches(text))
                    {
                        var (guarded, unguarded) = launches.GetValueOrDefault(relative);
                        launches[relative] = match.Groups["guard"].Success ? (guarded + 1, unguarded) : (guarded, unguarded + 1);
                        if (!processLaunches.ContainsKey(relative))
                        {
                            var line = text.AsSpan(0, match.Index).Count('\n') + 1;
                            findings.Add($"{relative}:{line} process launch is not listed and not begun as a LocalProcess entry");
                        }
                    }
                }

                if (!relative.StartsWith("ETL-SQL.Connectors", StringComparison.Ordinal))
                {
                    foreach (Match match in RemoteFileCall.Matches(text))
                    {
                        var line = text.AsSpan(0, match.Index).Count('\n') + 1;
                        findings.Add($"{relative}:{line} {match.Groups[1].Value} is a remote file change not reached through MutationGuard");
                    }
                }

                if (relative.StartsWith("ETL-SQL.Engine/", StringComparison.Ordinal))
                {
                    foreach (Match match in StoreChange.Matches(text))
                    {
                        var line = text.AsSpan(0, match.Index).Count('\n') + 1;
                        var member = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                        findings.Add($"{relative}:{line} {member} is a store change not reached through MutationGuard");
                    }
                }

                if (fileHandlers.TryGetValue(relative, out var rules))
                    findings.AddRange(CheckSites(relative, text, rules, LocalFileSend, LocalMutation, "a local file change outside MutationGuard.LocalFile"));
                if (connectorSends.TryGetValue(relative, out var sendRules))
                    findings.AddRange(CheckSites(relative, text, sendRules, ConnectorGuard, ConnectorSend, "a connector send outside MutationGuard.Send"));
            }

            foreach (var (file, (guarded, unguarded, _)) in processLaunches)
            {
                var seen = launches.GetValueOrDefault(file);
                if (seen != (guarded, unguarded))
                    findings.Add($"{file}: {seen.Guarded} guarded and {seen.Unguarded} unguarded process launch(es) found, {guarded} and {unguarded} listed");
            }

            foreach (var file in fileHandlers.Keys.Concat(connectorSends.Keys))
            {
                if (!File.Exists(Path.Combine(sourceRoot, file)))
                    findings.Add($"{file}: listed for guarded sends but not found");
            }

            foreach (var (file, (count, _)) in readOnly)
            {
                var seen = reads.GetValueOrDefault(file);
                if (seen != count)
                    findings.Add($"{file}: {seen} read-only statement(s) found, {count} listed");
            }
            return findings;
        }

        private static IEnumerable<string> CheckSites(string relative, string text, FileHandlerRules rules, Regex guard, Regex site, string what)
        {
            var code = BlankLiteralsAndComments(text);
            var guards = (rules.Guard is null ? guard : new Regex(rules.Guard)).Matches(code).Select(m => (Start: m.Index + m.Length, End: ClosingParen(code, m.Index + m.Length - 1))).ToList();
            if (guards.Count != rules.GuardedSends)
                yield return $"{relative}: {guards.Count} guarded send(s) found, {rules.GuardedSends} listed";

            var unguarded = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (Match match in site.Matches(code))
            {
                if (guards.Any(g => match.Index >= g.Start && match.Index < g.End))
                    continue;
                var call = Regex.Replace(match.Value, @"\s+", "");
                var key = rules.Unguarded.Keys.FirstOrDefault(k => call.EndsWith(k, StringComparison.Ordinal));
                if (key is not null)
                {
                    unguarded[key] = unguarded.GetValueOrDefault(key) + 1;
                    continue;
                }
                var line = code.AsSpan(0, match.Index).Count('\n') + 1;
                yield return $"{relative}:{line} {call} is {what}";
            }

            foreach (var (key, (count, _)) in rules.Unguarded)
            {
                var seen = unguarded.GetValueOrDefault(key);
                if (seen != count)
                    yield return $"{relative}: {seen} unguarded {key} found, {count} listed";
            }
        }

        /// <summary>The index of the parenthesis that closes the one at <paramref name="open"/>, or the end of the text.</summary>
        private static int ClosingParen(string code, int open)
        {
            var depth = 0;
            for (var i = open; i < code.Length; i++)
            {
                if (code[i] == '(') depth++;
                else if (code[i] == ')' && --depth == 0) return i;
            }
            return code.Length;
        }

        /// <summary>
        /// The text with the contents of string and character literals and of comments replaced by spaces,
        /// so a call named in a message or a comment is not a site and a parenthesis in one does not count.
        /// Line breaks are kept, so line numbers still hold. Interpolation holes are blanked too: a call
        /// made inside one is not seen, which the handlers do not do.
        /// </summary>
        private static string BlankLiteralsAndComments(string text)
        {
            var chars = text.ToCharArray();
            var i = 0;
            while (i < text.Length)
            {
                int end;
                if (text.AsSpan(i).StartsWith("//"))
                {
                    end = text.IndexOf('\n', i);
                    end = end < 0 ? text.Length : end;
                }
                else if (text.AsSpan(i).StartsWith("/*"))
                {
                    end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    end = end < 0 ? text.Length : end + 2;
                }
                else if (text.AsSpan(i).StartsWith("\"\"\""))
                {
                    end = text.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                    end = end < 0 ? text.Length : end + 3;
                }
                else if (text[i] is '"' or '\'')
                {
                    var quote = text[i];
                    var verbatim = i > 0 && text[i - 1] == '@' || i > 1 && text[i - 2] == '@';
                    end = i + 1;
                    while (end < text.Length && text[end] != quote)
                        end += !verbatim && text[end] == '\\' ? 2 : 1;
                    if (verbatim && end + 1 < text.Length && text[end + 1] == quote)
                    {
                        // A doubled quote inside a verbatim string: keep scanning past it.
                        while (end + 1 < text.Length && text[end + 1] == quote)
                        {
                            end += 2;
                            while (end < text.Length && text[end] != quote) end++;
                        }
                    }
                    end = Math.Min(end + 1, text.Length);
                }
                else
                {
                    i++;
                    continue;
                }

                for (var k = i; k < end; k++)
                {
                    if (chars[k] != '\n' && chars[k] != '\r') chars[k] = ' ';
                }
                i = end;
            }
            return new string(chars);
        }

        private static string FindRepoRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ETL-SQL.slnx")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }
    }
}
