### Fixed

- **`init` scaffolds a starter script that runs (#196).** The generated `hello.etlsql` named its
  connection `sample`, a reserved word, so it failed to parse. It now uses `demo`, runs, and returns
  five rows from the built-in `MOCKDB` `Users` table. The next-steps text points at the shipped
  getting-started guide instead of a `Docs/User_Manual.md` that does not exist.
