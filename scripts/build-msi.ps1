# ETL-SQL Windows Installer Build Script
# Requires WiX Toolset v3.x installed and in PATH or under Program Files.
[CmdletBinding()]
param([string]$WindowsPayloadDirectory, [string]$WindowsPayloadHash)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($WindowsPayloadDirectory) -ne [string]::IsNullOrWhiteSpace($WindowsPayloadHash)) {
    throw 'Windows payload directory and manifest hash must be supplied together.'
}
& (Join-Path $PSScriptRoot 'Test-InstallerSources.ps1')
if ($LASTEXITCODE -ne 0) { throw 'Installer source validation failed.' }
& node (Join-Path $PSScriptRoot 'sync-assets.js')
if ($LASTEXITCODE -ne 0) { throw 'Browser asset preparation failed. Run npm ci --prefix scripts/typecheck first.' }
$Version = if ($env:ETL_SQL_VERSION) { $env:ETL_SQL_VERSION } else { "0.24.0" }
$InstallerDir = Join-Path $PSScriptRoot "..\src\ETL-SQL.Installer"
$PayloadSourceSha = $null
if ($WindowsPayloadDirectory) {
    $repo = Split-Path $PSScriptRoot -Parent
    $PayloadSourceSha = (& git -C $repo rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve MSI payload source.' }
    $dirty = @(& git -C $repo status --porcelain)
    if ($LASTEXITCODE -ne 0 -or $dirty.Count) { throw 'Shared MSI packaging requires clean source.' }
    & node (Join-Path $PSScriptRoot 'windows-payload.mjs') verify $WindowsPayloadDirectory $PayloadSourceSha $Version $WindowsPayloadHash
    if ($LASTEXITCODE -ne 0) { throw 'MSI Windows payload verification failed.' }
    $BuildDir = Join-Path ([IO.Path]::GetFullPath($WindowsPayloadDirectory)) 'bin'
}

function Get-WixProductVersion {
    param([Parameter(Mandatory = $true)][string]$InputVersion)

    if ($InputVersion -notmatch '^(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?') {
        throw "ETL_SQL_VERSION '$InputVersion' must start with a semantic version like 1.2.3 or 1.2.3.4."
    }

    $major = [int]$Matches[1]
    $minor = [int]$Matches[2]
    $build = [int]$Matches[3]
    $revision = if ($Matches[4]) { [int]$Matches[4] } else { 0 }

    foreach ($part in @($major, $minor, $build, $revision)) {
        if ($part -lt 0 -or $part -gt 65535) {
            throw "WiX product version part '$part' is outside the supported 0-65535 range."
        }
    }

    return "$major.$minor.$build.$revision"
}

function Assert-InstallerInputFiles {
    param([Parameter(Mandatory = $true)][string]$InputDir)

    $required = @(
        "ETL-SQL.exe",
        "ETL-SQL-LSP.exe",
        "ETL-SQL-Report.exe",
        "ETL-SQL-Player.exe",
        "ETL-SQL-Service.exe",
        "ETL-SQL-Portal.exe"
    )

    $missing = @()
    foreach ($file in $required) {
        $path = Join-Path $InputDir $file
        if (-not (Test-Path -LiteralPath $path)) {
            $missing += $file
        }
    }

    if ($missing.Count -gt 0) {
        throw "MSI input folder '$InputDir' is missing required files: $($missing -join ', ')"
    }
}

function Resolve-WixToolset {
    $candle = Get-Command candle.exe -ErrorAction SilentlyContinue
    $light = Get-Command light.exe -ErrorAction SilentlyContinue

    if (-not ($candle -and $light)) {
        $programRoots = @(
            ${env:ProgramFiles(x86)},
            $env:ProgramFiles
        ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }

        $wixBin = $programRoots |
            ForEach-Object { Get-ChildItem -LiteralPath $_ -Directory -Filter 'WiX Toolset v3*' -ErrorAction SilentlyContinue } |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName 'bin' } |
            Where-Object {
                (Test-Path -LiteralPath (Join-Path $_ 'candle.exe')) -and
                (Test-Path -LiteralPath (Join-Path $_ 'light.exe'))
            } |
            Select-Object -First 1

        if ($wixBin) {
            $env:PATH = "$wixBin;$env:PATH"
            $candle = Get-Command candle.exe -ErrorAction SilentlyContinue
            $light = Get-Command light.exe -ErrorAction SilentlyContinue
        }
    }

    if (-not ($candle -and $light)) {
        Write-Host "[ERROR] WiX Toolset v3.x (candle.exe/light.exe) was not found." -ForegroundColor Red
        Write-Host "  Install WiX 3.x and re-run, or add this CI step before build-msi.ps1:" -ForegroundColor Gray
        Write-Host "  choco install wixtoolset -y --no-progress --skip-if-installed" -ForegroundColor Gray
        return $null
    }

    return [pscustomobject]@{
        Candle = $candle.Source
        Light = $light.Source
    }
}

Write-Host "--- ETL-SQL MSI Build Process (v$Version) ---" -ForegroundColor Cyan

$WixToolset = Resolve-WixToolset
if (-not $WixToolset) {
    exit 1
}

# Only temporary build inputs belong to this invocation. Never clean the caller's verified payload.
$scratch = [IO.Directory]::CreateTempSubdirectory('etl-sql-msi-').FullName
try {
    # 1. Publish all components
    Write-Host "Preparing installer inputs..." -ForegroundColor Gray
    $Projects = @(
        "..\src\ETL-SQL.App\ETL-SQL.App.csproj",
        "..\src\ETL-SQL.LanguageServer\ETL-SQL.LanguageServer.csproj",
        "..\src\ETL-SQL.ReportBuilder.CLI\ETL-SQL.ReportBuilder.CLI.csproj",
        "..\src\ETL-SQL.ReportPlayer\ETL-SQL.ReportPlayer.csproj",
        "..\src\ETL-SQL.Orchestrator.Service\ETL-SQL.Orchestrator.Service.csproj",
        "..\src\ETL-SQL.Portal\ETL-SQL.Portal.csproj"
    )

    if (-not $WindowsPayloadDirectory) {
        # Self-contained hosts embed the runtime packs that restore selects. Restore every host through the
        # shared release helper first, which refuses vulnerable, missing or unrecognized runtime packs (#201),
        # then publish with --no-restore so exactly the verified packs are embedded.
        . (Join-Path $PSScriptRoot 'ReleasePublish.Helpers.ps1')
        $readyToRun = Get-ReleasePublishReadyToRun
        $BuildDir = Join-Path $scratch 'bin'
        Publish-ReleaseHosts -Projects @($Projects | ForEach-Object { Join-Path $PSScriptRoot $_ }) -RuntimeIdentifier win-x64 -ReadyToRun $readyToRun -BinFolder $BuildDir
    }

    # Ensure appsettings.json is copied to the build directory
    $appsettingsSrc = Join-Path $PSScriptRoot "..\src\appsettings.json"
    $appsettingsDest = Join-Path $BuildDir "appsettings.json"
    if (-not $WindowsPayloadDirectory -and (Test-Path $appsettingsSrc)) {
        Write-Host "Copying appsettings.json to $BuildDir" -ForegroundColor Gray
        Copy-Item $appsettingsSrc $appsettingsDest -Force
    }

    Assert-InstallerInputFiles -InputDir $BuildDir

    # 2. Compile WiX Manifest
    Write-Host "Compiling WiX manifest (using $($WixToolset.Candle))..." -ForegroundColor Gray
    Push-Location $InstallerDir
    try {
        $WixVersion = Get-WixProductVersion -InputVersion $Version
        Write-Host "  ProductVersion: $WixVersion" -ForegroundColor Gray

        # Harvest the portal's static web assets (wwwroot) into the PortalWwwroot component group.
        $heat = Join-Path (Split-Path -Parent $WixToolset.Candle) 'heat.exe'
        $wwwrootSource = Join-Path $BuildDir 'wwwroot'
        & $heat dir $wwwrootSource -cg PortalWwwroot -dr INSTALLFOLDER -ag -g1 -scom -sreg -sfrag -var var.WwwrootSource -out wwwroot.wxs
        if ($LASTEXITCODE -ne 0) {
            Write-Error "heat.exe failed (exit code $LASTEXITCODE)"
            exit $LASTEXITCODE
        }

        # Harvest binaries only. Configuration and web assets have separate ownership and upgrade rules.
        $runtime = Join-Path $scratch 'runtime'
        New-Item -ItemType Directory -Path $runtime -ErrorAction Stop | Out-Null
        foreach ($file in Get-ChildItem -LiteralPath $BuildDir -File -Recurse -Force) {
            $relative = [IO.Path]::GetRelativePath($BuildDir, $file.FullName)
            if ($relative -notmatch '^(?:[^\\/]+(?:\.dll|\.deps\.json|\.runtimeconfig\.json)|createdump\.exe|[\w-]+[\\/][^\\/]+\.resources\.dll)$') { continue }
            # The CLI loads both assemblies in-process. Only the absent apphosts need these JSON files.
            if ($relative -match '^ETL-SQL-(TUI|Editor)\.(deps|runtimeconfig)\.json$') { continue }
            $target = Join-Path $runtime $relative
            [IO.Directory]::CreateDirectory((Split-Path -Parent $target)) | Out-Null
            [IO.File]::Copy($file.FullName, $target)
        }
        foreach ($required in 'coreclr.dll','hostfxr.dll','ETL-SQL.dll','ETL-SQL.Engine.dll','ETL-SQL-TUI.dll','ETL-SQL-Editor.dll','ETL-SQL.deps.json','ETL-SQL.runtimeconfig.json') {
            if (!(Test-Path -LiteralPath (Join-Path $runtime $required) -PathType Leaf)) { throw "Missing MSI runtime file $required" }
        }
        & $heat dir $runtime -cg SharedRuntime -dr INSTALLFOLDER -srd -ag -g1 -scom -sreg -sfrag -var var.RuntimeSource -out runtime.wxs
        if ($LASTEXITCODE -ne 0) { throw 'WiX runtime harvest failed.' }
        & $WixToolset.Candle Installer.wxs wwwroot.wxs runtime.wxs "-dRuntimeSource=$runtime" "-dProductVersion=$WixVersion" "-dWwwrootSource=$wwwrootSource" "-dPublishDir=$BuildDir" -arch x64
        if ($LASTEXITCODE -ne 0) {
            Write-Error "candle.exe failed (exit code $LASTEXITCODE)"
            exit $LASTEXITCODE
        }

        # 3. Link MSI
        Write-Host "Linking MSI package..." -ForegroundColor Gray
        # The native SQLite binary has a version but no MSI language. Keep ICE60 active
        # for every other file and preserve the original diagnostic in verbose output.
        [xml]$harvest = Get-Content -LiteralPath 'runtime.wxs' -Raw
        $sqlite = $harvest.SelectSingleNode('//*[local-name()="File" and @Source="$(var.RuntimeSource)\e_sqlite3.dll"]')
        & $WixToolset.Light Installer.wixobj wwwroot.wixobj runtime.wixobj -o "ETL-SQL-v$Version.msi" -ext WixUIExtension |
            ForEach-Object {
                if ($sqlite -and $_ -cmatch 'warning LGHT1076 : ICE60: The file (\w+) .*Language column\.$' -and $Matches[1] -ceq $sqlite.Id) {
                    Write-Verbose $_
                } else {
                    $_
                }
            }
        if ($LASTEXITCODE -ne 0) {
            Write-Error "light.exe failed (exit code $LASTEXITCODE)"
            exit $LASTEXITCODE
        }

    } finally {
        Pop-Location
    }
} finally {
    if ([IO.Path]::GetDirectoryName($scratch) -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) -or
        [IO.Path]::GetFileName($scratch) -notlike 'etl-sql-msi-*') { throw 'Invalid MSI scratch directory.' }
    Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction Stop
}

if ($WindowsPayloadDirectory) {
    & node (Join-Path $PSScriptRoot 'windows-payload.mjs') verify $WindowsPayloadDirectory $PayloadSourceSha $Version $WindowsPayloadHash
    if ($LASTEXITCODE -ne 0) { throw 'MSI payload changed during packaging.' }
    $after = (& git -C $repo rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $after -cne $PayloadSourceSha) { throw 'MSI source changed during packaging.' }
    $dirty = @(& git -C $repo status --porcelain)
    if ($LASTEXITCODE -ne 0 -or $dirty.Count) { throw 'MSI source changed during packaging.' }
}
Write-Host "[SUCCESS] Installer created: ETL-SQL-v$Version.msi" -ForegroundColor Green
Write-Host "`nBuild process complete." -ForegroundColor Cyan
exit 0
