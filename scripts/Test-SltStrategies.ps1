[CmdletBinding()]
param(
    [ValidateSet('PR', 'Certification', 'Extended')] [string] $Tier = 'Certification',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    # Row and column storage, each in memory and with Arrow and JSON files on disk, and a saved session.
    [ValidateSet('Row', 'Column', 'Session')] [string[]] $Storage = @('Row', 'Column', 'Session'),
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
    $rows = @()
    Set-SltOption ETL_SQL_RUN_SLT 1
    Set-SltOption ETL_SQL_SLT_FILE ''
    Set-SltOption ETL_SQL_SLT_TIER $Tier
    $lanes = foreach ($kind in $Storage) {
        foreach ($place in $(if ($kind -eq 'Session') { 'Memory' } else { 'Memory', 'Arrow', 'Json' })) { , @($kind, $place) }
    }
    foreach ($pair in $lanes) {
        $kind, $place = $pair
        $lane = "$kind-$place"
        $dir = Join-Path $run $lane
        $spill = $place -ne 'Memory'
        Set-SltOption ETL_SQL_SLT_COLUMN_STORAGE $(if ($kind -eq 'Column') { '1' } else { '' })
        Set-SltOption ETL_SQL_SLT_SAVED_SESSION $(if ($kind -eq 'Session') { '1' } else { '' })
        Set-SltOption ETL_SQL_SLT_EVIDENCE_DIR $dir
        Set-SltOption ETL_SQL_SLT_REQUIRE_MULTI_PASS ([int]$spill)
        Set-SltOption ETL_SQL_SLT_MIN_SPILL_PERCENT $(if ($spill -and $Tier -eq 'Extended') { '35' } else { '' })
        Set-SltOption Security__SpillFormat $(if ($place -eq 'Json') { 'Json' } else { 'Arrow' })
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
        # A few records are larger than the normal limits on purpose, such as a count of 1.2 million rows.
        if (!$spill -and $stats.queriesSpilled -gt $stats.queriesRun / 1000) { throw "Unexpected spill in $lane" }
        if ($spill -and $Tier -ne 'PR') {
            foreach ($operator in 'sort', 'join', 'aggregate', 'distinct', 'window') {
                if ($stats.spills.$operator -lt 1) { throw "No $operator spill in $lane" }
            }
        }
        $counts += $stats.queriesRun
        [pscustomobject]@{ Lane = $lane; Tier = $Tier; Seconds = $timer.Elapsed.TotalSeconds; Evidence = $stats } |
            ConvertTo-Json -Depth 6 | Set-Content (Join-Path $dir 'run.json')
        $rows += '| {0} | {1} | {2:N0} | {3:N0} | {4:N0} | {5:N0} | {6:N0} |' -f $kind, $place, $stats.queriesRun,
            $stats.queriesSpilled, $stats.columnStoredTables, $stats.sessionsReopened, $timer.Elapsed.TotalSeconds
    }
    if (($counts | Sort-Object -Unique).Count -ne 1) { throw 'Lane query counts differ' }
    $table = @('| Storage | Data in | Queries checked | Queries that used the disk | Tables stored by column | Sessions loaded | Seconds |',
        '| --- | --- | --- | --- | --- | --- | --- |') + $rows
    $table | Set-Content (Join-Path $run 'coverage.md')
    $table | Write-Output
    Write-Output "SLT evidence in $run"
}
finally {
    foreach ($key in $prior.Keys) { [Environment]::SetEnvironmentVariable($key, $prior[$key]) }
    Pop-Location
}
