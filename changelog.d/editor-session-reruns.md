### Fixed

- The bundled VS Code walkthrough pipeline and the Quickstart's scripts now run again when you
  press **F5** a second time in the same file. The editor keeps one session per file, so the
  second run used to stop with `Connection 'demo' already exists`. They now start with
  `SET INTERACTIVE_MODE ON;`, as the Academy samples do.

### Documentation

- The session guide now separates editor sessions from command-line checkpoints. `--session`
  saves state at section labels, and only `--resume` loads it, from the same script. The old
  examples showed connections carrying from one script to the next, and passed a `--pass`
  option that `run` does not accept. The guide also covers when to use `SET INTERACTIVE_MODE ON;`,
  `CREATE OR ALTER CONNECTION` or `DROP CONNECTION`, and both stale-session cleanup rules
  (24 hours and 7 days). The `run` CLI reference example is corrected.
