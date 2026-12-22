# Kept Slopwatch findings

Slopwatch 0.5.0 cannot suppress one finding: its config only suppresses whole files by glob, and a
`catch` whose body holds only a comment still counts as empty. So a finding we decide to keep stays
in `baseline.json`, and this ledger records why. Each line names the file, the baselined line (the
baseline tolerates line shifts, so it can drift from the source) and the reason.

Fix a finding when the catch can be narrowed, logged or given an explicit fallback. Keep it only when
swallowing is the intended outcome: cleanup that must not replace the original error, a shutdown
race, a retry loop, or a best-effort hardening step. Lines marked **Review** are kept for now but
hide something a user may need to see; each needs a behavior decision, not just a code change.

The 2026 burn-down (SB01, SB03, SB04) added one section per project or rule below. A newly kept
finding adds a line to the matching section.

## SW003 — `src/ETL-SQL.Core` (reviewed 2026-11-30)

Fixed in this batch (17 baseline entries removed): completion sources in `LanguageService` log the
failed source at debug level; the hosted error and refusal readers return explicit fallbacks and
narrow to read and JSON errors; `TypeConverter` and `SqlFormatter` return explicit fallbacks for
non-JSON text and unreadable formatter config; SKIP_ERROR row drops in `DataSources` are counted and
reported in one warning per batch.

Fixed after owner review (Review items, 3 more entries removed): an `ENC:` configuration value
that cannot be decrypted stops startup, naming only the key; unreadable or malformed user snippet
files are listed by `HELP SNIPPETS`; the variable scan no longer swallows errors, reading only
properties with a public getter.

Kept:

- `Common/CryptoUtils.cs:378`, `Common/MachineBoundCrypto.cs:272` — temporary-file cleanup on a
  failed encrypt; the original exception must surface.
- `Common/CryptoUtils.cs:877` — retry loop while another process finishes writing the machine key;
  the 20th attempt throws.
- `Common/CryptoUtils.cs:1156` — retry loop on a locked file; the loop reports failure after it.
- `Common/FileConnectorPathHelper.cs:207`, `:211` — stale stage cleanup; a locked stage may belong to
  an active writer.
- `Common/ProtectedInstallFile.cs:52` (two catches) — staging-file cleanup; the write's own outcome
  must surface, and the leftover file carries the destination ACL.
- `Data/DataSources.cs:391`, `:402` — unregistering a spillable during shutdown after the service
  provider is disposed.
- `Data/DataSources.cs:1343`, `:1351` — cleanup in an error path; rethrows the original exception.
- `Execution/DefaultSystemResources.cs:142`, `:193` — OS memory probes; the GC-based estimate is the
  documented fallback.
- `Governance/BootstrapSecurityEventSinks.cs:36` — bootstrap reporting must never replace the
  startup failure it reports.
- `Governance/EnterpriseEnrollment.cs:191` — elevated recovery removes malformed protected state.
- `Governance/SecurityEventRuntime.cs:280` — diagnostics show the configured outbox without leaking
  provider errors.
- `Governance/SecurityEventTransport.cs:169` — awaiting the cancelled send loop on stop.
- `Governance/SecurityEventTransport.cs:186` — a corrupt local outbox must not end the process-level
  sink; the event is still sent to the remote sink.
- `Governance/VerifiedViewerContext.cs:149` — temporary-file cleanup before refusing with
  `GatewayProtocolException`.
- `Hosted/HostedClientSessionService.cs:446` — best-effort token revocation at sign-out; local
  tokens are already cleared.
- `Hosted/HostedClientSessionService.cs:501` — a throwing `StateChanged` subscriber must not break
  sign-in state transitions.
- `Hosted/LoopbackPkceAuthenticator.cs:68`, `:69`, `:116` — stopping and closing the loopback
  listener after sign-in or cancellation.
- `Portability/TenantChunkTransfer.cs:98` — drains pending chunk writes before rethrowing the
  original failure.
- `SecurityService.cs:1431`, `:1463` — symlink resolution for a sandbox zone is best effort; an
  unusable entry still matches as written.
- `Services/MetadataManager.cs:1236` — deleting expired metadata cache files.
- `Spill/SpillRootOwnership.cs:58` — removing the owner marker after the spill root is gone.
- `Storage/FencedArtifactStorage.cs:130` — awaiting the cancelled lease-renewal loop.
- `Storage/FileSystemArtifactStorage.cs:182`, `:190` — temporary-file cleanup, and a `chmod`
  hardening step that must not fail the write.
- `Storage/InMemoryArtifactStorage.cs:140` — cleanup of an aborted in-memory write.
- `Storage/ObjectNativeArtifactStorage.cs:113` — conditional-write retry; the 8th attempt throws.
- `Storage/ObjectNativeArtifactStorage.cs:134` — abandoned staging cleanup; storage GC owns it after
  an outage.
- `Storage/ObjectNativeArtifactStorageAdapter.cs:86`, `:105` — temporary download cleanup on failure
  and on lease disposal.
- `Storage/TenantScopedArtifactStorage.cs` — the storage-metering catch is gone (SA37,
  2026-12-01): storage is metered as a daily per-tenant total through the SA04 delivery path, not per
  read and write.

## SW003 — `src/ETL-SQL.TUI` (reviewed 2026-11-30)

Fixed in this batch (16 baseline entries removed):

- **Portal publish:** a folder list that could not be fetched (unreachable portal, HTTP error,
  non-JSON body) now says so. It used to come back empty, and Publish blamed missing folder
  permissions.
- **Portal settings:**
  - `PortalConfig.Save` and `Clear` report failure. Reset Portal Connection says when the stored
    login could not be deleted, instead of claiming the reset worked.
  - Publish notes settings it could not save. An unreadable or corrupt config narrows to
    first-time setup.
- **Editor:**
  - Revealing an Output file says when the file manager could not open.
  - A failed session restore shows its reason in the status bar.
  - Live-analysis errors are logged at debug level.
  - Sidebar catalog and folder listings say when they could not load.
  - The lineage view notes an unavailable graph.
- **Narrowed with explicit fallbacks:** the debounced session save, tab path matching, the
  sidebar root and parent, the Portal response body, and the workspace session read.

Kept (lines drift; `ConsoleEditor.cs:271` and `:1870` were re-baselined because nearby edits changed
their hash, not new catches):

- `App/TuiRunner.cs:26`, `:36`, `UI/ConsoleEditor.cs:212`, `:271`, `:1131`, `UI/EditorRenderer.cs:246`,
  `UI/IConsoleInterface.cs:54` — terminal capability calls (Ctrl+C capture, buffer height, window
  size, alternate screen, clear, out-of-bounds writes) that redirected or limited consoles refuse;
  the editor runs without them.
- `UI/ConsoleEditor.cs:283` — a render raced by a background run skips one frame; the next heartbeat
  repaints.
- `UI/ConsoleEditor.cs:307` — best-effort hosted session revocation at exit, as in Core's sign-out.
- `UI/ConsoleEditor.cs:309`, `:315`–`:317`, `:1317`, `:1334` — exit and console-mode restore; the
  process is leaving and must still reach the remaining restore steps.
- `UI/ConsoleEditor.cs:394`, `:419` — report-server output readers; a failed read leaves no URL,
  and the error overlay then shows whatever stdout and stderr were captured.
- `UI/AutocompleteController.cs:62`, `UI/ConsoleEditor.cs:1870` — cancellation by a newer keystroke
  is the expected outcome; other errors are logged.
- `UI/MetadataManager.cs:158`, `UI/SuggestionProviders.cs:157` — catalog column lookup falls through
  to the database and default column sources right after the catch.
- `UI/ReportLauncher.cs:126` — the browser launch is best effort; the URL is also shown to click.
- `UI/TuiTheme.cs:37`, `:67`, `:107`, `:312` — writing preset and default theme files, and deleting
  the active theme file when cycling back to default; the in-memory theme is already applied.
- `UI/WorkspaceStore.cs:69`, `:95`, `:101` — session and crash-sentinel persistence is best effort
  (a failed save loses only the restore point; a stale sentinel only offers recovery once).

## SW003 — `src/ETL-SQL.Orchestrator` and `src/ETL-SQL.Orchestrator.Service` (reviewed 2026-11-30)

Fixed in this batch (4 baseline entries removed):

- **Connection catalog list and export:** the two `/api/admin/connections` endpoints (list and
  export) no longer present an entry whose definition cannot be read (corrupt, or protected under
  another node's key) as an empty, active connection. The entry carries `readError` with the
  exception type and a warning is logged. Request cancellation now propagates instead of being
  swallowed.
- **Script-hash Block policy:** a failure to record the BLOCKED run or to advance the blocked job's
  schedule is logged as an error. It used to vanish, leaving no history row for a blocked
  tampered script, or a job that re-blocks every tick.
- **Bundle lineage (owner-approved follow-up):** a bundle script whose lineage cannot be extracted
  is returned in `BundleVersionInfo.LineageSkipped` and named in the PUBLISH BUNDLE output,
  instead of leaving an unexplained gap in lineage.

Kept:

- `Execution/ProcessJobExecutor.cs:233` — removing the per-run directory in `finally`; the run's
  own result must surface.
- `Execution/ProcessJobExecutor.cs:494`–`:497`, `:1107`, `:1175`, `:1180`,
  `Execution/DockerSandboxExecutionProvider.cs:50` — stopping, killing and disposing a cancelled or
  timed-out child process that may already have exited; the cancellation result or the rethrown
  error is what reports.
- `Execution/ProcessJobExecutor.cs:513` — peak memory and CPU of an exited process can be unavailable;
  the run reports zero for them.
- `Execution/ProcessJobExecutor.cs:657` — a stdout line that looked like the worker's JSON envelope
  but was not is treated as ordinary output.
- `Execution/ChildProcessTracker.cs:114`, `:147` — the child exited before it could be registered.
- `Execution/JobThrottle.cs:338`, `:343` — rolling back a failed slot claim; the first returns null
  for a retry on the next tick, the second rethrows.
- `Execution/JobThrottle.cs:405` — contention on the slot table; retried on the next poll.
- `Execution/JobThrottle.cs:559`, `Execution/LedgerBackedSandboxAdmissionController.cs:260`,
  `Execution/BufferManager.cs:592`, `Scheduling/ClusterLock.cs:88` — awaiting a heartbeat, renewal
  or wait loop that this code just cancelled.
- `Scheduling/ClusterLock.cs:143` — cancelling the critical section after a lost lock, which is
  already logged as a warning.
- `Execution/BufferManager.cs:715` — disposing reservations whose owner was garbage-collected; the
  reclamation is logged as a warning first.
- `Execution/ImmutableSandboxArtifactStore.cs:67` — a concurrent writer created the same immutable
  artifact first.
- `Execution/SandboxWorkspaceProvider.cs:400` — cleanup that must preserve the original allocation
  error.
- `Scheduling/NodeCapacityMonitor.cs:443` — an unreadable `/proc` or P/Invoke probe; capacity falls
  back to the managed estimate.
- `Scheduling/SchedulerService.cs:1687`, `Orchestrator.Service/JobApiEndpoints.PortalBridge.cs:488` —
  non-JSON run output or node metadata is shown without the parsed fields rather than failing the
  run detail or the fleet view.
- `Orchestrator.Service/JobApiEndpoints.cs:3881` — cancelling a run whose token source was already
  disposed after it finished.
- `Storage/RelationalJobHistoryStore.Bundles.cs:731` — malformed legacy script text while finding
  bundle references; ambiguous bundles are left for operator reassignment.
- `Storage/SQLiteJobHistoryStore.cs:605` — a concurrent node created the same schema object.

## SW003 — `src/ETL-SQL.Engine` (reviewed 2026-11-30)

Fixed in this batch (7 baseline entries removed):

- **View lineage:** a view whose definition cannot be read or parsed is still left out of lineage
  expansion, but now leaves a debug line naming the view and error type (`Evaluator.cs`, catalog
  lineage and `ExpandViewLineageAsync`).
- **Disposal:** disposing local sources on reset and teardown, evicted subquery results, and the
  fork's subquery cache logs failures at debug level, matching the fork's existing local-source
  path.
- **`JsonFunctions.ValueToJsonNode`:** narrowed to `JsonException`, with the string fallback
  explicit.

Kept:

- `Engines/ExternalAggregateEngine.cs:215`, `:409` — memory pressure in the in-memory pass leaves the
  result null, which selects repartitioning or the governor policy.
- `Engines/ExternalDistinctEngine.cs:85`, `Handlers/FileOperationStatementHandler.cs:658`,
  `Handlers/FileTransferStatementHandler.cs:402`, `Services/ColumnQualityValidator.cs:1350`,
  `Services/SafeArchiveService.cs:686` — temporary or partial file cleanup on a failure path that
  rethrows.
- `Handlers/CreateDatasetStatementHandler.cs:210`, `Handlers/PublishDatasetStatementHandler.cs:157`,
  `Handlers/SelectStatementHandler.cs:177`, `Services/CteManager.cs:317` — cleanup that must not
  replace the statement's own error.
- `Handlers/DatasetFileTransaction.cs:92`, `Handlers/DatasetTransport.cs:44`, `:48` — best-effort
  removal of staged dataset files; startup reconciliation removes what is left.
- `Evaluator.cs:847`, `:869` — awaiting the adaptive sampler this code just cancelled.
- `Handlers/ExecuteStatementHandler.cs:110`, `Handlers/RunScriptStatementHandler.cs:118`,
  `Services/ProcedureExecutor.cs:81` — `RETURN` ends a called script or procedure normally.
- `Handlers/ExecuteToolStatementHandler.cs:601`, `:692` — stream read failures already observed and
  reported above; this only waits for the tasks to finish.
- `Handlers/FileOperationStatementHandler.cs:638` — the protocol has no server-side copy (SFTP, FTP);
  falls through to the temp-file copy.
- `Handlers/OutputClauseHelper.cs:45` — the pre-mutation OUTPUT probe only checks names; any other
  error is decided by the real evaluation after the mutation.
- `Handlers/WaitForFileStatementHandler.cs:73` — the file exists but is still locked by its writer;
  the wait loop polls again.

## SW003 — `src/ETL-SQL.Portal` (reviewed 2026-11-30)

Fixed in this batch (4 baseline entries removed):

- **Data Quality rules:** `GET rules/all` still lists the other jobs when one job's script cannot
  be read or analyzed. That job's rules were silently missing from the steward view; it now logs a
  warning naming the job (`DataQualityController.cs`). Cancellation propagates.
- **Pipeline refusals:** `StudioPipelineRunsController` makes the fallback explicit when an
  Orchestrator refusal body is not JSON (three sites): the response is decided by status code.

Kept:

- `Controllers/FleetStatusController.cs:351`, `Services/OperationalMetricsService.cs:244`, `:443`,
  `Services/OperationsPostureService.cs:229`, `Services/CredentialPostureService.cs:93`, `:157` —
  status and posture views report a value as absent or unknown rather than failing the page or
  leaking store and certificate errors.
- `Controllers/StudioPipelineRunsController.cs:187`, `Services/JobDependencyGraphBuilder.cs:404`,
  `Services/PolicyImpactService.cs:169` — non-JSON or malformed stored payloads are shown without
  their parsed fields.
- `Data/PortalDatabase.cs:67` — connection pool cleanup at shutdown.
- `Services/AccessSimulationService.cs:149` — an unreadable script is reported as "not scanned".
- `Services/DatasetAtRestKeyRotationService.cs:179` — a later rotation retry or startup
  maintenance finishes the interrupted step.
- `Services/DatasetViewerService.cs:327`, `:348`, `Services/SubscriptionDeliveryService.cs:385` —
  temporary decrypt and export file cleanup; the original error or result surfaces.
- `Services/SubscriptionDeliveryService.cs:449` — reading the error body of a failed dispatch; the
  status code is reported without it.
- `Services/DocumentationLibraryService.cs:117`, `:177` — built-in help lookups; a missing topic
  falls back to the file library.
- `Services/ExecutionJobService.cs:211`, `:785`, `:808`,
  `Services/PortalTopologyReadinessService.cs:171` — cancelling token sources that are already
  disposed or cancelled.
- `Services/PortalDesignerSchemaService.cs:138` — falls back to datasource columns.
- `Services/PortalStorageUsageSampler.cs:119` — files disappear while a shared root is sampled.
- `Services/ReportStructureService.cs:233`, `:235`, `:299` — cross-script lineage enrichment is
  optional for the structure render, which falls back to persisted lineage.

## SW003 — `src/ETL-SQL.App` (reviewed 2026-11-30)

Fixed in this batch (5 baseline entries removed):

- **Support bundle:** log files or log directories that could not be copied are listed in
  `logs/SKIPPED.txt` with the error type, so support knows the bundle is incomplete
  (`SupportBundle_NamesLogFilesItCouldNotCopy`).
- **`doctor`:** the base, temp and log directory write probes report the error type (denied,
  read-only, full or missing path) instead of a flat "Denied".

Kept:

- `Admin/OneTimeSecretFile.cs:107`, `:108`, `SupportBundleBuilder.cs:80` — removing an uncommitted
  secret file or the bundle staging directory on a failure path that already reports.
- `BackupRestoreService.cs:1485`, `:1491` — `chmod` hardening of a backup file must not fail the
  backup.
- `ConnectionAdminService.cs:42` — `admin-machine-connection-verify` still checks the definition and
  reports secret resolution as unavailable.
- `DataPurgeService.cs:230` — a file that cannot be measured is left out of the size estimate.
- `EngineRunner.cs:1510` (lines drift; the Node.js `doctor` check) — reports "Node.js not found" when
  PATH cannot be probed.
- `EngineRunner.cs:1681` — an invalid PATH entry is skipped while searching for an executable.
- `ProcessCallerIdentityLoader.cs:72` — nonces are also tracked in memory, so a failed write does
  not reopen replay.

## SW003 — `src/ETL-SQL.Connectors.Databases` (reviewed 2026-12-01)

Fixed in this batch (3 baseline entries removed):

- **ODBC procedure discovery:** a connection or driver failure now raises the wrapped ODBC connector
  error, like Postgres, Oracle and SQL Server. It used to return an empty list, so a broken
  connection looked like a database with no procedures
  (`OdbcConnector_GetProceduresWithAMalformedString_IsAnExecutionException`).
- **Narrowed with explicit fallbacks:** the MongoDB URL database-name probe (the data source
  constructor reports a malformed URL), and the SQL Server lineage label (a malformed or still
  `ENC:` string labels the source "MSSQL").

Kept:

- `ConnectorRetryPolicy.cs:50`, `DataWarehouseTimeouts.cs:23` — reading a provider option from a
  disposed or non-supporting connection falls back to the default retry and timeout.
- `Mongodb/MongodbDataSource.cs:646` — a string that looks like JSON but is neither a document nor
  an array is stored as a plain string; the parse can throw several driver exception types, so it
  is not narrowed.
- `Neo4j/Neo4jConnector.cs:51` — a non-URI endpoint is treated as a host name.
- `Postgres/PostgresDataSource.cs:247` — a cancel request on a connection already closing.
- `SqlServer/SqlServerDataSource.cs:738` — rollback after a failed statement must not replace its
  error.
- `Sqlite/SqliteDataSource.cs:326`, `:708`, `:715`, `:726` — rollback and dispose on a failure path
  that rethrows, or when the caller asked for suppression while closing a transaction.

## SW003 — Gateway, LanguageServer, Reporting, Connectors.Files (reviewed 2026-12-01)

Fixed in this batch (3 baseline entries removed):

- **Report manifest row count:** a dataset whose rows cannot be read still gets 0 in the manifest,
  but the run output now warns that the count is unavailable, naming the dataset and error type
  (`ManifestBuilder.cs`; the old "may not support ReadBatches" comment was stale, since
  `ReadBatches` is part of the data source interface).
- **Formatting:** a document URI that is not a file (for example `untitled:`) narrows to
  `UriFormatException`/`InvalidOperationException` with an explicit null path, in both formatting
  handlers (`FormattingProvider.cs`).

Kept:

- `Gateway/GatewayBroker.cs` — the Gateway-metering catch is gone (SA37, 2026-12-01): the broker
  records each operation through `ITenantMeteringSink`, which outboxes a refused event and never
  throws.
- `Gateway/GatewayBroker.cs:138`, `:552`, `:558`, `:233`, `Gateway/GatewaySessionClient.cs:229` —
  disposing a displaced half-open session, closing a socket the peer may already have closed, and
  waiting briefly for the pump to stop during dispose.
- `LanguageServer/TextDocumentHandler.cs:201`, `:375`, `:387`, `:388` — a debounce token cancelled by
  a newer edit, or disposed when the document closed.
- `Reporting/CascadingFilters.cs:231` — non-JSON filter input is read with the legacy parser below.
- `Reporting/HtmlVisual/HtmlTemplateEvaluator.cs:321` — values that are not comparable as numbers
  fall through to string comparison.
- `Reporting/SnapshotStore.cs:95`, `:166`, `:171` — deleting orphaned snapshot temp files; another
  writer may still hold one.
- `Connectors.Files/Excel/ExcelDataSource.cs:626`, `:635`, `FlatFile/FlatFileDataSource.cs:1147`,
  `Json/JsonDataSource.cs:216`, `Xml/XmlDataSource.cs:418` — deleting a zip or encryption temp file
  after the output was published.
- `Connectors.Files/Parquet/ParquetDataSource.cs:295` — a metadata probe the Parquet reader does not
  support falls back to reading the schema.

## SW003 — remaining `src/` projects (reviewed 2026-12-01)

Analysis, Connectors, Connectors.Cloud, Connectors.Remote, Infrastructure.Docker,
Infrastructure.Logging, ReportBuilder.CLI, ReportHosting and WorkstationEditor.

Fixed in this batch (3 baseline entries removed):

- **Log retention:** one old log file that could not be deleted (still open, or locked) ended the
  whole purge, so older logs piled up. Each file is now handled on its own; a directory that cannot
  be listed is skipped (`LoggerService.cs`, `LogRetentionTests`).
- **Docker re-attach:** a failed probe for an existing container still falls through to starting a
  new one, but logs why at debug level, and cancellation now propagates
  (`DockerContainerManager.cs`).
- **Grammar regex scan:** narrowed to `RegexMatchTimeoutException`; a broken built-in pattern now
  surfaces instead of reading as "no match" (`DefaultGrammar.cs`).

Kept:

- `Analysis/Linting/Grammar/TokenWalker.cs:127` — non-strict grammar mode tolerates a rule failure;
  strict mode (tests) rethrows.
- `Analysis/Linting/Linter.cs:260` — falls back to the regex scan when the token walk fails.
- `Analysis/Linting/ScriptMetadataOverlay.cs:74`, `:100` — linting works offline; script-defined
  tables still overlay.
- `Connectors.Cloud/ObjectStorage/S3ObjectStore.cs:82` — temporary upload file cleanup in
  `finally`.
- `Connectors.Remote/SftpConnector.cs:490`, `:527`, `:530` — remote temp cleanup; the file may belong
  to an active writer, and write-only accounts cannot list or delete.
- `Connectors/Portal/PortalDataSource.cs:2043`, `Connectors/Rest/RestDataSource.cs:1299` — non-JSON
  response bodies are handled as text.
- `Infrastructure.Docker/DockerContainerManager.cs:223` — probing Docker named pipes; the next pipe
  is tried.
- `ReportBuilder.CLI/Program.cs:568`, `:579` — opening the browser (the URL is printed) and deleting
  the temporary manifest.
- `ReportHosting/DashboardService.cs:116`, `:157` — cancelling a refresh whose token source was
  already disposed.
- `WorkstationEditor/StudioSessionRegistry.cs:254`, `WorkstationDataSampleService.cs:49` — narrowed
  catches with fallbacks (session file and sample reads).
- `WorkstationEditor/WorkstationGitService.cs:240` — killing a timed-out git process that may already
  have exited; the timeout is reported.
- `WorkstationEditor/WorkstationHostedService.cs:190` — best-effort token revocation at sign-out.

## SW004 — test delays (SB03, reviewed 2026-12-01)

All 148 reviewed. Fixed (baseline 717 → 705): each of these slept for a fixed time and then
asserted that something had happened, or that nothing had, without proving the code had run.

- `SchedulerServiceTests` — two "nothing runs" tests stopped after 300 ms whether or not the
  scheduler had looked at the job, so on a slow runner they passed without testing anything. They
  now wait for the second poll of the job store (one complete tick).
- `GatewayBrokerAndHostTests` — waits for `Connected` instead of asserting it after 100 ms.
- `StudioPipelineScheduleTests`, `StudioPipelineRunJourneyTests` — dropped the 250 ms sleep after a
  run ended. The run API reports `isTerminal` only after the job's start guard is released
  (`JobApiEndpoints.RevisionRuns`), and the operator's provisioning run is now followed by its run
  id instead of through history rows.
- `ActiveDirectoryFixture`, `PortalLdapIntegrationTests` — retry an admin bind until slapd accepts
  it, instead of sleeping 2 s after the port opens.
- `WorkstationHostedTests` — the wait for op2 to start running gave up silently, so "a stale Stop
  does not cancel op2" could hold trivially; it now fails if op2 never runs.
- `CatalogMetadataImportTests`, `NodeRegistryTests`, `ZombieReservationTests` — `WhenAny(work,
  Delay)` hang guards became `WaitAsync(timeout)`.

Kept, by kind (136):

- **Never-completing fakes** — `Task.Delay(Timeout.Infinite…, token)` in test doubles for an
  operation that only ends when cancelled (`ExecutionJobServiceTests`, `ExecutionNodeDrainTests`,
  `OrchestratorJobApiAuthTests`, `ExternalToolSecurityTests`, `ToolLifecycleTests`,
  `LedgerBackedSandboxAdmissionControllerTests`, `SandboxExecutionCoordinatorTests`).
- **Simulated work or latency** — fakes, browser routes and background writers that must take time
  for the scenario to exist (`AnalysisLinterTests`, `HostedClientTests` refresh, `JobExecutionLeaseTests`
  executor, `ClusterLockTests` section, `BufferStressTests`, `PortalDesignerSchemaServiceTests`,
  `StudioPipelineRunIdempotencyTests`, `GatewayBrokerAndHostTests` first send,
  `DetailSurfaceBehaviourTests`, `StudioDesktopDatasetWizardTests`, `DesktopStudioJourneyTests.Hosted`
  run submit, `JobThrottleBackoffTests` holder, `BatchPipelineBufferTests` source,
  `SnapshotSafetyTests` jitter, `StmtPollingTests` setters, perf-test pacing, benchmark cleanup).
- **Poll interval inside a bounded wait** — the loop has an attempt cap or deadline and fails or
  asserts when it runs out (most Portal job/run followers, the Orchestration `WaitUntil` helpers,
  `CancellationTests`, `LiveDiagnosticsTests`, `ReplProtocolTests`, `DockerSandboxLifecycleTestsBase`,
  and `LoadAwareWait` itself).
- **Real-time expiry** — leases, locks, node TTLs, staleness horizons and cache windows the code
  measures on the wall clock, and timestamp gaps between rows (`ClusterLockTests`,
  `FencingTokenTests`, `OrchestratorPostgresStoreTests`, `NodeRegistryTests`, `JobExecutionLeaseTests`,
  `ExecutionJobServiceTests` lease, `RelationalSandboxAdmissionLedgerTests`,
  `SandboxAdmissionReconciliationServiceTests`, `NodeCapacityMonitorTests`, `WorkstationEditorTests`
  heartbeat, `ReportOptimTests`, `JobMetricsProviderTests`).
- **Negative checks** — a fixed window proving something stays blocked or does not happen; load can
  only hide a failure, never cause one (`TenantExecutionQuotaTests`, `SandboxWorkloadPolicyResolverTests`,
  `UnifiedMemoryCoordinatorTests`, `HostWideAdmissionWorkloadTests`, `SpillWriterTests`,
  `SqlitePragmaOptionsTests`, `BatchPipelineBufferTests` backpressure, `ProviderRobustnessTests`,
  `MigrationConvergenceTests`, `PortalPostgresProviderTests`, `JobRevisionRunTests`,
  `StudioPipelineScheduleTests` ticks, `SubscriptionIntegrationTests`, `ExecutionJobServiceTests`
  stability window, `DesktopStudioJourneyTests.Hosted` stale response, `SchedulerServiceTests`
  quarantine write, `HostedServiceLaneTests` soak).
- **Retries against real infrastructure** — Docker/Oracle start-up retries, connector retry backoff,
  file deletes held by the OS, port release (`DockerTests`, `PlatformConnectorDockerIntegrationTests`,
  `SpillEncryptionTests`, `InstalledConfigurationBootstrapTests`, `SessionPersistenceTests`).
- **Other** — `StmtPollingTests` cancel (either order is a valid cancellation);
  `RestBoundaryRegressionTests` (asserts the read ends within 2 s against a 1 s timeout);
  `OrchestratorPostgresStoreTests` reclaim (a gap before seeding the abandoned slot; the acquire it
  guards has its own timeout).
- `DestinationReplacementContainmentTests` cancel (#234): polls for 2 KB of TRANSFORM output, then
  cancels mid-write. It waits on a condition, not a fixed time; a filesystem watcher would miss size
  changes of a file still open for writing.
- `DatasetWriteIntegrityTests.WaitUntilCatalogOpensAsync`: poll interval inside a 15 s bounded wait.
  Windows can keep a killed process's SQLite mapping briefly after exit. Only SQLITE_IOERR is retried,
  and it fails the test when the wait runs out.

## SW003 — test empty catches (SB04, reviewed 2026-12-01)

All 360 reviewed (the 4 `review/` entries no longer exist; that folder is gone). Fixed (baseline
705 → 701):

- `StmtConnectionTests.TestCanonicalSendCommandsParsing` executed `SEND EMAIL`, `SEND FILE` and
  `RECEIVE FILE` against `localhost` and swallowed every error not worded "Unexpected token". The
  `SEND EMAIL` line had been a syntax error ever since `FROM` became required, so the test was
  passing without testing anything. It now parses only, asserts no diagnostics and checks the
  statement types.
- `SecurityTests` decryption helper no longer hides a failed decrypt behind a later "does not
  contain" assertion.

Kept, by kind (356):

- **Teardown deletes** (about 270) — temp files, directories and databases removed in `finally`,
  `Dispose` or fixture cleanup; a leftover in a uniquely named temp path never affects another test,
  and a teardown failure must not replace the assertion that failed.
- **Teardown dispose, kill, stop and abort** (about 35) — closing listeners, processes, containers
  and HTTP responses that may already be gone.
- **Expected cancellation** (about 10) — awaiting a background task after the test cancelled it.
- **Loopback test servers** — `HttpListener` handlers that abort a response the client already
  dropped (`St56LiveEndToEndTests`, `St57TuiHostedLiveTests`, `DesktopStudioJourneyTests.Hosted`,
  `RestApiTests`, `GatewayBrokerAndHostTests` loopback server).
- **Superseded browser requests** — Playwright `route.ContinueAsync` on a request the page already
  aborted (`StudioCatalogScaleJourneyTests`, `StudioDocumentLimitJourneyTests`).
- **Diagnostics and progress output** — writing debug or progress logs must never change a test's
  result (`BrowserNavigationDiagnostics`, `ScaleCertificationTests`, `SltRunner`, `SltTests`,
  `FtpIntegrationTests` output after the test ended).
- **Probes with a fallback** — trying the next Docker pipe, detecting whether symlinks can be created,
  reading an optional version property (`DockerTests`, `StmtFileSystemTests`, `IfMatchVersioning`,
  `InstalledConfigurationBootstrapTests` retry, `WorkstationEditorTests` attribute reset).
- **Assertion made elsewhere** — `RestBoundaryRegressionTests` (the outcome is asserted above the
  `finally`), `DocSanityTests` (parse failures belong to the syntax documentation tests),
  `SftpConnectorTests` (the client factory returns null on purpose; the assertion is on what it was
  called with).

## v0.24.0 native-block and credential tests (reviewed 2026-12-03, PV04/PV05/NT02/NT03 review)

These ten findings were added without a baseline entry, so the whole-tree gate failed. Each fits a
kept kind above:

- SW003 teardown deletes: `Engine/NativeNamedParameterTests.cs:35`,
  `Security/CommentSealingAndLintTests.cs:35`, `Security/UnattendedCredentialFailClosedTests.cs:117`,
  `:119` (clears read-only attributes, then deletes), `Statements/NativeBlockTimeoutTests.cs:40`.
- SW004 simulated work: `Statements/NativeBlockTimeoutTests.cs:248`, `:273`, `:398`, `:422` hold a
  database lock for 2.2 s so the block outlasts a 1 s connection timeout and only succeeds with
  `OPTION (TIMEOUT_SECONDS)`; `Statements/NativeBlockRetryTests.cs:286` opens the window in which
  SQL Server picks the deadlock victim.


## SW004 — process and service waits (2026-12-20)

- `DatasetAtRestKeyRotationRecoveryTests.cs` lines 648, 696, 738 and 778 poll for orphan removal with a deadline. Line 691 holds the staging directory offline through a retry.
- `DatasetWriteIntegrityTests.cs` line 754 parks a child at a known write boundary until its parent terminates it.
- `DockerSandboxLifecycleTestsBase.cs` line 303 keeps the container paused across the termination window. Line 617 polls Docker for lifecycle changes.
- `ColdJobDispatcherTests.AdHoc.cs` line 92 polls for the attempt. Line 118 spans a lease renewal. The three detections at line 123 cover one cancellation wait with a five-second deadline.
- `DispatchAuthorityConformanceTests.PolicyCoordination.cs` lines 159 and 239 wait for the retry queue to drain with a deadline.
- `ColdJobDispatcherTests.cs` line 444 polls for a worker state change with a deadline.

## SW003 — reviewed cleanup and fallback paths (2026-12-20)

Locations below identify the reviewed handlers. The baseline stores their structural hashes.

### Runtime

- `MongodbDataSource.cs` 654 keeps a string when optional BSON array parsing fails.
- `SftpConnector.cs` 509 preserves the upload error if temporary file cleanup fails. Line 546 leaves a restricted or busy staging file alone. Line 549 permits write-only publication when staging enumeration is unavailable.
- `DataSources.cs` 478 and 489 tolerate disposal of the buffer manager during unregister and register on shutdown. Lines 1440 and 1448 preserve the initial spill error while draining pending work and disposing the extent writer.
- `CreateDatasetStatementHandler.cs` 240 preserves the write error. Startup reconciliation handles any unfinished dataset.
- `FileOperationStatementHandler.cs` 701 falls back to a staged copy when the connector lacks server-side copy.
- `ColdWorkerLauncher.cs` 320 reports launch failure even when termination of an unassigned process races its exit. Line 404 keeps the observed process result if the retirement callback fails. A retained registration remains subject to recovery.
- `ConnectionServiceOperations.cs` 111 denies access for an unreadable grant and propagates cancellation.
- `ColdWorkerLivenessRegistry.cs` 140 preserves the registration failure if temporary file removal fails. Line 286 uses the machine name if the platform identifier is unavailable.
- `PolicyFenceCoordinator.cs` 257 ends the retry loop on its own cancellation token.
- `SchedulerService.cs` 1952 uses the default timeout for free-form options that are not JSON.
- `DatasetFileMaintenanceService.cs` 23 accepts cancellation requested by the host.
- `DatasetAtRestRotationRecoveryHostedService.cs` 175 accepts host cancellation. Line 201 falls back to storage enumeration. Line 222 skips an unreadable directory. Line 228 keeps tenants already discovered in the database. All discovery paths propagate cancellation.
- `DatasetFileVersions.cs` 41 accepts an existing marker after a concurrent create.
- `DatasetAtRestRotationJournal.cs` 91 removes the in-process lock entry even when stream disposal fails. The file lock still governs subsequent acquisition.

### Tests

- Temporary directory teardown must preserve the assertion when a file is still open. This covers `DatasetAtRestKeyVerificationServiceTests.cs` 24, `DatasetAtRestKeyRotationRecoveryTests.cs` 32, `DatasetWriteIntegrityTests.cs` 95, `DockerSandboxProtocolV2Tests.cs` 31 and 424, and `SandboxCpuBudgetTests.cs` 22.
- The same teardown rule covers `ColdCutoverMigrationTests.cs` 96, `ColdAuthorityTransitionConformanceTests.cs` 131 and 190, `ColdWorkerLivenessRegistryTests.cs` 27, `ColdAuthorityTransitionTests.cs` 33, `ColdCutoverRuntimeTests.cs` 40, `ReportJobEmptyScriptTests.cs` 30 and `LegacyWorkerRetirementGateTests.cs` 96.
- Child termination can race process exit in `DatasetAtRestKeyRotationRecoveryTests.cs` 471, `ColdWorkerLivenessRegistryTests.cs` 78 and `ColdCutoverRuntimeTests.cs` 269 and 630. Teardown preserves the test result.
- `DockerSandboxProtocolV2Tests.cs` 198 and `AuditRecoverySoleOwnerTests.cs` 302 tolerate platforms that disallow symlink creation. Their creation flags control the link-specific checks.
