### Security

- Update the Snowflake driver to 6.1.0 to fix GHSA-q57w-g8rw-8595 (CVE-2026-86600), which could send a cloud workload identity token to a host that isn't Snowflake. ETL-SQL's own sign-in options use a password or key pair, not the affected method.
- Move the Portal's token libraries to 8.21 and pin `Microsoft.Bcl.Cryptography` to 10.0.16, because the new driver needs them.

### Fixed

- Snowflake `TIMESTAMP_TZ` values with part-hour offsets such as `+05:30` keep the full offset, and timestamps before 1970 with fractional seconds are read correctly. Both fixes come from the driver.
