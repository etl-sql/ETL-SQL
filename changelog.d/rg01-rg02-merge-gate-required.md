### Internal

- **Merge Gate is the required check (RG01, RG02).** A GitHub ruleset now requires `Merge Gate`,
  up to date with the base, on `main` and every `release/**` branch, which had no required checks.
  `main` no longer lists the per-job `Build & Test` and `Build VS Code Extension` checks that
  Merge Gate covers. A proof PR with one failing test outside the smoke filters was caught by the
  engine regression lane and blocked by the required Merge Gate.
