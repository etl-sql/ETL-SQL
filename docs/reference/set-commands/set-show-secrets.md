# SET SHOW_SECRETS

> **Removed in v0.24.0.** Protected values can no longer be revealed in script output. `SET SHOW_SECRETS ON` (and its alias `SET SHOW_PASSWORD ON`) stops the script with an error before any statement runs. `SET SHOW_SECRETS OFF` is a deprecated no-op that logs a warning during v0.24.x and will be rejected from v0.25.0.

## Syntax
```text
SET SHOW_SECRETS = OFF;   -- deprecated, no effect
```

## Aliases
```text
SET SHOW_PASSWORD = OFF;  -- deprecated, no effect
```

## Behavior
- **ON** — rejected while the script is parsed, so nothing in the script runs. Remove the statement.
- **OFF** — accepted, does nothing, and logs a deprecation warning. Remove the statement.

Protected variables (`ENCRYPTED`, and its aliases `SECRET` and `SENSITIVE`, or the `PASSWORD` modifier) are always masked in `PRINT @var`, `eng.variables`, the variables panel and diagnostics. No host setting, runtime option or command-line flag turns masking off. Protected values are still used normally by connections, credentials and expressions. See [protected variables](../variables-parameters/declare.md#protected-variables).

## Migration
Delete `SET SHOW_SECRETS` and `SET SHOW_PASSWORD` statements from scripts. To check a protected value while developing, compare it in an expression (for example `IF @apiKey = 'expected' PRINT 'match';`) instead of displaying it.

## References
- [SET Commands](README.md)
