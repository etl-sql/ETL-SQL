# Qualify npm packages locally

Use a published release with four platform ZIPs, `sha256sums.txt` and GitHub build attestations. The scripts do not publish packages or reserve npm names.

Run from the repository root with PowerShell 7.4+, GitHub CLI, tar and the repository Node.js toolchain. On Unix, use the following commands with a new output directory.

```powershell
$version = '0.23.1'
gh release download "v$version" --repo etl-sql/ETL-SQL --pattern "ETL-SQL-v$version-*.zip" --pattern sha256sums.txt --dir artifacts/npm-assets
./scripts/npm-distribution/Pack-Release.ps1 -Version $version -Assets artifacts/npm-assets -Output artifacts/npm-packages
node scripts/npm-distribution/test-install.mjs artifacts/npm-packages
```

On Windows, add `-UnixPackImage node:26-bookworm-slim` to the packaging command after pulling that trusted image locally. The container runs offline to preserve Unix executable permissions. For a single-platform check use `-Platforms win-x64` or another release RID. Partial sets are for local tests only.

The packager verifies each archive against its checksum and the release workflow attestation for the exact tag. It compares the packed executables against the extracted files by SHA-256 and checks the package file list. The launcher pins all four optional packages to its own version.

Run the install test on Windows x64, Linux x64, Intel macOS and Apple Silicon. Use only trusted tarballs. The test serves them over loopback, installs into a temporary global prefix with scripts disabled, and checks that npm downloads only the launcher and matching platform. It runs `etl-sql --version` and `etl-sql-tui --repl`, then verifies the diagnostic for a missing platform package. The host needs the same native dependencies as the release ZIP, including ICU on Linux.

Public distribution requires confirmed package ownership, trusted publisher configuration and release authorization. These local checks do not grant approval.
