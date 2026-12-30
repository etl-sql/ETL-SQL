# Configuring Script and Engine Logging

ETL-SQL provides structured execution logging for command-line runs, automated schedules, and background worker services. Logs record statement execution timings, row counts, warning aggregates, and error traces while automatically redacting sensitive credentials and secrets.

---

> **Applies to:** every deployment profile (Solo, Team, Enterprise, SaaS).

## Where a CLI run writes files

Every `etl-sql run` writes these, with or without `--log`:

| What | Default location | Change it with |
| :--- | :--- | :--- |
| Script log, one per run | `logs/<script>_<yyyyMMdd_HHmmss>-.log` in the current directory | `--log <directory>` |
| Application log, one per day | `logs/app/etlsql-<yyyyMMdd>.log` in the current directory | `Logging:AppLog:Directory` |
| Session state | `%LOCALAPPDATA%\ETL-SQL\Sessions\<id>` (local application data folder on Linux and macOS) | `Session:Root` |

```bash
# Write the script log to another directory
etl-sql run nightly_etl.etlsql --log C:\ETL\Logs
```

`--log` takes a directory, not a file name: `--log nightly.log` creates a folder called `nightly.log`.

Every CLI run saves its session when the script finishes. Start a script with `SET PERSIST OFF;` to skip that. Use `SET PERSIST ON;` to enable saving again. Both forms take the switch directly without an equals sign.
Unused sessions are
[cleaned up automatically](../../administration/orchestration/sessions-and-variables.md#session-cleanup).
A plain run isn't added to the job history unless you pass `--record` or turn on `Engine:AuditAdHocRuns`.

---

## Log Retention Configuration (`appsettings.json`)

Configure global log rotation, maximum file size limits, and retention periods in `appsettings.json`:

```json
{
  "Logging": {
    "ScriptLog": {
      "Directory": "logs/scripts",
      "DefaultRetentionDays": 30,
      "FileSizeLimitMb": 10,
      "LogLevel": "Information"
    }
  }
}
```

- **`Directory`**: The script log folder for hosts that don't set one. `etl-sql run` always sets one, `logs` or the `--log` directory, so it doesn't use this value.
- **`DefaultRetentionDays`**: Automatically purges log files older than the specified age.
- **`FileSizeLimitMb`**: Splits log files when size exceeds the threshold.

---

## Automatic Credential Redaction

The logging subsystem enforces zero-trust redaction rules across all output targets:
- Password parameters and API tokens are never written to log files.
- `SECRET:name` references and encrypted strings (`ENC:...`) remain redacted.
- Diagnostic data-quality sample values for `@pii`-tagged columns are automatically masked.

---

## Related Topics

- [Tuning Pipeline Performance](tuning-pipeline-performance.md) — Profiling and memory management.
- [Automating Quality Gates](../data-quality/automating-quality-gates.md) — CI/CD execution and evidence.
- [Platform Administration](../../administration/platform/README.md) — Enterprise service configuration.
