# R15 — Guided Parameter Binding for Portal Paginated Reports

**Status:** Implemented and verified (2026-11-27).
**Verification:**
- `DesignerScriptPatcherTests.AddsParameterBeforeFilteredDataset_OnMinimalPaginatedScript` (same-offset insertion ordering: `DECLARE` before `CREATE DATASET`).
- `StudioPaginatedJourneyTests.Certifies_TheSsrsLikePaginatedJourney` (existing journey, 10 s).
- `StudioPaginatedJourneyTests.OrdinaryAuthor_GuidedParameterBinding_FiltersPaginatedPdfWithoutEditorRewrites` (ordinary `Publisher` identity, zero `editor.setValue` rewrites, filtered vs. `'All'` PDF proof, 7 s).
- Browser gates clean (`sync-assets.js -Check`, `typecheck-browser.mjs`, `lint-browser.mjs`).
**Parent:** [Studio Beginner Acceptance Assessment](studio-beginner-acceptance-assessment.md#remaining-gaps).

## 1. The Two Editor Rewrites in `StudioPaginatedJourneyTests`

In [StudioPaginatedJourneyTests.cs](../../../tests/ETL-SQL.Portal.BrowserTests/StudioPaginatedJourneyTests.cs), the seeded Products report starts with:

```sql
SELECT ProductName, Category, Price INTO #catalog FROM <alias>.Products;
CREATE PAGE [Main] AS PAGINATED (
  LAYOUT (STRUCTURE = '.')
);
```

Two `editor.setValue(...)` calls are required to make the `@category` prompt actually filter the rendered bands and totals:

1. **Parameter predicate injection (`StudioPaginatedJourneyTests.cs:84-98`):**
   Step 2 (`runParameterStep` in [studio-authoring-report.ts](../../../src/ETL-SQL.ReportRuntime/Resources/TypeScript/designer/studio-authoring-report.ts#L59-L257)) emits only `DECLARE @category VARCHAR = 'All' INPUT;` via `DesignerScriptPatcher.PatchParameters`. It has no filter-column binding, so the test injects:
   ```sql
   WHERE @category = 'All' OR Category = @category
   ```
   onto `SELECT ProductName, Category, Price INTO #catalog FROM <alias>.Products;`.

2. **Band source re-pointing (`StudioPaginatedJourneyTests.cs:129-138`):**
   Step 1 samples `<alias>.Products`, setting `studioContext.snapshot.source = "<alias>.Products"`. Step 3 (`runDetailsStep`, `studio-authoring-report.ts:259-358`) calls `visualSourceBinding()` in [studio-authoring-data.ts](../../../src/ETL-SQL.ReportRuntime/Resources/TypeScript/designer/studio-authoring-data.ts#L52-L73), which rewrites `<alias>.Products` as `SOURCE = (SELECT * FROM <alias>.Products)`. Both the `MATRIX` group summary and the `TABLE` detail band (and Step 4's `GRAND_TOTAL`) read the unfiltered connection table instead of `#catalog`. The test then replaces every `(SELECT * FROM ...)` with `#catalog`.

## 2. Smallest Helper Change

No new parser grammar or backend endpoint is required. [DesignerScriptPatcher.cs](../../../src/ETL-SQL.Reporting/Authoring/DesignerScriptPatcher.cs) already patches both `design.parameters` (`PatchParameters`) and `design.datasets` (`PatchDatasets` / `PatchExistingDataset`), and `visualSourceBinding()` already accepts `&dataset` and `#temp` sources verbatim.

1. **Parameter filter-column binding in Step 2 (`studio-authoring-report.ts`):**
   - Add an optional **Filter data by column** `<select data-parameter-filter-column>` (populated from `guidedColumnNames()`, defaulting to `(none)`) and an **Include 'All' wildcard** checkbox (default checked when the default value is `'All'`).
   - When a filter column is chosen, upsert a `CREATE DATASET &filtered_<table>` entry in `design.datasets` inside the same `hostContext.mutate(...)` call, generating:
     ```sql
     CREATE DATASET &filtered_products AS (
       SELECT * FROM <alias>.Products
       WHERE @category = 'All' OR Category = @category
     );
     ```
     (or `WHERE Category = @category` when the wildcard toggle is unchecked), and point `studioContext.snapshot.source` to `&filtered_products`.
   - Switch the `name`/`type`/`initial` listeners in `paintForm` from full re-render on `change` to in-place preview updates on `input`, fixing the mid-edit focus loss noted at `StudioPaginatedJourneyTests.cs:61-63`.

2. **Band data-source selector in Step 3 (`studio-authoring-report.ts`):**
   - Add a **Data source** `<select data-details-source>` to `runDetailsStep` listing the script's declared `&datasets` and `#temp` tables alongside the sampled source.
   - Default it to the parameter-bound `&dataset` (or first `#temp` table if no `&dataset` exists) so `MATRIX`, `TABLE`, and Step 4's `GRAND_TOTAL` all emit `SOURCE = &filtered_products` (or `SOURCE = #catalog`) with zero `editor.setValue` rewrites.

## 3. Estimate

**Size: S/M (1.5–2 days total)**

| Slice | Scope | Estimate |
| :--- | :--- | :--- |
| Step 2 parameter filter-column binding + in-place form preview | `studio-authoring-report.ts`, `studio-authoring-data.ts` | 0.5–0.75 day |
| Step 3 data-source selector defaulting to bound `&dataset` / `#temp` | `studio-authoring-report.ts` | 0.25 day |
| Unit tests for parameter-to-dataset SQL and Step 3 binding | Vitest designer tests | 0.25 day |
| Ordinary-author Playwright acceptance journey (zero `editor.setValue`) | `ETL-SQL.Portal.BrowserTests` | 0.5 day |

## 4. Proposed Acceptance Test (Ordinary Author Identity)

- **Identity:** Ordinary `Publisher` (non-Admin) with `Read` on the shared `MOCKDB` connection and write access to their own folder (matching `StudioContinuousJourneyTests` / ST10).
- **Seeded script:** Minimal `CREATE PAGE [Main] AS PAGINATED (LAYOUT (STRUCTURE = '.'));` (no pre-seeded `INTO #catalog` query).
- **Gui steps (zero `editor.setValue` calls):**
  1. Step 1: Sample `MOCKDB.Products`.
  2. Step 2: Add `@category` (`VARCHAR`, default `'All'`, `INPUT`) with **Filter data by column = `Category`**; assert `DECLARE @category` and `CREATE DATASET &filtered_products` with `WHERE @category = 'All' OR Category = @category` appear in the script.
  3. Step 3: Verify **Data source** defaults to `&filtered_products`; add `MATRIX` (`Category` / `Price`) and `TABLE` (`ProductName`, `Category`, `Price`); assert `SOURCE = &filtered_products` and no `SOURCE = (SELECT`.
  4. Step 4–6: Add `GRAND_TOTAL = SUM`, header/footer + page break, and A4 Landscape.
  5. **Filtered vs. unfiltered PDF proof:**
     - Export with `@category = 'All'` -> assert `> 1` pages, header date, `Page N of M`, and grand total matching all `Products` rows.
     - Export with `@category = 'Electronics'` -> assert only `Electronics` rows render (other categories absent) and the grand total equals the exact sum of `Electronics` prices.
  6. Capture independent pre-save script text, save, reload via `/api/reports/{id}/script-content`, assert exact normalized match and zero `session.PageErrors`.
