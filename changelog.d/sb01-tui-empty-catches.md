### Fixed

- **TUI Publish no longer blames permissions for a portal it could not reach.** When the folder list
  could not be fetched (network error, HTTP error or a non-JSON reply), Publish said "No folders
  available. You need Manage permission on at least one folder." It now says the folders could not
  be listed and why (`PortalClient.cs`).
- **Reset Portal Connection says when the stored login is still on disk.** If the portal settings
  file could not be deleted, the TUI still reported the reset as done. Publish also says when it
  could not save the portal URL or token (`PortalConfig.cs`).
- **The TUI explains more silent failures:**
  - Opening an Output file in the file manager.
  - Restoring the previous session.
  - Expanding a sidebar connection, table or folder that cannot be listed.
  - Drawing the lineage graph.

  Live-analysis errors are logged at debug level. Kept best-effort catches are listed in
  `.slopwatch/kept-findings.md`.
