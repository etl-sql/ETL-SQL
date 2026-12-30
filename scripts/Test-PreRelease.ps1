<#
.SYNOPSIS
    Runs local pre-release validation before pushing tags or creating release installers.

.DESCRIPTION
    This script is intentionally local-first. It runs the checks that should pass
    before spending GitHub-hosted runner time, records exact commands, and writes
    JSON/Markdown reports under ./release-validation/.

    Use -Resume after fixing a failed phase. Resume reuses completed phases only
    when the current source fingerprint matches the saved run.

.EXAMPLE
    .\scripts\Test-PreRelease.ps1

.EXAMPLE
    .\scripts\Test-PreRelease.ps1 -Resume

.EXAMPLE
    .\scripts\Test-PreRelease.ps1 -IncludeDockerIntegration -IncludeStandardScale

.EXAMPLE
    .\scripts\Test-PreRelease.ps1 -Quick -IncludeSlt

.EXAMPLE
    .\scripts\Test-PreRelease.ps1 -Explain -IncludeSlt -IncludeDockerIntegration

.EXAMPLE
    .\scripts\Test-PreRelease.ps1 -BuildInstallers -Platforms win-x64
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release",

    [switch]$Resume,
    [switch]$ForceResume,

    [switch]$SkipNode,
    [switch]$SkipScale,
    [switch]$IncludeDockerIntegration,
    [switch]$IncludeSlt,
    [switch]$IncludeStandardScale,
    [switch]$BuildInstallers,
    [switch]$Quick,
    [switch]$Explain,

    [string[]]$Platforms = @("win-x64"),

    [string]$OutDir = "release-validation",

    # Watchdog. A phase that stops producing output for this long is treated as hung and killed.
    # This is the rule that actually catches wedged phases: work prints, hangs go quiet.
    #
    # 20 minutes was measured, not guessed. The engine lane is the phase with the longest legitimate
    # silences — it streams one block per test shard — and those gaps run 2 to 4 minutes across an
    # 18-minute phase. The longest phase overall, the Docker integration lane, has historically run
    # about 26 minutes end to end while printing pull and container progress throughout. 20 minutes
    # therefore clears the worst observed silence by roughly 5x.
    #
    # If a legitimately silent phase is ever killed, make that phase report progress rather than
    # widening this window: a stall limit tuned above the longest hang it might see stops being a
    # gate at all.
    [int]$PhaseStallMinutes = 20,

    # Absolute per-phase ceiling regardless of output, for the live-lock that keeps printing while
    # making no progress. Generous by design — roughly 9x the longest phase ever recorded — because
    # this is the backstop, not the primary rule.
    [int]$PhaseTimeoutMinutes = 240,

    # Escape hatch for debugging the gate itself under a breakpoint or an attached profiler.
    [switch]$NoWatchdog
)

$ErrorActionPreference = "Stop"
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
$RepoRoot = Resolve-Path (Join-Path $ScriptRoot "..")

# Shared NuGet dependency-audit helpers (reliable deprecated/vulnerable audit under SDK 10.0.300 + CPM).
. (Join-Path $ScriptRoot "lib/DependencyAudit.ps1")
. (Join-Path $ScriptRoot "Release.Helpers.ps1")
. (Join-Path $ScriptRoot "lib/PhaseWatchdog.Helpers.ps1")
# A caller may pass an absolute evidence path; Join-Path would re-root it under the repo.
$ValidationRoot = if ([IO.Path]::IsPathRooted($OutDir)) { [IO.Path]::GetFullPath($OutDir) } else { Join-Path $RepoRoot $OutDir }
$LatestDir = Join-Path $ValidationRoot "latest"
$StatePath = Join-Path $LatestDir "state.json"
$RunId = Get-Date -Format "yyyyMMdd-HHmmss"
$RunDir = Join-Path $ValidationRoot $RunId
$ReportJsonPath = Join-Path $RunDir "pre-release-report.json"
$ReportMarkdownPath = Join-Path $RunDir "pre-release-report.md"
# Child lanes join this onto the repo root, so it must stay relative even when -OutDir is absolute.
$CoverageResultsRelative = [IO.Path]::GetRelativePath([string]$RepoRoot, (Join-Path $RunDir "coverage"))
$CoverageReportDir = Join-Path $RunDir "coverage\report"
$smokeBaselineReport = Join-Path $RunDir "cert-baseline-smoke.md"
$standardBaselineReport = Join-Path $RunDir "cert-baseline-standard.md"

$EffectiveSkipNode = $SkipNode -or $Quick
$EffectiveSkipScale = $SkipScale -or $Quick
$EffectiveIncludeDockerIntegration = $IncludeDockerIntegration -and -not $Quick
$EffectiveIncludeStandardScale = $IncludeStandardScale -and -not $Quick
$EffectiveBuildInstallers = $BuildInstallers -and -not $Quick

function Get-PowerShellExecutable {
    $pwsh = Get-Command pwsh -ErrorAction SilentlyContinue
    if ($pwsh) {
        return $pwsh.Source
    }

    $powershell = Get-Command powershell -ErrorAction SilentlyContinue
    if ($powershell) {
        return $powershell.Source
    }

    throw "Could not locate pwsh or powershell on PATH."
}

$PowerShellExe = Get-PowerShellExecutable

function Get-PlannedPreReleasePhases {
    $phases = New-Object System.Collections.Generic.List[object]

    $phases.Add([ordered]@{ Phase = "Source preflight"; Command = "node scripts/release-preflight.mjs"; Reason = "Collect every independent source-check failure before restore/build." })
    $phases.Add([ordered]@{ Phase = "Asset preparation"; Command = "node .\scripts\sync-assets.js"; Reason = "Generate browser assets before checks and builds consume them." })
    $phases.Add([ordered]@{ Phase = "Asset drift check"; Command = "node .\scripts\sync-assets.js -Check"; Reason = "Shared report runtime files must match generated host copies." })
    $phases.Add([ordered]@{ Phase = "Asset ownership check"; Command = "node .\scripts\browser-asset-ownership.mjs --check"; Reason = "Every browser owner and input is tracked, and generated outputs match the layout .gitignore declares." })
    $phases.Add([ordered]@{ Phase = "Changelog compilation"; Command = ".\scripts\Compile-Changelog.ps1"; Reason = "Any feature-branch changelog fragments are compiled into CHANGELOG.md." })
    $phases.Add([ordered]@{ Phase = "Secret scan"; Command = "node scripts/scan-secrets.js"; Reason = "No real credentials (keys/provider tokens) reach the public repo — early local tripwire ahead of GitGuardian." })
    $phases.Add([ordered]@{ Phase = "Dotnet restore"; Command = "dotnet restore ETL-SQL.slnx; dotnet tool restore"; Reason = "Package graph and repository-local release tools resolve before build, tests, and coverage reporting." })
    $phases.Add([ordered]@{ Phase = "Phase watchdog self-test"; Command = ".\scripts\Test-PhaseWatchdog.ps1"; Reason = "The per-phase hang watchdog kills a stalled phase and leaves a working one alone — proven before the long lanes it protects run." })
    $phases.Add([ordered]@{ Phase = "Dependency-audit self-test"; Command = ".\scripts\Test-DependencyAudit.ps1"; Reason = "The dependency-audit helpers behave correctly (reliable fallback + hard failure)." })
    $phases.Add([ordered]@{ Phase = "NuGet dependency audit"; Command = "dotnet list package --outdated/--deprecated/--vulnerable"; Reason = "Release should not ship known vulnerable or deprecated packages." })
    $phases.Add([ordered]@{ Phase = "SBOM generation"; Command = "node scripts/generate-sbom.js"; Reason = "The released SBOM generates and its component version matches Directory.Build.props." })
    $phases.Add([ordered]@{ Phase = "Third-party inventory drift"; Command = "node scripts/generate-third-party-inventory.js --check"; Reason = "THIRD-PARTY-INVENTORY.md matches the current package graph, so the licence review and NOTICES reflect what actually ships." })
    $phases.Add([ordered]@{ Phase = "Dotnet build"; Command = "dotnet build ETL-SQL.slnx --configuration $Configuration --no-restore"; Reason = "All projects compile in the release configuration." })
    $phases.Add([ordered]@{ Phase = "Format verify"; Command = "dotnet format ETL-SQL.slnx --verify-no-changes --no-restore (auto-applies 'dotnet format' on drift)"; Reason = "Code formatting (whitespace + import ordering) matches .editorconfig — same check the CI format gate runs. On drift the fix is applied automatically; commit it and re-run." })
    if (-not $EffectiveSkipScale) {
        $phases.Add([ordered]@{ Phase = "Scale certification smoke"; Command = ".\scripts\Test-ScaleCertification.ps1 -Tier Smoke -OutDir <run>\scale-smoke"; Reason = "Small certification workload still meets baseline before the long test lanes heat the machine." })
        $phases.Add([ordered]@{ Phase = "Cert baseline regression check (smoke)"; Command = ".\scripts\Compare-CertBaseline.ps1 -NewReport <run>\scale-smoke\cert-report.json -DeterministicReportOnly -MarkdownReport <run>\cert-baseline-smoke.md"; Reason = "Smoke certification metrics have not regressed; warning evidence is preserved in the validation artifacts." })
    }
    if ($EffectiveIncludeStandardScale) {
        $phases.Add([ordered]@{ Phase = "Scale certification standard"; Command = ".\scripts\Test-ScaleCertification.ps1 -Tier Standard -OutDir <run>\scale-standard"; Reason = "Release-size certification workload still meets baseline before the long test lanes heat the machine." })
        $phases.Add([ordered]@{ Phase = "Cert baseline regression check (standard)"; Command = ".\scripts\Compare-CertBaseline.ps1 -NewReport <run>\scale-standard\cert-report.json -DeterministicReportOnly -MarkdownReport <run>\cert-baseline-standard.md"; Reason = "Standard certification metrics have not regressed; warning evidence is preserved in the validation artifacts." })
        $phases.Add([ordered]@{ Phase = "Spill allocation budget (10M)"; Command = ".\scripts\Test-SpillAllocProfile.ps1 -Rows 10000000 -SkipBuild -OutDir <run>\spill-allocation"; Reason = "Gate F round-trip allocation, GC, and peak-memory containment stay within the checked-in budget." })
    }
    $phases.Add([ordered]@{ Phase = "Smoke lane"; Command = ".\scripts\test-lane.ps1 -Lane smoke"; Reason = "Critical startup, security, report, and portal checks." })
    $phases.Add([ordered]@{ Phase = "Fast lane"; Command = ".\scripts\test-lane.ps1 -Lane fast"; Reason = "Bounded quick-feedback lane: smoke coverage plus language-server tests." })
    $phases.Add([ordered]@{ Phase = "EBNF conformance lane"; Command = ".\scripts\test-lane.ps1 -Lane ebnf"; Reason = "Deterministic grammar generation strictly agrees with execution-parser acceptance and rejection." })
    $phases.Add([ordered]@{ Phase = "Engine lane"; Command = ".\scripts\test-lane.ps1 -Lane engine -CollectCoverage"; Reason = "Broad engine/parser/evaluator regression coverage collected across deterministic shards." })
    $phases.Add([ordered]@{ Phase = "Coverage gate"; Command = ".\scripts\Test-CoverageGate.ps1 -MinimumLineCoverage 70"; Reason = "Coverage report generation enforcing the fail-closed 70% line-coverage release threshold." })
    $phases.Add([ordered]@{ Phase = "Portal lane"; Command = ".\scripts\test-lane.ps1 -Lane portal"; Reason = "Portal API coverage, including the role/permission authorization matrix, departmental environment isolation, policy distribution, and Studio capabilities." })
    $phases.Add([ordered]@{ Phase = "Browser lane"; Command = ".\scripts\test-lane.ps1 -Lane browser"; Reason = "Everything only a real browser can prove: the critical journey, role journeys, accessibility/responsive checks, and UI-sandbox stories." })
    $phases.Add([ordered]@{ Phase = "N->N+1 upgrade-path drill"; Command = "dotnet test ETL-SQL.Portal.Tests --filter FullyQualifiedName~UpgradePathDrillTests"; Reason = "In-place EF migration over a live release-N catalog keeps permissions, jobs, subscriptions, datasets, and audit history intact." })
    $phases.Add([ordered]@{ Phase = "Sample scripts (pass 1)"; Command = ".\scripts\Test-AllSamples.ps1 -Passes 1 -Configuration $Configuration"; Reason = "Published samples remain runnable on a clean state." })
    $phases.Add([ordered]@{ Phase = "Sample scripts (pass 2)"; Command = ".\scripts\Test-AllSamples.ps1 -Passes 1 -Configuration $Configuration"; Reason = "Published samples remain runnable a second time without failing on pre-existing artifacts." })
    $phases.Add([ordered]@{ Phase = "HA soak contract gate"; Command = ".\scripts\Test-HaSoakContracts.ps1"; Reason = "PostgreSQL HA soak topology, workload, metrics, diagnostics, runbook, and evidence validation contracts stay usable." })

    if ($IncludeSlt) {
        $phases.Add([ordered]@{ Phase = "SLT lane"; Command = ".\scripts\test-lane.ps1 -Lane slt"; Reason = "SQL logic corpus checks parser/evaluator compatibility." })
    }

    if (-not $EffectiveSkipNode) {
        $phases.Add([ordered]@{ Phase = "VS Code npm ci"; Command = "npm ci"; Reason = "Extension dependencies install from lockfile." })
        $phases.Add([ordered]@{ Phase = "VS Code UI npm ci"; Command = "npm ci"; Reason = "UI package dependencies install from lockfile." })
        $phases.Add([ordered]@{ Phase = "VS Code npm audit"; Command = "npm outdated / npm audit (all six npm roots)"; Reason = "Extension, UI, browser and unsigned packaging dependency risk is visible before release." })
        $phases.Add([ordered]@{ Phase = "VS Code compile"; Command = "npm run compile"; Reason = "TypeScript extension compiles." })
        $phases.Add([ordered]@{ Phase = "VS Code lint"; Command = "npm run lint"; Reason = "Production extension lint warnings fail the release gate." })
        $phases.Add([ordered]@{ Phase = "VS Code UI lint"; Command = "npm run lint"; Reason = "UI package lint warnings fail the release gate." })
        $phases.Add([ordered]@{ Phase = "VS Code UI build"; Command = "npm run build"; Reason = "UI TypeScript and Vite bundle compile." })
        $phases.Add([ordered]@{ Phase = "VS Code UI unit tests"; Command = "npm run test:unit"; Reason = "UI package unit tests pass before release." })
        $phases.Add([ordered]@{ Phase = "VS Code VSIX package"; Command = "scripts/build-vsix.ps1 -OutputDir <run>/vsix"; Reason = "Complete native VSIX payload passes the locked packager and binary/archive inspection." })
        $phases.Add([ordered]@{ Phase = "VS Code unit tests"; Command = "npm run test:unit"; Reason = "Extension unit tests pass." })
    }

    if ($EffectiveIncludeDockerIntegration) {
        $phases.Add([ordered]@{ Phase = "Docker connector integration"; Command = "dotnet test tests\ETL-SQL.Tests --filter Category=Integration"; Reason = "External connector boundaries pass against local containers." })
        $phases.Add([ordered]@{ Phase = "Docker portal integration"; Command = "dotnet test tests\ETL-SQL.Portal.Tests --filter Category=Integration"; Reason = "Portal distributed integration boundaries pass against local containers." })
        $phases.Add([ordered]@{ Phase = "Local/container smoke parity"; Command = ".\scripts\Invoke-SmokeParity.ps1"; Reason = "The same acceptance profile runs against a locally-hosted Portal and the production image, compared check by check." })
    }

    if ($EffectiveBuildInstallers) {
        $phases.Add([ordered]@{ Phase = "Release publish artifacts"; Command = ".\scripts\publish-release.ps1"; Reason = "Release binaries can be published for target platforms." })
        if ($Platforms -contains "win-x64") {
            $phases.Add([ordered]@{ Phase = "Windows MSI"; Command = ".\scripts\build-msi.ps1"; Reason = "Windows installer can be built." })
        }
    }

    return $phases
}

function Show-PreReleasePlan {
    Write-Host "Pre-release validation plan" -ForegroundColor Cyan
    Write-Host ("Configuration: {0}" -f $Configuration)
    Write-Host ("Results: {0}" -f $RunDir)
    Write-Host ("Coverage results (repo-relative): {0}" -f $CoverageResultsRelative)
    Write-Host ("Quick: {0}; IncludeSlt: {1}; Docker: {2}; StandardScale: {3}; BuildInstallers: {4}" -f `
        [bool]$Quick, [bool]$IncludeSlt, [bool]$EffectiveIncludeDockerIntegration, [bool]$EffectiveIncludeStandardScale, [bool]$EffectiveBuildInstallers)
    Write-Host ""

    $index = 1
    foreach ($phase in Get-PlannedPreReleasePhases) {
        Write-Host ("{0,2}. {1}" -f $index, $phase.Phase) -ForegroundColor White
        Write-Host ("    {0}" -f $phase.Command) -ForegroundColor DarkGray
        Write-Host ("    {0}" -f $phase.Reason)
        $index++
    }
}

function New-Sha256 {
    param([string]$Text)

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($Text)
        $hash = $sha.ComputeHash($bytes)
        return -join ($hash | ForEach-Object { $_.ToString("x2") })
    }
    finally {
        $sha.Dispose()
    }
}

function Get-SourceFingerprint {
    return Get-ReleaseSourceFingerprint -RepoRoot $RepoRoot
}

function Read-State {
    if (-not (Test-Path $StatePath)) {
        return $null
    }

    try {
        return Get-Content $StatePath -Raw | ConvertFrom-Json
    }
    catch {
        Write-Warning "Could not read previous validation state: $($_.Exception.Message)"
        return $null
    }
}

function Convert-PhaseMap {
    param($State)

    $map = @{}
    if ($State -and $State.phases) {
        foreach ($phase in $State.phases) {
            $map[$phase.name] = $phase
        }
    }
    return $map
}

function Invoke-NpmJsonCommand {
    param(
        [Parameter(Mandatory = $true)]
        [string]$WorkingDirectory,

        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [switch]$AllowNonZeroExit
    )

    Push-Location $WorkingDirectory
    try {
        $oldPreference = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        try {
            $output = & npm @Arguments 2>&1
        }
        finally {
            $ErrorActionPreference = $oldPreference
        }
        $exitCode = if ($LASTEXITCODE -ne $null) { $LASTEXITCODE } else { 0 }
        $text = ($output -join "`n").Trim()
        $json = $null

        if (-not [string]::IsNullOrWhiteSpace($text)) {
            $json = $text | ConvertFrom-Json
        }

        if ($exitCode -ne 0 -and -not $AllowNonZeroExit) {
            throw "npm $($Arguments -join ' ') failed with exit code $exitCode"
        }

        return [ordered]@{
            exitCode = $exitCode
            text = $text
            json = $json
        }
    }
    finally {
        Pop-Location
    }
}

function Get-NpmOutdatedFindings {
    param(
        [Parameter(Mandatory = $true)]
        $AuditResult
    )

    $findings = New-Object System.Collections.Generic.List[object]
    if (-not $AuditResult.json) {
        return $findings
    }

    foreach ($package in $AuditResult.json.PSObject.Properties) {
        $value = $package.Value
        if (-not $value.latest) {
            continue
        }

        $findings.Add([ordered]@{
            name = $package.Name
            current = $value.current
            wanted = $value.wanted
            latest = $value.latest
            location = $value.location
            type = $value.type
        })
    }

    return $findings
}

function Get-NpmAuditFindings {
    param(
        [Parameter(Mandatory = $true)]
        $AuditResult
    )

    if ($null -eq $AuditResult.json -or $null -eq $AuditResult.json.metadata.vulnerabilities -or
        $null -eq $AuditResult.json.vulnerabilities) {
        throw "npm audit did not return an authoritative vulnerability report. Check registry access and the lockfile."
    }

    $summary = [ordered]@{
        total = 0
        low = 0
        moderate = 0
        high = 0
        critical = 0
        packages = New-Object System.Collections.Generic.List[object]
    }

    if ($AuditResult.json -and $AuditResult.json.metadata -and $AuditResult.json.metadata.vulnerabilities) {
        $vuln = $AuditResult.json.metadata.vulnerabilities
        foreach ($severity in @("info", "low", "moderate", "high", "critical")) {
            if ($vuln.PSObject.Properties.Name -contains $severity) {
                $summary[$severity] = [int]$vuln.$severity
            }
        }
        if ($vuln.PSObject.Properties.Name -contains "total") {
            $summary.total = [int]$vuln.total
        }
    }

    if ($AuditResult.json -and $AuditResult.json.vulnerabilities) {
        foreach ($package in $AuditResult.json.vulnerabilities.PSObject.Properties) {
            $value = $package.Value
            $severity = $value.severity
            if ([string]::IsNullOrWhiteSpace($severity) -and $value.via) {
                $severity = @($value.via | Where-Object { $_.severity } | Select-Object -ExpandProperty severity -First 1)
            }

            $summary.packages.Add([ordered]@{
                name = $package.Name
                severity = $severity
                via = $value.via
                effects = $value.effects
                range = $value.range
                fixAvailable = $value.fixAvailable
            })
        }

        if ($summary.total -eq 0) {
            $summary.total = $summary.packages.Count
        }
    }

    if ($AuditResult.exitCode -ne 0 -and $summary.total -eq 0 -and $summary.packages.Count -eq 0) {
        throw "npm audit failed without a vulnerability finding. Check registry access and the lockfile."
    }

    return $summary
}

function Format-NpmOutdatedFinding {
    param(
        [Parameter(Mandatory = $true)]
        $Finding
    )

    $location = if ($Finding.location) { " @ $($Finding.location)" } else { "" }
    $type = if ($Finding.type) { " [$($Finding.type)]" } else { "" }
    return ("{0}{1}{2}: {3} -> {4} (latest {5})" -f $Finding.name, $type, $location, $Finding.current, $Finding.wanted, $Finding.latest)
}

function Format-NpmVulnerabilityFinding {
    param(
        [Parameter(Mandatory = $true)]
        $Finding
    )

    $severity = if ($Finding.severity) { $Finding.severity } else { "unknown" }
    return ("{0}: {1}" -f $Finding.name, $severity)
}

function Save-State {
    param(
        [array]$Results,
        [string]$Status,
        [string]$Fingerprint
    )

    New-Item -ItemType Directory -Force -Path $LatestDir | Out-Null

    $identityError = $null
    if ($Status -eq 'Passed') {
        try {
            if ((Get-SourceFingerprint) -cne $Fingerprint) {
                throw 'Candidate sources changed during validation. Rerun certification on the frozen candidate.'
            }
        } catch {
            $identityError = $_.Exception.Message
            $Status = 'Failed'
        }
    }
    
    $commitHash = ""
    try { $commitHash = (& git rev-parse HEAD 2>$null) -join "" } catch { }

    $state = [ordered]@{
        generatedAt = (Get-Date -Format "o")
        runId = $RunId
        status = $Status
        sourceFingerprint = $Fingerprint
        commitHash = $commitHash
        configuration = $Configuration
        evidenceSchemaVersion = 1
        scope = [ordered]@{
            quick = [bool]$Quick
            forceResume = [bool]$ForceResume
            skipNode = [bool]$EffectiveSkipNode
            skipScale = [bool]$EffectiveSkipScale
            includeSlt = [bool]$IncludeSlt
            includeDockerIntegration = [bool]$EffectiveIncludeDockerIntegration
            includeStandardScale = [bool]$EffectiveIncludeStandardScale
        }
        plannedPhases = @((Get-PlannedPreReleasePhases) | ForEach-Object { $_.Phase })
        coverageResultsRelative = $CoverageResultsRelative
        coverageReportDirectory = $CoverageReportDir
        smokeBaselineReport = $smokeBaselineReport
        standardBaselineReport = $standardBaselineReport
        phases = @($Results)
    }

    $state | ConvertTo-Json -Depth 8 | Set-Content -Path $StatePath -Encoding UTF8
    if ($identityError) { throw $identityError }
}

function Get-PreReleasePhaseDependencies {
    param([string]$Name)

    switch ($Name) {
        "Asset drift check" { return @("Asset preparation") }
        "Asset ownership check" { return @("Asset preparation", "Asset drift check") }
        "Dotnet build" { return @("Dotnet restore", "Asset preparation", "Asset drift check") }
        "Test structure audit" { return @("Dotnet build") }
        "Format verify" { return @("Dotnet restore", "Asset preparation", "Asset drift check") }
        "Smoke lane" { return @("Dotnet build") }
        "Fast lane" { return @("Dotnet build") }
        "Engine lane" { return @("Dotnet build") }
        "Coverage gate" { return @("Engine lane") }
        "Portal lane" { return @("Dotnet build") }
        "Browser lane" { return @("Dotnet build") }
        "N->N+1 upgrade-path drill" { return @("Dotnet build") }
        "SLT lane" { return @("Dotnet build") }
        "Docker connector integration" { return @("Dotnet build") }
        "Docker portal integration" { return @("Dotnet build") }
        "Local/container smoke parity" { return @("Dotnet build") }
        "Release publish artifacts" { return @("Dotnet build") }
        "Windows MSI" { return @("Release publish artifacts") }
        "VS Code npm audit" { return @("VS Code npm ci", "VS Code UI npm ci") }
        "VS Code compile" { return @("VS Code npm ci", "Asset preparation", "Asset drift check") }
        "VS Code lint" { return @("VS Code npm ci") }
        "VS Code VSIX package" { return @("VS Code npm ci", "VS Code compile", "VS Code UI build", "Asset drift check") }
        "VS Code unit tests" { return @("VS Code npm ci", "VS Code compile") }
        "VS Code UI lint" { return @("VS Code UI npm ci") }
        "VS Code UI build" { return @("VS Code UI npm ci") }
        "VS Code UI unit tests" { return @("VS Code UI npm ci", "VS Code UI build") }
        "Scale certification smoke" { return @("Dotnet build") }
        "Cert baseline regression check (smoke)" { return @("Scale certification smoke") }
        "Scale certification standard" { return @("Dotnet build") }
        "Cert baseline regression check (standard)" { return @("Scale certification standard") }
        "Spill allocation budget (10M)" { return @("Dotnet build") }
        default { return @() }
    }
}

function Get-FailedPreReleasePrerequisites {
    param(
        [string]$Name,
        [System.Collections.Generic.List[object]]$Results
    )

    $failedDependencies = New-Object System.Collections.Generic.List[string]
    foreach ($dependencyName in @(Get-PreReleasePhaseDependencies $Name)) {
        $dependency = $Results | Where-Object { $_.name -eq $dependencyName } | Select-Object -Last 1
        if (-not $dependency) {
            continue
        }

        $isDependencySkip = $dependency.status -eq "Skipped" -and $dependency.note -like "Skipped because prerequisite phase*"
        if ($dependency.status -eq "Failed" -or $isDependencySkip) {
            $failedDependencies.Add($dependencyName)
        }
    }

    return $failedDependencies.ToArray()
}

function Write-PreReleaseFailureSummary {
    param([array]$Failures)

    if (-not $Failures -or $Failures.Count -eq 0) {
        return
    }

    Write-Host ""
    Write-Host "Failed phases:" -ForegroundColor Red
    foreach ($failure in $Failures) {
        Write-Host ("  - {0}: {1}" -f $failure.name, $failure.note) -ForegroundColor Red
        if ($failure.log) {
            Write-Host ("    Log: {0}" -f $failure.log) -ForegroundColor Yellow
        }
    }
}

function Start-PhaseWatchdog {
    param(
        [string]$Name,
        [string]$LogPath,
        [string]$LogBase
    )

    if ($NoWatchdog) { return $null }

    $watchScript = Join-Path $ScriptRoot "lib/Watch-PhaseTimeout.ps1"
    if (-not (Test-Path -LiteralPath $watchScript)) {
        throw "Required phase watchdog is missing at $watchScript."
    }

    $markerPath = $LogBase + ".running"
    $reasonPath = $LogBase + ".timeout"
    Remove-Item -LiteralPath $reasonPath -Force -ErrorAction SilentlyContinue
    # The marker is the watchdog's liveness signal for the phase: while it exists the phase is
    # still running, and removing it is how the parent says "stand down" without a kill.
    (Get-Date).ToString("o") | Set-Content -LiteralPath $markerPath -Encoding UTF8

    try {
        $process = Start-PhaseWatchdogProcess -PowerShellPath $PowerShellExe -Arguments @(
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $watchScript,
            "-OwnerPid", $PID,
            "-LogPath", $LogPath,
            "-MarkerPath", $markerPath,
            "-ReasonPath", $reasonPath,
            "-PhaseName", $Name,
            "-StallSeconds", ($PhaseStallMinutes * 60),
            "-HardSeconds", ($PhaseTimeoutMinutes * 60)
        )
    }
    catch {
        Remove-Item -LiteralPath $markerPath -Force -ErrorAction SilentlyContinue
        throw "Cannot start the required phase watchdog: $($_.Exception.Message)"
    }

    return [ordered]@{ Process = $process; MarkerPath = $markerPath; ReasonPath = $reasonPath }
}

function Stop-PhaseWatchdog {
    param($Watchdog)

    if (-not $Watchdog) { return $null }

    # Drop the marker first: a watchdog mid-poll sees the phase is over and exits on its own rather
    # than racing us into killing a subtree that has already finished.
    Remove-Item -LiteralPath $Watchdog.MarkerPath -Force -ErrorAction SilentlyContinue

    $reason = $null
    if (Test-Path -LiteralPath $Watchdog.ReasonPath) {
        $reason = (Get-Content -LiteralPath $Watchdog.ReasonPath -Raw).Trim()
    }

    try {
        if (-not $Watchdog.Process.HasExited) {
            $Watchdog.Process.Kill()
        }
    }
    catch { }

    return $reason
}

function Invoke-LoggedPhase {
    param(
        [string]$Name,
        [string]$Command,
        [scriptblock]$Action,
        [hashtable]$PreviousPhaseMap,
        [string]$Fingerprint,
        [System.Collections.Generic.List[object]]$Results,
        [string[]]$Artifacts = @(),
        [switch]$AlwaysRun
    )

    $failedDependencies = @(Get-FailedPreReleasePrerequisites -Name $Name -Results $Results)
    if ($failedDependencies.Count -gt 0) {
        $phaseLog = Join-Path $RunDir (($Name -replace '[^A-Za-z0-9_.-]', '_') + ".log")
        $note = "Skipped because prerequisite phase(s) failed: $($failedDependencies -join ', ')."
        $note | Set-Content -Path $phaseLog -Encoding UTF8

        $Results.Add([ordered]@{
            name = $Name
            command = $Command
            status = "Skipped"
            elapsedSeconds = 0
            log = $phaseLog
            artifacts = @($Artifacts)
            note = $note
        })

        $hasAnyFailure = $Results | Where-Object { $_.status -eq "Failed" }
        Save-State -Results $Results.ToArray() -Status $(if ($hasAnyFailure) { "Failed" } else { "Running" }) -Fingerprint $Fingerprint
        Write-Host "SKIP $Name - $note" -ForegroundColor DarkGray
        return
    }

    if ($Resume -and -not $AlwaysRun -and $PreviousPhaseMap.ContainsKey($Name)) {
        $previous = $PreviousPhaseMap[$Name]
        if (Test-PreReleasePhaseReusable -PreviousPhase $previous -Command $Command) {
            $Results.Add([ordered]@{
                name = $Name
                command = $Command
                status = "Passed"
                elapsedSeconds = 0
                completedAt = $previous.completedAt
                log = $previous.log
                artifacts = @($previous.artifacts)
                note = "Reused by -Resume; matching command passed within seven days for this source fingerprint and its log exists."
            })
            $hasAnyFailure = $Results | Where-Object { $_.status -eq "Failed" }
            Save-State -Results $Results.ToArray() -Status $(if ($hasAnyFailure) { "Failed" } else { "Running" }) -Fingerprint $Fingerprint
            Write-Host "SKIP $Name" -ForegroundColor DarkGray
            return
        }
    }

    Write-Host ""
    Write-Host "==> $Name" -ForegroundColor Cyan
    Write-Host "    $Command" -ForegroundColor DarkGray

    $phaseLogBase = Join-Path $RunDir (($Name -replace '[^A-Za-z0-9_.-]', '_'))
    $phaseLog = $phaseLogBase + ".log"
    $timer = [System.Diagnostics.Stopwatch]::StartNew()
    $status = "Passed"
    $note = ""

    # Start clean: the streamed writes below append, and a re-run of a failed phase under -Resume
    # would otherwise read as one log with two interleaved attempts in it.
    Remove-Item -LiteralPath $phaseLog -Force -ErrorAction SilentlyContinue
    # Tee-Object creates nothing for a phase that prints nothing (a clean Format verify), and release
    # evidence requires every passed phase's log to exist.
    New-Item -ItemType File -Path $phaseLog -Force | Out-Null

    $watchdog = Start-PhaseWatchdog -Name $Name -LogPath $phaseLog -LogBase $phaseLogBase

    try {
        Push-Location $RepoRoot
        try {
            $oldPreference = $ErrorActionPreference
            $ErrorActionPreference = "Continue"
            try {
                # Streamed, not collected. The old form was `$output = & $Action 2>&1` followed by a
                # single Tee-Object once the phase returned, so a phase that hung wrote nothing at
                # all: no log to read, no way to tell a wedged phase from a slow one. Streaming also
                # gives the watchdog its heartbeat — the log's last-write time is what it watches.
                & $Action 2>&1 | Tee-Object -FilePath $phaseLog -Append
            }
            finally {
                $ErrorActionPreference = $oldPreference
            }
            $exitCode = if ($LASTEXITCODE -ne $null) { $LASTEXITCODE } else { 0 }
            if ($exitCode -ne 0) {
                throw "Command exited with code $exitCode"
            }
        }
        finally {
            Pop-Location
        }
    }
    catch {
        $status = "Failed"
        $note = $_.Exception.Message
        if (-not (Test-Path $phaseLog)) {
            $note | Set-Content -Path $phaseLog -Encoding UTF8
        }
    }
    finally {
        $timer.Stop()
        # A watchdog trip surfaces as a non-zero exit from the killed child, which the catch above
        # already turned into a failure. Replace that generic note with the reason the phase was
        # killed, so the report says "no output for 22 minutes" rather than "exited with code 1".
        $timeoutReason = Stop-PhaseWatchdog -Watchdog $watchdog
        if ($timeoutReason) {
            $status = "Failed"
            $note = $timeoutReason
            Add-Content -Path $phaseLog -Value "`n$timeoutReason" -Encoding UTF8
        }
    }

    $result = [ordered]@{
        name = $Name
        command = $Command
        status = $status
        elapsedSeconds = [Math]::Round($timer.Elapsed.TotalSeconds, 2)
        completedAt = [datetimeoffset]::UtcNow.ToString('o')
        log = $phaseLog
        artifacts = @($Artifacts)
        note = $note
    }
    $Results.Add($result)
    $hasAnyFailure = $Results | Where-Object { $_.status -eq "Failed" }
    Save-State -Results $Results.ToArray() -Status $(if ($hasAnyFailure) { "Failed" } else { "Running" }) -Fingerprint $Fingerprint

    if ($status -eq "Failed") {
        Write-Host "FAILED $Name" -ForegroundColor Red
        Write-Host "Log: $phaseLog" -ForegroundColor Yellow
        Write-Host "Note: $note" -ForegroundColor DarkYellow
    }
    else {
        Write-Host "PASS $Name ($($result.elapsedSeconds)s)" -ForegroundColor Green
    }
}

function Write-Reports {
    param(
        [array]$Results,
        [string]$Status,
        [string]$Fingerprint,
        [datetime]$StartedAt
    )

    $finishedAt = Get-Date
    $report = [ordered]@{
        generatedAt = $finishedAt.ToString("o")
        runId = $RunId
        status = $Status
        sourceFingerprint = $Fingerprint
        configuration = $Configuration
        elapsedSeconds = [Math]::Round(($finishedAt - $StartedAt).TotalSeconds, 2)
        phases = @($Results)
    }

    $report | ConvertTo-Json -Depth 8 | Set-Content -Path $ReportJsonPath -Encoding UTF8

    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# ETL-SQL Pre-Release Validation")
    $lines.Add("")
    $lines.Add(('Run: `{0}`' -f $RunId))
    $lines.Add("")
    $lines.Add(('Status: **{0}**' -f $Status))
    $lines.Add("")
    $lines.Add(('Generated: {0}' -f $finishedAt.ToString('yyyy-MM-dd HH:mm:ss')))
    $lines.Add("")
    $lines.Add(('Configuration: `{0}`' -f $Configuration))
    $lines.Add("")
    $lines.Add(('Source fingerprint: `{0}`' -f $Fingerprint))
    $lines.Add("")
    $lines.Add("| Phase | Status | Seconds | Command | Log | Artifacts |")
    $lines.Add("| :--- | :---: | ---: | :--- | :--- | :--- |")
    foreach ($r in $Results) {
        $relativeLog = Resolve-Path -LiteralPath $r.log -ErrorAction SilentlyContinue
        $logText = if ($relativeLog) { $relativeLog.Path } else { $r.log }
        $artifactText = ""
        if ($r.artifacts) {
            $artifactText = (@($r.artifacts) | ForEach-Object {
                $artifactPath = Resolve-Path -LiteralPath $_ -ErrorAction SilentlyContinue
                if ($artifactPath) { $artifactPath.Path } else { $_ }
            }) -join "<br>"
        }
        $escapedCommand = ($r.command -replace '\|', '\|')
        $lines.Add(('| {0} | {1} | {2} | `{3}` | `{4}` | {5} |' -f $r.name, $r.status, $r.elapsedSeconds, $escapedCommand, $logText, $artifactText))
    }
    $lines.Add("")
    if ($Status -ne "Passed") {
        $failures = @($Results | Where-Object { $_.status -eq "Failed" })
        if ($failures.Count -gt 0) {
            $lines.Add("## Failed phases")
            $lines.Add("")
            foreach ($failure in $failures) {
                $lines.Add(('- **{0}** - {1}' -f $failure.name, $failure.note))
                if ($failure.log) {
                    $lines.Add(('  Log: `{0}`' -f $failure.log))
                }
            }
        }
    }

    $lines | Set-Content -Path $ReportMarkdownPath -Encoding UTF8
}

if ($Explain) {
    Show-PreReleasePlan
    exit 0
}

New-Item -ItemType Directory -Force -Path $RunDir | Out-Null

# Preflight git signing configuration check
try {
    $gpgFormat = (& git config --get gpg.format 2>$null) -join ""
    if ($gpgFormat.Trim() -eq "ssh") {
        $allowedSigners = (& git config --get gpg.ssh.allowedSignersFile 2>$null) -join ""
        if ([string]::IsNullOrWhiteSpace($allowedSigners)) {
            Write-Host ""
            Write-Host "=========================================================================" -ForegroundColor Yellow
            Write-Host "WARNING: Git config 'gpg.format' is set to 'ssh', but 'gpg.ssh.allowedSignersFile' is not set." -ForegroundColor Yellow
            Write-Host "Without allowedSignersFile, Git cannot verify SSH-signed commits, which may lead to false-negative verification failures." -ForegroundColor Yellow
            Write-Host "To fix this, configure your allowed signers file, e.g.:" -ForegroundColor Yellow
            Write-Host "  git config --global gpg.ssh.allowedSignersFile ~/.ssh/allowed_signers" -ForegroundColor Yellow
            Write-Host "=========================================================================" -ForegroundColor Yellow
            Write-Host ""
        }
    }
}
catch { }

# ── Fail-fast preflight ─────────────────────────────────────────────────────
#
# Three things reliably turn an error into an unbounded hang rather than a failure. Each is cheap to
# rule out here, and doing so costs seconds against hours of a stalled gate.
function Invoke-HangPreflight {
    Write-Host "Preflight: making failures fail rather than hang..." -ForegroundColor Cyan

    # 1. A crashed test host must not raise the Windows Error Reporting dialog. WER's default is to
    #    show UI, and a modal dialog on an unattended machine blocks the process forever — the crash
    #    is never reported as a failure because the crashing process never exits. Scoped to this
    #    process tree via the environment, so nothing on the machine is reconfigured.
    $env:DOTNET_DbgEnableMiniDump = "0"
    $env:COMPlus_DbgEnableMiniDump = "0"
    # A managed crash should terminate the process rather than wait for a debugger to attach.
    $env:DOTNET_DbgWaitForDebuggerAttach = "0"
    $env:COMPlus_DbgWaitForDebuggerAttach = "0"

    # 2. Any tool that decides to prompt must hit EOF instead of an operator who is not there.
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
    $env:DOTNET_NOLOGO = "1"
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
    $env:POWERSHELL_UPDATECHECK = "Off"
    $env:CI = "true"

    # 3. Clear only stale test processes whose command line proves workspace ownership. Browser
    # names alone cannot distinguish a test instance from the maintainer's interactive browser.
    $stale = @()
    if ($IsWindows) {
        try {
            $candidates = @(Get-CimInstance Win32_Process -Filter "Name='chromedriver.exe' OR Name='testhost.exe' OR Name='vstest.console.exe' OR Name='msedgedriver.exe'" -ErrorAction Stop)
            foreach ($candidate in $candidates) {
                if ($candidate.ProcessId -eq $PID -or [string]::IsNullOrWhiteSpace($candidate.CommandLine)) { continue }
                if ($candidate.CommandLine.Contains([string]$RepoRoot, [StringComparison]::OrdinalIgnoreCase)) {
                    $proc = Get-Process -Id $candidate.ProcessId -ErrorAction SilentlyContinue
                    if ($proc) { $stale += $proc }
                }
            }
        } catch {
            Write-Host '  Cannot prove stale test-process ownership; no processes cleared.' -ForegroundColor DarkYellow
        }
    }
    if ($stale.Count -gt 0) {
        Write-Host "  Clearing $($stale.Count) leftover process(es) from an earlier run: $(($stale | ForEach-Object { $_.ProcessName } | Sort-Object -Unique) -join ', ')" -ForegroundColor Yellow
        foreach ($proc in $stale) {
            try { Stop-Process -Id $proc.Id -Force -ErrorAction Stop } catch { }
        }
    }

    # An interrupted lane leaves MSBuild and compiler server nodes behind — one abandoned run left 43
    # of them — and they hold file locks that make the next build wait rather than fail. Shutting
    # them down is the supported, targeted way to reclaim those: killing every `dotnet` process by
    # name would take this gate's own tooling with it.
    try {
        & dotnet build-server shutdown 2>&1 | Out-Null
        Write-Host "  Build servers shut down." -ForegroundColor DarkGray
    }
    catch {
        Write-Host "  (could not shut down build servers: $($_.Exception.Message))" -ForegroundColor DarkYellow
    }

    # 4. If Docker phases are requested, prove the daemon answers *now*. An unresponsive Docker
    #    Desktop makes the CLI wait rather than error, so the Docker phase hangs instead of failing,
    #    and it sits deep in the run where the cost of discovering it is highest.
    if ($EffectiveIncludeDockerIntegration) {
        $dockerCmd = Get-Command docker -ErrorAction SilentlyContinue
        if (-not $dockerCmd) {
            throw "-IncludeDockerIntegration was requested but 'docker' is not on PATH. Install/start Docker or drop the switch."
        }
        # Start-Process refuses to send both streams to one path, so the probe gets two temp files.
        $probeOut = [System.IO.Path]::GetTempFileName()
        $probeErr = [System.IO.Path]::GetTempFileName()
        try {
            $probe = Start-Process -FilePath $dockerCmd.Source -ArgumentList @("version", "--format", "{{.Server.Os}}") `
                -NoNewWindow -PassThru -RedirectStandardOutput $probeOut -RedirectStandardError $probeErr
            if (-not $probe.WaitForExit(60000)) {
                try { $probe.Kill() } catch { }
                throw "-IncludeDockerIntegration was requested but 'docker version' did not answer within 60s. The daemon is unresponsive; start Docker Desktop and retry rather than letting the Docker phase hang."
            }
            if ($probe.ExitCode -ne 0) {
                $detail = (Get-Content -LiteralPath $probeErr -Raw -ErrorAction SilentlyContinue)
                throw "-IncludeDockerIntegration was requested but 'docker version' failed with exit code $($probe.ExitCode). Start the Docker daemon and retry. $($detail -replace '\s+', ' ')"
            }
        }
        finally {
            Remove-Item -LiteralPath $probeOut, $probeErr -Force -ErrorAction SilentlyContinue
        }
        Write-Host "  Docker daemon responded." -ForegroundColor DarkGray
    }

    if ($NoWatchdog) {
        Write-Host "  Watchdog DISABLED (-NoWatchdog): phases run unbounded." -ForegroundColor Yellow
    }
    else {
        Write-Host "  Watchdog armed: stall $PhaseStallMinutes min, hard cap $PhaseTimeoutMinutes min per phase." -ForegroundColor DarkGray
    }
}

Invoke-HangPreflight

$startedAt = Get-Date
$fingerprint = Get-SourceFingerprint
$previousState = Read-State
$previousPhaseMap = @{}

if ($Resume) {
    if (-not $previousState) {
        throw "-Resume was specified, but no previous state exists at $StatePath."
    }

    if (-not $ForceResume -and $previousState.sourceFingerprint -ne $fingerprint) {
        throw "Source fingerprint changed since the previous run. Rerun without -Resume. -ForceResume is only for development iteration, not release evidence."
    }

    if (-not $ForceResume -and ($previousState.evidenceSchemaVersion -ne 1 -or $previousState.scope.forceResume -ne $false)) {
        throw 'Previous run has unknown or forced-resume scope. Start a fresh run without -Resume for release evidence.'
    }
    $previousPhaseMap = Convert-PhaseMap $previousState
    # Carry the original artifact paths through repeated resumes. Changing a run directory must not
    # rerun the memory-heavy lanes just to add the Docker segment to the same candidate evidence.
    if ($previousState.coverageResultsRelative) { $CoverageResultsRelative = $previousState.coverageResultsRelative }
    if ($previousState.coverageReportDirectory) { $CoverageReportDir = $previousState.coverageReportDirectory }
    if ($previousState.smokeBaselineReport) { $smokeBaselineReport = $previousState.smokeBaselineReport }
    if ($previousState.standardBaselineReport) { $standardBaselineReport = $previousState.standardBaselineReport }
}

$results = New-Object System.Collections.Generic.List[object]
$smokeScaleOutput = Join-Path (Split-Path -Parent $smokeBaselineReport) 'scale-smoke'
$standardScaleOutput = Join-Path (Split-Path -Parent $standardBaselineReport) 'scale-standard'
$smokeScaleJson = Join-Path $smokeScaleOutput 'cert-report.json'
$standardScaleJson = Join-Path $standardScaleOutput 'cert-report.json'
$spillAllocationOutput = Join-Path (Split-Path -Parent $standardBaselineReport) 'spill-allocation'
$spillAllocationJson = Join-Path $spillAllocationOutput ("profile-10000000rows-{0}.json" -f ((& git -C $RepoRoot rev-parse --short HEAD).Trim()))

try {
    Invoke-LoggedPhase "Source preflight" `
        "node scripts/release-preflight.mjs" `
        { & node "scripts/setup-actionlint.mjs"; if ($LASTEXITCODE -ne 0) { throw "Workflow checker setup failed." }; & node "scripts/release-preflight.mjs" } `
        $previousPhaseMap $fingerprint $results -AlwaysRun

    Invoke-LoggedPhase "Asset preparation" `
        "node .\scripts\sync-assets.js" `
        { & node ".\scripts\sync-assets.js" } `
        $previousPhaseMap $fingerprint $results -AlwaysRun

    Invoke-LoggedPhase "Asset drift check" `
        "node .\scripts\sync-assets.js -Check" `
        { & node ".\scripts\sync-assets.js" "-Check" } `
        $previousPhaseMap $fingerprint $results -AlwaysRun

    # The index can change without the source fingerprint changing, so this runs on every resume.
    Invoke-LoggedPhase "Asset ownership check" `
        "node .\scripts\browser-asset-ownership.mjs --check" `
        { & node ".\scripts\browser-asset-ownership.mjs" "--check" } `
        $previousPhaseMap $fingerprint $results -AlwaysRun

    Invoke-LoggedPhase "Changelog compilation" `
        ".\scripts\Compile-Changelog.ps1" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Compile-Changelog.ps1" } `
        $previousPhaseMap $fingerprint $results

    # Early, fast tripwire: catch real credentials (keys/provider tokens) before they reach the
    # public repo (GitGuardian only fires post-push). High-signal patterns only; allowlist in the script.
    Invoke-LoggedPhase "Secret scan" `
        "node scripts/scan-secrets.js" `
        { & node "scripts/scan-secrets.js"; if ($LASTEXITCODE -ne 0) { throw "Secret scan found potential secret(s) (exit $LASTEXITCODE)." } } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "Dotnet restore" `
        "dotnet restore ETL-SQL.slnx; dotnet tool restore" `
        {
            & dotnet restore "ETL-SQL.slnx"
            if ($LASTEXITCODE -ne 0) { throw "Solution restore failed with exit code $LASTEXITCODE." }
            & dotnet tool restore
            if ($LASTEXITCODE -ne 0) { throw "Local tool restore failed with exit code $LASTEXITCODE." }
        } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "Phase watchdog self-test" `
        ".\scripts\Test-PhaseWatchdog.ps1" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Test-PhaseWatchdog.ps1" } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "Dependency-audit self-test" `
        ".\scripts\Test-DependencyAudit.ps1" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Test-DependencyAudit.ps1" } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "NuGet dependency audit" `
        "dotnet list ETL-SQL.slnx package --outdated/--deprecated/--vulnerable --include-transitive --format json --no-restore" `
        {
            # Reliable under SDK 10.0.300 + CPM: solution-level audit with per-project fallback for
            # deprecated/vulnerable, and a hard, actionable failure if no authoritative audit can run.
            # Keep the diagnostic lines in the phase log; drop only the returned summary object.
            Invoke-NuGetDependencyAudit -RepoRoot $RepoRoot -Solution "ETL-SQL.slnx" |
                Where-Object { $_ -is [string] }
            # NuGet and every npm root, minus the advisories accepted in scripts/accepted-advisories.json.
            $advisories = Join-Path ([IO.Path]::GetTempPath()) "library-advisories-$([guid]::NewGuid().ToString('N')).json"
            try {
                & node "scripts/library-advisories.mjs" "audit" "." $advisories
                if ($LASTEXITCODE -ne 0) { throw "The library advisory check could not run." }
                & node "scripts/library-advisories.mjs" "gate" $advisories
                if ($LASTEXITCODE -ne 0) { throw "Known library advisories block the release. See SECURITY.md section 14.1." }
            }
            finally { Remove-Item -LiteralPath $advisories -ErrorAction SilentlyContinue }
        } `
        $previousPhaseMap $fingerprint $results

    # The release attaches sbom.json; generate it and assert its component version matches the single
    # source of truth so a broken generator or a re-hardcoded version is caught before release.
    Invoke-LoggedPhase "SBOM generation" `
        "node scripts/generate-sbom.js (component version must match Directory.Build.props)" `
        {
            & node "scripts/generate-sbom.js"
            if ($LASTEXITCODE -ne 0) { throw "generate-sbom.js failed with exit code $LASTEXITCODE" }
            $expected = [regex]::Match((Get-Content "Directory.Build.props" -Raw), '<VersionPrefix>([\d.]+)</VersionPrefix>').Groups[1].Value
            $actual = (Get-Content "release/sbom.json" -Raw | ConvertFrom-Json).metadata.component.version
            if ($actual -ne $expected) { throw "SBOM version '$actual' does not match Directory.Build.props '$expected'." }
            Write-Output "SBOM component version $actual matches Directory.Build.props."
        } `
        $previousPhaseMap $fingerprint $results

    # Licence-compliance gate. Nothing in the pipeline checked the inventory against the real package
    # graph, so it drifted silently once the connector projects were split — the file still credited
    # the monolith for packages that had moved. Vulnerability scanning is deliberately not repeated
    # here: the "NuGet dependency audit" phase above already fails on advisories *and* deprecated
    # packages, with a per-project fallback for the solution-level CPM bug.
    Invoke-LoggedPhase "Third-party inventory drift" `
        "node scripts/generate-third-party-inventory.js --check" `
        {
            & node "scripts/generate-third-party-inventory.js" "--check"
            if ($LASTEXITCODE -ne 0) {
                throw "THIRD-PARTY-INVENTORY.md is out of date. Run: node scripts/generate-third-party-inventory.js"
            }
        } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "Dotnet build" `
        "dotnet build ETL-SQL.slnx --configuration $Configuration --no-restore" `
        { & dotnet build "ETL-SQL.slnx" "--configuration" $Configuration "--no-restore" } `
        $previousPhaseMap $fingerprint $results

    # Matches the CI 'dotnet format --verify-no-changes' gate so formatting drift fails locally
    # (a fast static check) before the long test lanes run. On drift, the fix is applied automatically
    # with 'dotnet format' so it never has to be run by hand — the phase then fails with an actionable
    # message so the reformatted files are reviewed and committed (and thus reach CI), then re-run.
    Invoke-LoggedPhase "Format verify" `
        "dotnet format ETL-SQL.slnx --verify-no-changes --no-restore (auto-applies 'dotnet format' on drift)" `
        {
            & dotnet format "ETL-SQL.slnx" "--verify-no-changes" "--no-restore"
            if ($LASTEXITCODE -ne 0) {
                Write-Output "Formatting drift detected. Applying 'dotnet format' to fix it..."
                & dotnet format "ETL-SQL.slnx" "--no-restore"
                if ($LASTEXITCODE -ne 0) {
                    throw "dotnet format failed to apply fixes (exit $LASTEXITCODE)."
                }
                throw "Formatting drift was found and automatically fixed in the working tree. Review and commit the reformatted files, then re-run without -Resume."
            }
        } `
        $previousPhaseMap $fingerprint $results

    if (-not $EffectiveSkipScale) {
        Invoke-LoggedPhase "Scale certification smoke" `
            ".\scripts\Test-ScaleCertification.ps1 -Tier Smoke -OutDir $smokeScaleOutput" `
            { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Test-ScaleCertification.ps1" "-Tier" "Smoke" "-OutDir" $smokeScaleOutput } `
            $previousPhaseMap $fingerprint $results @($smokeScaleJson, (Join-Path $smokeScaleOutput 'cert-report.md'))

        Invoke-LoggedPhase "Cert baseline regression check (smoke)" `
            ".\scripts\Compare-CertBaseline.ps1 -NewReport $smokeScaleJson -DeterministicReportOnly -MarkdownReport $smokeBaselineReport" `
            { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Compare-CertBaseline.ps1" "-NewReport" $smokeScaleJson "-DeterministicReportOnly" "-MarkdownReport" $smokeBaselineReport } `
            $previousPhaseMap $fingerprint $results @($smokeBaselineReport)
    }

    if ($EffectiveIncludeStandardScale) {
        Invoke-LoggedPhase "Scale certification standard" `
            ".\scripts\Test-ScaleCertification.ps1 -Tier Standard -OutDir $standardScaleOutput" `
            { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Test-ScaleCertification.ps1" "-Tier" "Standard" "-OutDir" $standardScaleOutput } `
            $previousPhaseMap $fingerprint $results @($standardScaleJson, (Join-Path $standardScaleOutput 'cert-report.md'))

        Invoke-LoggedPhase "Cert baseline regression check (standard)" `
            ".\scripts\Compare-CertBaseline.ps1 -NewReport $standardScaleJson -DeterministicReportOnly -MarkdownReport $standardBaselineReport" `
            { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Compare-CertBaseline.ps1" "-NewReport" $standardScaleJson "-DeterministicReportOnly" "-MarkdownReport" $standardBaselineReport } `
            $previousPhaseMap $fingerprint $results @($standardBaselineReport)

        # Release configuration is already built by the Dotnet build phase, hence -SkipBuild.
        Invoke-LoggedPhase "Spill allocation budget (10M)" `
            ".\scripts\Test-SpillAllocProfile.ps1 -Rows 10000000 -SkipBuild -OutDir $spillAllocationOutput" `
            { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Test-SpillAllocProfile.ps1" "-Rows" "10000000" "-SkipBuild" "-OutDir" $spillAllocationOutput } `
            $previousPhaseMap $fingerprint $results @($spillAllocationJson)
    }

    Invoke-LoggedPhase "Smoke lane" `
        ".\scripts\test-lane.ps1 -Lane smoke -Configuration $Configuration -NoRestore -NoBuild" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\test-lane.ps1" "-Lane" "smoke" "-Configuration" $Configuration "-NoRestore" "-NoBuild" } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "Fast lane" `
        ".\scripts\test-lane.ps1 -Lane fast -Configuration $Configuration -NoRestore -NoBuild" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\test-lane.ps1" "-Lane" "fast" "-Configuration" $Configuration "-NoRestore" "-NoBuild" } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "EBNF conformance lane" `
        ".\scripts\test-lane.ps1 -Lane ebnf -Configuration $Configuration -NoRestore -NoBuild" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\test-lane.ps1" "-Lane" "ebnf" "-Configuration" $Configuration "-NoRestore" "-NoBuild" } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "Engine lane" `
        ".\scripts\test-lane.ps1 -Lane engine -Configuration $Configuration -NoRestore -NoBuild -CollectCoverage -ResultsDirectory $CoverageResultsRelative" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\test-lane.ps1" "-Lane" "engine" "-Configuration" $Configuration "-NoRestore" "-NoBuild" "-CollectCoverage" "-ResultsDirectory" $CoverageResultsRelative } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "Coverage gate" `
        ".\scripts\Test-CoverageGate.ps1 -CoverageDirectory $CoverageResultsRelative -ReportDirectory $CoverageReportDir -MinimumLineCoverage 70 -Configuration $Configuration -NoRestore -NoBuild" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Test-CoverageGate.ps1" "-CoverageDirectory" $CoverageResultsRelative "-ReportDirectory" $CoverageReportDir "-MinimumLineCoverage" "70" "-Configuration" $Configuration "-NoRestore" "-NoBuild" } `
        $previousPhaseMap $fingerprint $results @(
            (Join-Path $CoverageReportDir "Summary.txt"),
            (Join-Path $CoverageReportDir "coverage-gate.json"),
            (Join-Path $CoverageReportDir "Cobertura.xml")
        )

    Invoke-LoggedPhase "Portal lane" `
        ".\scripts\test-lane.ps1 -Lane portal -Configuration $Configuration -NoRestore -NoBuild" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\test-lane.ps1" "-Lane" "portal" "-Configuration" $Configuration "-NoRestore" "-NoBuild" } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "Browser lane" `
        ".\scripts\test-lane.ps1 -Lane browser -Configuration $Configuration -NoRestore -NoBuild" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\test-lane.ps1" "-Lane" "browser" "-Configuration" $Configuration "-NoRestore" "-NoBuild" } `
        $previousPhaseMap $fingerprint $results

    # Explicit release gate: prove the in-place N->N+1 upgrade drill on its own so it can never be
    # silently lost inside the broader Portal lane. This named phase makes the upgrade gate visible
    # and independently logged.
    Invoke-LoggedPhase "N->N+1 upgrade-path drill" `
        "dotnet test tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj --filter FullyQualifiedName~UpgradePathDrillTests --configuration $Configuration --no-restore --no-build" `
        { & dotnet test "tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj" "--filter" "FullyQualifiedName~UpgradePathDrillTests" "--configuration" $Configuration "--no-restore" "--no-build" } `
        $previousPhaseMap $fingerprint $results

    # Two passes, split into granular checkpoints: sample output is gitignored, so a sample that writes
    # to a persistent store can pass on a clean checkout and fail for every user who runs it a second time.
    Invoke-LoggedPhase "Sample scripts (pass 1)" `
        ".\scripts\Test-AllSamples.ps1 -Passes 1 -Configuration $Configuration" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Test-AllSamples.ps1" "-Passes" "1" "-Configuration" $Configuration } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "Sample scripts (pass 2)" `
        ".\scripts\Test-AllSamples.ps1 -Passes 1 -Configuration $Configuration" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Test-AllSamples.ps1" "-Passes" "1" "-Configuration" $Configuration } `
        $previousPhaseMap $fingerprint $results

    Invoke-LoggedPhase "HA soak contract gate" `
        ".\scripts\Test-HaSoakContracts.ps1" `
        { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Test-HaSoakContracts.ps1" } `
        $previousPhaseMap $fingerprint $results

    if ($IncludeSlt) {
        Invoke-LoggedPhase "SLT lane" `
            ".\scripts\test-lane.ps1 -Lane slt -Configuration $Configuration -NoRestore -NoBuild" `
            { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\test-lane.ps1" "-Lane" "slt" "-Configuration" $Configuration "-NoRestore" "-NoBuild" } `
            $previousPhaseMap $fingerprint $results
    }

    if (-not $EffectiveSkipNode) {
        Invoke-LoggedPhase "VS Code npm ci" `
            "npm ci (src\etl-sql-vscode)" `
            { Push-Location "src\etl-sql-vscode"; try { & npm ci } finally { Pop-Location } } `
            $previousPhaseMap $fingerprint $results

        Invoke-LoggedPhase "VS Code UI npm ci" `
            "npm ci (src\etl-sql-vscode\ui)" `
            { Push-Location "src\etl-sql-vscode\ui"; try { & npm ci } finally { Pop-Location } } `
            $previousPhaseMap $fingerprint $results

        Invoke-LoggedPhase "VS Code npm audit" `
            "npm outdated / npm audit (extension, UI, typecheck, lint, CodeMirror, VSIX)" `
            {
                $npmRoots = @(
                    [ordered]@{ label = "src\etl-sql-vscode"; path = "src\etl-sql-vscode" },
                    [ordered]@{ label = "src\etl-sql-vscode\ui"; path = "src\etl-sql-vscode\ui" },
                    [ordered]@{ label = "scripts\typecheck"; path = "scripts\typecheck" },
                    [ordered]@{ label = "scripts\lint"; path = "scripts\lint" },
                    [ordered]@{ label = "scripts\codemirror"; path = "scripts\codemirror" },
                    [ordered]@{ label = "scripts\vsix"; path = "scripts\vsix" }
                )

                $totalOutdated = 0
                foreach ($root in $npmRoots) {
                    $outdated = Invoke-NpmJsonCommand -WorkingDirectory $root.path -Arguments @("outdated", "--json") -AllowNonZeroExit
                    $outdatedFindings = @(Get-NpmOutdatedFindings -AuditResult $outdated)
                    $totalOutdated += $outdatedFindings.Count

                    Write-Output ("[{0}] Outdated packages: {1}" -f $root.label, $outdatedFindings.Count)
                    foreach ($finding in ($outdatedFindings | Select-Object -First 20)) {
                        Write-Output ("  - {0}" -f (Format-NpmOutdatedFinding $finding))
                    }
                    if ($outdatedFindings.Count -gt 20) {
                        Write-Output ("  - ... and {0} more" -f ($outdatedFindings.Count - 20))
                    }

                    $audit = Invoke-NpmJsonCommand -WorkingDirectory $root.path -Arguments @("audit", "--json") -AllowNonZeroExit
                    $auditFindings = Get-NpmAuditFindings -AuditResult $audit
                    Write-Output ("[{0}] Vulnerabilities: total={1}, low={2}, moderate={3}, high={4}, critical={5}" -f $root.label, $auditFindings.total, $auditFindings.low, $auditFindings.moderate, $auditFindings.high, $auditFindings.critical)

                    foreach ($finding in ($auditFindings.packages | Select-Object -First 20)) {
                        Write-Output ("  - {0}" -f (Format-NpmVulnerabilityFinding $finding))
                    }
                    if ($auditFindings.packages.Count -gt 20) {
                        Write-Output ("  - ... and {0} more" -f ($auditFindings.packages.Count - 20))
                    }
                }

                Write-Output ("Total outdated npm packages across audited roots: {0}" -f $totalOutdated)
            } `
            $previousPhaseMap $fingerprint $results

        Invoke-LoggedPhase "VS Code compile" `
            "npm run compile (src\etl-sql-vscode)" `
            { Push-Location "src\etl-sql-vscode"; try { & npm run compile } finally { Pop-Location } } `
            $previousPhaseMap $fingerprint $results

        Invoke-LoggedPhase "VS Code lint" `
            "npm run lint (src\etl-sql-vscode)" `
            { Push-Location "src\etl-sql-vscode"; try { & npm run lint } finally { Pop-Location } } `
            $previousPhaseMap $fingerprint $results

        Invoke-LoggedPhase "VS Code UI lint" `
            "npm run lint (src\etl-sql-vscode\ui)" `
            { Push-Location "src\etl-sql-vscode\ui"; try { & npm run lint } finally { Pop-Location } } `
            $previousPhaseMap $fingerprint $results

        Invoke-LoggedPhase "VS Code UI build" `
            "npm run build (src\etl-sql-vscode\ui)" `
            { Push-Location "src\etl-sql-vscode\ui"; try { & npm run build } finally { Pop-Location } } `
            $previousPhaseMap $fingerprint $results

        Invoke-LoggedPhase "VS Code UI unit tests" `
            "npm run test:unit (src\etl-sql-vscode\ui)" `
            { Push-Location "src\etl-sql-vscode\ui"; try { & npm run test:unit } finally { Pop-Location } } `
            $previousPhaseMap $fingerprint $results

        # Exercise complete native packaging through the same coordinator used by release builds.
        Invoke-LoggedPhase "VS Code VSIX package" `
            "scripts/build-vsix.ps1 -OutputDir <run>/vsix" `
            {
                & (Join-Path $PSScriptRoot 'build-vsix.ps1') -OutputDir (Join-Path $RunDir 'vsix')
            } `
            $previousPhaseMap $fingerprint $results

        Invoke-LoggedPhase "VS Code unit tests" `
            "npm run test:unit (src\etl-sql-vscode)" `
            { Push-Location "src\etl-sql-vscode"; try { & npm run test:unit } finally { Pop-Location } } `
            $previousPhaseMap $fingerprint $results
    }

    if ($EffectiveIncludeDockerIntegration) {
        Invoke-LoggedPhase "Docker connector integration" `
            "dotnet test tests\ETL-SQL.Tests\ETL-SQL.Tests.csproj --filter Category=Integration --configuration $Configuration --no-restore --no-build" `
            { & dotnet test "tests\ETL-SQL.Tests\ETL-SQL.Tests.csproj" "--filter" "Category=Integration" "--configuration" $Configuration "--no-restore" "--no-build" } `
            $previousPhaseMap $fingerprint $results

        Invoke-LoggedPhase "Docker portal integration" `
            "dotnet test tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj --filter Category=Integration --configuration $Configuration --no-restore --no-build" `
            { & dotnet test "tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj" "--filter" "Category=Integration" "--configuration" $Configuration "--no-restore" "--no-build" } `
            $previousPhaseMap $fingerprint $results

        Invoke-LoggedPhase "Local/container smoke parity" `
            ".\scripts\Invoke-SmokeParity.ps1" `
            { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\Invoke-SmokeParity.ps1" } `
            $previousPhaseMap $fingerprint $results
    }

    if ($EffectiveBuildInstallers) {
        $platformText = $Platforms -join ","
        Invoke-LoggedPhase "Release publish artifacts" `
            ".\scripts\publish-release.ps1 -Platforms $platformText" `
            { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\publish-release.ps1" "-Platforms" $Platforms } `
            $previousPhaseMap $fingerprint $results

        if ($Platforms -contains "win-x64") {
            Invoke-LoggedPhase "Windows MSI" `
                ".\scripts\build-msi.ps1" `
                { & $PowerShellExe "-NoProfile" "-ExecutionPolicy" "Bypass" "-File" ".\scripts\build-msi.ps1" } `
                $previousPhaseMap $fingerprint $results
        }
    }

    $hasFailures = $results | Where-Object { $_.status -eq "Failed" }
    if ($hasFailures) {
        Save-State -Results $results.ToArray() -Status "Failed" -Fingerprint $fingerprint
        Write-Reports -Results $results.ToArray() -Status "Failed" -Fingerprint $fingerprint -StartedAt $startedAt
        Write-Host ""
        Write-Host "Pre-release validation FAILED with $($hasFailures.Count) failure(s)." -ForegroundColor Red
        Write-Host "Report: $ReportMarkdownPath" -ForegroundColor Yellow
        exit 1
    }
    else {
        Save-State -Results $results.ToArray() -Status "Passed" -Fingerprint $fingerprint
        Write-Reports -Results $results.ToArray() -Status "Passed" -Fingerprint $fingerprint -StartedAt $startedAt
        Write-Host ""
        Write-Host "Pre-release validation PASSED." -ForegroundColor Green
        Write-Host "Report: $ReportMarkdownPath" -ForegroundColor Cyan
        exit 0
    }
}
catch {
    Write-Reports -Results $results.ToArray() -Status "Failed" -Fingerprint $fingerprint -StartedAt $startedAt
    Write-Host ""
    Write-Host $_.Exception.Message -ForegroundColor Red
    Write-Host "Report: $ReportMarkdownPath" -ForegroundColor Yellow
    exit 1
}
