### Changed

- **The engine leaves a trace for skipped view lineage and failed cleanup.** A view whose definition
  cannot be read or parsed is still left out of lineage expansion, but debug logging now names the
  view and the error type. Failures disposing local sources and cached subquery results on reset
  or teardown are logged at debug level too (`Evaluator.cs`). Kept best-effort catches are listed
  in `.slopwatch/kept-findings.md`.
