### Security

- `Microsoft.AspNetCore.Identity.EntityFrameworkCore` and `Microsoft.Extensions.Identity.Core` move to
  10.0.16 (Portal and Portal.Data), which fixes the ASP.NET Core denial-of-service advisories
  GHSA-47j5-f64q-w7xc (CVE-2026-136581) and GHSA-fq9x-gv3c-8fxr (CVE-2026-133289). The same version
  change covers both, so GHSA-fq9x needs no separate package update. The patched Identity packages
  need EF Core and `Microsoft.Extensions.*` 10.0.16, so those packages move too. EF Core (`Design`,
  `Sqlite`) moves in the Portal. `Microsoft.Extensions.*`, `System.Data.Odbc` and
  `System.Security.Cryptography.ProtectedData` move from 10.0.9 to 10.0.16 in every host that
  references them, including the CLI, TUI, language server, report tools and orchestrator service, not
  only the Portal. `THIRD-PARTY-INVENTORY.md` lists the new versions.
- `Microsoft.AspNetCore.Authentication.JwtBearer` and `Microsoft.AspNetCore.Mvc.Testing` stay on
  10.0.9. Neither package is in these advisories. Their 10.0.16 line pulls `Microsoft.IdentityModel`
  8.19 and `Microsoft.Bcl.Cryptography` 10.0.2, which GHSA-jhxf-6qff-p2jg flags, and restore then
  fails with NU1903. They move later together with a `Microsoft.Bcl.Cryptography` pin of 10.0.16 or
  later.
- `Microsoft.Data.Sqlite.Core` now resolves to two versions. The Portal, Portal.Data, the Postgres
  migrations and the engine, Portal and performance test projects use 10.0.16, because EF Core
  Sqlite 10.0.16 requires it. The standalone CLI, TUI, language server, report tools, orchestrator
  service and the engine libraries stay on 10.0.9. The bundled SQLite native library
  (SQLitePCLRaw 3.0.3) is the same in both. Test results on 10.0.16 are not evidence for the
  standalone CLI on 10.0.9.
- Self-contained publishing stops before building any host if restore selects a .NET, ASP.NET Core
  or Windows Desktop runtime pack older than 10.0.16, or none at all. Runtime packs 10.0.16 fix
  GHSA-47j5-f64q-w7xc and GHSA-fq9x-gv3c-8fxr in ASP.NET Core and the .NET runtime advisory
  GHSA-jhxf-6qff-p2jg (CVE-2026-128145). The check covers five self-contained routes: the native
  package lanes (`publish-release.ps1`, `Publish-WindowsPayload.ps1`), the local MSI build without a
  shared payload (`build-msi.ps1`), `Publish-TenantValidator.ps1`, and the VS Code extension build
  (`package-vsix.mjs` build mode, run by `build-vsix.ps1` and `build-vsix.sh`). A regression test
  classifies every self-contained publish script, so a new one must be gated or explain why it is
  not.
- Building ETL-SQL now needs .NET SDK 10.0.405 or later (`global.json`), which selects runtime packs
  10.0.16. Older SDKs, such as 10.0.303 with runtime 10.0.11, are rejected.
- The container images move to patched base images as well: .NET and ASP.NET Core runtime 10.0.16,
  built with SDK 10.0.405. All four Dockerfiles pin these images by digest.

### Internal

- Added `scripts/checks/test-runtime-pack-gate.mjs`: refusal and control cases for the runtime-pack
  check, restore-stage behavior across four platforms, mutation checks, and the publish-route guard.
- `Publish-TenantValidator.ps1` uses forward-slash paths so it also resolves on Linux and macOS.
