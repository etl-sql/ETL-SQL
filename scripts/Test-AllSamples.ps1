<#
.SYNOPSIS
    Executes all ETL-SQL sample and real-world scripts to validate engine integrity.

.DESCRIPTION
    This script finds all *.etlsql files within the current directory (or targeting the scripts folder),
    runs them sequentially through the ETL-SQL runtime engine, and logs their Exit Codes.
    It generates a final color-coded summary report highlighting successes and failures.

    Exits non-zero when any sample fails, so callers (Test-PreRelease.ps1, Master-Release.ps1) can
    gate on it. This mirrors the POSIX twin, test-all-samples.sh.

.PARAMETER Passes
    How many times to run the whole suite. More than one pass proves the samples are re-runnable:
    a sample that writes to a persistent store (a SQLite file, an appended table) can pass on a
    clean checkout and fail for anyone who runs it twice. Sample output is gitignored, so a single
    pass on a fresh CI checkout cannot see that class of defect.

.PARAMETER Configuration
    Build configuration containing the already-built CLI. Defaults to Debug for local development;
    the pre-release gate supplies its selected configuration.

.EXAMPLE
    .\Test-AllSamples.ps1

.EXAMPLE
    .\Test-AllSamples.ps1 -Passes 2
#>

param(
    [ValidateRange(1, 10)]
    [int]$Passes = 1,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$ReleaseMode
)

$ErrorActionPreference = "Stop"

# Navigate to solution root relative to this script's location
$solutionRoot = Split-Path -Path $PSScriptRoot -Parent
Set-Location $solutionRoot

$samplesDir = Join-Path $solutionRoot "samples"
$validatorStateRoot = Join-Path $solutionRoot "release-validation\sample-validator-$PID"
$securityEventOutboxPath = Join-Path $validatorStateRoot "security-events.db"
$sessionRoot = Join-Path $validatorStateRoot "sessions"
$orchestratorDatabasePath = Join-Path $validatorStateRoot "orchestrator.db"
New-Item -ItemType Directory -Path $validatorStateRoot -Force | Out-Null

# Run a copy of the samples, never the repository files: the first run of a script with a literal
# USE PASSWORD or plaintext secret seals it on disk (USE PASSWORD PROMPT, ENC:...). Every pass runs
# the same copy with ETL_SQL_MASTER_PASSWORD set, so a later pass proves a sealed script runs
# unattended. Stage script-relative inputs alongside the copy. samples/output is generated.
$sampleCopyRoot = Join-Path $validatorStateRoot "samples"
$sampleSealPassword = "etlsql-sample-gate"
foreach ($file in Get-ChildItem -Path $samplesDir -File -Recurse) {
    $relative = [IO.Path]::GetRelativePath($samplesDir, $file.FullName)
    if ($relative -like "output[\/]*") { continue }
    $destination = Join-Path $sampleCopyRoot $relative
    New-Item -ItemType Directory -Path (Split-Path $destination -Parent) -Force | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $destination
}
$fixtureRoot = Join-Path $validatorStateRoot 'testdata'
New-Item -ItemType Directory -Path $fixtureRoot -Force | Out-Null
foreach ($fixture in 'test_source.csv', 'test_sales.csv', 'test_large_1M.csv', 'test_stress_SmallTable.csv') {
    Copy-Item -LiteralPath (Join-Path $solutionRoot "testdata/$fixture") -Destination $fixtureRoot
}
$etlScripts = Get-ChildItem -Path $sampleCopyRoot -Include "*.etlsql", "*.rptsql" -Recurse
$total = $etlScripts.Count * $Passes

$pgContainerName = "etlsql-sample-pg-$PID"
$orchContainerName = "etlsql-sample-orch-$PID"
$portalContainerName = "etlsql-sample-portal-$PID"
$startedPgContainer = $false
$startedOrchContainer = $false
$startedPortalContainer = $false

if ($ReleaseMode) {
    Write-Host " [ReleaseMode] Checking Docker availability for release services..." -ForegroundColor Yellow
    $dockerCmd = Get-Command docker -ErrorAction SilentlyContinue
    if ($null -ne $dockerCmd) {
        $osType = & $dockerCmd.Source info --format '{{.OSType}}' 2>$null
        if ($LASTEXITCODE -eq 0 -and $osType -eq 'linux') {
            # 1. PostgreSQL
            Write-Host " [ReleaseMode] Starting ephemeral PostgreSQL container on port 5432..." -ForegroundColor Yellow
            & docker rm -f $pgContainerName 2>$null | Out-Null
            & docker run -d --rm --name $pgContainerName -p 5432:5432 -e POSTGRES_PASSWORD=postgres postgres:15-alpine | Out-Null
            if ($LASTEXITCODE -eq 0) {
                $startedPgContainer = $true
                Write-Host " [ReleaseMode] Waiting for PostgreSQL readiness on port 5432..." -ForegroundColor Yellow
                $ready = $false
                for ($attempt = 1; $attempt -le 30; $attempt++) {
                    if (Test-NetConnection -ComputerName localhost -Port 5432 -WarningAction SilentlyContinue -InformationLevel Quiet) {
                        $ready = $true
                        break
                    }
                    Start-Sleep -Seconds 1
                }
                if ($ready) {
                    Write-Host " [ReleaseMode] PostgreSQL container is ready on port 5432." -ForegroundColor Green
                }
                else {
                    Write-Warning " [ReleaseMode] PostgreSQL container started but did not respond on port 5432 within 30s."
                }
            }
            else {
                Write-Warning " [ReleaseMode] Failed to start PostgreSQL container."
            }

            # 2. Orchestrator Service
            Write-Host " [ReleaseMode] Determining Orchestrator image..." -ForegroundColor Yellow
            $orchImage = $null
            foreach ($candidate in @("etlsql-section1-source-only-service:candidate", "etl-sql-orchestrator-service-test:latest")) {
                & docker image inspect $candidate 2>$null | Out-Null
                if ($LASTEXITCODE -eq 0) {
                    $orchImage = $candidate
                    break
                }
            }
            if ($null -eq $orchImage) {
                Write-Host " [ReleaseMode] Building Orchestrator image 'etl-sql-orchestrator-service-test:latest'..." -ForegroundColor Yellow
                & docker build -f "src/ETL-SQL.Orchestrator.Service/Dockerfile" -t "etl-sql-orchestrator-service-test:latest" . | Out-Null
                if ($LASTEXITCODE -eq 0) {
                    $orchImage = "etl-sql-orchestrator-service-test:latest"
                }
            }
            if ($null -ne $orchImage) {
                Write-Host " [ReleaseMode] Starting ephemeral Orchestrator container on port 5001 ($orchImage)..." -ForegroundColor Yellow
                & docker rm -f $orchContainerName 2>$null | Out-Null
                & docker run -d --rm --name $orchContainerName -p 5001:5001 `
                    -e "ASPNETCORE_URLS=http://+:5001" `
                    -e "Orchestrator__ApiKey=LocalDevApiKey_32CharsMinimumRequiredForSecurity!" `
                    -e "Orchestrator__IdentitySigningSecret=LocalDevIdentitySigningSecret_32CharsMinimum!" `
                    -e "Orchestrator__RequireFederatedIdentity=false" `
                    -e "Jobs__UseProcessSpawning=false" `
                    -e "Session__Root=/tmp/Sessions" `
                    $orchImage | Out-Null
                if ($LASTEXITCODE -eq 0) {
                    $startedOrchContainer = $true
                    Write-Host " [ReleaseMode] Waiting for Orchestrator readiness on port 5001..." -ForegroundColor Yellow
                    $ready = $false
                    for ($attempt = 1; $attempt -le 30; $attempt++) {
                        try {
                            $resp = Invoke-WebRequest -Uri "http://localhost:5001/health" -UseBasicParsing -TimeoutSec 2 -ErrorAction SilentlyContinue
                            if ($resp.StatusCode -eq 200) { $ready = $true; break }
                        } catch {}
                        Start-Sleep -Seconds 1
                    }
                    if ($ready) {
                        Write-Host " [ReleaseMode] Orchestrator container is ready on port 5001." -ForegroundColor Green
                    }
                    else {
                        Write-Warning " [ReleaseMode] Orchestrator container started but did not respond on port 5001 within 30s."
                    }
                }
                else {
                    Write-Warning " [ReleaseMode] Failed to start Orchestrator container."
                }
            }

            # 3. Portal Service
            Write-Host " [ReleaseMode] Determining Portal image..." -ForegroundColor Yellow
            $portalImage = $null
            foreach ($candidate in @("etlsql-portal:smoke-parity", "etlsql-section1-source-only-portal:candidate", "etl-sql-portal-test:latest")) {
                & docker image inspect $candidate 2>$null | Out-Null
                if ($LASTEXITCODE -eq 0) {
                    $portalImage = $candidate
                    break
                }
            }
            if ($null -eq $portalImage) {
                Write-Host " [ReleaseMode] Building Portal image 'etl-sql-portal-test:latest'..." -ForegroundColor Yellow
                & docker build -f "src/ETL-SQL.Portal/Dockerfile" -t "etl-sql-portal-test:latest" . | Out-Null
                if ($LASTEXITCODE -eq 0) {
                    $portalImage = "etl-sql-portal-test:latest"
                }
            }
            if ($null -ne $portalImage) {
                Write-Host " [ReleaseMode] Starting ephemeral Portal container on port 5000 ($portalImage)..." -ForegroundColor Yellow
                & docker rm -f $portalContainerName 2>$null | Out-Null
                & docker run -d --rm --name $portalContainerName -p 5000:5000 `
                    -v "${solutionRoot}/samples:/app/reports" `
                    -e "ASPNETCORE_URLS=http://+:5000" `
                    -e "Portal__ScriptRootPath=/app/reports" `
                    -e "Portal__DatabasePath=/tmp/portal.db" `
                    -e "Portal__SnapshotDirectory=/tmp/snapshots" `
                    -e "Portal__Jwt__Secret=LocalDevelopmentSecretKeyForPortal_32CharsMinimum!" `
                    -e "Portal__Dataset__AtRestKey=c29tZS1zZWN1cmUtYmFzZTY0LWF0LXJlc3Qta2V5LTMyLWJ5dGVzLSE=" `
                    -e "Portal__FirstRun__AdminUsername=admin" `
                    -e "Portal__FirstRun__AdminPassword=Admin12345!Password" `
                    -e "Portal__FirstRun__MustChangePassword=false" `
                    -e "Portal__Studio__Mode=SourceControlled" `
                    -e "Portal__Studio__RoleCapabilities__Admin__0=StudioAccess" `
                    -e "Portal__Studio__RoleCapabilities__Admin__1=ReportPublish" `
                    -e "Portal__Studio__RoleCapabilities__Admin__2=ScriptIngress" `
                    $portalImage | Out-Null
                if ($LASTEXITCODE -eq 0) {
                    $startedPortalContainer = $true
                    Write-Host " [ReleaseMode] Waiting for Portal readiness on port 5000..." -ForegroundColor Yellow
                    $ready = $false
                    for ($attempt = 1; $attempt -le 30; $attempt++) {
                        try {
                            $resp = Invoke-WebRequest -Uri "http://localhost:5000/healthz" -UseBasicParsing -TimeoutSec 2 -ErrorAction SilentlyContinue
                            if ($resp.StatusCode -eq 200) { $ready = $true; break }
                        } catch {}
                        Start-Sleep -Seconds 1
                    }
                    if ($ready) {
                        Write-Host " [ReleaseMode] Portal container is ready on port 5000." -ForegroundColor Green
                    }
                    else {
                        Write-Warning " [ReleaseMode] Portal container started but did not respond on port 5000 within 30s."
                    }
                }
                else {
                    Write-Warning " [ReleaseMode] Failed to start Portal container."
                }
            }
        }
        else {
            Write-Warning " [ReleaseMode] Docker daemon or Linux containers unavailable; skipping container startup."
        }
    }
    else {
        Write-Warning " [ReleaseMode] Docker command not found on PATH; skipping container startup."
    }
}

Write-Host "=======================================================" -ForegroundColor Cyan
Write-Host " ETL-SQL SAMPLE VALIDATOR STARTING..." -ForegroundColor Cyan
Write-Host " Configuration: $Configuration" -ForegroundColor Cyan
Write-Host " Mode         : $(if ($ReleaseMode) { 'Release (Docker services + Performance enabled)' } else { 'Standard (Fast / Unit)' })" -ForegroundColor Cyan
Write-Host " Found $($etlScripts.Count) scripts to validate in '$samplesDir' (run from a copy)." -ForegroundColor Cyan
if ($Passes -gt 1) {
    Write-Host " Running $Passes passes to prove the samples are re-runnable." -ForegroundColor Cyan
}
Write-Host "=======================================================`n" -ForegroundColor Cyan

$passed = 0
$failed = 0
$failedScripts = @()

$skipped = 0
$skippedScripts = @()

try {
foreach ($pass in 1..$Passes) {
if ($Passes -gt 1) {
    Write-Host "`n--- Pass $pass of $Passes ---`n" -ForegroundColor Cyan
}

foreach ($script in $etlScripts) {
    # Tags belong in the first five lines. @expected-error keeps deliberate failure
    # demonstrations honest by proving that the intended guardrail caused the non-zero exit.
    $firstLines = Get-Content $script.FullName -TotalCount 5 -ErrorAction SilentlyContinue
    $requiresTag = $firstLines | Where-Object { $_ -match '--\s*@requires:' } | Select-Object -First 1
    if ($requiresTag) {
        $service = ($requiresTag -replace '.*@requires:\s*', '').Trim().ToLower()
        $available = $true
        if ($service -eq 'postgres' -or $service -eq 'postgresql') {
            $available = (Test-NetConnection -ComputerName localhost -Port 5432 -WarningAction SilentlyContinue -InformationLevel Quiet)
        }
        elseif ($service -eq 'mssql' -or $service -eq 'sqlserver') {
            $available = (Test-NetConnection -ComputerName localhost -Port 1433 -WarningAction SilentlyContinue -InformationLevel Quiet)
        }
        elseif ($service -eq 'performance') {
            $available = $ReleaseMode.IsPresent  # Enabled when running in -ReleaseMode
        }
        elseif ($service -eq 'portal') {
            $available = (Test-NetConnection -ComputerName localhost -Port 5000 -WarningAction SilentlyContinue -InformationLevel Quiet)
        }
        elseif ($service -eq 'orchestrator') {
            $available = (Test-NetConnection -ComputerName localhost -Port 5001 -WarningAction SilentlyContinue -InformationLevel Quiet)
        }
        elseif ($service -eq 'portal-manual' -or $service -eq 'portal-interactive') {
            $available = $false  # Multi-user verification deck documented in datasets/README.md; verified by DatasetExampleDeckTests
        }
        elseif ($service -eq 'docker') {
            $dockerCommand = Get-Command docker -ErrorAction SilentlyContinue
            if ($null -eq $dockerCommand) {
                $available = $false
            }
            else {
                $osType = & $dockerCommand.Source info --format '{{.OSType}}' 2>$null
                $available = ($LASTEXITCODE -eq 0 -and $osType -eq 'linux')
            }
        }
        # Release mode needs Docker and starts PostgreSQL, the Orchestrator and the Portal itself. If one
        # of them is not there, its samples fail instead of passing the run as skipped.
        if (-not $available -and $ReleaseMode -and $service -in @('docker', 'postgres', 'postgresql', 'portal', 'orchestrator')) {
            Write-Host "FAILED ($service did not start in release mode)" -ForegroundColor Red
            $failed++
            $failedScripts += [PSCustomObject]@{
                Name     = if ($Passes -gt 1) { "$($script.Name) (pass $pass)" } else { $script.Name }
                ExitCode = -1
                Output   = "Release mode requires $service, but its container was not reachable. See the [ReleaseMode] warnings above."
            }
            continue
        }
        if (-not $available) {
            Write-Host "SKIPPED ($service unavailable)" -ForegroundColor Yellow
            $skipped++
            $skippedScripts += $script.Name
            continue
        }
    }

    $expectedExitTag = $firstLines | Where-Object { $_ -match '--\s*@expected-exit-code:' } | Select-Object -First 1
    $expectedErrorTag = $firstLines | Where-Object { $_ -match '--\s*@expected-error:' } | Select-Object -First 1
    $expectsFailure = $null -ne $expectedExitTag
    $expectedExitCode = if ($expectsFailure) {
        [int](($expectedExitTag -replace '.*@expected-exit-code:\s*', '').Trim())
    } else { 0 }
    $expectedError = if ($null -ne $expectedErrorTag) {
        ($expectedErrorTag -replace '.*@expected-error:\s*', '').Trim()
    } else { $null }

    Write-Host "Starting: $($script.Name) ... " -NoNewline

    # Execute the engine and capture output streams
    $cliOutput = ""
    $exitCode = 0
    try {
        $procInfo = New-Object System.Diagnostics.ProcessStartInfo
        $procInfo.FileName = "dotnet"
        $projectPath = Join-Path $solutionRoot "src/ETL-SQL.App"
        foreach ($argument in @('run', '--no-build', '--configuration', $Configuration,
            '--project', $projectPath, '--', 'run', $script.FullName, '--silent')) {
            $procInfo.ArgumentList.Add($argument)
        }
        $procInfo.WorkingDirectory = $solutionRoot
        $procInfo.RedirectStandardOutput = $true
        $procInfo.RedirectStandardError = $true
        $procInfo.UseShellExecute = $false
        $procInfo.CreateNoWindow = $true
        $procInfo.Environment["ETLSQL_SECURITY_EVENT_OUTBOX_PATH"] = $securityEventOutboxPath
        $procInfo.Environment["Session__Root"] = $sessionRoot
        $procInfo.Environment["Orchestrator__DatabasePath"] = $orchestratorDatabasePath
        $procInfo.Environment["ETL_SQL_MASTER_PASSWORD"] = $sampleSealPassword
        # The gate is the host administrator here: approve exactly the images the samples start.
        $procInfo.Environment["Governance__Docker__AllowedImages"] = 'mcr.microsoft.com/mssql/server:2022-latest,postgres:15-alpine'

        $proc = New-Object System.Diagnostics.Process
        $proc.StartInfo = $procInfo
        $proc.Start() | Out-Null

        # Start async reads before WaitForExit to prevent pipe-buffer deadlock
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()

        if ($proc.WaitForExit(360000)) {
            $exitCode = $proc.ExitCode
        }
        else {
            $proc.Kill()
            $exitCode = -1
            $cliOutput += "`n[TIMEOUT] Script execution exceeded 360 seconds and was terminated."
        }

        $cliOutput += $stdoutTask.GetAwaiter().GetResult()
        $cliOutput += $stderrTask.GetAwaiter().GetResult()
    }
    catch {
        $exitCode = -1
        $cliOutput = $_.Exception.Message
    }

    # Some scripts might throw internal errors but not bubble the exit code correctly.
    # We do a secondary baseline check on the output text.
    $hasInternalError = ($cliOutput -match "CRITICAL FAILURE|Unhandled exception")
    
    $matchesExpectedFailure = $expectsFailure `
        -and $exitCode -eq $expectedExitCode `
        -and (-not $hasInternalError) `
        -and (-not [string]::IsNullOrWhiteSpace($expectedError)) `
        -and ($cliOutput.IndexOf($expectedError, [StringComparison]::OrdinalIgnoreCase) -ge 0)

    if ((-not $expectsFailure -and $exitCode -eq 0 -and (-not $hasInternalError)) `
        -or $matchesExpectedFailure) {
        Write-Host "PASSED" -ForegroundColor Green
        $passed++
    }
    else {
        Write-Host "FAILED" -ForegroundColor Red
        $failed++
        $failedScripts += [PSCustomObject]@{
            Name     = if ($Passes -gt 1) { "$($script.Name) (pass $pass)" } else { $script.Name }
            ExitCode = $exitCode
            Output   = $cliOutput
        }
    }

}
}
}
finally {
    if ($startedPgContainer) {
        Write-Host "`n [ReleaseMode] Stopping and removing ephemeral PostgreSQL container '$pgContainerName'..." -ForegroundColor Gray
        & docker stop $pgContainerName 2>$null | Out-Null
        & docker rm -f $pgContainerName 2>$null | Out-Null
    }
    if ($startedOrchContainer) {
        Write-Host " [ReleaseMode] Stopping and removing ephemeral Orchestrator container '$orchContainerName'..." -ForegroundColor Gray
        & docker stop $orchContainerName 2>$null | Out-Null
        & docker rm -f $orchContainerName 2>$null | Out-Null
    }
    if ($startedPortalContainer) {
        Write-Host " [ReleaseMode] Stopping and removing ephemeral Portal container '$portalContainerName'..." -ForegroundColor Gray
        & docker stop $portalContainerName 2>$null | Out-Null
        & docker rm -f $portalContainerName 2>$null | Out-Null
    }

    # Do not mix certification events or sessions with the interactive user's machine state.
    $resolvedValidatorRoot = [IO.Path]::GetFullPath($validatorStateRoot)
    $expectedValidatorPrefix = [IO.Path]::GetFullPath((Join-Path $solutionRoot "release-validation\sample-validator-"))
    if ($resolvedValidatorRoot.StartsWith($expectedValidatorPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolvedValidatorRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "`n=======================================================" -ForegroundColor Cyan
Write-Host " VALIDATION SUMMARY" -ForegroundColor Cyan
Write-Host "=======================================================" -ForegroundColor Cyan
Write-Host " Total Scripts : $total"
Write-Host " Passed        : $passed" -ForegroundColor Green
Write-Host " Skipped       : $skipped" -ForegroundColor Yellow
Write-Host " Failed        : $failed" -ForegroundColor Red

if ($failed -gt 0) {
    Write-Host "`nFailed Scripts Detail:" -ForegroundColor Yellow
    foreach ($f in $failedScripts) {
        Write-Host " - $($f.Name) (Exit Code: $($f.ExitCode))" -ForegroundColor Red
        $preview = ($f.Output -split '\r?\n')[0..5] -join "`n   "
        Write-Host "   Preview: $preview" -ForegroundColor Gray
    }

    Write-Host "`nRecommendation: Run failing scripts individually using the verbose flag (-v) to debug." -ForegroundColor Yellow
    if ($Passes -gt 1 -and ($failedScripts | Where-Object { $_.Name -notlike "*(pass 1)" })) {
        Write-Host "A sample that passed an earlier pass and failed a later one is not re-runnable:" -ForegroundColor Yellow
        Write-Host "it leaves state behind. Make it start from a known state." -ForegroundColor Yellow
    }
    Write-Host "=======================================================" -ForegroundColor Cyan
    exit 1
}

Write-Host "`nSUCCESS: All ETL-SQL Samples validated flawlessly!" -ForegroundColor Green
Write-Host "=======================================================" -ForegroundColor Cyan
exit 0
