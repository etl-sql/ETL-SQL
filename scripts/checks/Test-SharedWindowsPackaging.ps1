$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture = Join-Path $tempRoot ('windows-payload-public-' + [guid]::NewGuid().ToString('N'))
$global:SharedWindowsFixtureNodeExecutable = (Get-Command node -CommandType Application | Select-Object -First 1).Source
$global:SharedWindowsFixtureHosts = & $global:SharedWindowsFixtureNodeExecutable (Join-Path $repo 'scripts/windows-payload.mjs') projects | ConvertFrom-Json
$global:SharedWindowsFixturePublishes = 0
$global:SharedWindowsFixtureRestores = 0
$global:SharedWindowsFixtureFailRestore = 0
$global:SharedWindowsFixtureVulnerablePack = 0
$global:SharedWindowsFixtureExpectedReadyToRun = 'true'
$global:SharedWindowsFixtureFailPublish = 0
$global:SharedWindowsFixtureDrift = $false
$global:SharedWindowsFixtureFailHeat = $false
$global:SharedWindowsFixtureWixCalls = [Collections.Generic.List[object]]::new()
$priorVersion = $env:ETL_SQL_VERSION
$priorCandidate = $env:CANDIDATE_SHA
$priorOutput = $env:GITHUB_OUTPUT
$priorActions = $env:GITHUB_ACTIONS
$priorEvent = $env:GITHUB_EVENT_NAME
$env:GITHUB_ACTIONS = 'true'
$env:GITHUB_EVENT_NAME = 'workflow_dispatch'
$env:GITHUB_OUTPUT = $null
function Write-Fixture([string]$Relative, [string]$Value) {
    $file = Join-Path $fixture $Relative
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
    [IO.File]::WriteAllText($file, $Value)
}
function git {
    $global:LASTEXITCODE = 0
    if ($args -contains 'rev-parse') { if ($global:SharedWindowsFixtureDrift -and $global:SharedWindowsFixturePublishes) { return 'b' * 40 }; return 'a' * 40 }
    if ($args -notcontains 'status') { throw 'Unexpected Git fixture call.' }
}
function dotnet {
    $global:LASTEXITCODE = 0
    if ($args[0] -eq '--version') { return '10.0.100' }
    if ($args[0] -eq 'restore') {
        $global:SharedWindowsFixtureRestores++
        if ($global:SharedWindowsFixturePublishes -ne 0) { throw 'Restore occurred after publishing started.' }
        $normalized = ($args -join ' ').Replace('-p: ', '-p:').Split(' ')
        foreach ($option in @('-p:Configuration=Release', '-p:SelfContained=true', '-p:SharedVsix=true', '-p:PublishSingleFile=false', "-p:PublishReadyToRun=$global:SharedWindowsFixtureExpectedReadyToRun", '-p:IncludeNativeLibrariesForSelfExtract=false')) {
            if ($normalized -notcontains $option) { throw "Restore omitted publish input $option" }
        }
        if ($args[[Array]::IndexOf($args, '-r') + 1] -cne 'win-x64') { throw 'Restore used the wrong RID.' }
        # Record the runtime packs a self-contained restore selects, as restore does in obj/project.assets.json.
        $runtime = if ($global:SharedWindowsFixtureRestores -eq $global:SharedWindowsFixtureVulnerablePack) { '10.0.15' } else { '10.0.16' }
        $obj = Join-Path (Split-Path -Parent $args[1]) 'obj'
        $null = [IO.Directory]::CreateDirectory($obj)
        @{ project = @{ frameworks = @{ 'net10.0' = @{ frameworkReferences = @{ 'Microsoft.NETCore.App' = @{} }; downloadDependencies = @(@{ name = 'Microsoft.NETCore.App.Runtime.win-x64'; version = "[$runtime, $runtime]" }) } } } } |
            ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $obj 'project.assets.json')
        if ($global:SharedWindowsFixtureRestores -eq $global:SharedWindowsFixtureFailRestore) { $global:LASTEXITCODE = 19 }
        return
    }
    if ($args[0] -ne 'publish') { throw 'Unexpected .NET fixture call.' }
    if ($global:SharedWindowsFixtureRestores -ne $(if ($global:SharedWindowsFixtureFailHeat) { 6 } else { 8 }) -or $args -notcontains '--no-restore') { throw 'Publish did not use all restored inputs.' }
    $global:SharedWindowsFixturePublishes++
    foreach ($argument in @('-p:SharedVsix=true', '-p:PublishSingleFile=false', "-p:PublishReadyToRun=$global:SharedWindowsFixtureExpectedReadyToRun", '-p:IncludeNativeLibrariesForSelfExtract=false')) {
        if (($args -join ' ').Replace('-p: ', '-p:').Split(' ') -notcontains $argument) { throw ('Windows producer options changed: ' + ($args | ConvertTo-Json -Compress)) }
    }
    if ($global:SharedWindowsFixturePublishes -eq $global:SharedWindowsFixtureFailPublish) { $global:LASTEXITCODE = 7; return }
    $project = [IO.Path]::GetFileNameWithoutExtension($args[1])
    $specification = $global:SharedWindowsFixtureHosts | Where-Object { [IO.Path]::GetFileNameWithoutExtension($_.project) -eq $project }
    if (@($specification).Count -ne 1) { throw 'Unknown Windows host.' }
    $output = $args[[Array]::IndexOf($args, '-o') + 1]
    [IO.File]::WriteAllText((Join-Path $output $specification.executable), "synthetic $project")
    if ($project -in 'ETL-SQL.Portal', 'ETL-SQL.ReportPlayer') {
        [IO.File]::WriteAllText((Join-Path $output 'web.config'), $project)
    }
    if ($project -eq 'ETL-SQL.App') {
        foreach ($name in 'ETL-SQL-TUI', 'ETL-SQL-Editor') {
            foreach ($suffix in '.dll', '.runtimeconfig.json', '.deps.json') {
                [IO.File]::WriteAllText((Join-Path $output "$name$suffix"), 'synthetic runtime')
            }
        }
    }
    $stem = [IO.Path]::GetFileNameWithoutExtension($specification.executable)
    foreach ($shared in 'coreclr.dll','hostfxr.dll','hostpolicy.dll','ETL-SQL.Engine.dll',"$stem.dll","$stem.deps.json","$stem.runtimeconfig.json") {
        [IO.File]::WriteAllText((Join-Path $output $shared), 'synthetic runtime')
    }
    $null = [IO.Directory]::CreateDirectory((Join-Path $output 'wwwroot'))
    [IO.File]::WriteAllText((Join-Path $output 'wwwroot/app.js'), 'synthetic public asset')
    [IO.File]::WriteAllText((Join-Path $output '.public-license'), 'synthetic public attribution')
}
function node {
    if ([IO.Path]::GetFileName($args[0]) -eq 'windows-payload.mjs') { & $global:SharedWindowsFixtureNodeExecutable @args; return }
    if ($args[0] -like '*collect-windows-payload.mjs') {
        if ($global:SharedWindowsFixtureFailSelection) { $global:LASTEXITCODE = 17; return }
        $null = [IO.Directory]::CreateDirectory($args[3])
        $copy = Join-Path $args[3] 'bundle'
        Copy-Item -LiteralPath $global:SharedWindowsFixturePayload -Destination $copy -Recurse
        @{ sourceSha = 'a' * 40; version = '0.22.0'; manifestSha256 = $global:SharedWindowsFixtureHash;
           publishReadyToRun = $global:SharedWindowsFixtureExpectedReadyToRun -ceq 'true';
           artifactId = 123; executionAttempt = 1; payloadDirectory = $copy } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $args[3] 'selection.json')
        $global:LASTEXITCODE = 0
        return
    }
    if ($args[0] -like '*generate-sbom.js') {
        $output = $args[[Array]::IndexOf($args, '--output-dir') + 1]
        [IO.File]::WriteAllText((Join-Path $output 'sbom.json'), '{"metadata":{"component":{"version":"0.22.0"}}}')
    } elseif ($args[0] -like '*build-offline-reference.mjs') {
        [IO.File]::WriteAllText($args[2], "# ETL-SQL v$($args[1]) Quick Reference")
    } elseif ($args[0] -notlike '*sync-assets.js') { throw 'Unexpected Node fixture call.' }
    $global:LASTEXITCODE = 0
}
function Get-Command {
    param($Name, $ErrorAction)
    if ($Name -notin @('candle.exe', 'light.exe')) { throw 'Unexpected WiX resolution.' }
    return [pscustomobject]@{ Source = (Join-Path $fixture "tools/$Name") }
}
function Invoke-FakeWix {
    param($Tool)
    $global:SharedWindowsFixtureWixCalls.Add(@{ tool = $Tool; arguments = @($args) })
    if ($Tool -eq 'heat' -and $args -contains 'SharedRuntime') {
        $global:SharedWindowsFixtureStage = Split-Path -Parent $args[1]
        foreach ($stem in 'ETL-SQL-TUI', 'ETL-SQL-Editor') {
            if (!(Test-Path -LiteralPath (Join-Path $args[1] "$stem.dll"))) { throw "Missing CLI dependency $stem" }
            foreach ($suffix in '.runtimeconfig.json', '.deps.json') {
                if (Test-Path -LiteralPath (Join-Path $args[1] "$stem$suffix")) { throw "Unused launcher file $stem$suffix" }
            }
        }
        if ($global:SharedWindowsFixtureFailHeat) { throw 'Injected runtime harvest failure' }
        Set-Content -LiteralPath 'runtime.wxs' -Value '<Wix><File Id="filSqlite" Source="$(var.RuntimeSource)\e_sqlite3.dll" /></Wix>'
    }
    if ($Tool -eq 'light') {
        'warning LGHT1076 : ICE60: The file filSqlite should have a language specified in the Language column.'
        'warning LGHT1076 : ICE60: The file filOther should have a language specified in the Language column.'
        'warning LGHT1076 : ICE30: The file filSqlite has another problem.'
    }
    if ($Tool -eq 'light') { [IO.File]::WriteAllText((Join-Path $fixture 'src/ETL-SQL.Installer/ETL-SQL-v0.22.0.msi'), 'synthetic MSI') }
    $global:LASTEXITCODE = 0
}
try {
    . (Join-Path $repo 'scripts/ReleasePublish.Helpers.ps1')
    $null = [IO.Directory]::CreateDirectory($fixture)
    foreach ($relative in @('Publish-WindowsPayload.ps1', 'Build-WindowsNativePackages.ps1', 'windows-payload.mjs', 'ReleaseOutput.Helpers.ps1', 'ReleasePublish.Helpers.ps1', 'runtime-pack-policy.json', 'ReleaseEvidence.Helpers.ps1', 'DeploymentCertification.Contracts.ps1', 'DeploymentTestEvidence.Helpers.ps1', 'publish-release.ps1', 'lib/package-runtime-state.patterns', 'lib/node-toolchain.mjs')) {
        Write-Fixture "scripts/$relative" (Get-Content -LiteralPath (Join-Path $repo "scripts/$relative") -Raw)
    }
    Write-Fixture '.node-version' (Get-Content -LiteralPath (Join-Path $repo '.node-version') -Raw)
    # Only the three external WiX tools are simulated. The authored argument/validation flow runs.
    foreach ($helper in Get-ChildItem -LiteralPath (Join-Path $repo 'scripts') -Filter 'DeploymentCertification*.ps1') {
        Write-Fixture "scripts/$($helper.Name)" (Get-Content -LiteralPath $helper.FullName -Raw)
    }
    $msi = Get-Content -LiteralPath (Join-Path $repo 'scripts/build-msi.ps1') -Raw
    $msi = $msi.Replace('& $heat dir ', 'Invoke-FakeWix heat dir ').Replace('& $WixToolset.Candle ', 'Invoke-FakeWix candle ').Replace('& $WixToolset.Light ', 'Invoke-FakeWix light ')
    Write-Fixture 'scripts/build-msi.ps1' $msi
    Write-Fixture 'scripts/Test-InstallerSources.ps1' 'exit 0'
    Write-Fixture 'Directory.Build.props' '<Project><PropertyGroup><VersionPrefix>0.22.0</VersionPrefix></PropertyGroup></Project>'
    Write-Fixture 'src/appsettings.json' '{}'
    Write-Fixture 'src/ETL-SQL.Installer/Installer.wxs' '<Wix />'
    foreach ($file in @('CHANGELOG.md', 'LICENSE.md', 'NOTICE.md', 'THIRD-PARTY-NOTICES.md')) { Write-Fixture $file 'synthetic public document' }
    $samples = '00_QuickStart/sample_Hello.etlsql', '01_Basics/Variables_and_State.etlsql', '04_Orchestration/Data_Lineage.etlsql',
        '07_Real_World/realworld_01_dw_load.etlsql', '07_Real_World/realworld_02_secure_sftp_alert.etlsql',
        '07_Real_World/realworld_04_incremental_merge.etlsql', '07_Real_World/realworld_09_directory_watcher.etlsql',
        '03_SQL_Engines/Docker_Orchestration.etlsql', '01_Basics/Function_Library.etlsql', '03_SQL_Engines/ANSI_SQL_Extensions.etlsql',
        '02_Data_Movement/Avro_Read_Write.etlsql', '02_Data_Movement/Parquet_Read_Write.etlsql',
        '08_Reporting/sales_report.rptsql', '08_Reporting/slicer_test.rptsql', '99_Experimental/verify_env.etlsql'
    foreach ($sample in $samples) { Write-Fixture "samples/$sample" 'synthetic packaging bytes' }
    Write-Fixture 'scripts/publish-vsix.ps1' @'
param($Platform, $BinSourceDir, $OutputDir, [switch]$SharedRuntime)
if (-not $SharedRuntime -or $BinSourceDir) { throw 'Release VSIX must build its shared tools from source.' }
$null = [IO.Directory]::CreateDirectory($OutputDir)
$output = Join-Path $OutputDir 'etl-sql-vscode-0.22.0-win32-x64-shared.vsix'
[IO.File]::WriteAllText($output, 'shared')
$global:LASTEXITCODE = 0
return $output
'@
    $env:ETL_SQL_VERSION = '0.22.0'
    $payload = Join-Path $fixture 'artifacts/payload/bundle'
    & (Join-Path $fixture 'scripts/Publish-WindowsPayload.ps1') -OutputDirectory $payload
    if ($LASTEXITCODE -ne 0 -or $global:SharedWindowsFixturePublishes -ne 8) { throw 'Shared producer did not publish exactly eight hosts.' }
    $hash = (Get-FileHash -LiteralPath (Join-Path $payload 'windows-payload.json')).Hash.ToLowerInvariant()
    foreach ($project in 'ETL-SQL.Portal', 'ETL-SQL.ReportPlayer') {
        if ([IO.File]::ReadAllText((Join-Path $payload "bin/$project.web.config")) -cne $project) { throw 'Host configuration changed.' }
    }
    if (Test-Path -LiteralPath (Join-Path $payload 'bin/web.config')) { throw 'A host owns the shared IIS configuration.' }
    $original = (Get-FileHash -LiteralPath (Join-Path $payload 'bin/ETL-SQL.exe')).Hash
    $linkOutput = & (Join-Path $fixture 'scripts/build-msi.ps1') -WindowsPayloadDirectory $payload -WindowsPayloadHash $hash
    if (($linkOutput -match 'ICE60: The file filSqlite') -or !($linkOutput -match 'ICE60: The file filOther') -or
        !($linkOutput -match 'ICE30: The file filSqlite')) { throw 'Unexpected WiX diagnostic filtering.' }
    if ($LASTEXITCODE -ne 0 -or $global:SharedWindowsFixturePublishes -ne 8 -or $global:SharedWindowsFixtureWixCalls.Count -ne 4) { throw 'MSI packaging republished or skipped WiX.' }
    if (Test-Path -LiteralPath $global:SharedWindowsFixtureStage) { throw 'Successful MSI build retained staging.' }
    $candle = $global:SharedWindowsFixtureWixCalls | Where-Object tool -eq 'candle'
    if ($candle.arguments -notcontains "-dPublishDir=$(Join-Path $payload 'bin')") { throw 'WiX did not consume the shared payload.' }
    & (Join-Path $fixture 'scripts/publish-release.ps1') -Platforms win-x64 -WindowsPayloadDirectory $payload -WindowsPayloadHash $hash
    if ($LASTEXITCODE -ne 0 -or $global:SharedWindowsFixturePublishes -ne 8) { throw 'Native packaging republished the Windows payload.' }
    $asset = Join-Path $fixture 'release/etl-sql-vscode-0.22.0-win32-x64.vsix'
    if ([IO.File]::ReadAllText($asset) -cne 'shared') { throw 'Shared VSIX was not promoted under the release asset name.' }
    $archive = Join-Path $fixture 'release/ETL-SQL-v0.22.0-win-x64.zip'
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $entry = $zip.GetEntry('bin/ETL-SQL.exe')
        $stream = $entry.Open()
        try { $archiveHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) } finally { $stream.Dispose() }
        if ($archiveHash -cne $original -or $null -eq $zip.GetEntry('bin/.public-license')) { throw 'ZIP did not preserve payload bytes/attribution.' }
        if ($null -eq $zip.GetEntry('docs/QUICK-REFERENCE.md')) { throw 'ZIP has no offline quick reference.' }
    } finally { $zip.Dispose() }
    $acceptedHash = (Get-FileHash -LiteralPath $archive).Hash
    # Keep the standalone build separate from the eight original shared publishes.
    Add-Content -LiteralPath (Join-Path $fixture 'scripts/ReleasePublish.Helpers.ps1') -Value @'

function Publish-StandaloneCli {
    param($RepoRoot, $RuntimeIdentifier, $Version, $ReleaseRoot, $ReadyToRun)
    if ($RuntimeIdentifier -cne 'win-x64' -or $Version -cne '0.22.0' -or !$ReadyToRun) { throw 'Wrong standalone build inputs.' }
    [IO.File]::WriteAllText((Join-Path $ReleaseRoot "ETL-SQL-CLI-v$Version-$RuntimeIdentifier.zip"), 'standalone fixture')
}
'@
    Write-Fixture 'scripts/Invoke-CertificationProcess.ps1' @'
param($ScriptPath, [string[]]$ScriptArguments, $EvidenceDirectory, $TimeoutSeconds)
if ($TimeoutSeconds -ne 1800) { throw 'Unexpected packaging budget.' }
if ($ScriptArguments.Count -ne 7 -or $ScriptArguments[0] -cne '-Platforms' -or
    $ScriptArguments[2] -cne '-IncludeStandaloneCli' -or $ScriptArguments[3] -cne '-WindowsPayloadDirectory' -or $ScriptArguments[5] -cne '-WindowsPayloadHash') { throw 'Unexpected consumer arguments.' }
& $ScriptPath -IncludeStandaloneCli -Platforms $ScriptArguments[1] -WindowsPayloadDirectory $ScriptArguments[4] -WindowsPayloadHash $ScriptArguments[6]
'@
    Write-Fixture 'artifacts/native-packages/win-x64/certification.json' '{"schemaVersion":1,"status":"Incomplete"}'
    $global:SharedWindowsFixturePayload = $payload
    $global:SharedWindowsFixtureHash = $hash
    $global:SharedWindowsFixtureFailSelection = $false
    $env:CANDIDATE_SHA = 'a' * 40
    & (Join-Path $fixture 'scripts/Build-WindowsNativePackages.ps1')
    $cliName = 'ETL-SQL-CLI-v0.22.0-win-x64.zip'
    $cliDigest = (Get-FileHash -LiteralPath (Join-Path $fixture "release/$cliName")).Hash
    if ((Get-Content (Join-Path $fixture 'release/sha256sums.txt')) -notcontains "$cliDigest  $cliName") { throw 'Standalone CLI checksum missing.' }
    $summary = Get-Content (Join-Path $fixture 'artifacts/native-packages/win-x64/certification.json') -Raw | ConvertFrom-Json
    if ($summary.windowsPayload.manifestSha256 -cne $hash -or $summary.windowsPayload.artifactId -ne 123 -or
        $summary.windowsPayload.PSObject.Properties.Name -contains 'payloadDirectory' -or $global:SharedWindowsFixturePublishes -ne 8) { throw 'Windows consumer lost original payload identity or republished.' }
    if (@(Get-ChildItem (Join-Path $fixture 'artifacts/windows-payload-consumers') -Force).Count) { throw 'Private payload download was not cleaned.' }
    $acceptedHash = (Get-FileHash -LiteralPath $archive).Hash
    $global:SharedWindowsFixtureFailSelection = $true
    $rejected = $false
    try { & (Join-Path $fixture 'scripts/Build-WindowsNativePackages.ps1') } catch { $rejected = $true }
    if (-not $rejected -or $global:SharedWindowsFixturePublishes -ne 8 -or (Get-FileHash -LiteralPath $archive).Hash -cne $acceptedHash) { throw 'Missing producer caused fallback publishing or changed accepted output.' }
    [IO.File]::WriteAllText((Join-Path $payload 'bin/ETL-SQL.exe'), 'mutated')
    $rejected = $false
    try { & (Join-Path $fixture 'scripts/publish-release.ps1') -Platforms win-x64 -WindowsPayloadDirectory $payload -WindowsPayloadHash $hash } catch { $rejected = $true }
    if (-not $rejected -or (Get-FileHash -LiteralPath $archive).Hash -cne $acceptedHash -or $global:SharedWindowsFixturePublishes -ne 8) { throw 'Changed payload rebuilt or replaced accepted output.' }
    $rejected = $false
    try { & (Join-Path $fixture 'scripts/build-msi.ps1') -WindowsPayloadDirectory $payload -WindowsPayloadHash $hash } catch { $rejected = $true }
    if (-not $rejected -or $global:SharedWindowsFixtureWixCalls.Count -ne 4 -or $global:SharedWindowsFixturePublishes -ne 8) { throw 'MSI accepted a changed payload.' }
    if ($global:SharedWindowsFixtureRestores -ne 8) { throw 'A verified payload consumer restored dependencies again.' }
    foreach ($event in @('workflow_dispatch', 'push', 'schedule')) {
        $env:GITHUB_EVENT_NAME = $event
        if ((Get-ReleasePublishReadyToRun) -ne $true) { throw 'Full release publishing lost ReadyToRun.' }
    }
    $env:GITHUB_EVENT_NAME = 'pull_request'
    if ((Get-ReleasePublishReadyToRun) -ne $false) { throw 'Hosted PR publishing did not select the faster profile.' }
    $env:GITHUB_ACTIONS = 'false'
    if ((Get-ReleasePublishReadyToRun) -ne $true) { throw 'Local publication must keep release optimization.' }
    $env:GITHUB_ACTIONS = 'true'
    $global:SharedWindowsFixturePublishes = 0; $global:SharedWindowsFixtureRestores = 0
    $global:SharedWindowsFixtureExpectedReadyToRun = 'false'
    $prPayload = Join-Path $fixture 'artifacts/pr-payload/bundle'
    & (Join-Path $fixture 'scripts/Publish-WindowsPayload.ps1') -OutputDirectory $prPayload
    if ($global:SharedWindowsFixturePublishes -ne 8 -or $global:SharedWindowsFixtureRestores -ne 8) { throw 'PR profile skipped a host.' }
    $prManifest = Get-Content (Join-Path $prPayload 'windows-payload.json') -Raw | ConvertFrom-Json
    if ($prManifest.options.readyToRun -ne $false) { throw 'PR payload did not bind its optimization profile.' }
    $prHash = (Get-FileHash (Join-Path $prPayload 'windows-payload.json')).Hash.ToLowerInvariant()
    $env:GITHUB_EVENT_NAME = 'workflow_dispatch'
    $rejected = $false
    try { & (Join-Path $fixture 'scripts/build-msi.ps1') -WindowsPayloadDirectory $prPayload -WindowsPayloadHash $prHash } catch { $rejected = $true }
    if (-not $rejected -or $global:SharedWindowsFixtureWixCalls.Count -ne 4) { throw 'Release MSI packaging accepted unoptimized PR inputs.' }
    $global:SharedWindowsFixtureExpectedReadyToRun = 'true'
    foreach ($failedRestore in @(1, 8)) {
        $global:SharedWindowsFixturePublishes = 0; $global:SharedWindowsFixtureRestores = 0
        $global:SharedWindowsFixtureFailRestore = $failedRestore
        $rejected = $false
        $restoreFailurePayload = Join-Path $fixture "artifacts/restore-failed-$failedRestore/bundle"
        try { & (Join-Path $fixture 'scripts/Publish-WindowsPayload.ps1') -OutputDirectory $restoreFailurePayload } catch { $rejected = $_.Exception.Message -like '*Publish input restore failed*' }
        if (-not $rejected -or $global:SharedWindowsFixturePublishes -ne 0 -or $global:SharedWindowsFixtureRestores -ne $failedRestore -or (Test-Path -LiteralPath $restoreFailurePayload)) { throw 'Restore failure started publishing or created accepted input.' }
    }
    $global:SharedWindowsFixtureRestores = 0; $global:SharedWindowsFixtureFailRestore = 0
    $global:SharedWindowsFixturePublishes = 0; $global:SharedWindowsFixtureVulnerablePack = 8
    $rejected = $false
    $vulnerablePayload = Join-Path $fixture 'artifacts/vulnerable-runtime/bundle'
    try { & (Join-Path $fixture 'scripts/Publish-WindowsPayload.ps1') -OutputDirectory $vulnerablePayload } catch { $rejected = $_.Exception.Message -like '*Runtime pack check failed*Microsoft.NETCore.App.Runtime.win-x64 10.0.15 is below the patched minimum 10.0.16*' }
    if (-not $rejected -or $global:SharedWindowsFixturePublishes -ne 0 -or $global:SharedWindowsFixtureRestores -ne 8 -or (Test-Path -LiteralPath $vulnerablePayload)) { throw 'A vulnerable runtime pack started publishing or created accepted input.' }
    $global:SharedWindowsFixtureRestores = 0; $global:SharedWindowsFixtureVulnerablePack = 0
    $global:SharedWindowsFixturePublishes = 0; $global:SharedWindowsFixtureFailPublish = 3
    $rejected = $false
    $failedPayload = Join-Path $fixture 'artifacts/failed/bundle'
    try { & (Join-Path $fixture 'scripts/Publish-WindowsPayload.ps1') -OutputDirectory $failedPayload } catch { $rejected = $true }
    if (-not $rejected -or (Test-Path -LiteralPath (Join-Path $failedPayload 'windows-payload.json'))) { throw 'Failed producer created accepted input.' }
    $global:SharedWindowsFixtureFailHeat = $true
    $global:SharedWindowsFixtureStage = $null
    $global:SharedWindowsFixturePublishes = 0
    $global:SharedWindowsFixtureRestores = 0
    $global:SharedWindowsFixtureFailPublish = 0
    $global:SharedWindowsFixtureExpectedReadyToRun = 'true'
    $env:GITHUB_ACTIONS = 'false'
    $rejected = $false
    try { & (Join-Path $fixture 'scripts/build-msi.ps1') } catch {
        if ($_.Exception.Message -ne 'Injected runtime harvest failure') { throw }
        $rejected = $true
    }
    if (!$rejected -or !$global:SharedWindowsFixtureStage -or (Test-Path -LiteralPath $global:SharedWindowsFixtureStage)) {
        throw 'Failed standalone build retained staging.'
    }
    Write-Host 'Public Windows packaging: eight publishes feed MSI and ZIP unchanged; consumers never republish, reject changed input and preserve accepted output.'
} finally {
    $env:ETL_SQL_VERSION = $priorVersion
    $env:CANDIDATE_SHA = $priorCandidate
    $env:GITHUB_OUTPUT = $priorOutput
    $env:GITHUB_ACTIONS = $priorActions
    $env:GITHUB_EVENT_NAME = $priorEvent
    $resolved = [IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -cne $tempRoot.TrimEnd('\', '/') -or [IO.Path]::GetFileName($resolved) -cnotmatch '^windows-payload-public-[a-f0-9]{32}$') { throw 'Unsafe fixture cleanup.' }
    if (Test-Path -LiteralPath $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
}
