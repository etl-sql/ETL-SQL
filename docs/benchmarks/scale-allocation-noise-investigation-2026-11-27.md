# Scale Harness Allocation Noise Investigation (2026-11-27)

Investigation of the two allocation-noise items then open in the TODO.md performance watch (closed in v0.24.0 by the hosted scale baseline recalibration) (originally observed in v0.23.0 hosted calibration run `44941117546`, commit `acb6a33a6`):

1. **Standard `CubeGroupingSets` bimodal allocation** (~1,150 MB vs. ~2,010 MB per sample).
2. **Smoke `ExternalJoin` and `ExternalAggregate` allocation noise** (2–3 MB spread between runs, tripping the +2% warning band).

All measurements below were captured on Windows x64, .NET 10.0.15, Release build of `ETL-SQL.Scale.Tests`, using an in-process `GCAllocationTick` (`Microsoft-Windows-DotNETRuntime`, `EventId = 10`) listener alongside `GC.GetTotalAllocatedBytes(precise: false)` and `GC.GetTotalAllocatedBytes(precise: true)`.

---

## 1. Standard `CubeGroupingSets` Bimodal Allocation (~1,150 vs. ~2,010 MB)

**Root cause:** .NET 10 Server GC **DATAS** (`DOTNET_GCDynamicAdaptationMode=1`, enabled by default under `DOTNET_gcServer=1`) dynamically scales the active GC heap count (`n_heaps`) up and down during execution. When DATAS adjusts the heap count between `StartOperation()` and `FinishOperation()`, `GC.GetTotalAllocatedBytes()` (both `precise: false` and `precise: true`) under-reports or mis-sums per-heap allocation totals by hundreds of MB to over 1 GB, even though the engine allocates the exact same bytes.

### Evidence (`CERT_ROW_SCALE=10`, Server GC)

| Mode | Run | `GC.GetTotalAllocatedBytes` (MB) | `GCAllocationTick` sum (MB) | `spillReadBytes` | Gen2 GCs |
| :--- | ---: | ---: | ---: | ---: | ---: |
| `DATAS=1` (default) | 1 | **976.90** | 2,037.90 | 14,737,893 | 16 |
| `DATAS=1` (default) | 2 | **1,642.36** | 2,047.08 | 16,549,771 | 17 |
| `DATAS=1` (default) | 3 | 2,058.31 | 2,058.49 | 18,222,706 | 20 |
| `DATAS=1` (default) | 4 | **1,861.60** | 2,034.28 | 12,876,000 | 16 |
| `DATAS=1` (default) | 5 | **1,741.45** | 2,032.89 | 13,615,655 | 15 |
| `DATAS=1` (default) | 6 | **1,748.55** | 2,036.53 | 15,676,297 | 16 |
| `DATAS=0` | 1 | 2,039.26 | 2,039.61 | 17,338,688 | 2 |
| `DATAS=0` | 2 | 2,045.60 | 2,046.07 | 17,235,569 | 2 |
| `DATAS=0` | 3 | 2,060.22 | 2,060.74 | 21,327,979 | 2 |
| `DATAS=0` | 4 | 2,029.77 | 2,030.17 | 15,782,570 | 2 |
| `DATAS=0` | 5 | 2,024.36 | 2,024.87 | 14,609,423 | 2 |
| `DATAS=0` | 6 | 2,042.48 | 2,043.08 | 17,445,496 | 2 |

Under `DATAS=0`, `GC.GetTotalAllocatedBytes` matches `GCAllocationTick` to within **0.01 MB** on 6/6 runs and Gen2 count drops from 15–20 to a flat 2.

Note: `ScaleCertification.Helpers.ps1` checks observed `gcConfiguration.dynamicAdaptationMode` equality against `baseline-smoke.json` and `baseline-standard.json` (both captured with `dynamicAdaptationMode: 1.0`). Setting `DOTNET_GCDynamicAdaptationMode=0` in `scripts/Test-ScaleCertification.ps1` therefore must be paired with a hosted *Calibrate performance baselines* run (`perf-calibration.yml`).

---

## 2. Smoke & Standard `ExternalJoin` Bimodal Allocation (~2.9 MB Smoke / ~22.3 MB Standard)

**Root cause:** `ExternalJoinEngine.PackedBuildTable` ([ExternalJoinEngine.cs](../../src/ETL-SQL.Engine/Engines/ExternalJoinEngine.cs)) rents its backing arrays (`_rows`, `_buckets`, `_entries` = `KeyEntry[]`) from `ArrayPool<T>.Shared` per partition and returns them in `Dispose()`.

- `KeyEntry[]` alone is **2.00 MB** at Smoke (`32,768` entries) and **16+ MB** at Standard (`262,144` entries); together with `_rows` and `_buckets` it totals ~2.9 MB (Smoke) and ~22.3 MB (Standard).
- `MeasureAfterOwnPathWarmUp` runs `GC.Collect(2)` after the untimed warm-up. `ArrayPool<T>.Shared` (`TlsOverPerCoreLockedStacksArrayPool`) trims buckets on Gen2 GC and stores one buffer per thread in TLS plus per-core stacks.
- When the measured run hits a warm `ArrayPool` slot left by warm-up, `KeyEntry[]` allocation is `0 MB` (`74.65 MB` Smoke, `702.9–703.0 MB` Standard). When Gen2 trim evicted it or execution resumed on a different thread/core, `KeyEntry[]` is re-allocated (`77.51–78.20 MB` Smoke, `725.0–725.5 MB` Standard).

### Evidence (`CERT_ROW_SCALE=1`, `GCAllocationTick`)

| Run | Total Allocated (MB) | `KeyEntry[]` Allocated (MB) |
| ---: | ---: | ---: |
| 1 | 77.81 | 2.00 |
| 2 | 78.20 | 2.00 |
| 3 | **74.65** | **0.00** |
| 4 | 77.51 | 2.00 |

The same bimodal split (`74.4–74.5 MB` vs. `76.9–77.6 MB`) reproduces under Workstation GC with identical `gen0 = 5, gen2 = 1`.

---

## 3. Smoke `ExternalAggregate` (~1.4 MB) and Residual `CubeGroupingSets` (~36 MB) Spread

**Root cause:** `ExternalAggregateEngine` ([ExternalAggregateEngine.cs](../../src/ETL-SQL.Engine/Engines/ExternalAggregateEngine.cs)) routes rows to partition files using `CompoundKey.GetHashCode()`, which uses `.NET`'s per-process randomized `System.HashCode`.

- **`ExternalAggregate` (10 groups across 32 partitions):** Different processes randomly hash the 10 groups into different numbers of non-empty partitions (birthday collisions), shifting `ArrowSpillWriter`/`ArrowSpillReader` extent flushes and producing ~1.4 MB allocation variance (`71.39–72.80 MB`) and `spillReadBytes` variance (`315 KB–329 KB`).
- **`CubeGroupingSets` (4 grouping sets sharing 32 partition files):** `setIdx = 3` (`()`, all 500,000 rows) always hashes to partition `3` (`3 % 32`). Whenever randomized per-process hashes place any key from `setIdx = 0, 1, 2` into partition `3`, `ReadPartitionForSet` re-reads and decodes all 500,000 rows of partition `3` once per colliding set (1×–4× total). Under `DATAS=0`, `spillReadBytes` tracks allocation linearly from `14.6 MB` (`2,024.4 MB`) to `21.3 MB` (`2,060.2 MB`).

### Bonus Allocation Finding in `CubeGroupingSets`

`ExternalAggregateEngine.PartitionStreamMultiSet` calls `row.Clone(); rowToStore["__SET_IDX"] = sIdx;` on rows whose `TableSchema` does not contain `"__SET_IDX"`. That forces `Row` to allocate a fallback `Dictionary<string, object>` + `Entry[]` for all 2,000,000 expanded rows (`~326 MB` of the `~2,040 MB` total: `178 MB Entry[]` + `148 MB Dictionary`). Pre-building a 4-column `TableSchema` including `"__SET_IDX"` would eliminate ~326 MB (~16%) of `CubeGroupingSets` allocations.

---

## Recommended Remediations

1. **Disable DATAS in the scale harness (shipped) + recalibrate hosted baselines (pending hosted run):** `$env:DOTNET_GCDynamicAdaptationMode = '0'` is set in [Test-ScaleCertification.ps1](../../scripts/Test-ScaleCertification.ps1); run `perf-calibration.yml` after push to capture matching hosted baselines. Eliminates the ~1,150 vs. ~2,010 MB bimodal cube jump.
2. **Isolate `PackedBuildTable` pooling across partitions (shipped):** `ExternalJoinEngine` now uses operator-scoped `PackedBuildTable.Pools` (`ArrayPool<T>.Create(1 << 20, 2)`) per `ApplyHashJoinExternal` call so consecutive partitions reuse arrays deterministically without leaking warm-up buffers across runs via `ArrayPool<T>.Shared`.
3. **Deterministic partition hash + pre-built `__SET_IDX` schema in `ExternalAggregateEngine` (shipped):** Replaced `CompoundKey.GetHashCode()` partition routing with deterministic 64-bit FNV-1a + SplitMix64 (`ComputeDeterministicPartitionIndex`) and replaced `row.Clone(); row["__SET_IDX"] = sIdx` with schema-backed `WithSetIndex`.

### Post-Fix Verification (2026-11-27, Release, Server GC, `DATAS=0`)

| Scenario | Before | After | `spillReadBytes` | Work counters |
| :--- | :--- | :--- | :--- | :--- |
| Smoke `ExternalAggregate` (5 runs) | 70.5–72.8 MB (2.3 MB spread) | **51.9–52.7 MB** (-28%, 0.8 MB spread) | **314,395** (exact across 5/5 runs) | `spillW=4,800,000`, `ext=32`, `pass=1` |
| Smoke `ExternalJoin` (5 runs) | 74.4–78.2 MB (bimodal 3.8 MB) | **76.9–77.6 MB** (0.7 MB spread, 0.9%) | 337,064–338,452 | `spillW=2,400,000`, `ext=4`, `pass=2` |
| Standard `CubeGroupingSets` (4 runs) | 2,024.4–2,060.2 MB (`DATAS=0`) / 976.9–2,058.3 MB (`DATAS=1`) | **1,441.4–1,442.2 MB** (-29%, **0.05% spread**, `gen2=1`) | **12,656,062** (exact across 4/4 runs) | `spillW=128,000,000`, `ext=32`, `pass=1` |
