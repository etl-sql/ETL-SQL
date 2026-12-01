### Added

- **Tenant import verifies and imports large content (SA34).** When a tenant bundle carries chunked
  content, import reads every chunk from the export's companion object store and checks each
  chunk's hashes, order and location, then the whole item's length and hash, before anything is
  written. A tampered, missing, reordered or misplaced chunk refuses the bundle with nothing
  applied. Verified content is written to the target's artifact storage before the Portal and
  Orchestrator halves. `admin tenant import` refuses a bundle with chunked content for now, because
  it has no option to name the companion store.
