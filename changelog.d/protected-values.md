### Security

- **Protection follows the value.** A value declared `SECRET`, `ENCRYPTED`, `SENSITIVE` or `PASSWORD` stays protected when it is assigned to another variable, used in an expression, interpolated, aggregated, passed to a script or procedure, or returned through `OUTPUT`. `PRINT`, `SELECT`, error messages and `eng.variables` show `********` for all of these.
- **Protected values are refused where they would leave the engine.** Writing one to a file, table (temp tables included) or message fails with `PROTECTED_VALUE_TO_DESTINATION`. Passing one to native SQL, a stored procedure or an external program fails with `PROTECTED_VALUE_TO_NATIVE`. Running text built from one fails with `PROTECTED_VALUE_AS_CODE`. None of these messages contains the value.
- **Child scripts are checked before the run starts.** If a script named with a literal path in `RUN SCRIPT` or `EXECUTE` declares a parameter protected, the input that feeds it is masked in the caller from the first statement. If such a script can't be read, every run input is masked. A script file that changes between that check and its turn to run is refused with `PREFLIGHT_PIN_MISMATCH`.
- **A script chosen at run time can't protect a public value after the fact.** When it declares a parameter protected and the caller passes a value that isn't, the run ends with `PROTECTION_CONFLICT` before the script's first statement, and no `CATCH` runs. Declare the source protected in the caller before passing it to a dynamically selected script.
- **Checkpoints no longer hold protected values in a form the machine account alone can read.** Without a key provider, protected values and inputs no script declares aren't saved, and `--resume` stops with `PROTECTED_VALUE_NOT_SAVED` until they are passed again with `--var`. Undeclared inputs used to be saved in plaintext. A checkpoint also drops the values of variables that no longer exist.
- **Checkpoints no longer hold connection credentials without a key provider.** A resumed run makes such connections again by running their top-level `CREATE CONNECTION` and `ALTER CONNECTION` statements, and stops with `PROTECTED_VALUE_NOT_SAVED` if it can't or if their other settings changed. The last Docker connection string, with its password, used to be saved in plaintext; no Docker connection string is saved now.
- **`--resume` continues only with unchanged scripts.** If the script or a child it names with a literal path has changed since the first attempt, the run stops with `PREFLIGHT_PIN_MISMATCH` before any output.
- **Each script has its own password.** A child script no longer uses or replaces its caller's `USE PASSWORD`. Hand one over with a protected parameter and the new `USE PASSWORD @variable`.
- **Connections open a protected value only for a credential.** Using one as a path, host, database or user name is refused; it used to appear in errors such as "file not found".
- **A protected value can be a Portal user's password** in `CREATE USER` and `ALTER USER`. It is sent only in the password field, and an error from the Portal no longer repeats it.
- **`ALTER USER ... SET PASSWORD` changes the password.** It reported success and changed nothing. It now also refuses an unresolved `SECRET:` reference or `${NAME}` placeholder, as `CREATE USER` does.
- `EXPORT REPORT` and HTML visuals no longer show the value of an input that no script declares.
- Statement text in logs and profiles masks values passed to `RUN SCRIPT`, and `EXEC` text that declares protection.

### Breaking Changes

- A protected value can no longer be selected into a table or file, bound as a native SQL parameter, or shown by assigning it to an ordinary variable first. Use it to authenticate a connection or as an encryption key. To store or show a value, don't declare it protected.
- `eng.variables` shows `********` (eight characters) for a masked value. It used to show seven.
- A run that ends with `PROTECTION_CONFLICT` used to continue. Declare the caller's variable `SECRET` to run it.
- `--resume` no longer accepts an edited script or a session saved before v0.24.0. Start a new run.
- A child script's protected variable no longer masks a caller's own variable that only shares its name.
