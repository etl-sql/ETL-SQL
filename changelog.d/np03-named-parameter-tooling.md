### Added

- **Named-parameter tooling.** `PushdownValidationRule` now flags unknown `?name` markers and unused `WITH` entries in literal native blocks and `EXEC (...) AT` strings as lint errors. The language server triggers completion on `?` inside named `EXECUTE ... WITH (...) BEGIN ... END` blocks to suggest declared `?name` parameters.
