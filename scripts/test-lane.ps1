[CmdletBinding()]
param(
    [ValidateSet("smoke", "fast", "engine", "portal", "portal-hosted", "browser", "integration", "perf", "release", "full", "benchmarks", "slt", "slt-index", "spill", "ebnf", "fuzz-smoke", "fuzz")]
    [string]$Lane = "fast",

    [string]$Configuration = "Debug",

    [switch]$NoRestore,

    [switch]$NoBuild,

    [switch]$CollectCoverage,

    [string]$ResultsDirectory = "coverage",

    # Run every project even after one fails, then exit non-zero at the end. A gate wants the
    # first failure and nothing further; triage wants the whole picture in one pass, which the
    # default cannot give -- the spill lane stops before SLT runs, so one run never lists
    # everything that lane broke.
    [switch]$ContinueOnFailure,

    # Hard ceiling on the test host's managed heap, in GB. A runaway test should fail its own run,
    # not take the developer's machine down with it -- on 2026-08-11 a full engine lane consumed all
    # available RAM and crashed the host, and nothing stopped it or said what it was doing. The
    # runtime enforces this itself via DOTNET_GCHeapHardLimit, so an allocation past the ceiling
    # raises OutOfMemoryException inside the run and names the test, instead of the OS thrashing.
    #
    # Set to 0 to disable (for a deliberate scale run that legitimately needs more).
    [int]$MemoryLimitGB = 8,

    # The low-threshold spill lane runs the large engine project in fresh deterministic shards.
    # This bounds retained process state and leaves one TRX per shard, while a value of 1 remains
    # available for reproducing behavior in the former all-in-one host.
    [ValidateRange(1, 32)]
    [int]$EngineShardCount = 12,

    # Portal factories and EF state also accumulate in a long-lived test host. Keep whole classes
    # together in fresh sequential hosts without excluding any tests. Use 1 only for reproduction.
    [ValidateRange(1, 32)]
    [int]$PortalShardCount = 12,

    # CI distributes the existing engine shards across independent workers. Local runs keep
    # every shard by default; a partial group cannot satisfy the aggregate coverage gate.
    [ValidateRange(1, 32)]
    [int]$EngineShardGroup = 1,
    [ValidateRange(1, 32)]
    [int]$EngineShardGroupCount = 1,

    # The same split for the Portal lane: its twelve shards take longer in sequence than one CI
    # job's budget. The HostedServices process runs in group 1 only.
    [ValidateRange(1, 32)]
    [int]$PortalShardGroup = 1,
    [ValidateRange(1, 32)]
    [int]$PortalShardGroupCount = 1,

    # The integration and timing lanes check the machine first (scripts/Test-Environment.ps1)
    # and stop in seconds when Docker, the ODBC driver, free memory or an idle processor is
    # missing, instead of failing minutes in. CI provisions its runners itself and skips it.
    [switch]$SkipEnvironmentCheck
)

$ErrorActionPreference = "Stop"

if ($EngineShardGroup -gt $EngineShardGroupCount -or $EngineShardGroupCount -gt $EngineShardCount) {
    throw 'Engine shard groups must partition the configured shard count.'
}
if ($EngineShardGroupCount -gt 1 -and $Lane -notin @('engine', 'spill')) {
    throw 'Engine shard groups are only valid for the engine and spill lanes.'
}
if ($PortalShardGroup -gt $PortalShardGroupCount -or $PortalShardGroupCount -gt $PortalShardCount) {
    throw 'Portal shard groups must partition the configured shard count.'
}
if ($PortalShardGroupCount -gt 1 -and $Lane -ne 'portal') {
    throw 'Portal shard groups are only valid for the portal lane.'
}

if ($MemoryLimitGB -gt 0) {
    # DOTNET_GCHeapHardLimit is a hex byte count, no 0x prefix.
    $env:DOTNET_GCHeapHardLimit = ([int64]$MemoryLimitGB * 1GB).ToString("X")
    Write-Host "Memory ceiling: ${MemoryLimitGB}GB (DOTNET_GCHeapHardLimit=0x$($env:DOTNET_GCHeapHardLimit))" -ForegroundColor DarkGray
} else {
    $env:DOTNET_GCHeapHardLimit = $null
    Write-Host "Memory ceiling: disabled" -ForegroundColor Yellow
}

$script:LaneFailures = @()
$script:LaneExitCode = 0

# Lanes whose results mean nothing on a machine that lacks what they need.
$environmentTier = switch ($Lane) {
    'integration' { 'Integration' }
    'perf' { 'Timing' }
    'benchmarks' { 'Timing' }
    default { $null }
}
if ($environmentTier -and -not $SkipEnvironmentCheck -and $env:CI -ne 'true') {
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Test-Environment.ps1') -For $environmentTier
    if ($LASTEXITCODE -ne 0) {
        Write-Host "The $Lane lane did not start. Fix the above, or pass -SkipEnvironmentCheck to run it anyway." -ForegroundColor Red
        exit 1
    }
}

$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Release.Helpers.ps1')
. (Join-Path $PSScriptRoot 'TestLane.Helpers.ps1')
if ($NoBuild) {
    & node (Join-Path $PSScriptRoot 'sync-assets.js') -Check
} else {
    & node (Join-Path $PSScriptRoot 'sync-assets.js')
}
if ($LASTEXITCODE -ne 0) { throw "Browser asset preparation failed. Run npm ci --prefix scripts/typecheck, then node scripts/sync-assets.js." }
$engineFilter = "(Category!=Integration)&(Category!=Performance)&(Category!=ScaleCertification)&(Category!=ScaleAssessment)&(Category!=BillionRowCertification)&(Category!=DeploymentProfile)&(Category!=EbnfConformance)"
# Portal lanes run the whole Portal project (its WebApplicationFactory tests have
# "Integration" in their names but need no Docker). Exclude only Docker-backed and
# hosted-service tests by category instead of inferring ownership from names.
$portalFilter = "(Category!=Integration)&(Category!=HostedServices)"

function Assert-ScopedBuiltBrowserAssets {
    param([string]$ProjectPath)
    if ($NoBuild) {
        & node (Join-Path $PSScriptRoot 'check-built-browser-assets.mjs') --configuration $Configuration --project $ProjectPath
        if ($LASTEXITCODE -ne 0) { throw 'Selected project has missing, stale or unverifiable browser assets. Rebuild without -NoBuild.' }
    }
}

function Invoke-DotNetTest {
    param(
        [string]$Project,
        [string]$Filter = ""
    )

    $projectPath = Join-Path $repoRoot $Project
    Assert-ScopedBuiltBrowserAssets -ProjectPath $projectPath
    $args = @(
        "test",
        $projectPath,
        "--configuration", $Configuration,
        "--logger", "console;verbosity=minimal"
    )

    if ($NoRestore) { $args += "--no-restore" }
    if ($NoBuild) { $args += "--no-build" }
    if ($Filter) { $args += @("--filter", """$Filter""") }
    if ($CollectCoverage) {
        $args += @(
            "--collect:XPlat Code Coverage",
            "--results-directory",
            (Join-Path $repoRoot $ResultsDirectory)
        )
    }

    # The TRX lets a failed run retry its failed tests once (scripts/TestRetry.Helpers.ps1).
    $trxDirectory = Join-Path $repoRoot 'release-validation/test-lane-results'
    New-Item -ItemType Directory -Force -Path $trxDirectory | Out-Null
    $trxName = "$Lane-$([IO.Path]::GetFileNameWithoutExtension($Project))-$([guid]::NewGuid().ToString('N')).trx"
    $args += @("--logger", "trx;LogFileName=$trxName")
    if (-not $CollectCoverage) { $args += @("--results-directory", $trxDirectory) }
    $trxPath = Join-Path $(if ($CollectCoverage) { Join-Path $repoRoot $ResultsDirectory } else { $trxDirectory }) $trxName

    $testsExecuted = $false
    & dotnet @args 2>&1 | ForEach-Object {
        $testsExecuted = $testsExecuted -or (Test-ReleaseTestOutputExecuted -Output "$_")
        Write-Host $_
    }
    $testExit = $LASTEXITCODE
    if ($testExit -ne 0 -and (Test-Path -LiteralPath $trxPath)) {
        . (Join-Path $PSScriptRoot 'TestRetry.Helpers.ps1')
        $retry = Invoke-FailedTestRetry -TrxPath $trxPath -Project $projectPath -Configuration $Configuration `
            -ResultsDirectory (Split-Path -Parent $trxPath) -Label "$Lane lane $Project"
        if ($retry.Cleared) { return }
        Write-Warning "$Lane lane $Project not retried or still failing: $($retry.Reason)"
    }
    # The console summary is localized; the TRX is not.
    if (-not $testsExecuted) { $testsExecuted = Test-ReleaseTrxExecuted -Path $trxPath }
    if ($testExit -eq 0 -and -not $testsExecuted) {
        throw "Test lane '$Lane' produced no passed test summary for '$Project' with filter '$Filter'."
    }
    if ($testExit -ne 0) {
        if ($ContinueOnFailure) {
            $script:LaneFailures += "$Project $Filter".Trim()
            $script:LaneExitCode = $testExit
            return
        }
        exit $testExit
    }
}

function Invoke-ShardedTests {
    param(
        [string]$Project,
        [string]$Filter,
        [int]$ShardCount,
        [string]$EvidenceDirectory,
        [string]$LaneName,
        [int]$Group = 1,
        [int]$GroupCount = 1
    )

    $projectPath = Join-Path $repoRoot $Project
    Assert-ScopedBuiltBrowserAssets -ProjectPath $projectPath
    $listArgs = @(
        "test", $projectPath,
        "--configuration", $Configuration,
        "--list-tests",
        "--filter", $Filter,
        "--logger", "console;verbosity=quiet"
    )
    if ($NoRestore) { $listArgs += "--no-restore" }
    if ($NoBuild) { $listArgs += "--no-build" }

    Write-Host "Discovering $LaneName tests for deterministic sharding..." -ForegroundColor Cyan
    $listing = @(& dotnet @listArgs 2>&1)
    if ($LASTEXITCODE -ne 0) {
        $listing | ForEach-Object { Write-Host $_ }
        throw "$LaneName test discovery failed with exit code $LASTEXITCODE."
    }

    $marker = [Array]::FindIndex($listing, [Predicate[object]] { param($line) "$line" -match '^The following Tests are available:' })
    if ($marker -lt 0) { throw "$LaneName test discovery did not emit its test-list marker." }
    $testNames = @($listing[($marker + 1)..($listing.Count - 1)] |
        ForEach-Object { "$($_)".Trim() } |
        Where-Object { $_ -match '^ETL_SQL\.' })
    if ($testNames.Count -eq 0) { throw "$LaneName test discovery returned no runnable tests." }

    # Keep all cases of one test class in the same host. Greedy placement by discovered case count
    # is deterministic and avoids one theory-heavy class making a shard much larger than the rest.
    $classes = $testNames | ForEach-Object {
        $withoutArguments = ($_ -split '\(', 2)[0]
        $lastDot = $withoutArguments.LastIndexOf('.')
        if ($lastDot -le 0) { throw "Cannot derive a test class from discovered name '$_'." }
        $withoutArguments.Substring(0, $lastDot)
    } | Group-Object | Sort-Object @{ Expression = 'Count'; Descending = $true }, Name

    $buckets = @()
    $loads = @(0) * $ShardCount
    for ($i = 0; $i -lt $ShardCount; $i++) {
        $buckets += ,([System.Collections.Generic.List[string]]::new())
    }
    foreach ($class in $classes) {
        $target = 0
        for ($i = 1; $i -lt $ShardCount; $i++) {
            if ($loads[$i] -lt $loads[$target]) { $target = $i }
        }
        $buckets[$target].Add($class.Name)
        $loads[$target] += $class.Count
    }

    New-Item -ItemType Directory -Path $EvidenceDirectory -Force | Out-Null
    $manifest = [ordered]@{
        schemaVersion = 1
        commit = (& git -C $repoRoot rev-parse HEAD) -join ''
        runId = $env:GITHUB_RUN_ID
        runAttempt = $env:GITHUB_RUN_ATTEMPT
        shardGroup = $Group
        shardGroupCount = $GroupCount
        shardCount = $ShardCount
        configuration = $Configuration
        generatedUtc = [DateTimeOffset]::UtcNow.ToString('O')
        project = $Project
        filter = $Filter
        discoveredTests = $testNames.Count
        discoveredClasses = $classes.Count
        shards = @()
    }

    $shardEntries = @{}
    for ($shard = 0; $shard -lt $ShardCount; $shard++) {
        if ($buckets[$shard].Count -eq 0) { continue }
        $number = $shard + 1
        # Use exact method identities rather than substring class filters. VSTest's `~` operator
        # can still over-select despite punctuation at a nominal class boundary (observed as five
        # duplicate cases in the second shard). Theory rows share one method identity and remain
        # together because classes are assigned atomically.
        $classSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $buckets[$shard] | ForEach-Object { [void]$classSet.Add($_) }
        $methods = $testNames | ForEach-Object {
            $method = ($_ -split '\(', 2)[0]
            $lastDot = $method.LastIndexOf('.')
            if ($lastDot -gt 0 -and $classSet.Contains($method.Substring(0, $lastDot))) { $method }
        } | Sort-Object -Unique
        $methodExpression = ($methods | ForEach-Object { "FullyQualifiedName=$_" }) -join '|'
        $combinedFilter = "($Filter)&($methodExpression)"
        $escapedFilter = [System.Security.SecurityElement]::Escape($combinedFilter)
        $settingsPath = Join-Path $EvidenceDirectory ("shard-{0:D2}.runsettings" -f $number)
        $settings = "<RunSettings><RunConfiguration><TestCaseFilter>$escapedFilter</TestCaseFilter></RunConfiguration></RunSettings>"
        Set-Content -LiteralPath $settingsPath -Value $settings -Encoding utf8NoBOM
        $entry = [ordered]@{
            number = $number
            group = [int][Math]::Floor($shard * $GroupCount / $ShardCount) + 1
            expectedTests = $loads[$shard]
            classes = @($buckets[$shard])
            methods = @($methods)
            expectedMethodCounts = @($testNames | ForEach-Object { ($_ -split '\(', 2)[0] } |
                Where-Object { $_ -cin $methods } | Group-Object |
                ForEach-Object { [ordered]@{ method = $_.Name; count = $_.Count } })
            results = ("shard-{0:D2}.trx" -f $number)
        }
        $manifest.shards += $entry
        $shardEntries[$number] = $entry
    }
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'manifest.json') -Encoding utf8NoBOM

    Write-Host "$LaneName inventory: $($testNames.Count) tests in $($classes.Count) classes across $ShardCount shards." -ForegroundColor Cyan
    $executedTotal = 0
    $testIdShards = @{}
    for ($shard = 0; $shard -lt $ShardCount; $shard++) {
        if ($buckets[$shard].Count -eq 0) { continue }
        $number = $shard + 1
        if ($shardEntries[$number].group -ne $Group) { continue }
        Write-Host ("$LaneName shard {0}/{1}: {2} expected tests in {3} classes" -f $number, $ShardCount, $loads[$shard], $buckets[$shard].Count) -ForegroundColor Yellow
        $args = @(
            "test", $projectPath,
            "--configuration", $Configuration,
            "--settings", (Join-Path $EvidenceDirectory ("shard-{0:D2}.runsettings" -f $number)),
            "--results-directory", $EvidenceDirectory,
            "--logger", "console;verbosity=minimal",
            "--logger", ("trx;LogFileName=shard-{0:D2}.trx" -f $number)
        )
        if ($NoRestore) { $args += "--no-restore" }
        if ($NoBuild) { $args += "--no-build" }
        if ($CollectCoverage) { $args += "--collect:XPlat Code Coverage" }
        $processInfo = [System.Diagnostics.ProcessStartInfo]::new("dotnet")
        foreach ($a in $args) {
            $processInfo.ArgumentList.Add($a)
        }
        $processInfo.UseShellExecute = $false
        $process = [System.Diagnostics.Process]::Start($processInfo)
        # Only a hang should reach this. Shards are balanced by test count, not time: one full of
        # connector tests takes about 23 minutes on Windows with the spill settings.
        $timeoutMs = 2700000
        $completed = $process.WaitForExit($timeoutMs)
        if (-not $completed) {
            try { $process.Kill($true) } catch { }
            Write-Warning "$LaneName shard $number timed out after $($timeoutMs / 1000)s and was terminated."
            $script:LaneFailures += "$LaneName shard $number/$ShardCount (timed out)"
            $script:LaneExitCode = 1
            continue
        }
        $trxPath = Join-Path $EvidenceDirectory ("shard-{0:D2}.trx" -f $number)
        $shardExit = $process.ExitCode
        # A test that fails, then passes rerun alone on the same build, is recorded as a flake and
        # does not fail the shard; failing twice, or failing without a failed result, still does.
        if ($shardExit -ne 0 -and (Test-Path -LiteralPath $trxPath)) {
            . (Join-Path $PSScriptRoot 'TestRetry.Helpers.ps1')
            $retry = Invoke-FailedTestRetry -TrxPath $trxPath -Project $projectPath -Configuration $Configuration `
                -ResultsDirectory $EvidenceDirectory -Label "$LaneName shard $number/$ShardCount"
            if ($retry.Cleared) { $shardExit = 0; $shardEntries[$number]['flakyMethods'] = @($retry.Methods) }
            else { Write-Warning "$LaneName shard $number not retried or still failing: $($retry.Reason)" }
        }
        if ($shardExit -ne 0) {
            $script:LaneFailures += "$LaneName shard $number/$ShardCount"
            $script:LaneExitCode = $shardExit
        }

        if (-not (Test-Path -LiteralPath $trxPath)) {
            $script:LaneFailures += "$LaneName shard $number/$ShardCount missing TRX"
            $script:LaneExitCode = 1
            continue
        }

        $verification = Read-ShardTestResults -TrxPath $trxPath -ExpectedMethodCounts $shardEntries[$number].expectedMethodCounts
        $results = @($verification.results)
        $shardEntries[$number]['coverageFiles'] = @(Get-ShardCoverageFiles -TrxPath $trxPath)
        if ($CollectCoverage -and $shardEntries[$number].coverageFiles.Count -ne 1) {
            $script:LaneFailures += "$LaneName shard $number has missing or ambiguous coverage"
            $script:LaneExitCode = 1
        }
        $shardEntries[$number]['missingOrIncompleteMethods'] = @($verification.missingMethods)
        $shardEntries[$number]['unexpectedMethods'] = @($verification.unexpectedMethods)
        if ($verification.missingMethods.Count -gt 0 -or $verification.unexpectedMethods.Count -gt 0) {
            $script:LaneFailures += "$LaneName shard $number has incomplete or unplanned test cases"
            $script:LaneExitCode = 1
        }
        if ($shardEntries.ContainsKey($number)) {
            $shardEntries[$number]["actualResults"] = $results.Count
        }
        $executedTotal += $results.Count

        foreach ($testId in @($results | ForEach-Object { $_.testId } | Sort-Object -Unique)) {
            if (-not $testIdShards.ContainsKey($testId)) {
                $testIdShards[$testId] = [System.Collections.Generic.HashSet[int]]::new()
            }
            [void]$testIdShards[$testId].Add($number)
        }
    }

    $crossShardTestIds = @($testIdShards.GetEnumerator() | Where-Object { $_.Value.Count -gt 1 })
    $manifest["executionSummary"] = [ordered]@{
        actualResults = $executedTotal
        expectedTests = ($manifest.shards | Where-Object { $_.group -eq $Group } | ForEach-Object { $_.expectedTests } | Measure-Object -Sum).Sum
        discoveryDelta = $executedTotal - ($manifest.shards | Where-Object { $_.group -eq $Group } | ForEach-Object { $_.expectedTests } | Measure-Object -Sum).Sum
        crossShardTestIdCount = $crossShardTestIds.Count
    }
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'manifest.json') -Encoding utf8NoBOM

    Write-Host "$LaneName group $Group/$GroupCount execution: $executedTotal results; cross-shard test identities: $($crossShardTestIds.Count)." -ForegroundColor Cyan
    if ($crossShardTestIds.Count -gt 0) {
        $script:LaneFailures += "$LaneName shard overlap ($($crossShardTestIds.Count) test identities)"
        $script:LaneExitCode = 1
    }
}

function Invoke-FuzzLane {
    param(
        [string]$Seed,
        [string]$Iterations,
        [string]$StrictExec
    )

    # Save and restore the fuzzer's environment overrides so this lane cannot leak configuration
    # into other lanes invoked in the same process.
    $prev = @{
        Seed   = $env:ETLSQL_FUZZ_SEED
        Iter   = $env:ETLSQL_FUZZ_ITERATIONS
        Strict = $env:ETLSQL_FUZZ_STRICT_EXEC
    }
    try {
        if ($Seed) { $env:ETLSQL_FUZZ_SEED = $Seed } else { $env:ETLSQL_FUZZ_SEED = $null }
        if ($Iterations) { $env:ETLSQL_FUZZ_ITERATIONS = $Iterations }
        if ($StrictExec) { $env:ETLSQL_FUZZ_STRICT_EXEC = $StrictExec }
        # Reproducer files are written only when a bug bucket is non-empty (i.e. on failure), so a
        # green smoke run leaves no artifacts behind.
        Invoke-DotNetTest "tests\ETL-SQL.FuzzTests\ETL-SQL.FuzzTests.csproj" "Category=Fuzz"
    }
    finally {
        $env:ETLSQL_FUZZ_SEED = $prev.Seed
        $env:ETLSQL_FUZZ_ITERATIONS = $prev.Iter
        $env:ETLSQL_FUZZ_STRICT_EXEC = $prev.Strict
    }
}

function Invoke-LineageUiSmoke {
    # First, because a page whose inline module does not parse renders nothing at all, and every other
    # browser-side assertion below is about code that would never have run.
    & node (Join-Path $repoRoot "scripts\checks\test-portal-inline-scripts.mjs")
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
    & node (Join-Path $repoRoot "scripts\checks\test-lineage-ui.mjs")
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
    & node (Join-Path $repoRoot "scripts\checks\test-publish-folders.mjs")
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
    & node (Join-Path $repoRoot "scripts\checks\test-subscription-history-ui.mjs")
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
    & node (Join-Path $repoRoot "scripts\checks\test-result-grid-ui.mjs")
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
    & node (Join-Path $repoRoot "scripts\checks\test-admin-catalog-ui.mjs")
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
    & node (Join-Path $repoRoot "scripts\checks\test-dataset-acl-ui.mjs")
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
    & node (Join-Path $repoRoot "scripts\checks\test-orchestrator-acl-ui.mjs")
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
    & node (Join-Path $repoRoot "scripts\checks\test-orchestrator-admin-ui.mjs")
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

switch ($Lane) {
    "smoke" {
        $smokeArgs = @{
            Lane = "all"
            Configuration = $Configuration
        }
        if ($NoRestore) { $smokeArgs.NoRestore = $true }
        if ($NoBuild) { $smokeArgs.NoBuild = $true }
        & (Join-Path $PSScriptRoot "test-smoke.ps1") @smokeArgs
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    "fast" {
        $smokeArgs = @{
            Lane = "all"
            Configuration = $Configuration
        }
        if ($NoRestore) { $smokeArgs.NoRestore = $true }
        if ($NoBuild) { $smokeArgs.NoBuild = $true }
        & (Join-Path $PSScriptRoot "test-smoke.ps1") @smokeArgs
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        Invoke-DotNetTest "tests\ETL-SQL.LanguageServer.Tests\ETL-SQL.LanguageServer.Tests.csproj"
    }
    "engine" {
        if ($EngineShardCount -gt 1) {
            $evidenceDir = if ($CollectCoverage -or $ResultsDirectory -ne "coverage") {
                Join-Path $repoRoot $ResultsDirectory
            } else {
                Join-Path $repoRoot ("release-validation\engine-lane-{0}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
            }
            # Name tests that leave MemoryGrantArbiter.Shared reservations behind (see the spill lane).
            # Disable the ambient host RAM floor so transient CI runner memory dips do not reject tiny
            # operator grants in unrelated unit tests; dedicated BufferManager tests verify the floor
            # deterministically with explicit options and a mock ISystemResources.
            $previousArbiterTrace = $env:ETLSQL_ARBITER_TRACE_DIR
            $previousSystemFloor = $env:Orchestration__ResourceManagement__SystemMemoryFloorMB
            $env:ETLSQL_ARBITER_TRACE_DIR = $evidenceDir
            $env:Orchestration__ResourceManagement__SystemMemoryFloorMB = "0"
            try {
                Invoke-ShardedTests "tests\ETL-SQL.Tests\ETL-SQL.Tests.csproj" $engineFilter $EngineShardCount $evidenceDir engine -Group $EngineShardGroup -GroupCount $EngineShardGroupCount
            } finally {
                $env:ETLSQL_ARBITER_TRACE_DIR = $previousArbiterTrace
                $env:Orchestration__ResourceManagement__SystemMemoryFloorMB = $previousSystemFloor
            }
        } else {
            Invoke-DotNetTest "tests\ETL-SQL.Tests\ETL-SQL.Tests.csproj" $engineFilter
        }
    }
    "portal" {
        if ($PortalShardCount -gt 1) {
            $evidenceDir = if ($CollectCoverage -or $ResultsDirectory -ne "coverage") {
                Join-Path $repoRoot $ResultsDirectory
            } else {
                Join-Path $repoRoot ("release-validation\portal-lane-{0}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
            }
            Invoke-ShardedTests "tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj" $portalFilter $PortalShardCount $evidenceDir portal -Group $PortalShardGroup -GroupCount $PortalShardGroupCount
        } else {
            Invoke-DotNetTest "tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj" $portalFilter
        }
        if ($PortalShardGroup -eq 1) {
            # The real IHostedService pipeline gets its own process so unrelated Portal classes cannot
            # consume its startup/shutdown budget or share its background-service state.
            Invoke-DotNetTest "tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj" "Category=HostedServices"
            Invoke-LineageUiSmoke
        }
    }
    "portal-hosted" {
        Invoke-DotNetTest "tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj" "Category=HostedServices"
    }
    "browser" {
        # Opt-in: drives a real Chromium against a Kestrel-hosted Portal. Chromium is downloaded on
        # first run unless ETLSQL_PLAYWRIGHT_SKIP_INSTALL=1 says the browsers are already provisioned.
        Invoke-DotNetTest "tests\ETL-SQL.Portal.BrowserTests\ETL-SQL.Portal.BrowserTests.csproj" "Category=Browser"
    }
    "integration" {
        # CI runs this lane on Linux and the engine lane on Windows, so the Unix-only tests run here.
        Invoke-DotNetTest "tests\ETL-SQL.Tests\ETL-SQL.Tests.csproj" "Category=Integration|Platform=Unix"
        Invoke-DotNetTest "tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj" "Category=Integration"
        # Real Docker practice journey (StudioSandboxPracticeTests); needs the sandbox worker image the CI job builds.
        Invoke-DotNetTest "tests\ETL-SQL.Portal.BrowserTests\ETL-SQL.Portal.BrowserTests.csproj" "Category=Integration"
    }
    "perf" {
        # Scale assessments are engine-lane exclusions too; this lane is their only runner (nightly-tests.yml).
        Invoke-DotNetTest "tests\ETL-SQL.Tests\ETL-SQL.Tests.csproj" "Category=Performance|Category=ScaleAssessment"
        Invoke-DotNetTest "tests\ETL-SQL.PerfTests\ETL-SQL.PerfTests.csproj" "Category=Performance"
    }
    "full" {
        Invoke-DotNetTest "tests\ETL-SQL.Tests\ETL-SQL.Tests.csproj"
        Invoke-DotNetTest "tests\ETL-SQL.Scale.Tests\ETL-SQL.Scale.Tests.csproj"
        Invoke-DotNetTest "tests\ETL-SQL.LanguageServer.Tests\ETL-SQL.LanguageServer.Tests.csproj"
        Invoke-DotNetTest "tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj" $portalFilter
        Invoke-DotNetTest "tests\ETL-SQL.Portal.Tests\ETL-SQL.Portal.Tests.csproj" "Category=HostedServices"
        Invoke-LineageUiSmoke
        Invoke-DotNetTest "tests\ETL-SQL.PerfTests\ETL-SQL.PerfTests.csproj"
    }
    "release" {
        & $PSCommandPath -Lane "fast" -Configuration $Configuration -NoRestore:$NoRestore -NoBuild:$NoBuild -CollectCoverage:$CollectCoverage -ResultsDirectory $ResultsDirectory
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        & $PSCommandPath -Lane "engine" -Configuration $Configuration -NoRestore:$NoRestore -NoBuild:$NoBuild -CollectCoverage:$CollectCoverage -ResultsDirectory $ResultsDirectory
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        & $PSCommandPath -Lane "portal" -Configuration $Configuration -NoRestore:$NoRestore -NoBuild:$NoBuild -CollectCoverage:$false
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        & $PSCommandPath -Lane "fuzz-smoke" -Configuration $Configuration -NoRestore:$NoRestore -NoBuild:$NoBuild -CollectCoverage:$false
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        & $PSCommandPath -Lane "ebnf" -Configuration $Configuration -NoRestore:$NoRestore -NoBuild:$NoBuild -CollectCoverage:$false
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        & $PSCommandPath -Lane "slt" -Configuration $Configuration -NoRestore:$NoRestore -NoBuild:$NoBuild -CollectCoverage:$false
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        Write-Host "Running layout/page regression evidence generation..." -ForegroundColor Cyan
        & (Join-Path $scriptRoot "Test-ReportLayoutEvidence.ps1")
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    "spill" {
        # Re-runs the engine and SLT suites with the spill/batch thresholds set to a handful of
        # rows, so the columnar spill path executes on ordinary test data.
        #
        # It exists because that path was otherwise unreachable by any lane. The thresholds default
        # to 10k-1M rows; the fuzzer runs against a three-row table, SLT files insert two to five
        # rows, and unit tests use inline literals. Nothing in the suite was large enough to spill,
        # so a spill defect could only ever be found by a customer or a sample. Lowering the
        # thresholds turns every query the corpus already contains into spill coverage, which is
        # far more surface than any spill tests we would sit down and write.
        $previous = @{}
        $previousSessionRoot = $env:Session__Root
        $spillSessionRoot = Join-Path ([IO.Path]::GetTempPath()) ("etl-sql-spill-lane-" + [Guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Path $spillSessionRoot | Out-Null
        $overrides = @{
            "Engine__BatchSize"                                         = "7"
            "Engine__JoinSpillThreshold"                                = "10"
            "Engine__ExternalSortChunkSize"                             = "10"
            "Engine__WindowSpillThreshold"                              = "10"
            "Engine__TempTableSpillThresholdRows"                       = "25"
            "Engine__MaxInMemoryBatches"                                = "2"
            # Disable ambient host RAM floor during sharded spill runs (dedicated BufferManager tests
            # cover SystemMemoryFloorMB with explicit options and a mock ISystemResources).
            "Orchestration__ResourceManagement__SystemMemoryFloorMB"    = "0"
        }
        # BatchSize is deliberately not a round number and not a multiple of the row counts in the
        # corpus: batch boundaries that always land between logical groups hide exactly the
        # cross-batch defects this lane is for.
        try {
            # Keep checkpoint/spill metadata isolated from the developer profile and from prior
            # runs. Besides preventing cross-run contamination, this makes the lane usable in
            # restricted CI/sandbox accounts that cannot write LocalAppData.
            $env:Session__Root = $spillSessionRoot
            foreach ($key in $overrides.Keys) {
                $previous[$key] = [Environment]::GetEnvironmentVariable($key)
                [Environment]::SetEnvironmentVariable($key, $overrides[$key])
            }

            $spillEvidence = Join-Path $repoRoot ("release-validation\spill-lane-{0}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
            # Name the tests that leave MemoryGrantArbiter.Shared reservations behind (they make later
            # tests in the process fail on the memory governor ceiling); restored with the overrides.
            $previous['ETLSQL_ARBITER_TRACE_DIR'] = $env:ETLSQL_ARBITER_TRACE_DIR
            $env:ETLSQL_ARBITER_TRACE_DIR = $spillEvidence
            Invoke-ShardedTests "tests\ETL-SQL.Tests\ETL-SQL.Tests.csproj" $engineFilter $EngineShardCount $spillEvidence engine -Group $EngineShardGroup -GroupCount $EngineShardGroupCount

            # CI splits the engine shards across workers (Spill Certification); the SLT corpus
            # runs once, in the first group.
            if ($EngineShardGroup -eq 1) {
                $previousRunSlt = $env:ETL_SQL_RUN_SLT
                $previousMinSpill = $env:ETL_SQL_SLT_MIN_SPILL_PERCENT
                $previousSltEvidence = $env:ETL_SQL_SLT_EVIDENCE_DIR
                # Corpus tables hold 2-30 rows, below the engine-suite thresholds above: at those
                # only 24.7% of result-checked queries spilled. At one or two rows 41% do, and
                # that found seven spill defects the corpus had never reached (2026-11-21).
                # Engine__BatchSize stays odd so batch boundaries cut through logical groups.
                $sltOverrides = @{
                    "Engine__BatchSize"                   = "3"
                    "Engine__JoinSpillThreshold"          = "1"
                    "Engine__ExternalSortChunkSize"       = "2"
                    "Engine__WindowSpillThreshold"        = "1"
                    "Engine__TempTableSpillThresholdRows" = "2"
                    "Engine__MaxInMemoryBatches"          = "1"
                }
                $sltPrevious = @{}
                try {
                    $env:ETL_SQL_RUN_SLT = "1"
                    foreach ($key in $sltOverrides.Keys) {
                        $sltPrevious[$key] = [Environment]::GetEnvironmentVariable($key)
                        [Environment]::SetEnvironmentVariable($key, $sltOverrides[$key])
                    }
                    # The floor catches an override that stops reaching the engine, which would
                    # leave the lane green with nothing spilled (measured 41.0%). The count is
                    # written to slt-spill-coverage.json in the lane evidence.
                    $env:ETL_SQL_SLT_MIN_SPILL_PERCENT = "35"
                    $env:ETL_SQL_SLT_EVIDENCE_DIR = $spillEvidence
                    Invoke-DotNetTest "tests\ETL-SQL.SqlLogicTests\ETL-SQL.SqlLogicTests.csproj" "Category=SLT"
                }
                finally {
                    foreach ($key in $sltPrevious.Keys) {
                        [Environment]::SetEnvironmentVariable($key, $sltPrevious[$key])
                    }
                    $env:ETL_SQL_RUN_SLT = $previousRunSlt
                    $env:ETL_SQL_SLT_MIN_SPILL_PERCENT = $previousMinSpill
                    $env:ETL_SQL_SLT_EVIDENCE_DIR = $previousSltEvidence
                }
            }
        }
        finally {
            foreach ($key in $previous.Keys) {
                [Environment]::SetEnvironmentVariable($key, $previous[$key])
            }
            $env:Session__Root = $previousSessionRoot
            if (Test-Path -LiteralPath $spillSessionRoot) {
                Remove-Item -LiteralPath $spillSessionRoot -Recurse -Force
            }
        }
    }
    "slt" {
        # The runner's own parser, value-format and error-handling tests carry no SLT category.
        Invoke-DotNetTest "tests\ETL-SQL.SqlLogicTests\ETL-SQL.SqlLogicTests.csproj" "Category!=SLT"
        $previousRunSlt = $env:ETL_SQL_RUN_SLT
        $previousColumnStorage = $env:ETL_SQL_SLT_COLUMN_STORAGE
        try {
            $env:ETL_SQL_RUN_SLT = "1"
            # The engine stores only '#' tables by column, and the corpus uses plain names. The second pass
            # stores the same tables by column, and expects the same answers (#346).
            foreach ($columnStorage in "0", "1") {
                $env:ETL_SQL_SLT_COLUMN_STORAGE = $columnStorage
                Invoke-DotNetTest "tests\ETL-SQL.SqlLogicTests\ETL-SQL.SqlLogicTests.csproj" "Category=SLT"
            }
        }
        finally {
            $env:ETL_SQL_RUN_SLT = $previousRunSlt
            $env:ETL_SQL_SLT_COLUMN_STORAGE = $previousColumnStorage
        }
    }
    "slt-index" {
        # About two million records, too many for the slt lane's time limit (#347). ETL_SQL_SLT_PART=2/4 runs one part.
        $previousRunSlt = $env:ETL_SQL_RUN_SLT
        $previousIndex = $env:ETL_SQL_SLT_INDEX
        try {
            $env:ETL_SQL_RUN_SLT = "1"
            $env:ETL_SQL_SLT_INDEX = "1"
            Invoke-DotNetTest "tests\ETL-SQL.SqlLogicTests\ETL-SQL.SqlLogicTests.csproj" "Category=SLT"
        }
        finally {
            $env:ETL_SQL_RUN_SLT = $previousRunSlt
            $env:ETL_SQL_SLT_INDEX = $previousIndex
        }
    }
    "ebnf" {
        # Fixed seeds in EbnfConformanceTests make failures exactly reproducible and report the
        # generated SQL/counterexample. Keep this separate from fast/smoke despite its small size:
        # it is a grammar-release contract, not a quick-feedback parser sample.
        Invoke-DotNetTest "tests\ETL-SQL.Tests\ETL-SQL.Tests.csproj" "Category=EbnfConformance"
    }
    "fuzz-smoke" {
        # Same deterministic smoke the fast lane runs, available on its own for quick local checks.
        Invoke-FuzzLane -Seed "12345" -Iterations "2000" -StrictExec "1"
    }
    "fuzz" {
        # Long randomized lane (opt-in). Random time seed. Template queries are always strict;
        # ETLSQL_FUZZ_STRICT_EXEC=1 also makes grammar-walk queries strict, which new seeds can
        # break with new benign rejections of the random objects a walk names.
        # Override count with ETLSQL_FUZZ_ITERATIONS; the seed is logged for reproduction.
        $iterations = if ($env:ETLSQL_FUZZ_ITERATIONS) { $env:ETLSQL_FUZZ_ITERATIONS } else { "100000" }
        Invoke-FuzzLane -Seed "" -Iterations $iterations -StrictExec $env:ETLSQL_FUZZ_STRICT_EXEC
    }
    "benchmarks" {
        $args = @(
            "run",
            "--project",
            (Join-Path $repoRoot "tests\ETL-SQL.Benchmarks\ETL-SQL.Benchmarks.csproj"),
            "--configuration",
            $Configuration
        )

        if ($NoRestore) { $args += "--no-restore" }

        & dotnet @args
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}


if ($script:LaneExitCode -ne 0) {
    Write-Host ""
    Write-Host "Lane completed with failures in:" -ForegroundColor Red
    foreach ($failure in $script:LaneFailures) { Write-Host "  - $failure" -ForegroundColor Red }
    exit $script:LaneExitCode
}
