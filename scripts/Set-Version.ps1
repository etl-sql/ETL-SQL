<#
.SYNOPSIS
    Update the ETL-SQL version across all canonical locations.

.DESCRIPTION
    Updates every hardcoded version reference in the repository to the specified
    version. Does NOT update CHANGELOG.md (requires human-authored content) or
    the WiX manifest (which uses a preprocessor variable injected at build time).

.PARAMETER Version
    Target version in Major.Minor.Patch format, e.g. "0.9.0".

.EXAMPLE
    .\scripts\Set-Version.ps1 -Version "0.9.0"
#>

param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z')]
    [string]$Version
)

$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent

function Update-File {
    param(
        [string]$RelPath,
        [string]$Pattern,
        [string]$Replacement
    )
    $FullPath = Join-Path $Root $RelPath
    if (-not (Test-Path -LiteralPath $FullPath)) {
        Write-Warning "  SKIP  $RelPath (file not found)"
        return
    }
    $Original = Get-Content -LiteralPath $FullPath -Raw
    $Updated  = $Original -replace $Pattern, $Replacement
    if ($Original -eq $Updated) {
        Write-Host "  OK    $RelPath" -ForegroundColor DarkGray
    } else {
        Set-Content -LiteralPath $FullPath $Updated -NoNewline
        Write-Host "  UPDATED  $RelPath" -ForegroundColor Green
    }
}

Write-Host ""
Write-Host "=======================================================" -ForegroundColor Cyan
Write-Host " ETL-SQL Version Bump -> $Version" -ForegroundColor Cyan
Write-Host "=======================================================" -ForegroundColor Cyan
Write-Host ""

# .NET version (Directory.Build.props)
Update-File "Directory.Build.props" `
    '(<VersionPrefix>)\d+\.\d+\.\d+(</VersionPrefix>)' `
    "`${1}$Version`${2}"

# VS Code extension manifest
Update-File "src/etl-sql-vscode/package.json" `
    '("version":\s*")\d+\.\d+\.\d+(")' `
    "`${1}$Version`${2}"

# VS Code extension README version badge (static: shields.io retired its Marketplace badges)
Update-File "src/etl-sql-vscode/README.md" `
    '(VS%20Marketplace-v)\d+\.\d+\.\d+(-007ACC)' `
    "`${1}$Version`${2}"


# VS Code extension lock file — only update the etl-sql-vscode name+version blocks
# (root and packages[""] entry). Third-party package versions are left untouched.
$LockPath = Join-Path $Root "src/etl-sql-vscode/package-lock.json"
if (Test-Path -LiteralPath $LockPath) {
    $LockOrig = Get-Content -LiteralPath $LockPath -Raw
    $LockNew  = $LockOrig -replace '("name": "etl-sql-vscode",\r?\n\s+"version": ")\d+\.\d+\.\d+', "`${1}$Version"
    if ($LockOrig -eq $LockNew) {
        Write-Host "  OK    src/etl-sql-vscode/package-lock.json" -ForegroundColor DarkGray
    } else {
        Set-Content -LiteralPath $LockPath $LockNew -NoNewline
        Write-Host "  UPDATED  src/etl-sql-vscode/package-lock.json" -ForegroundColor Green
    }
}

# README badge and release-script example
Update-File "README.md" `
    '(ETL--SQL-v)\d+\.\d+\.\d+(-blue)' `
    "`${1}$Version`${2}"

Update-File "README.md" `
    '(artifacts:\s*\n|\s+publish the )\d+\.\d+\.\d+( artifacts)' `
    "`${1}$Version`${2}"

Update-File "README.md" `
    '(Master-Release\.ps1 -Version ")\d+\.\d+\.\d+(")' `
    "`${1}$Version`${2}"

# Release scripts
Update-File "scripts/Master-Release.ps1" `
    '(\[string\]\$Version = ")\d+\.\d+\.\d+(")' `
    "`${1}$Version`${2}"

Update-File "scripts/Master-Release.ps1" `
    '(Master-Release\.ps1 -Version ")\d+\.\d+\.\d+(")' `
    "`${1}$Version`${2}"

Update-File "scripts/build-msi.ps1" `
    '(\} else \{ ")\d+\.\d+\.\d+(" \})' `
    "`${1}$Version`${2}"

Update-File "scripts/build-mac-dmg.sh" `
    '(VERSION=\$\{1:-")\d+\.\d+\.\d+("\})' `
    "`${1}$Version`${2}"

Update-File "scripts/build-linux-packages.sh" `
    '(VERSION=\$\{1:-")\d+\.\d+\.\d+("\})' `
    "`${1}$Version`${2}"

# User-facing docs (post-IA-restructure locations under docs/)
# Release checklist target-version pointer. Single copy: the checklist is a maintainer procedure
# and lives with the release notes it produces, not among the user-facing guides.
Update-File "docs/releases/release-checklist.md" `
    '(current target: \*\*)\d+\.\d+\.\d+(\*\*)' `
    "`${1}$Version`${2}"

Update-File "docs/guides/onboarding/migration-guide.md" `
    '(ETL-SQL Migration Guide \(v)\d+\.\d+\.\d+(\))' `
    "`${1}$Version`${2}"

Update-File "docs/reference/performance/performance.md" `
    '(\*\*Applies to ETL-SQL )\d+\.\d+\.\d+(\*\*)' `
    "`${1}$Version`${2}"

Update-File "docs/syntax-index.md" `
    '(\*\*Applies to ETL-SQL )\d+\.\d+\.\d+(\*\*)' `
    "`${1}$Version`${2}"

Update-File "docs/administration/platform/installation.md" `
    '(ETL-SQL-Enterprise-v)\d+\.\d+\.\d+(\.msi)' `
    "`${1}$Version`${2}"

Update-File "docs/administration/platform/installation.md" `
    '(etl-sql_)\d+\.\d+\.\d+(_amd64\.deb)' `
    "`${1}$Version`${2}"

# Security policy
Update-File "SECURITY.md" `
    '(\*\*Policy Version\*\*: )\d+\.\d+\.\d+' `
    "`${1}$Version"

# Architecture docs (each carries a per-doc "Applies to" baseline). The index
# README mirrors those baselines in a table, so it is bumped in one pass too.
# NOTE: standards/*.md deliberately pin the version a standard was *established*
# ("Applies to ETL-SQL 0.7.0 — Established with ...") and must NOT be bumped.
Update-File "docs/architecture/connectors.md" `
    '(\*\*Applies to ETL-SQL )\d+\.\d+\.\d+(\*\*)' `
    "`${1}$Version`${2}"

Update-File "docs/architecture/orchestrator.md" `
    '(\*\*Applies to ETL-SQL )\d+\.\d+\.\d+(\*\*)' `
    "`${1}$Version`${2}"

Update-File "docs/architecture/lineage.md" `
    '(\*\*Applies to ETL-SQL )\d+\.\d+\.\d+(\*\*)' `
    "`${1}$Version`${2}"

Update-File "docs/architecture/presentation.md" `
    '(\*\*Applies to ETL-SQL )\d+\.\d+\.\d+(\*\*)' `
    "`${1}$Version`${2}"

# Architecture index table rows: "**Applies to ETL-SQL X.Y.Z**" (4 rows, replace-all)
Update-File "docs/architecture/README.md" `
    '(\*\*Applies to ETL-SQL )\d+\.\d+\.\d+(\*\*)' `
    "`${1}$Version`${2}"

# Portal page cache-busting query strings ("?v=X.Y.Z"). A stale value lets an upgraded browser keep
# the previous release's scripts; v0.20.1 bumped these by hand and v0.21.0's first run missed them.
foreach ($page in Get-ChildItem -LiteralPath (Join-Path $Root "src/ETL-SQL.Portal/wwwroot") -Filter *.html) {
    Update-File "src/ETL-SQL.Portal/wwwroot/$($page.Name)" `
        '(\?v=)\d+\.\d+\.\d+' `
        "`${1}$Version"
}
# The Portal builds its report frame document in TypeScript, so its stamps live in source too.
$browserSources = Join-Path $Root "src/ETL-SQL.Portal/BrowserSources"
if (Test-Path -LiteralPath $browserSources) {
    foreach ($source in Get-ChildItem -LiteralPath $browserSources -Filter *.ts -File -Recurse) {
        Update-File ([IO.Path]::GetRelativePath($Root, $source.FullName)) '(\?v=)\d+\.\d+\.\d+' "`${1}$Version"
    }
}

Write-Host ""
Write-Host "Done." -ForegroundColor Cyan
Write-Host ""
Write-Host "Next steps:" -ForegroundColor Yellow
Write-Host "  1. Add a ## [$Version] entry to CHANGELOG.md"
Write-Host "  2. Commit: git commit -am `"Bump version to $Version`""
Write-Host "  3. Do not tag from this machine. When the release is certified, run the Tag Release"
Write-Host "     workflow (tag-release.yml) on the release branch with candidate_sha = the certified HEAD;"
Write-Host "     it creates v$Version after its checks and owner approval. See docs/releases/release-checklist.md."
Write-Host ""
