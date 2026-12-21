### Security

- Comments (`--` and `/* */`) are never sealed, rewritten (`USE PASSWORD`), or scrubbed
  (`NO_SAVE_SENSITIVE` / `NO_SAVE_CONNECTION`) on save or first run, bringing engine save/first-run
  behavior into parity with VS Code (`SecurityService.cs`, `connection-credential-save-cases.json`).
- Added the `CommentCredential` linter rule (`SEC-COMMENT-CREDENTIAL`) to warn when SQL comments
  contain credential-shaped plaintext (without modifying the comment or echoing the value), while
  allowing safe references (`ENC:`, `SECRET:`, `SHARED:`, `${...}`) and placeholders (`...`,
  `<secret>`, `***`).

### Fixed

- `NO_SAVE_SENSITIVE` no longer scrubs option-shaped text (`API_KEY = '...'`) or `Password=...`
  inside dynamic-SQL string literals or comments, preventing broken SQL quoting on save
  (`SecurityService.cs`).
