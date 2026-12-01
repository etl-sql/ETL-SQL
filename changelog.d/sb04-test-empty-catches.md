### Internal

- Removed empty catches that hid real failures in `StmtConnectionTests` and `SecurityTests`
  (baseline 705 → 701) and documented the remaining 356 kept teardown/probe entries by kind in
  `.slopwatch/kept-findings.md`.
