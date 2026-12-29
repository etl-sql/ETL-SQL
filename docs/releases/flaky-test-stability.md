# Flaky Test Stability

This is the canonical record and maintenance policy for timing-sensitive tests. It consolidates
the v0.15.0, v0.17.0, and v0.18.0 tracking notes after the wall-clock wait class was retired in
v0.19.0.

## Policy

Tests must wait for an observable condition, not sleep and hope that work completed. Use
`LoadAwareWait.UntilAsync` from `tests/TestSupport/LoadAwareWait.cs` when an asynchronous condition
needs a bounded wait. Each call names the condition, supplies a baseline budget, and describes its
last observed state. The helper calibrates ThreadPool dispatch once per test process and scales the
baseline by a bounded factor from 1x to 4x.

A timeout reports the condition, elapsed time, baseline and scaled budgets, calibration result,
attempt count, and last state. Set `ETLSQL_WAIT_TIMING_EVIDENCE` to a JSONL path to retain the same
data for successful waits.

Do not add retries inside a test or around an assertion. Retries there hide intermittent product
defects as effectively as they hide scheduler noise.

**Lane retry-once (owner decision, 2026-11-08).** The engine, browser and plain `dotnet test` lanes
rerun a failed test once, alone, on the same build (`scripts/TestRetry.Helpers.ps1`). A test that
then passes is a flake. It does not fail the lane, but it is recorded: a `Flaky test (passed on
retry)` job warning, a line in `flaky-tests.jsonl` beside the TRX, and `flakyMethods` in the shard
receipt or manifest. A flake is still an open defect to fix at its cause. A test that fails again,
more than three failing methods in one run, or a failed run with no failed result (crash, timeout,
discovery) still fails the lane. Why: on release/v0.22.0, CI passed 16 of 28 runs from 2026-10-25
to 2026-11-08, and about 13 different tests or steps caused the failures, most of them only once. With a gate that needs every lane
green in one round, a long tail of rare flakes fails most rounds even though no single test is
common.

## Reference pattern

```csharp
await LoadAwareWait.UntilAsync(
    "job 'daily-sales' to become terminal",
    cancellationToken => client.GetJobAsync("daily-sales", cancellationToken),
    job => job.Status is "Completed" or "Failed",
    TimeSpan.FromSeconds(15),
    pollInterval: TimeSpan.FromMilliseconds(200),
    describe: job => $"status={job.Status}");
```

Use a deliberate bounded observation window only for a negative assertion, TTL/lease behavior, or
an upper bound with a wide discriminating gap. Annotate reviewed exceptions with
`flaky-delay-ok`, `flaky-time-bound-ok`, or `flaky-wait-budget-ok` and a concrete reason.
`scripts/check-flaky-test-delays.mjs` enforces these rules in CI, including bare deadline loops and
waiting helpers.

## Closure evidence (v0.19.0)

`scripts/Measure-TestWaitDistribution.ps1` repeated the historically sensitive Orchestrator and
Portal slices three times under two concurrent CPU-load workers on 2026-08-09. All six lane runs
passed. The raw JSONL, per-run logs, and generated JSON/Markdown summary are reproducible build
artifacts under `artifacts/test-wait-evidence/<timestamp>` and are intentionally not committed.

| Condition family | Samples | p95 | Maximum | Baseline budget |
| :--- | ---: | ---: | ---: | ---: |
| Scheduler mock invocation | 27 | 64 ms | 82 ms | 10 s |
| Portal startup validators | 6 | 0.3 ms | 0.3 ms | 15 s |
| Portal audit/token maintenance | 6 | 1.05 s | 1.05 s | 15 s |
| Subscription completion history | 3 | 532 ms | 532 ms | 15 s |
| Portal execution terminal state | 6 | 1.04 s | 1.04 s | 60 s |
| Process exit observation | 3 | 0.4 ms | 0.4 ms | 10 s |

The baselines therefore remain unchanged. They have substantial measured headroom, while the
bounded calibration protects a genuinely saturated ThreadPool without making ordinary failures
slow.

The first loaded run also exposed a real harness isolation bug: `SchedulerServiceTests` used the
machine-wide production throttle database. Each test instance now receives a private temporary
SQLite throttle store. The subscription trigger tests were also moved onto signed Admin identity
assertions so they exercise the production per-object authorization boundary instead of the legacy
API-key principal.

## Hosted-service lane decision

`HostedServiceLaneTests` starts the complete Portal `IHostedService` pipeline; ordinary Portal tests
remove that pipeline. It now carries `Category=HostedServices` and runs in the dedicated
`portal-hosted` process. The `portal`, `full`, and `release` lanes still run it, but in a separate
invocation after the ordinary Portal suite. This preserves coverage while removing unrelated xUnit
class load and shared background-service state from its startup/shutdown observations.

## History and outcomes

- **v0.22.0 — Windows Chromium loopback mitigation:** the test browser backports
  [Playwright's accepted mitigation](https://github.com/microsoft/playwright/pull/43605) for
  intermittent TCP port-allocation failures. Windows launches disable `TcpPortRandomizationWin`.
  One probe reads the pinned driver's effective feature list; the final launch preserves that list
  in a single switch. Other platforms keep their defaults. No request retry or assertion timeout
  changes. A real-browser regression checks every original disabled feature and other fixed switch.
  Local stress completes 1,600 default page loads without reproducing the error; its occupancy
  safeguard truncates later comparison arms. This does not establish the historical hosted
  cause. At proposal `fbcbccf85`, [CI](https://github.com/etl-sql/ETL-SQL/actions/runs/41267322023),
  [second inventory](https://github.com/etl-sql/ETL-SQL/actions/runs/41268947571) and
  [third inventory](https://github.com/etl-sql/ETL-SQL/actions/runs/41270889034) each pass all
  557 methods / 1,016 cases without retries, skips or overlapping shards. This establishes
  consecutive hosted stability for the mitigation, without establishing every historical
  timeout's cause. The [development evidence summary](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/release-process-development-2026-11-01.json)
  retains original run identities and receipt hashes. Raw probes and shard audits:
  `release-validation/current-ci-review/`.
- **v0.22.0 — missing-chart timeout evidence:** CI `41205139235` times out waiting for the
  missing-chart message in shard 3. The plain locator wait did not capture a snapshot. It now
  retains the existing bounded, sanitized request history and own-process resource counts before
  teardown, then rethrows the original exception under the same timeout. A controlled missing-element
  regression covers HTTP failure history, caller identity and token removal. The original test and
  its 23-case class pass locally, which does not explain the hosted failure. Retained baseline and
  follow-up evidence: `release-validation/current-ci-review/`. No retries or timeout increases were added.
- **v0.22.0 — Studio startup and reload evidence:** hosted Portal-shard rehearsal `40609095598`
  on `c9003c12dfb5d8d7914f0bc7b6a32e4e9da58227` includes two startup timeouts in
  `StudioPersistenceTests` and one empty editor read after reload. Existing snapshots cover failed
  navigation, but successful document navigation can still leave a failed module or startup API.
  Studio persistence now waits for its requested active report and editor text. Failed condition
  waits and script transport failures retain bounded process/transport/HTTP evidence, with URL
  credentials, queries, fragments and response bodies excluded. Three controlled browser probes
  fail against the previous helper and pass with this behavior; the full focused slice passes
  32 cases. The hosted cause remains unproven. A local baseline passes all three hosted cases but
  separately records a dataset-picker timeout after which Users appears in the failure text.
  Original failures and recovery: `release-validation/studio-hosted-failures/`.
- **v0.22.0 — desktop dataset-picker schema work:** the existing picker regression fails both in
  a 335/336 baseline shard and in isolation. Bounded request timings show completed analysis calls
  followed by a schema request that outlasts the 15-second wait. Constructing each MOCKDB source
  eagerly generated the million-row fixture even for declared-schema lookups. Row initialization
  is now deferred and shared; declared metadata does not start it. The same picker passes in about
  three seconds, or five seconds with a private empty schema cache, alongside all 33 focused browser
  cases and 31 connector cases. Initialization
  regressions cover concurrent/cancelled readers, metadata fallback and truncation before reading.
  They also expose and fix a P0: completed failed seeding could return partial rows. Failed seeds
  now reject reads with a sanitized error. Hosted verification of this source change remains open.
- **v0.15.0:** Eight scheduler tests used a fixed 500 ms delay before positive assertions. They
  moved to condition polling. A cluster-lock failure was separately diagnosed as a production
  lock-release defect and fixed with bounded release retry and ownership verification.
- **v0.17.0:** Process timeout/cancellation tests widened the discriminating gap to a 120-second
  child versus a 60-second upper bound. The concurrent Portal snapshot case remained an observable
  SQLite connection-lifetime investigation rather than receiving a retry.
- **v0.18.0:** The subscription failure scenario and missing dataset-key startup validator exceeded
  fixed wall-clock expectations only under full-suite load. Both now use the shared observable wait;
  the hosted-service suite also moved to its own process.
- **Browser fixture startup:** A separate alternating whole-assembly failure was traced to the
  machine-wide security-event SQLite outbox. Browser factories now use isolated outbox paths and a
  shared collection fixture, preserving a useful reminder that cross-process local database paths
  are part of test and deployment isolation.
- **v0.21.0 — Portal journey dependencies:** The Orchestrator page's new activity requests exposed
  a missing backend in the shared journey fixture: console checks received 503 responses from an
  unconfigured proxy target. `PortalJourneyFixture` now starts an isolated real Orchestrator and
  routes the Portal's authenticated client to its HTTP test server. It disables scheduler loops,
  starts the service before the Portal, and disposes the Portal before the service. Console checks
  retain their assertions and use the existing network-idle wait without an extra fixed sleep.
- **v0.21.0 — FTP fixture readiness:** `FtpIntegrationTests.ValidCredentials_ListRoot_Succeeds`
  was refused once in CI and once in four cold local starts, even after the fixture waited for the
  mapped control port. An open port only proves Docker's proxy accepts; the daemon, and on a cold
  start the passive data ports, were not yet forwarding. The fixture now waits with
  `LoadAwareWait` until it can sign in and list the root over a passive connection. That passed
  seven cold starts in a row.
- **v0.21.0 — Studio editor reads after a tab switch:** the keyboard journey and the private-draft
  journey read `editorInstance.getValue()` right after the document became active. On the slower
  Windows runner, the read landed before the text reached the editor and saw `""`. Both now wait
  for the editor to hold text before comparing it exactly. Neither reproduced locally in repeated
  runs.
- **v0.21.0 — sandbox stories sampled mid-mount:** `SandboxStoryTests.EveryStoryAndFixture_MountsWithoutThrowing`
  failed once in CI run 39075735144: `policy-authority-admin/unavailable mounted nothing into the
  stage`. The test slept 150 ms plus 250 ms, then counted the stage's children. That story awaits a
  module import and an API load before rendering, which outlasted the sleeps on a loaded runner.
  The sandbox shell now counts pending mounts on `#stage[data-mounts-pending]`, and the test waits
  with `LoadAwareWait` until it is `0`. Waiting for the mount to finish exposed a real story bug the
  sleeps had hidden: `data-quality-queue/rows-replaying` dispatched a non-bubbling `change` to a
  listener on the queue root, so its mount never finished. The event now bubbles. All 264 sandbox
  story tests pass.

- **v0.19.0 — the browser lane fails as a whole under gate load, and says nothing useful when it
  does.** Inside the release gate, after roughly forty minutes of other lanes, the lane reports
  **178 failed / 53 passed of 231**, every failure identical: `The server has not been started or no
  web application was configured`, thrown from `PortalBrowserFixture.InitializeAsync` line 28. That
  is *one* host that failed to start, reported 178 times, and it names none of the real conditions —
  the same shape that has already produced a wrong root cause more than once.

  The lane's content is sound. Run on its own it is **231/231** in Debug and **230/231** in Release,
  and the single Release outlier —
  `RoleJourneyTests.EachRole_IsOfferedExactlyTheSurfacesItCanUse`, a page error caught by
  `Assert.Empty(session.PageErrors)` — passes **5/5** when re-run alone. Configuration is not the
  variable: isolated Release passes. Free memory is a contributor but not the whole story; the
  cascade reproduced with 12.6 GB free after Docker's WSL VM was shut down.

  **The reusable lesson is about the instrument, not the tests.** A fixture whose failure is
  broadcast to every test in the assembly, stripped of its cause, converts one diagnosable problem
  into 178 undiagnosable ones and invites exactly the wrong root cause. Repairing that — surfacing
  the real startup exception, and not running every test class against one shared Portal, admin
  account and sign-in gate — is slice 3 of *Code Stability* in [`ROADMAP.md`](../../ROADMAP.md).
  Until then, treat a whole-assembly `PortalBrowserFixture` failure as an instrument reading and
  re-run the lane in isolation before believing anything it says about the product.

- **v0.19.0 — a connector's own timeout option is not a wait.**
  `KafkaIntegrationTests.KafkaDataSource_ProduceAndConsume_RoundTrip_Success` produced two rows,
  read once with the data source's `TIMEOUT_MS = 3000`, and asserted `NotEmpty` on the result. On a
  loaded CI runner the consumer's group join, partition assignment and offset reset can consume that
  entire window, so the single read returned nothing and the test failed in *exactly* three seconds
  — the timeout, not the broker. It passed everywhere else, including a full local Docker
  integration run.

  The lesson is that a timeout **parameter passed to the code under test** reads like a wait and is
  not one: it bounds one attempt, and the assertion still runs against whatever that attempt
  happened to see. The read is now inside `LoadAwareWait.UntilAsync`, waiting for the observable
  condition — both produced rows readable — which is not the same as retrying a flaky assertion: a
  read returning one row of two is polled again, and a broker that never delivers still fails, with
  the last observed state named. Worth checking wherever a test hands a `TIMEOUT_MS`, `poll`, or
  `wait` option to a connector and then asserts on a single call.

- **v0.20.0 — the wait-shape audit, and what it found.** All four v0.19.0 shapes were swept across
  the whole test tree, not only the browser lane: `TIMEOUT_MS` handed to code under test, a retry
  catching the wrong exception type, an assertion racing a first health probe, and presence-only
  waits. The first three are closed as classes — each had one instance, each is fixed, and the
  remaining lookalikes are deterministic (a mocked Kafka consumer, an `AlwaysHealthyHandler` stub).

  **The reusable lesson is how to tell a presence-only defect from a lookalike.** Three Studio
  journeys click *apply* and then check a filter value, but wait only for the
  `ETL-SQL-STUDIO-FILTER` marker — the MAPPINGS shape exactly. They are nonetheless correct, because
  `DesignerQueryFilterService.BuildCategorical` returns `null` for empty values, so the apply click
  writes no marker at all and the marker cannot appear before the value lands. A wait is presence-only
  when its predicate names a *container* and some earlier interaction can fill that container alone;
  reading the predicate is not enough to know that, and the answer is in the code that writes it.

  Two outcomes worth keeping. `StudioPaginatedJourneyTests` rewrites the script and then waits on
  `!includes('SOURCE = (SELECT')` without ever having asserted that text was present — a negative
  wait is satisfied by a script that never contained it, so the step would go quiet rather than red
  the day it stopped applying. It now asserts the premise first. And
  `SchedulerServiceTests.LegacyUnboundJob_DoesNotWriteTenantUsage` *looks* vacuous — it waits for
  `LogJobEndAsync` while the `SaveTenantUsageAsync` it forbids runs later, in the attempt's `finally`
  — but removing the tenant guard from `SchedulerService` makes it fail, so `Stop()` drains the
  in-flight attempt and the barrier holds. Mutating the product is what settles these; reading the
  ordering is what raises them.

- **v0.20.0 — the browser lane's Portals are split, and the cascade now reproduces locally.** The
  lane no longer runs every class against one Portal. Five themed collections each own a Portal, and
  therefore their own SQLite databases, script root, seeded administrator and forced first-run
  password change: `studio-authoring`, `studio-surfaces`, `portal-journeys`, `portal-admin` and
  `sandbox-stories`, alongside the existing Portal-less `detail-surface`. This is safe because
  `PortalWebFactory` already gives each instance its own `portal_test_<guid>` directory, so two live
  hosts share no files, and it costs about 21 seconds on a five-minute lane.

  **Containment was verified rather than assumed.** Making `SandboxStoryFixture` throw on startup
  failed 60 tests — all of them in `SandboxStoryTests`, each naming the injected cause — while the
  other four groups ran and reported normally. Before the split the same failure was 178 tests
  reporting a message that named nothing.

  During the initial split the startup race still reproduced locally, including a contained
  failure of all 70 portal-journey tests while the other groups passed. CreateHost returned without
  throwing, then CreateClient found a TestServer whose Application had not yet been assigned.

- **v0.21.0 — wait for each host's own startup signal.** The builder supplied to the browser factory
  is a DeferredHostBuilder. Both built hosts share its completion source: after Kestrel starts,
  Start() on the TestServer host can return before that host has started. PortalBrowserFactory now
  waits for each host's ApplicationStarted signal with a named timeout. Async teardown stops
  Kestrel before deleting the shared test files.

  The repaired browser lane passed 580 tests without skips. After the latest Portal-module changes,
  affected Portal journeys passed 26 tests and sandbox stories passed 69. The ordinary Portal lane
  passed 1,352 tests; its separate hosted-service lane passed six. Commands and TRX evidence belong
  under artifacts/section1; the final release still reruns the lanes against its complete source.

  Scoped connector-registry tests now capture the previous registry before invoking a constructor
  that publishes globally. The scope restores it on disposal and if construction throws. The
  focused dialect/suggestion run passed 30 tests, including both restoration regressions.


- **v0.21.0 — green slices are not a green lane.** The first full Portal and browser runs after a
  schema rename found 21 and 3 failures behind per-slice evidence that was all passing. Three of
  the shapes do not announce themselves as naming errors: a command interceptor matching the old
  `INSERT INTO` text never fires, so its test fails as a 10-second timeout; an assertion over
  captured SQL fails as an empty collection; and a Playwright route glob written for a replaced
  URL stops intercepting, so a failure-state test exercises the success path. After a rename,
  search the tests for raw SQL, interceptor string matches, and route globs before reading a
  timeout as load.

  Two browser journeys each timed out once in a full lane and passed alone. Both were recorded as
  probable load. Both were product defects.
  `AdminSubscriptionsPageTests.Subscriptions_ParametersPagingStatusAndDeletePersistThroughTheNativePage`
  timed out waiting for a page-one row after clicking Previous. Run alone in a loop it failed about
  one time in ten, and a dump of the page showed page one loaded but in an arbitrary order: the
  administrator catalog sorted and searched on `Subscription.Recipients`, which is encrypted at
  rest. The database was ordering ciphertext, so the journey's subscription landed on page two
  whenever its ciphertext sorted last, and a search by recipient could never match. The catalog now
  sorts by report, name, and id and matches recipients after decryption
  (`AdminSubscriptionCatalogTests`).
  `StudioStewardshipJourneyTests.Certifies_TheStewardshipFixLoop` timed out the same way and is now
  explained (2026-10-10): it was a product defect, not load. A governance tab opened while the
  reload after a scan was in flight was drawn as "Loading governance data…" and never redrawn. The
  journey's wait for the scan was satisfied by the previous scan's line, so its click landed in
  that window whenever the scan was quick. The page now redraws when that reload finishes
  (`Governance_ATabOpenedWhileAScanReloadsIsDrawnWhenTheReloadFinishes` holds the read to prove it)
  and the journey waits on its own scan response.

  **The reusable lesson: "once, under load, passes alone" is not a diagnosis.** Neither failure
  was reproduced by rerunning once. Each was found by looping the single test until it failed and
  making the failing wait print what the page held. A failure rate near 1/N for a fixture of N
  rows points at ordering; a wait stuck on a loading banner points at a click inside a read.
  One failure is explained in mechanism but not confirmed. `SubscriptionIntegrationTests` failed in
  two filtered Portal runs on 2026-10-10: two tests in one, ten of sixteen in the other, each after
  about 17 seconds, which is the 15-second wait for a triggered job's history. The failure text was
  filtered out of both runs and the failure did not recur in eight later runs, so there is no
  message to read. The runs were slow (4m34s and 5m14s against 2m39s to 3m20s), but ten 17-second
  timeouts account for that by themselves; slowness is not evidence of load.

  Reading the trigger path found the one way a trigger can answer `202` and leave no history row:
  an Orchestrator node that judged itself overloaded accepted a manual trigger and then dropped
  the run without a word. That is a product defect whatever caused these failures. The node now
  refuses the trigger with `503` (`OverloadedNode_RefusesAManualTriggerInsteadOfDroppingIt`,
  `TriggerOnAnOverloadedNodeIsRefusedAndRecordsNoRun`).

  Two things can make a test host's node judge itself overloaded. The first was a second defect:
  the first CPU sample after start-up spans under a millisecond, where one clock tick of processor
  time on two threads reads as 100% of every core. A probe measured it at 1 to 5 fresh monitors in
  100 with one to four busy threads on 24 cores; it is fixed
  (`Capture_FirstSampleAfterStartUp_DoesNotReadAFewBusyThreadsAsAnOverloadedNode`). It lasts one
  second, and these tests trigger roughly two seconds after their host starts, so it probably did
  not cause these failures. The second is host memory at or above 95%, which the real monitor
  reads from the machine. It would persist across consecutive tests, which fits ten failures in one
  run, and a consumer gate and a second session were using the machine that day. Nothing measured
  it at the time.

  **What a recurrence will now show.** The trigger helper prints the response body, so an
  overloaded node fails the test at the trigger with its reason instead of at a history timeout.
  If that message appears, give `OrchestratorWebFactory` the fixed capacity reading that
  `PortalWebFactory` already has. If a history timeout appears with a `202`, this explanation is
  wrong and the search starts again from that log.

  **A fixed wait around a full preparation is outgrown, not flaky.** The first CI run after 56
  commits (2026-10-11) failed three checks that had passed locally. Two had a known cause. The
  extension's unit test for the offline bundle runs `test-runtime-bundle.mjs`, more than a dozen
  full preparations in child processes, under the default five-second test timeout; it already takes six
  seconds on a fast machine. The watcher check in `test-asset-generation.mjs` allowed fifteen
  seconds for two preparations on a runner where the whole consumer gate took twice as long as it
  does locally. Both waits had been right when there were fewer TypeScript owners to compile. The
  first now has a timeout sized for what it runs; the second measures one preparation and waits ten
  of them.

  The third needed its own message first. `test-service-capacity-smoke.mjs` reported that a
  0.2-second workload against a local stub breached its criteria without saying which. Once it
  printed the breach, the next failure read `p95 3325.01ms > 2000ms` for the Orchestrator step, in
  a run where the consumer gate took 22 minutes against 8 locally. I took that for the runner being
  slow and raised the ceiling. That was wrong, and the next run said so: with latency out of the
  way the same check failed on a missing process-memory sample.

  Both came from one defect in the driver. On Windows it sampled process metrics by running
  `powershell.exe` synchronously. That froze the event loop that sends and times the workload's
  requests for as long as PowerShell took to start, so each sample added its start-up time to a
  request's latency; and when start-up passed the call's five-second limit, the sample was lost.
  Measured locally against the stub, the Orchestrator step reported a p95 of about 300 ms before
  the fix and under 1 ms after it, with the same request to the same stub. Any Windows capacity
  run with process sampling was reporting latencies that included its own instrument. The sampler
  is now asynchronous, the ceiling is back at 2,000 ms, and the smoke run fails if the sampled
  step's p95 against the stub exceeds 100 ms.

  The lesson: a slow runner was the comfortable explanation and it fitted the first symptom. The
  second symptom did not fit it, and a measurement on a fast machine showed the same inflation.

  **Open: the browser lane on the Windows CI runner.** Three CI runs on `release/v0.21.0` gave three
  different results: one sandbox journey timed out after 20 seconds (2026-10-08), all tests passed
  (2026-10-11, `90de4963d`), and two failed (`3c7d89195`). The same commit range passes 929 of 929
  locally and in a clean worktree. In the last run one navigation failed in 54 ms with
  `net::ERR_NO_BUFFER_SPACE`, which is Windows refusing a socket for lack of buffer space or ports,
  and a reader sandbox page never reported ready while its folder tree still said "Loading". Both
  fit one cause, requests that could not be made, but only the first is shown by the log. The run
  took 19 minutes against 13 locally. Not yet known: whether the runner is short of memory or the
  lane is leaving sockets open. No wait was lengthened and no retry was added. The next step is to
  record failed requests and the process's handle and socket counts when a navigation fails.

  Recurred 2026-10-17 at `512103744`: one of 986 failed after 12 minutes,
  `SandboxStoryTests.AdminGroups_SupersededMembershipReadCannotRenderUnderAnotherGroup` navigating in
  72 ms. That was the only socket error in the run; the other 985 passed. Still open, with the same
  next step.

  Two further runs the same day: one passed all 929, and one failed a single test in teardown.
  `OrchestratorWebFactory.DisposeAsync` deleted its temporary directory while `etlsql.db` was still
  open (`ScheduledJobActivityBrowserTests.TriageUsesRealDurableEvidenceAndReportsPartialProxyReruns`).
  Five runs, four different outcomes, none reproduced locally.

  Recurred 2026-10-18 at `b825b8667` (run 39129348670): one of 986,
  `SandboxStoryTests.LineageCatalog_MalformedRowsClearExportAndEditedFiltersInvalidatePendingHistory`,
  `net::ERR_NO_BUFFER_SPACE` navigating in 70 ms. The other 985 passed. Still open; deferred to the
  next release's dedicated flaky-test work.

  The next run (`7141a5df3`, run 39131831664) failed a different single test, 21 minutes in:
  `DesktopStudioJourneyTests.AuthenticatedDesktopHosts_AuthoringShutdownRelaunchAndProjectWindows`
  waited 10 s for the first host's `ApplicationStopping` after "Exit Without Saving" and timed out.
  It passed 3 of 3 locally the same day (9–11 s each). New, not yet diagnosed; same deferral.

  **v0.22.0 investigation:** an aborted final heartbeat reproduces that shutdown wait timeout in
  the desktop browser journey. The shell awaited the heartbeat before requesting shutdown, even
  after the user confirmed a forced exit. Confirmed forced exits now send the shutdown request
  without that heartbeat. Ordinary exits still refresh dirty state, including when the server's
  last heartbeat said dirty and the browser has since saved. The deterministic regression fails
  before the change and passes after it; the original desktop journey and the sandbox's
  discard/cancel confirmation also pass locally. Shutdown-wait failures retain the existing bounded
  transport/resource snapshot. The [original job log](https://github.com/etl-sql/ETL-SQL/actions/runs/39131831664/job/117688413031)
  records only the wait timeout, with no failed-request detail, so it cannot establish that a
  heartbeat failure caused that hosted incident. **Closed 2026-11-16 (#93):** from the fix
  (`61a7df60f`, 2026-10-24) to the release, 82 `release/v0.22.0` CI runs had 234 first-attempt
  Portal Browser Journey shard passes and 29 failures, none of them this test.

  The release candidate's first CI attempt (`cd1770eac`, run 39143534977) failed single browser
  tests on timeouts; the rerun of the failed jobs passed. Same deferral.

  The release push to `main` (`53a3343d4`, run 39156281594) failed one of 986:
  `ScheduledJobActivityBrowserTests.ReadGrantsLimitRowsAndCountsAndRevocationClearsThePage` timed
  out after 30 s waiting for navigation to `**/index.html`. The rerun of the job passed. Same deferral.

  The teardown failure has a cause. That journey is the only one in its class that triggers a real
  run through the Orchestrator, and a triggered run is a detached task. In the service,
  `OrchestratorHostedService` waits for such tasks at shutdown. The fixture removes every hosted
  service to keep the scheduling loop quiet, which removed the wait as well, so the run could
  still be writing its history when the directory was deleted. The pool was not the problem: every
  connection to that file uses the same connection string, and it was being cleared. The lock only
  exists while the run is inside a store call, so it cannot be staged; the regression test asserts
  the property that prevents it instead
  (`Dispose_WaitsForATriggeredRunBeforeDeletingItsDirectory` fails without the wait, with a run
  still active after disposal). `OrchestratorWebFactory.DisposeAsync` now stops the scheduler
  first, and a failed delete reports how many runs were still active and which files remained.
  The lesson: removing hosted services from a test host also removes their shutdown work.

  The run after that fix failed the same journey inside the test, and the page said why: the
  notice read "0 of 2 jobs triggered. Not triggered: triage-missing, triage-quality." The
  Orchestrator had refused the trigger. That is the overloaded-node refusal described above for
  `SubscriptionIntegrationTests`, arriving the way that passage said it would: as a refusal at
  the trigger, not a history timeout. `OrchestratorWebFactory` used the real capacity monitor,
  which reads the machine's memory and the test process's CPU, on a runner also driving a
  browser. It now has the same fixed reading as `PortalWebFactory`; tests about overload replace
  it. This is the first observation that supports the memory-or-CPU explanation for the October
  failures, and it is one observation: the notice names the refused jobs, not the reason.

  With that pinned, the next run failed a third way: `SignInAsync` waited 20 seconds for
  `index.html` and timed out, one minute into the lane, as a role journey had on 2026-10-08. A bare
  timeout cannot tell a refused sign-in from a library page still loading on a starved runner, so
  the helper now reports the URL and the page text when it gives up. Its wait is unchanged.

  **v0.21.0 FTP failure: `FtpIntegrationTests.ValidCredentials_ListRoot_Succeeds` in the Docker lane.** It failed in
  2 ms with "Failed to connect to host" in three runs on 2026-10-11 and passed in the two before
  them, while the other FTP tests in the same class passed each time. A 2 ms refusal means nothing
  was accepting on the mapped port when that test, the first to run, connected. The fixture waited
  for port 21 to listen inside the container, which does not mean the host mapping is forwarding
  yet. It now also waits for the mapped port from the host. This is a reading of the fixture and
  the log, not a reproduction: the Docker lane was not run locally, and why it began failing on
  that day is not known. The image is pulled as `latest`.

  The run after that fix passed the FTP test and failed a different one in the same lane:
  `Service_ExecutesScheduledJob_AgainstDockerService` read the job the moment its history row
  showed completion and found `lastRun` still empty. The scheduler writes the completion row, then
  the run's metrics, and only then the job's last and next run, so the read was racing those
  writes. The test now waits for the job to carry both values, as
  `JobSchedulingIntegrationTests` already did for the same reason.

## Docker follow-up closure (v0.22.0)

Reviewed the retained GitHub job logs on 2026-10-24. These three consecutive CI run numbers on
`release/v0.21.0` each executed the full Release integration lane. Counts below are passed/failed/skipped.

| CI Docker job | Candidate | Engine integration | Portal integration |
| :--- | :--- | :---: | :---: |
| [247](https://github.com/etl-sql/ETL-SQL/actions/runs/39131831664/job/117688413174) | `7141a5df3390178c5aa3b81a9b6dc6eebd52d280` | 224 / 0 / 0 | 63 / 0 / 0 |
| [248](https://github.com/etl-sql/ETL-SQL/actions/runs/39137736693/job/117705594862) | `e26936db7e6aa07ec90901f3e48fa2d97a647578` | 224 / 0 / 0 | 63 / 0 / 0 |
| [249, original attempt](https://github.com/etl-sql/ETL-SQL/actions/runs/39143534977/job/117722627004) | `cd1770eacd17b988c57b96c6f398af45093ada9a` | 224 / 0 / 0 | 63 / 0 / 0 |

Every checkout contains the mapped-port wait (`c7586fe26`), passive sign-in/list readiness
(`5344e3e6a`) and scheduled-job last/next-run wait (`373cdf980`). The FTP fixture, FTP integration
tests and platform Docker integration tests are unchanged through this review. The frozen lane
selects `Category=Integration` in both projects; both named regressions are ordinary facts in that
category. The original workflow retained console summaries, so these are full-lane results rather
than individual TRX timings.

Run 249 retried its browser job. Its later Docker job ID has the original execution timestamps and
a decoded log identical to the first attempt, so it counts once. Later completed Docker executions
in CI 251 and 254 also passed; [CI 258 at the current base](https://github.com/etl-sql/ETL-SQL/actions/runs/39171524120/job/117805403570)
passed the same 287 cases without skips. Cancelled executions do not add successful samples.

The [historical evidence record](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/flaky-docker-stability-2026-10-24.json)
retains candidate identities, original job links, log hashes and limitations. This closes the FTP
and scheduled-job stability follow-up. It does not certify the eventual release candidate or prove
that a timing defect can never recur. The browser transport and desktop exit investigations remain open.


## Browser navigation failure diagnostics (v0.22.0)

Transport failures may never produce an HTTP response, so the existing browser session's 4xx/5xx
history cannot explain `net::ERR_NO_BUFFER_SPACE`. Each browser context now records up to 100
transport failures separately. Records include timestamp, method, resource type, navigation flag,
sanitized URL and Chromium error code. User information, query strings and fragments are removed;
request headers, bodies and raw provider messages are never collected.

`GotoWithDiagnosticsAsync` and `WaitForURLWithDiagnosticsAsync` preserve Playwright options,
responses and original exceptions, collecting diagnostics on failures. Failed navigation requests
also trigger collection, including on additional pages or click-driven navigation. Collection is
bounded to eight snapshots per context and a four-second collection budget. A failed process lookup
retains the test host and an explicit unavailable reason. Diagnostic errors cannot replace the
original navigation failure.

Snapshots identify only the test host and processes reported by that Chromium instance's
[`SystemInfo.getProcessInfo`](https://chromedevtools.github.io/devtools-protocol/tot/SystemInfo/).
Windows snapshots collect handle counts and per-owner-PID TCP/UDP endpoint counts for both IPv4 and
IPv6 using [IP Helper TCP tables](https://learn.microsoft.com/en-us/windows/win32/api/iphlpapi/nf-iphlpapi-getextendedtcptable)
and [UDP tables](https://learn.microsoft.com/en-us/windows/win32/api/iphlpapi/nf-iphlpapi-getextendedudptable).
Addresses and ports are discarded. An exited/inaccessible process or unavailable table is recorded
explicitly; unsupported platforms do not report fabricated socket counts.

`Test-BrowserShard.ps1` puts JSON snapshots in its retained evidence directory's
`navigation-diagnostics/` folder. Records carry candidate/run/attempt/shard identity when available,
plus the navigation wrapper's caller name. Direct test runs can set `ETLSQL_BROWSER_DIAGNOSTICS_DIR`;
the default is `TestResults/navigation-diagnostics/` under the test output directory. Synthetic
diagnostic tests retain their deliberate-failure snapshots under `diagnostic-tests/`.

This instrumentation does not establish the cause or fix the Windows CI flake. Capture the next
hosted failure, correlate transport errors and process resource counts with its TRX, and retain
consecutive-run evidence before closing the TODO.

Future timing incidents belong in this document only when they add a reusable lesson. Per-run
diagnostics belong in generated evidence, not a new release-specific tracking file.
## Release-candidate flakes and supervised reruns (v0.22.0)

These failures on 2026-11-03/04 candidates are intermittent on unchanged code. A green rerun does not
close them; the table under "Root causes found (2026-11-09)" records which are fixed.

| Test | Failure | Job |
| :--- | :--- | :--- |
| `StudioPerformanceBudgetTests.CanonicalStudioFixture_StaysWithinPlatformBudgets` | Studio startup measured 5757.64 ms; budget is 5000.00 ms | [Release Certification 41710847926, Portal Browser Journey (1/3)](https://github.com/etl-sql/ETL-SQL/actions/runs/41710847926/job/126181482465) |
| `StudioDocumentLimitJourneyTests.PortalRateLimitedAnalysisExplainsStaleDiagnosticsAndRetriesTheKeptBuffer` | Locator expected to contain text 'Previous diagnostics are stale' | [Release Certification 41710847926, Portal Browser Journey (2/3)](https://github.com/etl-sql/ETL-SQL/actions/runs/41710847926/job/126181482741) |
| Source preflight `test-workflows` | FAIL test-workflows (60.0s): the preflight per-check watchdog | [CI 41676267442, Source preflight](https://github.com/etl-sql/ETL-SQL/actions/runs/41676267442/job/126057603643) |
| `PortalBrowserFixture.SignInAsync` (first sign-in of a collection, in `StudioPersistenceTests.ConnectionWizard_UsesProductionRegistryAndInsertsParserValidMockDb`) | Timeout 20000ms exceeded waiting for `#changeForm` to be visible; the next test took 19 s. Passed on 2026-11-03 rounds 4 and 5 with no Portal change | [CI 41744076759, Portal Browser Journey (3/3)](https://github.com/etl-sql/ETL-SQL/actions/runs/41744076759) |
| `SandboxStoryTests.Studio_FilterPane_RendersCategoricalNumericAndDateControls` | `[data-filter-sidebar] [data-filter-min='total_amount']` not visible within 5000 ms; passed when rerun alone. 2026-11-09 | [CI 42660977082 attempt 1, Portal Browser Journey (2/3)](https://github.com/etl-sql/ETL-SQL/actions/runs/42660977082/job/129314627170) |

That 2026-11-09 failure also exposed a defect in `scripts/Test-BrowserShard.ps1`: the in-shard retry
passed, but the shard failed anyway with "Browser shard result verification failed." The retry runs
through `Process.Start`, which never updates `$LASTEXITCODE`, and the result verifier runs no native
command, so the check after it read the first run's failed exit code. A browser shard whose flake
cleared on retry therefore always failed. The driver now clears the code before verification.

The Release Candidate Supervisor (`.github/workflows/candidate-supervisor.yml`) reruns a failed job
once when its log matches one of these signatures in
`scripts/lib/candidate-failure-signatures.mjs`. This is a job-level rerun on unchanged inputs, not a
retry inside the test, so the policy above still applies to the tests themselves. Each supervised
rerun appears in the supervisor's run log. Record new occurrences here. A second failure of the
same job on the same candidate is treated as a defect.

### Root causes found (2026-11-09)

A scan of 207 runs from 2026-11-03 to 2026-11-09 found every intermittent failure below. Each
fix was checked by making the failure happen on purpose first, unless the row says otherwise.

| Failure | Root cause | Fix |
| :--- | :--- | :--- |
| `StudioPerformanceBudgetTests` startup over 5000 ms | One sample per run; a single slow start on a shared runner failed it. Twelve CI runs peaked at 3027 ms. | `69d9fd5f2`: the budget applies to the median of three fresh rounds |
| `StudioDocumentLimitJourneyTests` "Previous diagnostics are stale" | Studio retries after Retry-After (2 s) and clears the message on success; a slow test looked after the retry. A 2.5 s pause failed it every time. | `031d71d0b`: the retry is held until the test has seen the stale state |
| `SandboxStoryTests.Studio_FilterPane…` | A script change makes Studio re-sample 400 ms later; the story mock answered with untyped rows, so the numeric filter vanished. It failed every time once that re-sample was awaited. | `9da165c03`: the story keeps its typed sample; the test waits for the re-sample |
| `LedgerBackedSandboxAdmissionControllerTests` heartbeat and lost fence | Fixed sleeps (150 ms, 450 ms) and a 3 s guard raced SQLite renewals on a slow runner. | `5b8d29b11`: condition polling with a 30 s hang guard |
| `PortalReaderJourneyTests.TwoReaders…` | The report frame loaded the runtime under a second URL, so every report rendered twice and the late render closed the open menu. | `678770d9b` |
| `StudioInteractionJourneyTests` drill-down and Ctrl+click | Forced clicks on bars still being drawn; state read once after an action. | `b0e05b498` |
| `ExternalJoinTests.OversizedPartitionsAreRewrittenAsNativeBatches` | The partition count depended on the string hash seed. | `bdcf9ac46` |
| MSI preflight: every pwsh check aborts | All pwsh processes share one multicore-JIT startup profile; once it is corrupt every later pwsh aborts. Hand-corrupting it reproduces the abort. What corrupts it on the runner was not reproduced. | `de65ec028`: checks run with `DOTNET_MultiCoreJitMinNumCpus=100000`, so pwsh never reads or writes the profile |
| Preflight `test-workstation-certification-driver` | The fixture read the clock twice; a phase completed 1 ms after its state was generated is rejected. A forced 2 ms gap failed it every time. | `ec75ab073` |
| Preflight `test-workflows` at 60.0 s | Not slow code: across 39 CI preflights its median was 47.5 s and two other checks reached 55 s, against a 60 s deadline. | `2e15fbc36`: the deadline is 180 s, a hang guard |
| Browser shard fails after its retry passed | `$LASTEXITCODE` kept the first run's code (see above). | `cd6870b93` |
| CI red after an engine shard's retry passed (CI 43302334001, shard 7) | `test-lane.ps1` recorded the flake in `flakyMethods`, but `Merge-EngineCoverage.ps1` still rejected the first `Failed` result. Replaying that run's artifacts reproduced it. | `a882240cd`: the merge accepts a listed method only when every case passed in the shard's retry TRX, and lists it in `flakyTests` |
| `SandboxAdmissionReconciliationServiceTests.AbandonedQueueEntryIsReclaimedWhileALiveWaiterKeepsItsPlace` (expected 1 cancelled, got 2) | The sweep used the clock after the live waiter's poll, against a 200 ms horizon; a runner stall over 200 ms aged the live waiter out too. | `51931f4f7`: the sweep runs as of the moment before the poll |

Instrumented, root cause not yet found. Each now fails with the state needed to diagnose it:

- `ReportLibrarySandboxTests.TheFolderTreeShowsSubfoldersAndOpensThemByMouseAndKeyboard` (CI 42609393604): no
  reproduction in 80 local runs, including under full CPU load. `3fcdacd27` reports visibility, the
  view transition, the page text and the reader mock's calls.
- `PortalBrowserFixture.SignInAsync` first sign-in (CI 41744076759): `55381a37d` says whether the
  login request was still pending or was refused.
- `FtpIntegrationTests.ValidCredentials_ListRoot_Succeeds` (CI 42502883560): `7f2553f48` names the
  port that refused. Not recurred: 37 consecutive first-attempt Docker Integration Tests runs on
  `release/v0.22.0` passed after it (2026-11-09 to 2026-11-16); closed as not reproduced.

Not test flakes: checkout and disk-cleanup action timeouts, lost runners, a full disk, and the
2026-11-03 `documentation`, `flaky-delays` and `DocSanityTests…DeveloperSpecificPaths` failures,
which were real defects on those commits and are fixed.

### Supervisor flaky signatures removed (2026-11-16)

A scan of every failed job on `release/v0.22.0` from 2026-11-03 to the release (all workflows, all
run attempts, 184 jobs) found no recurrence of the folder-tree failure, the first sign-in timeout,
`ERR_NO_BUFFER_SPACE` or a navigation timeout after the instrumentation above landed (2026-11-09).
Over the same period 43 CI runs passed 137 Portal Browser Journey shard jobs on the first attempt.
The `playwright-wait` (#74) and `first-run-sign-in-wait` (#75) signatures are removed, so the
supervisor no longer reruns these failures: a recurrence is a defect, and its report carries the
diagnostics above. The in-shard method retry is unchanged. No flaky signature remains.

The browser failures in that window that were not these flakes were real defects, fixed:
`SandboxStoryTests.Studio_Mounts_SwitchesProjections_AndScansSecrets` (2026-11-14, after the
sealing change: the test expected the old seal dialog title, `2d459ce00`, then the story had no
mock for `POST /api/designer/seal`, `c4f207d59`) and `StudioContinuousJourneyTests` (2026-11-15,
the publisher used an ungranted shared connection after deny-by-default; `907722b06`).

One is unexplained and tracked in #92:
`StudioSsisJourneyTests.AnIfIsGivenAnElseAndEachBranchATask` (CI 43617316996 attempt 1, Portal
Browser Journey (2/3), 2026-11-14). Dragging `load_primary` onto the IF card `orders_ready` changed
nothing within 15 s and showed no toast, so the drag never reached the canvas; the in-shard retry
passed. One failure in about 140 shard jobs. A drag that starts while the map is still laying out
the just-added card is the likely cause, unproven; no change until it recurs.
