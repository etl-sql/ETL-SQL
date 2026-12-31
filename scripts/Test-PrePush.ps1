[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [switch]$SkipFormat,
    [switch]$SkipSmoke,
    # What the pre-push hook runs: source preflight and formatting, a few minutes. The type, lint,
    # consumer-contract, smoke, extension and browser steps are left to CI, which runs every one of
    # them. Run this script without -Fast for the complete local set before a risky batch.
    [switch]$Fast
)

$ErrorActionPreference = "Stop"
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
$RepoRoot = Resolve-Path (Join-Path $ScriptRoot "..")

$scratchDir = Join-Path $RepoRoot "scratch"
if (Test-Path $scratchDir) {
    $env:TEMP = $scratchDir
    $env:TMP = $scratchDir
}

$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
Write-Host "=======================================================" -ForegroundColor Cyan
Write-Host " ETL-SQL FAST PRE-PUSH VALIDATION" -ForegroundColor Cyan
Write-Host " Validates current sources before pushing" -ForegroundColor Cyan
Write-Host "=======================================================" -ForegroundColor Cyan

Write-Host "Selecting affected validation lanes..."
& node (Join-Path $ScriptRoot "select-ci-lanes.mjs") --base '@{upstream}' --working-tree `
    --output (Join-Path $RepoRoot "release-validation/preflight/local-ci-impact.json")
if ($LASTEXITCODE -ne 0) { throw 'CI impact selection failed.' }

$impact = Get-Content (Join-Path $RepoRoot 'release-validation/preflight/local-ci-impact.json') -Raw | ConvertFrom-Json
if (@($impact.lanes).Count -eq 1 -and $impact.lanes[0] -eq 'source-preflight') {
    Write-Host "Documentation-only pre-push passed (heavy preflight skipped; CI validates on push). Full release certification remains required before tagging." -ForegroundColor Green
    exit 0
}

Write-Host "[1/7] Collecting source preflight findings..."
& node (Join-Path $ScriptRoot "setup-actionlint.mjs")
if ($LASTEXITCODE -ne 0) { throw "Workflow checker setup failed." }
& node (Join-Path $ScriptRoot "release-preflight.mjs")
if ($LASTEXITCODE -ne 0) { throw 'Source preflight failed. See all findings in the report above.' }
# CI stops at this check before any test runs (#750).
& node (Join-Path $ScriptRoot 'Measure-Knip.mjs') --check
if ($LASTEXITCODE -ne 0) { throw 'Unused or unlisted TypeScript code. If knip is missing, run npm ci --prefix scripts/knip.' }

$selectedSourceLanes = @($impact.lanes | Sort-Object) -join ','
if ($selectedSourceLanes -ceq 'msi-upgrade,source-preflight' -and
    $impact.nativePackages -is [bool] -and -not $impact.nativePackages) {
    # Source preflight includes the installer authoring, upgrade/reuse and supervisor fixtures.
    Write-Host 'MSI source pre-push passed. Hosted installed certification remains required; full release certification is unchanged.' -ForegroundColor Green
    exit 0
}

Write-Host "Preparing browser assets..." -ForegroundColor White
& node (Join-Path $ScriptRoot "sync-assets.js")
if ($LASTEXITCODE -ne 0) { throw 'Browser asset preparation failed. Run npm ci --prefix scripts/typecheck first.' }

if ($Fast) {
    if (-not $SkipFormat) {
        Write-Host "Verifying code formatting..." -ForegroundColor White
        & dotnet format (Join-Path $RepoRoot "ETL-SQL.slnx") --verify-no-changes --no-restore
        if ($LASTEXITCODE -ne 0) {
            Write-Error "Formatting check failed. Run 'dotnet format' to fix."
            exit $LASTEXITCODE
        }
    }
    $stopwatch.Stop()
    Write-Host (" FAST PRE-PUSH PASSED in {0:F1}s (lanes: {1})" -f $stopwatch.Elapsed.TotalSeconds, (@($impact.lanes | Sort-Object) -join ', ')) -ForegroundColor Green
    Write-Host " CI runs the type, lint, contract, smoke and browser checks. For the complete local set: .\scripts\Test-PrePush.ps1" -ForegroundColor Green
    exit 0
}

# Browser-test-only edits use the same consumers as regular CI. One complete shard also runs
# StudioPerformanceBudgetTests, so capture that result without a second test invocation.
function Invoke-PrePushBrowserValidation {
    $browserProject = Join-Path $RepoRoot 'tests/ETL-SQL.Portal.BrowserTests/ETL-SQL.Portal.BrowserTests.csproj'
    & dotnet build $browserProject --configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw 'Browser pre-push build failed.' }
    if (-not $SkipFormat) {
        & dotnet format $browserProject --verify-no-changes --no-restore
        if ($LASTEXITCODE -ne 0) { throw 'Browser pre-push formatting failed.' }
    }
    $browserEvidence = Join-Path $RepoRoot ('release-validation/pre-push-browser/' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $browserEvidence | Out-Null
    $performancePath = Join-Path $browserEvidence 'studio-performance.json'
    $previousPerformanceOutput = $env:ETLSQL_STUDIO_PERF_OUTPUT
    try {
        $env:ETLSQL_STUDIO_PERF_OUTPUT = $performancePath
        & pwsh -NoProfile -File (Join-Path $ScriptRoot 'Test-BrowserShard.ps1') `
            -Shard 1 -ShardCount 1 -Configuration $Configuration -NoBuild -EvidenceDirectory $browserEvidence
        if ($LASTEXITCODE -ne 0) { throw "Browser pre-push tests failed. Evidence: $browserEvidence" }
    } finally {
        $env:ETLSQL_STUDIO_PERF_OUTPUT = $previousPerformanceOutput
    }
    $browserManifest = Get-Content (Join-Path $browserEvidence 'manifest.json') -Raw | ConvertFrom-Json
    $performanceMethod = 'ETL_SQL.Portal.BrowserTests.StudioPerformanceBudgetTests.CanonicalStudioFixture_StaysWithinPlatformBudgets'
    if ($browserManifest.shardCount -ne 1 -or $performanceMethod -cnotin @($browserManifest.shards[0].methods)) {
        throw 'Browser pre-push inventory omitted Studio performance coverage.'
    }
    $performance = Get-Content -LiteralPath $performancePath -Raw | ConvertFrom-Json
    $platform = if ($IsWindows) { 'windows' } elseif ($IsLinux) { 'linux' } else { 'macos' }
    if ($performance.SchemaVersion -ne 1 -or $performance.Platform -cne $platform) {
        throw 'Browser pre-push Studio performance evidence is invalid.'
    }
    & node (Join-Path $ScriptRoot 'sync-assets.js') -Check
    if ($LASTEXITCODE -ne 0) { throw 'Browser pre-push left prepared browser assets changed.' }
    Write-Host "Browser validation passed. Evidence: $browserEvidence." -ForegroundColor Green
}

# Extension changes retain their engine integration prerequisite and both UI consumers.
function Invoke-PrePushExtensionValidation {
    & dotnet build (Join-Path $RepoRoot 'src/ETL-SQL.App/ETL-SQL.App.csproj') --configuration Debug
    if ($LASTEXITCODE -ne 0) { throw 'Extension integration prerequisite build failed.' }
    foreach ($package in @('src/etl-sql-vscode', 'src/etl-sql-vscode/ui')) {
        $tasks = if ($package.EndsWith('/ui')) { @('lint', 'build', 'test:unit') } else { @('compile', 'lint', 'test:unit') }
        foreach ($task in $tasks) {
            & npm --prefix (Join-Path $RepoRoot $package) run $task
            if ($LASTEXITCODE -ne 0) { throw "Extension validation failed: $package / $task" }
        }
    }
    & node (Join-Path $ScriptRoot 'sync-assets.js') -Check
    if ($LASTEXITCODE -ne 0) { throw 'Extension validation left prepared browser assets changed.' }
    Write-Host 'Extension validation passed.' -ForegroundColor Green
}

function Invoke-PrePushBrowserConsumerValidation {
    # 2. Shared Report Assets
    Write-Host "[3/7] Checking shared report runtime assets..." -ForegroundColor White
    & node (Join-Path $ScriptRoot "sync-assets.js") -Check
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Shared report runtime assets are out of sync. Edit canonical files in 'src/ETL-SQL.ReportRuntime/Resources/Shared/' and run 'node .\scripts\sync-assets.js'."
        exit $LASTEXITCODE
    }
    # The staged tree must hold every owner and input; generated outputs sit on the side of the index
    # that .gitignore declares.
    & node (Join-Path $ScriptRoot "browser-asset-ownership.mjs") --check
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Browser ownership check failed. Track the listed inputs, or move output edits into their owners and run 'node .\scripts\sync-assets.js'."
        exit $LASTEXITCODE
    }

    # 3. Browser Type Gate
    Write-Host "[4/7] Checking browser-side types..." -ForegroundColor White
    & node (Join-Path $ScriptRoot "typecheck-browser.mjs")
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Browser type gate failed. See the findings above; run 'node scripts/typecheck-browser.mjs --summary' for the current picture. If the toolchain is missing, run 'npm ci --prefix scripts/typecheck'."
        exit $LASTEXITCODE
    }

    # 4. Browser Lint Gate
    Write-Host "[5/7] Linting the browser sources..." -ForegroundColor White
    & node (Join-Path $ScriptRoot "lint-browser.mjs")
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Browser lint gate failed. See the findings above; run 'node scripts/lint-browser.mjs --summary' for the current picture. If the toolchain is missing, run 'npm ci --prefix scripts/lint'."
        exit $LASTEXITCODE
    }

    # 5. Consumer Contract Checks
    #
    # Was one script — test-page-layout-options.mjs — while its twenty-seven siblings ran nowhere. That
    # is how eight of them came to be red at the same time without anyone noticing. The runner discovers
    # every scripts/checks/test-*.mjs, so a new check is gated the moment it is written rather than when
    # somebody remembers to add a line here.
    Write-Host "[6/7] Running consumer contract checks over the shipped sources..." -ForegroundColor White
    & node (Join-Path $ScriptRoot "check-consumer-contracts.mjs") --exclude-preflight
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Consumer contract checks failed. Each failure above names the script and how to rerun it on its own."
        exit $LASTEXITCODE
    }
    # Some checks write temporary modules beside the sources they load. Nothing may be left changed.
    & node (Join-Path $ScriptRoot "sync-assets.js") -Check
    if ($LASTEXITCODE -ne 0) {
        Write-Error "A consumer check left the prepared browser assets changed. Run 'node .\scripts\sync-assets.js' and find the check that wrote to the checkout."
        exit $LASTEXITCODE
    }
}

$selectedLanes = @($impact.lanes | Sort-Object) -join ','
$targetedSelections = @(
    'build-vscode,source-preflight',
    'portal-browser-journey,source-preflight,studio-performance-budgets',
    'build-vscode,portal-browser-journey,source-preflight,studio-performance-budgets'
)
if ($selectedLanes -cin $targetedSelections) {
    $validateExtension = 'build-vscode' -cin $impact.lanes
    $validateBrowser = 'portal-browser-journey' -cin $impact.lanes
    if ($validateExtension) { Invoke-PrePushExtensionValidation }
    if ($validateBrowser) { Invoke-PrePushBrowserValidation }
    $scope = if ($validateExtension -and $validateBrowser) { 'Extension and browser' } elseif ($validateExtension) { 'Extension' } else { 'Browser' }
    Write-Host "$scope pre-push passed. Full release certification remains required before tagging." -ForegroundColor Green
    exit 0
}
$validateUiConsumers = $selectedLanes -ceq 'browser-consumer-contracts,build-vscode,portal-browser-journey,source-preflight,studio-performance-budgets'
if ($validateUiConsumers) {
    Invoke-PrePushExtensionValidation
}

# 1. Code Formatting
if (-not $SkipFormat) {
    Write-Host "[2/7] Verifying code formatting..." -ForegroundColor White
    & dotnet format (Join-Path $RepoRoot "ETL-SQL.slnx") --verify-no-changes --no-restore
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Formatting check failed. Run 'dotnet format' to fix."
        exit $LASTEXITCODE
    }
}

Invoke-PrePushBrowserConsumerValidation

# 13. Fast Contract & Smoke Suite
if (-not $SkipSmoke) {
    Write-Host "[7/7] Building and running generated browser contracts and fast smoke tests..." -ForegroundColor White
    & dotnet test (Join-Path $RepoRoot "tests/ETL-SQL.Portal.Tests/ETL-SQL.Portal.Tests.csproj") `
        -m:1 `
        -nr:false `
        --filter "FullyQualifiedName~BrowserContractsGeneratorTests|Category=Smoke.Portal" `
        --configuration $Configuration `
        --no-restore `
        --logger "console;verbosity=minimal"
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Portal smoke tests or generated browser contracts failed."
        exit $LASTEXITCODE
    }
    $filter = "Category=Architecture|Category=Docs|Category=Smoke.Core|Category=Smoke.Reporting|Category=Smoke.Security"
    & dotnet test (Join-Path $RepoRoot "tests/ETL-SQL.Tests/ETL-SQL.Tests.csproj") `
        -m:1 `
        -nr:false `
        --filter $filter `
        --configuration $Configuration `
        --no-restore `
        --logger "console;verbosity=minimal"
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Fast pre-push smoke/contract tests failed."
        exit $LASTEXITCODE
    }
}

if ($validateUiConsumers) {
    Invoke-PrePushBrowserValidation
    Write-Host 'UI pre-push passed. Full release certification remains required before tagging.' -ForegroundColor Green
}

$stopwatch.Stop()
Write-Host ""
Write-Host "=======================================================" -ForegroundColor Green
Write-Host (" PRE-PUSH VALIDATION SUCCEEDED in {0:F1}s" -f $stopwatch.Elapsed.TotalSeconds) -ForegroundColor Green
Write-Host " Safe to push to remote without wasting CI cycles." -ForegroundColor Green
Write-Host "=======================================================" -ForegroundColor Green
