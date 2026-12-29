# Keeping credentials out of files saved in VS Code

**Issue:** #290 (PV06). **Implemented:** 22 December 2026, for v0.24.0.

## Decision

1. **Encrypt before the write** whenever the master password is known: it is in the script, or it was
   entered for that document. The password is held in memory until the document closes.
2. **Encrypt right after the write** otherwise, and say so when a credential stays in the file.
3. **Offer a protected way in:** `ETL-SQL: Insert Encrypted Value` never puts the plaintext in the editor.

VS Code sets the limits. An extension gets about 1.5 seconds before a save, cannot make the save wait for
a password prompt, and cannot stop a save.

A full protected editing mode was not built. It would need its own editor for scripts, and the command
already covers entering a credential.

## What reaches disk

Measured in VS Code 1.132 on Windows with synthetic values. "At save" is the file at the moment VS Code
reports the save.

| Path | Before: at save | Before: afterwards | Now: at save | Now: afterwards |
| :--- | :--- | :--- | :--- | :--- |
| Manual save, password in the script | plaintext | encrypted | encrypted | encrypted |
| Any save while the language server is still starting | plaintext | encrypted | sometimes plaintext | encrypted once it has started |
| First save, password not known | plaintext | encrypted after the prompt | plaintext | encrypted after the prompt |
| Later save, within five seconds | plaintext | **plaintext** | encrypted | encrypted |
| Auto Save, password in the script | plaintext | encrypted | encrypted | encrypted |
| First save of a new file | plaintext | **plaintext** | encrypted | encrypted |
| Backup of unsaved text, hot exit on or off | plaintext until saved | removed | plaintext until saved | removed |

Unit tests with a stand-in editor cover a cancelled prompt, a slow or failed language server, overlapping
saves, and typing while encryption runs.

**Not measured:** Save As through its dialog, which a test cannot drive. The new-file case uses an
unsaved document that already has a path.

## What remains

- **The first save without a password writes the plaintext** until the password is entered.
- **A save that cannot be encrypted within 1.2 seconds writes the plaintext** and encrypts it right after.
  This happens while the language server starts. Each new credential also takes time: 20 at once took
  about 0.9 seconds, so more than that, or a slower computer, can exceed the limit.
- **A credential the server could not encrypt** stays in the file, and a warning says so.
- **VS Code's backup** of unsaved text holds whatever was typed. Only the insert command avoids it.
- **Undo** can bring the plaintext back into the editor, as it could before. The next save encrypts it.
- **Deleted or overwritten plaintext** can leave traces on the disk. Disk encryption covers that.

## Evidence

- `src/etl-sql-vscode/src/test/suite/saveExposure.integration.test.ts` (real VS Code)
- `src/etl-sql-vscode/src/test/scriptSealer.test.ts` and `documentWriter.test.ts`
