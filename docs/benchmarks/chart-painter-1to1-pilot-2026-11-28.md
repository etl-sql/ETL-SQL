# 1:1 Client-Side Chart Painter Pilot (`BarByRegion` & `LineTrend`)

**Date:** 2026-11-28
**Branch:** `feat/chart-painter-1to1-pilot`
**Fixture:** [report_kitchen_sink.rptsql](../../samples/10_Kitchen_Sinks/report_kitchen_sink.rptsql) (`Overview` page, `FIT = 'SCREEN'`, `STYLE (THEME = dark)`)
**Verification:** [ChartPainterPilotTests.cs](../../tests/ETL-SQL.Portal.BrowserTests/ChartPainterPilotTests.cs), [FitPageSizingTests.cs](../../tests/ETL-SQL.Portal.BrowserTests/FitPageSizingTests.cs)

## 1. Architecture Summary

- **Server semantics stay in C#:** [ChartRenderPlan.cs](../../src/ETL-SQL.Reporting/ChartRenderPlan.cs) projects eligible unstacked Cartesian `BAR` and `LINE` visuals from `PlotPlan` into a compact, versioned `ChartRenderPlan` DTO (`visual.renderPlan`). Scale domains, ticks, formatted labels, overlays (`GOAL`, `AVERAGE`, `MOVING_AVG`), series colors, and theme flags remain server-resolved.
- **Stateless 1:1 browser painter:** [rt-chart-painter.ts](../../src/ETL-SQL.ReportRuntime/Resources/TypeScript/rt-chart-painter.ts) maps `renderPlan` into `<svg width="W" height="H" viewBox="0 0 W H" data-painter="1to1">` sized to the tile's exact `ResizeObserver` `clientWidth × clientHeight`, repainting locally in `requestAnimationFrame` without `/layout` server round-trips.
- **Fallback & static export preserved:** Unsupported visual types leave `renderPlan = null` and continue using `visual.nativeSvg`. `PlotPlanSvgRenderer.cs`, PDF export, Markdown, and offline static exports are unchanged.

## 2. Side-by-Side Comparison (`BarByRegion` & `LineTrend`)

Measured in Chromium against the live Portal viewer across `1440 × 900` and `1280 × 800`, plus resize transitions (`1440×900 → 1280×800 → 1024×768 → 1440×900`).

| Metric | `BarByRegion` Server SVG | `BarByRegion` 1:1 Painter | `LineTrend` Server SVG | `LineTrend` 1:1 Painter |
| :--- | ---: | ---: | ---: | ---: |
| **Unused tile space (1440 × 900)** | 71.5% | **0.3%** | 52.9% | **0.3%** |
| **Unused tile space (1280 × 800)** | 66.4% | **0.3%** | 44.0% | **0.3%** |
| **Effective tick font (1440 × 900)** | 3.0 px | **11.0 px** | 3.5 px | **11.0 px** |
| **Effective tick font (1280 × 800)** | 3.0 px | **11.0 px** | 3.5 px | **11.0 px** |
| **Resize `/layout` requests** | 4 (combined) | **0** | 4 (combined) | **0** |
| **Payload (raw UTF-8)** | 3,866 B | **1,127 B (-70.8%)** | 7,202 B | **3,125 B (-56.6%)** |
| **Payload (gzip)** | 968 B | **564 B (-41.7%)** | 1,674 B | **949 B (-43.3%)** |

> **Payload scope (review correction):** the payload rows compare the `nativeSvg` field with the `renderPlan` field for the same chart. Painted charts still ship `nativeSvg` as well, as the fallback that Studio snapshots, the VS Code report tab, PDF export and the `/layout` patch read, so the manifest per chart currently grows rather than shrinks. The reduction lands once those consumers move off `nativeSvg` (TODO 2.5).

## 3. Interaction, Theme & Static Export Checks

- **Interactions:** Clicking a `BarByRegion` bar painted by the 1:1 painter triggers `DRILL_DOWN` / cross-filter into `TxnTable` (verified in `ChartPainterPilotTests` and `KitchenSinkOverviewStudioLayoutTests`). `RegionSlicer` filtering (`North` → `All`) works identically.
- **Dark theme:** Transparent SVG card background (no opaque white `<rect>`), dark-theme gridlines (`#334155`), axes (`#475569`), and muted/secondary labels (`#94a3b8` / `#cbd5e1`).
- **Static export:** `SvgChartRenderer.Render(visual.PlotPlan)` produces unchanged standalone SVG output for PDF, Markdown, and offline exports.
- **Browser gates:** `sync-assets.js -Check`, `typecheck-browser.mjs` (0 findings), `lint-browser.mjs` (0 findings), and `BrowserDeliveryCompatBreakTests` + `ChartInteractionContractTests` (26/26 passed).
