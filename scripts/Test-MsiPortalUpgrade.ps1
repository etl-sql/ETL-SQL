<#
.SYNOPSIS
    Certifies the MSI's Portal profile: a fresh install, an in-place upgrade from the previous
    release, and rollback to it. The first public release has no previous release, so without
    -PreviousMsi only the fresh install is certified.

.DESCRIPTION
    Test-MsiUpgrade.ps1 certifies the workstation-only profile. This installs the ENTERPRISE profile,
    whose Portal and Orchestrator run as Windows services, and checks what a person relies on:

      0. A fresh install of the candidate starts both services with no operator configuration,
         writes a one-time sign-in readable only by Administrators and SYSTEM, and serves the
         prepared browser assets.
      1. The previous release, configured as its documentation says, records what a browser would
         cache. Its databases and configuration are backed up with the services stopped.
      2. The upgrade restarts both services on the new executables, keeps every secret and the
         operator's own setting, serves the candidate's assets, and a cached browser refetches what
         changed (no stale 304).
      3. Rollback: uninstall the candidate (data kept), install the previous release, restore the
         backup, because the MSI refuses a downgrade and a newer schema need not open in an older
         release.

    Every check is reported; the script exits non-zero when any failed. Mutates the machine:
    elevated, on a disposable runner with no ETL-SQL installed. Node 26 must be on PATH.

.EXAMPLE
    .\scripts\Test-MsiPortalUpgrade.ps1 -PreviousMsi .\ETL-SQL-v0.22.0-x64-Setup.msi -CurrentMsi .\ETL-SQL-v0.23.0.msi

.EXAMPLE
    .\scripts\Test-MsiPortalUpgrade.ps1 -CurrentMsi .\ETL-SQL-v0.22.0.msi
#>
[CmdletBinding()]
param(
    [string]$PreviousMsi,
    [Parameter(Mandatory)] [string]$CurrentMsi,
    [string]$OutDir = './release-validation/msi-portal-upgrade',
    [ValidateSet('All', 'UpgradeRollback')] [string]$DiagnosticScenario = 'All'
)

$ErrorActionPreference = 'Stop'
if ($DiagnosticScenario -cne 'All' -and $env:ETLSQL_MSI_DIAGNOSTIC_ONLY -cne '1') {
    throw 'Partial Portal scenarios are diagnostic-only; certification requires All.'
}
. (Join-Path $PSScriptRoot 'MsiUpgrade.Helpers.ps1')
. (Join-Path $PSScriptRoot 'MsiCheckpoint.Helpers.ps1')

if (-not $IsWindows) { throw 'MSI certification runs on Windows only.' }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'MSI certification requires an elevated Administrator session.'
}
if (@(Get-EtlSqlUninstallEntries).Count -ne 0) { throw 'ETL-SQL is already installed. Use a clean runner.' }

$repoRoot = Split-Path -Parent $PSScriptRoot
$upgrade = -not [string]::IsNullOrWhiteSpace($PreviousMsi)
if (-not $upgrade -and $DiagnosticScenario -cne 'All') { throw 'The UpgradeRollback diagnostic needs -PreviousMsi.' }
$currentPath = (Resolve-Path -LiteralPath $CurrentMsi).Path
if ($upgrade) {
    $previousPath = (Resolve-Path -LiteralPath $PreviousMsi).Path
    $contract = Test-MsiUpgradeContract -PreviousMsi $previousPath -CurrentMsi $currentPath
    $previousVersion = $contract.PreviousVersion
    $currentVersion = $contract.CurrentVersion
} else {
    $previousVersion = $null
    $currentVersion = Get-MsiProperty $currentPath 'ProductVersion'
}
$out = [IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $out | Out-Null
$summary = Join-Path $out 'summary.txt'
Set-Content -LiteralPath $summary -Value $(if ($upgrade) { "previous $previousVersion current $currentVersion" } else { "fresh install only: current $currentVersion (no previous release)" })
if ($DiagnosticScenario -cne 'All') { Add-Content -LiteralPath $summary -Value "DIAGNOSTIC ONLY: $DiagnosticScenario; not full certification." }
$privateBackupRoot = Join-Path ([IO.Path]::GetTempPath()) ('etlsql-msi-backup-' + [guid]::NewGuid().ToString('N'))
if ($privateBackupRoot.StartsWith($out.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Backup scratch must be outside uploaded evidence.' }
New-Item -ItemType Directory -Path $privateBackupRoot | Out-Null
$script:failed = 0
$url = 'http://localhost:5002'
$checker = Join-Path $repoRoot 'scripts/test-installed-portal-assets.mjs'
$installDir = 'C:\Program Files\ETL-SQL'
# The Orchestrator's job history: SQLiteJobHistoryStore.DefaultDbPath() for LocalSystem.
$systemData = Join-Path $env:SystemRoot 'System32\config\systemprofile\AppData\Local\etlsql-data'

function Write-Line([string]$Text) {
    Write-Host $Text
    Add-Content -LiteralPath $summary -Value $Text
    if ($Text.StartsWith('== ')) { Write-ResourceSnapshot $Text }
}

# The first CI run lost its runner with no log. Record what was running at each stage, so a
# starved or crash-looping service shows up in the evidence.
function Write-ResourceSnapshot([string]$Stage) {
    $delivered = Write-MsiDurableCheckpoint -Stage $Stage
    Add-Content -LiteralPath $summary -Value "   durable checkpoint delivered: $delivered"
    $os = Get-CimInstance Win32_OperatingSystem
    $delivered = Write-MsiDurableCheckpoint -Stage $Stage -FreeMemoryMiB ([math]::Round($os.FreePhysicalMemory / 1KB)) -TotalMemoryMiB ([math]::Round($os.TotalVisibleMemorySize / 1KB))
    Add-Content -LiteralPath $summary -Value "   durable resource snapshot delivered: $delivered"
    Add-Content -LiteralPath $summary -Value ("   free memory {0:N0} MB of {1:N0} MB" -f ($os.FreePhysicalMemory / 1KB), ($os.TotalVisibleMemorySize / 1KB))
    Get-Process | Sort-Object CPU -Descending | Select-Object -First 6 | ForEach-Object {
        Add-Content -LiteralPath $summary -Value ("   {0,-28} cpu {1,8:N0}s  ws {2,6:N0} MB" -f $_.ProcessName, $_.CPU, ($_.WorkingSet64 / 1MB))
    }
    foreach ($name in 'ETL-SQL-Orchestrator', 'ETL-SQL-Portal') {
        $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
        if ($svc) { Add-Content -LiteralPath $summary -Value "   service $name $($svc.Status)" }
    }
    if ($env:GITHUB_ACTIONS -eq 'true') {
        $checkpoint = [ordered]@{ stage = $Stage; utc = [datetimeoffset]::UtcNow.ToString('o')
            freeMemoryMiB = [math]::Round($os.FreePhysicalMemory / 1KB)
            totalMemoryMiB = [math]::Round($os.TotalVisibleMemorySize / 1KB) } | ConvertTo-Json -Compress
        # Runner issue records are queued during the step; artifact upload only runs after it.
        # Hosted retention is checked separately. A notice is diagnostic, never certification.
        $escaped = $checkpoint.Replace('%', '%25').Replace("`r", '%0D').Replace("`n", '%0A')
        Write-Host "::notice title=MSI checkpoint::$escaped"
    }
}

# Each step is stamped as it starts, so evidence from a stuck run names the step it stuck in. A
# timeout aborts the run: later stages would only pile further waits onto a broken machine.
function Test-Step([string]$Name, [scriptblock]$Body) {
    Add-Content -LiteralPath $summary -Value "   $((Get-Date).ToString('HH:mm:ss')) start $Name"
    try {
        $result = & $Body
        if ($result -eq $false) { throw 'returned false' }
        Write-Line "PASS $Name"
    } catch {
        Write-Line "FAIL $Name — $($_.Exception.Message)"
        $script:failed = 1
        if ($_.Exception -is [TimeoutException]) { throw }
    }
}

# Stop-Service and Start-Service wait without limit while a service is pending. A stop also waits
# for the processes to exit: the SCM reports Stopped while SQLite is still closing, and the close
# deletes portal.db-shm under a backup that has just listed it.
function Set-ServicesState([string]$State) {
    $processIds = @(Get-CimInstance Win32_Service -Filter "Name LIKE 'ETL-SQL-%'" | Where-Object ProcessId -ne 0 | ForEach-Object ProcessId)
    foreach ($name in $services) {
        $svc = Get-Service -Name $name
        if ($State -eq 'Stopped') { Stop-Service -InputObject $svc -Force -NoWait }
        elseif ($svc.Status -ne 'Running') { $svc.Start() }
    }
    foreach ($name in $services) {
        try { (Get-Service -Name $name).WaitForStatus($State, [TimeSpan]::FromMinutes(3)) }
        catch { throw [TimeoutException]::new("$name did not reach $State within 3 minutes ($((Get-Service -Name $name).Status)).") }
    }
    if ($State -ne 'Stopped' -or $processIds.Count -eq 0) { return }
    foreach ($process in @(Get-Process -Id $processIds -ErrorAction SilentlyContinue)) {
        if (-not $process.WaitForExit(60000)) { throw [TimeoutException]::new("$($process.ProcessName) ($($process.Id)) did not exit within 60 s of stopping.") }
    }
}

function Wait-Portal([string]$Stage) {
    $deadline = (Get-Date).AddMinutes(4)
    while ((Get-Date) -lt $deadline) {
        try {
            $response = Invoke-WebRequest -Uri "$url/health" -UseBasicParsing -TimeoutSec 5 -SkipHttpErrorCheck
            if ($response.StatusCode -eq 200) { return }
        } catch { }
        Start-Sleep -Seconds 2
    }
    Get-ChildItem -LiteralPath (Join-Path $installDir 'logs') -Recurse -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime | Select-Object -Last 2 |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $out "$Stage-$($_.Name)") }
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-6) } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'ETL-SQL|\.NET Runtime|Application Error' } |
        Select-Object -First 20 TimeCreated, ProviderName, Message | Format-List | Out-File (Join-Path $out "$Stage-events.txt")
    throw "Portal did not answer /health within 4 minutes."
}

# A service runs the installed executable of the expected version.
function Assert-ServiceRunsVersion([string]$Service, [string]$Version) {
    $svc = Get-CimInstance Win32_Service -Filter "Name='$Service'"
    if ($null -eq $svc -or $svc.State -ne 'Running' -or $svc.ProcessId -eq 0) { throw "$Service is not running ($($svc.State))." }
    $path = (Get-Process -Id $svc.ProcessId).Path
    $product = (Get-Item -LiteralPath $path).VersionInfo.ProductVersion
    if (-not $path.StartsWith($installDir, [StringComparison]::OrdinalIgnoreCase)) { throw "$Service runs $path." }
    if ($product -notmatch [regex]::Escape(([version]$Version).ToString(3))) { throw "$Service runs $product, expected $Version." }
}

# The installer's registry record (MI01), or $null when it is absent or names another folder.
function Get-InstallRecord {
    $key = 'HKLM:\Software\ETL-SQL\Install'
    if (-not (Test-Path -LiteralPath $key)) { return $null }
    $record = Get-ItemProperty -LiteralPath $key
    if ([string]$record.InstallFolder -and
        ([string]$record.InstallFolder).TrimEnd('\') -ieq $installDir.TrimEnd('\')) { return $record }
    return $null
}

# The effective value, as the services read it (MI01 layers, lowest first): the release defaults,
# the installer's registry values, the operator's appsettings.json, then the installed secrets file.
function Get-Setting([string]$Path) {
    $value = ''
    foreach ($file in 'appsettings.defaults.json', '(registry)', 'appsettings.json', 'appsettings.secrets.json') {
        if ($file -ceq '(registry)') {
            $record = Get-InstallRecord
            if ($null -ne $record -and $Path -ceq 'Portal:Orchestrator:DatabasePath' -and $record.OrchestratorDatabasePath) {
                $value = [string]$record.OrchestratorDatabasePath
            }
            continue
        }
        $full = Join-Path $installDir $file
        if (-not (Test-Path -LiteralPath $full)) { continue }
        $node = Get-Content -LiteralPath $full -Raw | ConvertFrom-Json
        $found = $true
        # Strict mode: a key missing from one of the files is absent, not an error.
        foreach ($part in $Path.Split(':')) {
            if ($null -eq $node -or $null -eq $node.PSObject.Properties[$part]) { $found = $false; break }
            $node = $node.$part
        }
        if ($found) { $value = if ($node -is [string]) { $node } else { '' } }
    }
    return $value
}

function Initialize-PreviousPortalUpgradeSettings {
    $cfgPath = Join-Path $installDir 'appsettings.json'
    $cfg = Get-Content -LiteralPath $cfgPath -Raw | ConvertFrom-Json
    if (-not (Test-Path -LiteralPath (Join-Path $installDir 'appsettings.defaults.json') -PathType Leaf)) {
        # Legacy installers store the configuration in the shared file. The newer layout
        # supplies these values through the service bootstrap and protected secrets file.
        $random = { $bytes = [byte[]]::new(32); [Security.Cryptography.RandomNumberGenerator]::Fill($bytes); [Convert]::ToBase64String($bytes) }
        $cfg.Portal.FirstRun | Add-Member NoteProperty AdminPassword ('Upgrade-' + (& $random).Substring(0, 12).Replace('/', 'x') + '9!') -Force
        $cfg.Portal.Dataset.AtRestKey = & $random
        $signing = & $random
        $cfg.Orchestrator | Add-Member NoteProperty IdentitySigningSecret $signing -Force
        $cfg.Portal.Orchestrator | Add-Member NoteProperty IdentitySigningSecret $signing -Force
    }
    $cfg | Add-Member NoteProperty UpgradeSentinel ([pscustomobject]@{ Value = 'kept' }) -Force
    ($cfg | ConvertTo-Json -Depth 64) | Set-Content -LiteralPath $cfgPath -Encoding UTF8
}

function Initialize-PreviousPortalUpgradeBaseline {
    # The previous release may already use protected settings. Capture what its services read,
    # not a shared-file override hidden by that protected file.
    $baseline = [ordered]@{}
    foreach ($path in @('Portal:Jwt:Secret', 'Orchestrator:ApiKey', 'Portal:Dataset:AtRestKey', 'Orchestrator:IdentitySigningSecret')) {
        $value = Get-Setting $path
        if ([string]::IsNullOrWhiteSpace($value)) { throw 'Previous Portal has an empty required setting.' }
        $baseline[$path] = $value
    }
    foreach ($pair in @(@('Orchestrator:ApiKey', 'Portal:Orchestrator:ApiKey'),
        @('Orchestrator:IdentitySigningSecret', 'Portal:Orchestrator:IdentitySigningSecret'))) {
        if ((Get-Setting $pair[1]) -cne $baseline[$pair[0]]) { throw 'Previous Portal and Orchestrator settings disagree.' }
    }
    # Model the administrator consuming the previous install's bootstrap file. Its continued
    # presence would not prove that the upgrade generated another one.
    $signIn = Join-Path $installDir 'first-run-password.txt'
    if (Test-Path -LiteralPath $signIn -PathType Leaf) { Remove-Item -LiteralPath $signIn -Force }
    return $baseline
}

$generatedSecrets = 'Portal:Jwt:Secret', 'Portal:Dataset:AtRestKey', 'Orchestrator:ApiKey', 'Orchestrator:IdentitySigningSecret', 'Portal:Orchestrator:ApiKey', 'Portal:Orchestrator:IdentitySigningSecret'

# appsettings.json is readable by every local user; the secrets file only by Administrators and SYSTEM.
function Assert-SecretsProtected {
    $secretsFile = Join-Path $installDir 'appsettings.secrets.json'
    $grantees = (Get-Acl -LiteralPath $secretsFile).Access | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique
    if (($grantees -join ',') -ne 'S-1-5-18,S-1-5-32-544') { throw "Secrets file grantees: $($grantees -join ', ')" }
    $shared = Get-Content -LiteralPath (Join-Path $installDir 'appsettings.json') -Raw | ConvertFrom-Json
    foreach ($path in $generatedSecrets) {
        $node = $shared
        foreach ($part in $path.Split(':')) {
            if ($null -eq $node -or $null -eq $node.PSObject.Properties[$part]) { $node = $null; break }
            $node = $node.$part
        }
        if ($node -is [string] -and $node) { throw "appsettings.json still holds $path." }
    }
}

function Assert-Setting([string]$Path, [string]$Expected) {
    $value = Get-Setting $Path
    if ([string]::IsNullOrWhiteSpace($value) -or $value -ne $Expected) {
        throw "$Path changed (was $($Expected.Length) chars, now $($value.Length))."
    }
}

function Invoke-Assets([string[]]$Arguments) {
    & node $checker --url $url --install $installDir --dump (Join-Path $out 'served-mismatch') @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Served-asset check failed (exit $LASTEXITCODE)." }
}

# Restart Manager must not shut down the hosted runner's provjobd, which holds newly installed files
# for about a minute; that loses the runner. The MSI authors MSIRESTARTMANAGERCONTROL=Disable, and so
# does every release an upgrade starts from. Proof it held: no session in the log, nested ones
# included, may attempt a shutdown. Hosted runners only, where a lost runner is the failure.
function Assert-NoRestartManagerShutdown([string]$Log) {
    if ($env:GITHUB_ACTIONS -cne 'true') { return }
    $text = [IO.File]::ReadAllText((Join-Path $out $Log), [Text.Encoding]::Unicode)
    if ($text.Contains('RESTART MANAGER: Will attempt to shut down')) {
        throw "Restart Manager attempted to shut down applications during $Log."
    }
}

function Install-Msi([string]$Msi, [string]$Log) {
    Invoke-MsiExec @('/i', $Msi, 'DEPLOY_PROFILE=ENTERPRISE') (Join-Path $out $Log) "Install $Log"
    Assert-NoRestartManagerShutdown $Log
}

function Uninstall-All([string]$Log) {
    foreach ($entry in @(Get-EtlSqlUninstallEntries)) {
        Invoke-MsiExec @('/x', $entry.PSChildName) (Join-Path $out $Log) "Uninstall $Log"
        Assert-NoRestartManagerShutdown $Log
    }
}

function Invoke-EtlSqlAdmin([string]$ExePath, [string[]]$Arguments, [string]$LogPrefix, [string]$TimeoutMessage) {
    $stdoutLog = Join-Path $out "$LogPrefix.log"
    $stderrLog = Join-Path $out "$LogPrefix.err.log"
    $noInput = Join-Path $out 'empty-stdin.txt'
    Set-Content -LiteralPath $noInput -Value $null
    $proc = Start-Process -FilePath $ExePath -ArgumentList $Arguments `
        -WorkingDirectory $out -PassThru -NoNewWindow -RedirectStandardInput $noInput `
        -RedirectStandardOutput $stdoutLog -RedirectStandardError $stderrLog
    if (-not $proc.WaitForExit(300000)) {
        Write-HungInstallDiagnostics -LogPath $stdoutLog -OutPath (Join-Path $out "$LogPrefix.hung.txt")
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        throw [TimeoutException]::new($TimeoutMessage)
    }
    if ($proc.ExitCode -ne 0) {
        $detail = if (Test-Path -LiteralPath $stderrLog) { (Get-Content -LiteralPath $stderrLog -Raw).Trim() } else { '' }
        throw "$($Arguments[0..1] -join ' ') exited $($proc.ExitCode). $detail".Trim()
    }
}

$services = 'ETL-SQL-Orchestrator', 'ETL-SQL-Portal'
try {
    if ($DiagnosticScenario -ceq 'All') {
        # 0. Fresh install of the candidate, with no operator configuration at all.
        Write-Line "== fresh install of $($currentVersion)"
        Test-Step 'fresh: msiexec install' { Install-Msi $currentPath '00-fresh.log' }
        Test-Step 'fresh: Portal healthy' { Wait-Portal 'fresh' }
        foreach ($service in $services) {
            Test-Step "fresh: $service runs the installed executable" { Assert-ServiceRunsVersion $service $currentVersion }
        }
        Test-Step 'fresh: one-time sign-in for Administrators and SYSTEM only' {
            $signIn = Join-Path $installDir 'first-run-password.txt'
            $grantees = (Get-Acl -LiteralPath $signIn).Access | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique
            if (($grantees -join ',') -ne 'S-1-5-18,S-1-5-32-544') { throw "Grantees: $($grantees -join ', ')" }
        }
        Test-Step 'fresh: dataset at-rest key generated' { -not [string]::IsNullOrWhiteSpace((Get-Setting 'Portal:Dataset:AtRestKey')) }
        Test-Step 'fresh: secrets only in the Administrators and SYSTEM file' { Assert-SecretsProtected }
        # MI01: the MSI ran no script; the services configured themselves from these.
        Test-Step 'fresh: appsettings.json is the empty operator template' {
            $operator = Get-Content -LiteralPath (Join-Path $installDir 'appsettings.json') -Raw | ConvertFrom-Json
            if (@($operator.PSObject.Properties).Count -ne 0) { throw "appsettings.json holds $(@($operator.PSObject.Properties).Count) top-level settings." }
            if (-not (Test-Path -LiteralPath (Join-Path $installDir 'appsettings.defaults.json'))) { throw 'appsettings.defaults.json is missing.' }
        }
        Test-Step 'fresh: installer choices recorded' { if ($null -eq (Get-InstallRecord)) { throw 'HKLM\Software\ETL-SQL\Install does not name the install folder.' } }
        Test-Step 'fresh: served assets match the candidate' { Invoke-Assets @('--inventory-root', $repoRoot, '--out', (Join-Path $out 'fresh-assets.json')) }
        # `admin backup` runs as the operator, not LocalSystem, so it must be told where the service's
        # job history is.
        Test-Step 'fresh: admin backup includes the job history the service writes' {
            Write-ResourceSnapshot 'fresh backup start'
            $jobHistory = Join-Path $systemData 'etlsql.db'
            if ((Get-Setting 'Portal:Orchestrator:DatabasePath') -ne $jobHistory) { throw "Portal:Orchestrator:DatabasePath is '$(Get-Setting 'Portal:Orchestrator:DatabasePath')', expected $jobHistory." }
            if (-not (Test-Path -LiteralPath $jobHistory)) { throw "The Orchestrator wrote no $jobHistory." }
            Set-ServicesState 'Stopped'
            $backupDir = Join-Path $privateBackupRoot 'fresh-backup'
            New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
            # Bounded like msiexec: run 39131831623 lost its runner at the step timeout once this call was
            # reached. No console input exists here, so stdin is empty rather than inherited.
            Invoke-EtlSqlAdmin -ExePath (Join-Path $installDir 'ETL-SQL.exe') `
                -Arguments @('admin', 'backup', '--output-dir', "`"$backupDir`"") `
                -LogPrefix 'fresh-backup' `
                -TimeoutMessage 'admin backup did not finish within 5 minutes; see fresh-backup.hung.txt.'
            $archive = Get-ChildItem -LiteralPath $backupDir -Filter 'etl-sql-backup-*.zip' | Select-Object -First 1
            if ($null -eq $archive) { throw 'admin backup wrote no data archive.' }
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($archive.FullName)
            try { $entries = @($zip.Entries | ForEach-Object { $_.FullName -replace '\\', '/' }) } finally { $zip.Dispose() }
            foreach ($name in 'db/portal.db', 'db/etlsql.db') {
                if ($entries -notcontains $name) { throw "The backup has no $name ($($entries -join ', '))." }
            }
            Write-ResourceSnapshot 'fresh backup complete'
        }
        $null = Write-MsiDurableCheckpoint -Stage 'fresh uninstall start'
        Uninstall-All '00-fresh-uninstall.log'
        $null = Write-MsiDurableCheckpoint -Stage 'fresh uninstall complete'
        $null = Write-MsiDurableCheckpoint -Stage 'fresh cleanup start'
        Remove-Item -LiteralPath $installDir, $systemData -Recurse -Force -ErrorAction SilentlyContinue
        $null = Write-MsiDurableCheckpoint -Stage 'fresh cleanup complete'
    }

    # The first public release has no previous release to upgrade from or roll back to.
    if ($upgrade) {
        # 1. The previous release, configured as its documentation says.
        Write-Line "== install previous $($previousVersion)"
        Test-Step 'previous: msiexec install' { Install-Msi $previousPath '01-previous.log' }
        Test-Step 'previous: configure operator settings' { Initialize-PreviousPortalUpgradeSettings }
        Set-ServicesState Stopped
        Set-ServicesState Running
        Test-Step 'previous: Portal healthy' { Wait-Portal 'previous' }
        $baseline = Initialize-PreviousPortalUpgradeBaseline
        $secret = $baseline['Portal:Jwt:Secret']; $apiKey = $baseline['Orchestrator:ApiKey']
        $atRest = $baseline['Portal:Dataset:AtRestKey']; $signing = $baseline['Orchestrator:IdentitySigningSecret']
        $cachePrevious = Join-Path $out 'cache-previous.json'
        Test-Step 'previous: served assets recorded as a browser cache' { Invoke-Assets @('--record', $cachePrevious, '--out', (Join-Path $out 'previous-assets.json')) }
        $backup = Join-Path $privateBackupRoot 'pre-upgrade-backup'
        Set-ServicesState Stopped
        New-Item -ItemType Directory -Force -Path $backup | Out-Null
        Test-Step 'previous: admin backup packages databases, configuration, and keys' {
            Invoke-EtlSqlAdmin -ExePath (Join-Path $installDir 'ETL-SQL.exe') `
                -Arguments @('admin', 'backup', '--output-dir', "`"$backup`"") `
                -LogPrefix 'previous-backup' `
                -TimeoutMessage 'previous admin backup did not finish within 5 minutes; see previous-backup.hung.txt.'
            $dataArchive = Get-ChildItem -LiteralPath $backup -Filter 'etl-sql-backup-*.zip' | Select-Object -First 1
            $keysArchive = Get-ChildItem -LiteralPath $backup -Filter 'etl-sql-keys-*.zip' | Select-Object -First 1
            if ($null -eq $dataArchive -or $null -eq $keysArchive) { throw 'admin backup did not write both data and keys archives.' }
        }
        Set-ServicesState Running

        # 2. Upgrade in place.
        Write-Line "== upgrade to $($currentVersion)"
        # The previous release is removed after the candidate installs (MI01): a shared component
        # whose GUID changed would delete the candidate's file, the operator's appsettings.json included.
        Test-Step 'upgrade: component GUIDs match the previous release' {
            $compare = & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'checks/Compare-MsiComponentGuids.ps1') -Previous $previousPath -Current $currentPath
            $compare | ForEach-Object { Write-Line "  $_" }
            if ($LASTEXITCODE -ne 0) { throw 'Component GUIDs or file ownership differ from the previous release.' }
        }
        Test-Step 'upgrade: msiexec install' { Install-Msi $currentPath '02-upgrade.log' }
        Test-Step 'upgrade: one installed product' { [void](Assert-EntryCount 1 'Upgrade') }
        Test-Step 'upgrade: Portal healthy' { Wait-Portal 'upgrade' }
        foreach ($service in $services) {
            Test-Step "upgrade: $service runs the upgraded executable" { Assert-ServiceRunsVersion $service $currentVersion }
        }
        Test-Step 'upgrade: Portal JWT secret preserved' { Assert-Setting 'Portal:Jwt:Secret' $secret }
        Test-Step 'upgrade: Orchestrator API key preserved' { Assert-Setting 'Orchestrator:ApiKey' $apiKey }
        Test-Step 'upgrade: dataset at-rest key preserved' { Assert-Setting 'Portal:Dataset:AtRestKey' $atRest }
        Test-Step 'upgrade: identity signing secret preserved' { Assert-Setting 'Orchestrator:IdentitySigningSecret' $signing }
        Test-Step 'upgrade: operator setting preserved' { Assert-Setting 'UpgradeSentinel:Value' 'kept' }
        Test-Step 'upgrade: secrets moved to the Administrators and SYSTEM file' { Assert-SecretsProtected }
        Test-Step 'upgrade: no one-time sign-in for an existing Portal' { -not (Test-Path -LiteralPath (Join-Path $installDir 'first-run-password.txt')) }
        Test-Step 'upgrade: no configuration backup left behind' { -not (Test-Path -LiteralPath (Join-Path $installDir 'appsettings.pre-upgrade.json')) }
        Test-Step 'upgrade: release defaults installed and no installer script left' {
            if (-not (Test-Path -LiteralPath (Join-Path $installDir 'appsettings.defaults.json'))) { throw 'appsettings.defaults.json is missing.' }
            if (Test-Path -LiteralPath (Join-Path $installDir 'configure-portal-jwt.ps1')) { throw 'configure-portal-jwt.ps1 is still installed.' }
        }
        Test-Step 'upgrade: installer choices recorded' { if ($null -eq (Get-InstallRecord)) { throw 'HKLM\Software\ETL-SQL\Install does not name the install folder.' } }
        $cacheCurrent = Join-Path $out 'cache-current.json'
        Test-Step 'upgrade: served assets match the candidate; cached browser refetches changes' {
            Invoke-Assets @('--inventory-root', $repoRoot, '--revalidate', $cachePrevious, '--record', $cacheCurrent, '--out', (Join-Path $out 'upgrade-assets.json'))
        }

        # Rollback uninstalls the candidate and installs the previous release (v0.22.0), whose CLI does
        # not yet support `admin restore --in-place`. Stage the candidate's self-contained
        # CLI under private scratch before uninstalling it so rollback restores with the candidate's
        # `admin restore` instead of copying files by hand.
        $candidateCliDir = Join-Path $privateBackupRoot 'candidate-cli'
        New-Item -ItemType Directory -Force -Path $candidateCliDir | Out-Null
        $candidateCli = Join-Path $candidateCliDir 'ETL-SQL.exe'
        # Keep the runtime with the CLI across uninstall. Never copy operator configuration or state.
        foreach ($file in Get-ChildItem -LiteralPath $installDir -File -Force) {
            if ($file.Name -match '^(ETL-SQL\.exe|ETL-SQL\.(deps|runtimeconfig)\.json|.+\.dll)$') {
                Copy-Item -LiteralPath $file.FullName -Destination $candidateCliDir -ErrorAction Stop
            }
        }

        # 3. Roll back: the MSI refuses a downgrade, so uninstall the candidate (its data is kept),
        #    install the previous release, and restore the pre-upgrade backup via `admin restore`.
        Write-Line "== roll back to $($previousVersion)"
        Test-Step 'rollback: uninstall the candidate' { Uninstall-All '03-rollback-uninstall.log' }
        Test-Step 'rollback: msiexec install previous' { Install-Msi $previousPath '03-rollback-install.log' }
        Set-ServicesState Stopped
        Test-Step 'rollback: admin restore puts previous state back in place' {
            $dataArchive = Get-ChildItem -LiteralPath $backup -Filter 'etl-sql-backup-*.zip' | Select-Object -First 1
            $keysArchive = Get-ChildItem -LiteralPath $backup -Filter 'etl-sql-keys-*.zip' | Select-Object -First 1
            if ($null -eq $dataArchive -or $null -eq $keysArchive) { throw 'Pre-upgrade backup archives are missing.' }
            Invoke-EtlSqlAdmin -ExePath $candidateCli -Arguments @(
                'admin', 'restore',
                '--from', "`"$($dataArchive.FullName)`"",
                '--keys', "`"$($keysArchive.FullName)`"",
                '--in-place',
                '--to', "`"$installDir`""
            ) -LogPrefix 'rollback-restore' -TimeoutMessage 'admin restore did not finish within 5 minutes; see rollback-restore.hung.txt.'
        }
        Set-ServicesState Running
        Test-Step 'rollback: Portal healthy on the restored database' { Wait-Portal 'rollback' }
        Test-Step 'rollback: ETL-SQL-Portal runs the previous executable' { Assert-ServiceRunsVersion 'ETL-SQL-Portal' $previousVersion }
        Test-Step 'rollback: served assets are the previous release''s; cached browser refetches changes' {
            Invoke-Assets @('--revalidate', $cacheCurrent, '--out', (Join-Path $out 'rollback-assets.json'))
        }
    }
} catch {
    Write-Line "ABORT — $($_.Exception.Message)"
    $script:failed = 1
} finally {
    # The backup holds the test install's databases and generated secrets; it must not reach the
    # uploaded evidence.
    Remove-Item -LiteralPath $privateBackupRoot -Recurse -Force -ErrorAction SilentlyContinue
    Uninstall-All '04-cleanup-uninstall.log'
    Test-Step 'cleanup: no product remains' { [void](Assert-EntryCount 0 'Cleanup') }
}

Write-Line ($script:failed -eq 0 ? 'RESULT PASS' : 'RESULT FAIL')
exit $script:failed
