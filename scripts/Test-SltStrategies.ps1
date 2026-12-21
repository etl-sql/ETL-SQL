[CmdletBinding()]
param(
    [ValidateSet('PR', 'Certification', 'Extended')] [string] $Tier = 'Certification',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [switch] $NoBuild
)

$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '..')
$prior = @{}
function Set-SltOption([string] $Name, [string] $Value) {
    if (!$prior.ContainsKey($Name)) { $prior[$Name] = [Environment]::GetEnvironmentVariable($Name) }
    [Environment]::SetEnvironmentVariable($Name, $Value)
}
try {
    $project = 'tests/ETL-SQL.SqlLogicTests'
    if (!$NoBuild) {
        dotnet build $project -c $Configuration
        if ($LASTEXITCODE) { throw 'SLT build failed' }
    }
    $run = Join-Path $PWD "TestResults/slt-strategies/$([guid]::NewGuid())"
    $counts = @()
    Set-SltOption ETL_SQL_RUN_SLT 1
    Set-SltOption ETL_SQL_SLT_FILE ''
    Set-SltOption ETL_SQL_SLT_TIER $Tier
    foreach ($lane in 'Memory', 'Arrow', 'Json') {
        $dir = Join-Path $run $lane
        $spill = $lane -ne 'Memory'
        Set-SltOption ETL_SQL_SLT_EVIDENCE_DIR $dir
        Set-SltOption ETL_SQL_SLT_REQUIRE_MULTI_PASS ([int]$spill)
        Set-SltOption ETL_SQL_SLT_MIN_SPILL_PERCENT $(if ($spill -and $Tier -eq 'Extended') { '35' } else { '' })
        Set-SltOption Security__SpillFormat $(if ($lane -eq 'Json') { 'Json' } else { 'Arrow' })
        $limits = @{ BatchSize = 3; JoinSpillThreshold = 1; ExternalSortChunkSize = 2
            WindowSpillThreshold = 1; TempTableSpillThresholdRows = 2; MaxInMemoryBatches = 1 }
        foreach ($key in $limits.Keys) {
            Set-SltOption "Engine__$key" $(if ($spill) { $limits[$key] } else { '' })
        }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        dotnet test $project -c $Configuration --no-build --filter FullyQualifiedName~RunAllSltTests
        if ($LASTEXITCODE) { throw "SLT failed in $lane. See $dir" }
        $stats = Get-Content (Join-Path $dir 'slt-spill-coverage.json') -Raw | ConvertFrom-Json
        if (!$stats.queriesRun) { throw "No checked queries in $lane" }
        if (!$spill -and $stats.queriesSpilled) { throw 'Unexpected spill in the memory lane' }
        if ($spill -and $Tier -ne 'PR') {
            foreach ($operator in 'sort', 'join', 'aggregate', 'distinct', 'window') {
                if ($stats.spills.$operator -lt 1) { throw "No $operator spill in $lane" }
            }
        }
        $counts += $stats.queriesRun
        [pscustomobject]@{ Lane = $lane; Tier = $Tier; Seconds = $timer.Elapsed.TotalSeconds; Evidence = $stats } |
            ConvertTo-Json -Depth 6 | Set-Content (Join-Path $dir 'run.json')
    }
    if (($counts | Sort-Object -Unique).Count -ne 1) { throw 'Lane query counts differ' }
    Write-Output "SLT evidence in $run"
}
finally {
    foreach ($key in $prior.Keys) { [Environment]::SetEnvironmentVariable($key, $prior[$key]) }
    Pop-Location
}
