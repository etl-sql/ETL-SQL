### Fixed

- Passwordless positional connection strings (such as `SQLITE('Data Source=customers.db;Mode=ReadOnly;')`,
  integrated-security SQL Server strings, and passwordless PostgreSQL/ODBC strings) are no longer
  rejected as plaintext credentials on unattended runs, and `SQLITE` now also supports the structured
  `MODE` option (`ReadWriteCreate`, `ReadWrite`, `ReadOnly`, `Memory`) (#158).
- `ETL-SQL encrypt` now writes the generated `Encrypted: ENC:<ciphertext>` token directly to stdout
  instead of routing it through runtime log redaction (#160).
- The `CredentialLeak` linter rule now matches short abbreviations (`pat`, `pwd`, `conn`, `auth`,
  `cert`) on identifier segment boundaries so non-sensitive variables like `@map_path` or `@author`
  do not trigger false warnings, and `ConnectionEncryption` now recognizes `SECRET:` and `SHARED:`
  vault references alongside `ENC:` (#162).
