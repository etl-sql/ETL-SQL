# Studio Beginner Acceptance Assessment

**Task:** ST03 — re-assessed after R15/R16. **Verdict: not yet accepted.**
**Re-assessed:** 2026-11-29 at `98aa1e0b1` (the working tree held uncommitted documentation and
engine-test changes; no Studio source or browser test was modified).
**First assessed:** 2026-10-12 at `9f966778f`; that record follows the re-assessment unchanged.
**Parent:** [Studio authoring completeness](studio-authoring-completeness.md).

## Re-assessment (2026-11-29)

R15 (guided paginated parameter binding) and R16 (paginated detail rows and totals after reopening)
closed the two paginated rows the first assessment called out. Since then, the keyboard journeys
also create a dashboard from Studio Home as a Publisher, and the Portal practice exercise runs as a
Publisher. The verdict is still **not yet accepted**: no learner has been observed (ST16b), and no
report journey introduces and repairs a failure. OR09, the `/designer` cutover, stays on the roadmap.

### Evidence run

Browser assets passed `sync-assets.js -Check`. 50 tests ran and all 50 passed, none skipped
(2 min 14 s, local Chromium).

~~~powershell
dotnet test tests\ETL-SQL.Portal.BrowserTests\ETL-SQL.Portal.BrowserTests.csproj --filter "FullyQualifiedName~StudioContinuousJourneyTests|FullyQualifiedName~StudioDashboardJourneyTests|FullyQualifiedName~StudioPaginatedJourneyTests|FullyQualifiedName~StudioSsisJourneyTests|FullyQualifiedName~StudioPortalPipelineJourneyTests|FullyQualifiedName~StudioDesktopPracticeTests|FullyQualifiedName~StudioPortalPracticeTests|FullyQualifiedName~KitchenSinkOverviewStudioLayoutTests|FullyQualifiedName~StudioPipelineRunJourneyTests|FullyQualifiedName~StudioPrivateDraftJourneyTests|FullyQualifiedName~StudioInteractionJourneyTests|FullyQualifiedName~StudioKeyboardJourneyTests" --logger "trx;LogFileName=st03-rescore.trx" --results-directory .tmp\studio-journey-results
~~~

Two passing journeys outside that filter are also cited: `StudioRecoveryJourneyTests`
and `StudioDesktopRecoveryTests` (crash recovery), with the
[reader and RLS evidence](studio-reader-journey-evidence.md) (ST18, ST19).

### Scoring rule for criterion 2

Criterion 2 includes explaining the generated SQL. That needs an observed learner, so criterion 2
stays **Partial** in every exercise until ST16b runs, however complete the automated build is.

### Matrix

| Exercise | 1 Start | 2 Build | 3 Round trip | 4 Run / repair | 5 Save / hand off |
| --- | --- | --- | --- | --- | --- |
| Dashboard, Portal | **Met** | Partial | Met | Partial | **Met** |
| Dashboard, desktop | **Met** | Partial | Met | Partial | **Met** |
| Paginated, Portal | Partial | Partial | None | Partial | Partial |
| Paginated, desktop | **Partial** | **Partial** | None | **Partial** | **Partial** |
| ETL, desktop | Partial | Partial | Partial | Met | Partial |
| ETL, Portal | **Met** | **Partial** | None | **Met** | Partial |

Bold marks a change from 2026-10-12.

**Dashboard.**
- **1 Start:** `StudioKeyboardJourneyTests` creates a dashboard from the Home "New Dashboard"
  card as a Publisher, using only the keyboard, in both hosts. The saved and reloaded text matches
  exactly. The build journeys (`StudioContinuousJourneyTests`, `KitchenSinkOverviewStudioLayoutTests`)
  still begin from a seeded report.
- **4 Run / repair:** exact interaction values pass (`StudioInteractionJourneyTests`) and the
  kitchen-sink layout passes at two viewports. No failure is introduced and repaired (R14 → ST60).
- **5 Save / hand off:** Portal has private drafts and conflicts (`StudioPrivateDraftJourneyTests`),
  crash recovery, a separate reader and RLS (ST18, ST19). Desktop has crash recovery in its own draft
  folder (`StudioDesktopRecoveryTests`). Readers and RLS are host boundaries on desktop, not gaps.

**Paginated.**
- **1 Start:** in both hosts the R16 journeys start from a report seeded through the API (Portal) or
  a file on disk (desktop). Creating a paginated report from Home is covered only by sandbox and
  contract tests (R01 → ST63).
- **2 Build:** as a Publisher in Portal (`OrdinaryAuthor_GuidedParameterBinding_…`) and in desktop
  Studio, the parameter, its filtered dataset, the group summary, detail table, grand total,
  header, footer, page break and page setup are built through controls, with no injected SQL.
- **3 Round trip:** none. No paginated journey hand-edits the script and then reopens a helper (ST60).
- **4 Run / repair:** preview and PDF agree on exact detail rows, group totals and the grand total
  for `All` and for one category, in both hosts. Excluded rows are absent. Repair is unchecked (ST60).
  Print layout (page dimensions, margins, a row at a page boundary) is unchecked (R17 → ST61).
  Page numbering under a filtered answer and group totals inside the PDF are unchecked (R18 → ST62).
- **5 Save / hand off:** the pre-save buffer, the saved bytes and the reopened buffer are now three
  separate reads that must match. This fixes the first assessment's finding, where one string
  was compared with itself. No paginated reader, RLS or draft-recovery journey exists.

**ETL.**
- **Portal 1 Start:** `StudioPortalPracticeTests` and `StudioPipelineRunJourneyTests` create the
  pipeline from Studio Home as a Publisher with no administrative or Orchestrator role.
- **Portal 2 Build:** the learner types the script with the keyboard. Portal has no palette-built
  pipeline journey.
- **Portal 3 Round trip:** none (E14 → ST64).
- **Portal 4 Run / repair:** a failing validation, its repair, exact loaded rows and cleanup pass as a
  Publisher through the Orchestrator (ST21; sandboxed in ST21b).
- **Portal 5 Save / hand off:** the repaired script reopens exactly, and an ordinary author schedules
  the saved revision. Promotion has no beginner journey.
- **Desktop:** unchanged. The practice exercise opens a prepared file (no desktop Home ETL journey),
  palette tasks still need typed expressions, and E14 is still missing.

### Remaining gaps and new tasks

| Gap | Affects | Task |
| --- | --- | --- |
| Observed learner explains a generated clause and the repair | Criterion 2, every exercise | ST16b (deferred until a learner is available) |
| Introduce and repair a failure in a report; code edit, helper reopen and cancel | Dashboard and paginated 3–4 | ST60 (R14) |
| Paginated print layout on both hosts | Paginated 4 | ST61 (R17) |
| Page numbers under a filtered answer; group totals in the PDF | Paginated 4 | ST62 (R18 remainder) |
| Start a paginated report and a desktop pipeline from Home; inferred workflow; mixed-mode report | Paginated 1, ETL desktop 1 | ST63 (R01 remainder) |
| Pipeline task lifecycle and code round trip | ETL 3 | ST64 (E14) |
| Paginated reader, RLS and draft recovery | Paginated Portal 5 | Not sized; follows ST18/ST19 once paginated delivery is accepted |

The task finish lines are in the [Studio backlog](../../../ROADMAP.md#unified-authoring-experience-and-completeness-criteria).

---

## Assessment of 2026-10-12

## Verdict

A beginner can complete two of the six required exercises with evidence that meets the acceptance
rules: a dashboard-style report in each host. The desktop ETL exercise passes its run/repair
lifecycle. The other three exercises are not accepted:

- **Portal ETL** cannot be run at all. Saved-pipeline submission (ST04) does not exist yet.
- **Paginated report, Portal** passes only as Admin, and only with SQL the test injects.
- **Paginated report, desktop** has no journey.

No learner has been observed, so "explain the SQL they generated" is unproven in every exercise.
Closing ST03 records this assessment. It does not certify the beginner experience.

> **Since this assessment (2026-10-12, later the same day):** ST04–ST06 and ST10 landed. A Publisher
> can now submit, follow and stop a saved Portal pipeline through the Orchestrator
> ([as built](portal-etl-documents.md#5-slice-2-as-built-2026-10-12)). The Portal ETL *exercise*
> (ST21: deliberate failure, repair, exact rows and cleanup in a real sandbox) is still open, so the
> verdict above is unchanged. The rest of this document is the assessment as it was made.
>
> **Later still (2026-10-12):** ST21 passed on the Orchestrator's in-process executor
> ([evidence](studio-portal-practice-evidence.md)), so *ETL, Portal* criterion 4 is now met for a
> scoped Publisher, outside the sandbox. ST18 gave the dashboard a separate reader with a saved view
> ([evidence](studio-reader-journey-evidence.md)). Still open: a learner has not been observed
> (ST16b) and both paginated exercises. The sandbox run (ST21b) passed on 2026-10-17. The verdict stays **not yet accepted**.
>
> ST19 passed the same day: two readers of one row-level-secured report each see only their own
> rows, on screen and in export ([evidence](studio-reader-journey-evidence.md#st19-two-identities-one-report)).

## Evidence run

Assets were prepared and passed Check mode. Fifteen tests ran; fifteen passed, none skipped.

~~~powershell
dotnet test tests\ETL-SQL.Portal.BrowserTests\ETL-SQL.Portal.BrowserTests.csproj --filter "FullyQualifiedName~StudioContinuousJourneyTests|FullyQualifiedName~StudioDashboardJourneyTests|FullyQualifiedName~StudioPaginatedJourneyTests|FullyQualifiedName~StudioSsisJourneyTests|FullyQualifiedName~StudioPortalPipelineJourneyTests|FullyQualifiedName~StudioDesktopPracticeTests" --logger "trx;LogFileName=st03-journeys.trx" --results-directory .tmp\studio-journey-results
~~~

| Key | Test class | Host and identity | Tests |
| --- | --- | --- | --- |
| FLOW | StudioContinuousJourneyTests | Portal Publisher; desktop host | 2 |
| DASH | StudioDashboardJourneyTests | Portal Admin | 2 |
| PAGE | StudioPaginatedJourneyTests | Portal Admin | 1 |
| ETL | StudioSsisJourneyTests | Desktop host | 8 |
| PORT | StudioPortalPipelineJourneyTests | Portal Admin | 1 |
| PRAC | StudioDesktopPracticeTests | Desktop host | 1 |

A passing test supports only what it asserts. The limits recorded in the
[report inventory](studio-report-authoring-inventory.md) and
[script/ETL inventory](studio-script-etl-authoring-inventory.md) still apply to DASH, PAGE, ETL and PORT.

## Assessment by exercise

Criteria are the five in the parent document: **1** start, **2** build and inspect SQL,
**3** hand edit then reopen a helper, **4** run, check and repair, **5** save, reopen, recover and hand off.

- **Met** — automated, ordinary identity, visible controls or real keystrokes, exact comparison.
- **Partial** — part of the criterion is evidenced; the note names what is missing.
- **None** — no production-host evidence.
- **Blocked** — the product path does not exist yet.

| Exercise | 1 Start | 2 Build | 3 Round trip | 4 Run / repair | 5 Save / hand off |
| --- | --- | --- | --- | --- | --- |
| Dashboard, Portal | Partial | Partial | Met | Partial | Partial |
| Dashboard, desktop | Partial | Partial | Met | Partial | Partial |
| Paginated, Portal | Partial | Partial | None | Partial | Partial |
| Paginated, desktop | None | None | None | None | None |
| ETL, desktop | Partial | Partial | Partial | Met | Partial |
| ETL, Portal | Partial | None | None | Blocked | Partial |

### Dashboard (both hosts, FLOW; Portal also DASH)

1. Starts from a seeded sample report and MOCKDB connection. Creation from Home is unproven (R01).
2. One BAR visual is dragged, mapped and filtered through controls; the helper shows its SQL and a
   nonempty explanation. DASH builds a dataset, four visuals and a slicer, but as Admin.
3. A typed code edit survives reopening and cancelling the helper; the whole buffer is compared.
4. A typed query returns its expected value. Portal renders one viewer row; desktop runs the saved
   script. No exact chart aggregates, and no failure is introduced and repaired.
5. Pre-save, saved and reloaded text match apart from line endings. Draft recovery, a separate
   reader, RLS and scheduling are unproven (ST12–ST15, ST18, ST19, ST11).

### Paginated report

1. Portal only, Admin, seeded `AS PAGINATED` report.
2. Parameter, bands, total, header/footer, page break and page setup are built through controls.
   The test then injects the parameter predicate and repoints the bands at the staged table with
   `editor.setValue`. Without that, the prompt changes nothing on the page (R15).
3. No hand-edit and helper-reopen assertion exists for this workflow.
4. PDF export with `All` produces multiple pages, page numbers and a header date. Filtered rows,
   totals and repair are unchecked (R16–R18).
5. The saved text is read back, but the same string is supplied as both comparison arguments.

### ETL

1. Desktop opens a prepared exercise in a disposable workspace. Portal creates a pipeline from Home
   as Admin.
2. Desktop builds extract, load, reshape, summarise and join tasks from the palette and checks the
   generated script; expressions are still typed. Portal injects the script.
3. Desktop edits task fields in place and repairs by keyboard. No test hand-edits a task and then
   reopens its helper to prove untouched text survives (E14). Portal has none.
4. Desktop: the ASSERT failure, diagnostic, keyboard repair, exact loaded rows, same-session
   cleanup and a repeat run all pass. Portal: blocked on ST04, then ST21.
5. Desktop saves the repaired script. Portal reopens exact normalized text as Admin. Host-restart
   recovery, ordinary-author grants, schedule and promotion are unproven (E22, ST10, ST07–ST09).

## Answers to the ST03 questions

| Question | Reports | ETL |
| --- | --- | --- |
| Can users complete the workflow? | Dashboard: yes, from seeded data, in both hosts. Paginated: not without writing the parameter binding by hand. | Desktop: yes for the bounded practice exercise. Portal: authoring only; no execution. |
| Do helper and code round trips keep work? | Yes for one visual helper in both hosts. | Unproven as a round trip; task field edits and saved text are covered. |
| Can they explain the generated SQL? | Not observed. The helper presents an explanation. | Not observed. |

## Remaining gaps

Ordered by how much of the matrix each one unblocks.

| Gap | Affects | Owner |
| --- | --- | --- |
| Saved Portal pipeline submission, then the Portal practice exercise | ETL Portal 2–4 | ST04, ST21 |
| Guided paginated parameter binding; no injected SQL | Paginated 2, 4 | R15; needs its own sized task |
| Ordinary-author paginated journey on both hosts with exact rows and totals | Paginated, all criteria | R16–R18; needs its own sized task |
| Learner walkthrough: explain one generated clause and the repair | Criterion 2, every exercise | ST16, ST17, ST21 |
| Start from Home as an ordinary author | Criterion 1, every exercise | R01, ST10 |
| Introduce and repair a failure in a report | Dashboard and paginated 4 | R14 |
| Hand edit a pipeline task, reopen its helper, compare untouched text | ETL 3 | E14; supplemental |
| Private drafts, crash recovery, publish to a reader, RLS, schedule | Criterion 5 | ST12–ST15, ST18, ST19, ST11, ST07 |
| Independent pre-save capture in DASH, PAGE and the SSIS certification | Criterion 5 | Fix when those journeys are next strengthened |

R15 through R18 and E14 have no ST task. Size them before v0.21.0 claims a paginated or guided-ETL
beginner journey.

## Host-specific limits

- **Portal interactive Run** accepts one read-only query. Mutating pipelines must be saved and
  submitted through the Orchestrator sandbox; there is no in-process fallback.
- **Portal** owns catalog grants, leases, tenant isolation, publishing and scheduling. Unpublished
  work has no private draft store until ST12 decides one.
- **Desktop** owns project files, Git and host lifecycle. Each Run is a fresh session, so staged
  tables do not carry between runs. Execution is trusted local execution, not a sandbox, under a
  60-second timeout, 128 MB operator grant, 256 MB session ceiling and 1,000 returned rows.
- **Desktop** has no catalog, reader identity, RLS delivery or scheduler. Those rows are host
  boundaries, not gaps.

## Claim boundary

v0.21.0 may claim the automated beginner dashboard sequence in both hosts and the desktop ETL
practice exercise. It may not claim a beginner paginated journey, a Portal ETL lifecycle, or
observed learner understanding.
