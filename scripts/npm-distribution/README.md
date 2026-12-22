# npm packages

`npm install --global etl-sql` installs the CLI and TUI. `etl-sql` is a small launcher. It pulls in one platform package, such as `@etl-sql/cli-linux-x64`, where the two tools share a single copy of the engine and the .NET runtime. Users don't need .NET.

The packages are built from source because the release ZIPs can't be repackaged. Each tool there carries its own engine, and npm refused the resulting 299 MB package. `pack.mjs` fails if a package is over 190 MB.

## Build and test locally

You need the repository's .NET SDK and Node.js toolchain. These scripts don't publish anything.

```powershell
npm ci --prefix scripts/typecheck
node scripts/sync-assets.js
node scripts/npm-distribution/pack.mjs --output artifacts/npm-packages --version-suffix rc.1 --platforms win-x64
node scripts/npm-distribution/test-install.mjs artifacts/npm-packages
```

On Windows only `win-x64` can be built, because Windows can't record Unix executable permissions. Linux and macOS can build all four. Leave out `--version-suffix` only for a release.

The build uses the same .NET runtime check as the release. It stops if the two tools need different versions of a library, or if npm packs a different set of files.

The install test serves the tarballs over loopback and installs them into a temporary prefix with scripts disabled. It checks that npm downloads only the launcher and the matching platform, runs a script that writes SQLite and Parquet, starts the TUI, and checks the message for a missing platform package. Linux needs ICU, as the release ZIP does.

## Publish

[`publish-npm.yml`](../../.github/workflows/publish-npm.yml) builds the packages from the commit a published release was signed from and runs the install test on Windows x64, Linux x64, Intel macOS and Apple Silicon. It also runs when a push to `main` or a release branch changes the packaging. That run builds a release candidate version, such as `0.24.0-rc.7`, and never sends anything to npm.

**Size rehearsal (done 2026-12-22).** npm accepted all five `0.24.0-rc.2` packages for staging, the largest at 164 MB. Rejecting them also removed the `0.0.0-stage` placeholders npm had created. npm then blocks a removed name for 24 hours, so don't rehearse on the day before a release.

**First release.** npm sets up a trusted publisher in a package's settings, so the packages must exist first. Publish the first version by hand:

1. After GitHub Release publication, run the workflow from `main` with the release tag and **stage** off. Download its `npm-packages` artifact.
2. Sign in with `npm login` as an owner of the `etl-sql` organization, with 2FA on. Run `npm stage publish ./<file>.tgz --access public --tag latest` for the four platform packages, then for the launcher.
3. Approve the platform packages on npmjs.com, then `etl-sql`.

**Before the second release.** In each package's settings, add a trusted publisher: this repository, workflow `publish-npm.yml`, staged publishing only. It expires unless a publish succeeds within two days, so add it on release day, not earlier.

**For each later release**, after GitHub Release publication:

1. Run the workflow from `main` with the release tag and **stage** selected.
2. Approve the four platform packages on npmjs.com, then `etl-sql`. Nothing is public until you do.

Publishing needs the Product Owner's release authorization.
