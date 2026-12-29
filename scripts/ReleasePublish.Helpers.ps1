# Resolve each host's publish dependencies before compiling any host for this RID.
function Get-ReleasePublishReadyToRun {
    return -not ($env:GITHUB_ACTIONS -ceq 'true' -and $env:GITHUB_EVENT_NAME -ceq 'pull_request')
}

# Self-contained hosts embed the shared-framework runtime packs that restore selects, and
# `dotnet publish --no-restore` uses exactly those. Lowest accepted patch per runtime line:
# 10.0.16 fixes GHSA-47j5-f64q-w7xc (ASP.NET Core runtime packs) and GHSA-jhxf-6qff-p2jg
# (.NET runtime packs). A line missing from this table is refused, so a new framework
# line needs a deliberate entry here.
function Assert-ReleaseRuntimePacks {
    param(
        [Parameter(Mandatory)] [string]$Project,
        [Parameter(Mandatory)] [string]$RuntimeIdentifier,
        # --artifacts-path given to the restore, when the restore used one.
        [string]$ArtifactsPath
    )
    $name = [IO.Path]::GetFileNameWithoutExtension($Project)
    $context = "Runtime pack check failed for $name ($RuntimeIdentifier)"
    # ConvertFrom-Json -AsHashtable needs PowerShell 7. Refuse with a clear message rather than a parameter error.
    if ($PSVersionTable.PSVersion.Major -lt 7) { throw "${context}: PowerShell 7 or later is required to read restore assets." }
    # The policy is shared with scripts/runtime-pack-gate.mjs (the Node publishing routes); see runtime-pack-policy.json.
    try {
        $policy = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'runtime-pack-policy.json') -Raw | ConvertFrom-Json -AsHashtable
        if ($policy -isnot [System.Collections.IDictionary] -or $policy['schemaVersion'] -ne 1) { throw 'unsupported schema' }
        $minimums = @{}
        foreach ($line in $policy['minimums'].Keys) {
            if ($line -notmatch '^\d+\.\d+$' -or [string]$policy['minimums'][$line] -notmatch '^\d+\.\d+\.\d+$') { throw "invalid minimum $line" }
            $minimums[$line] = [version][string]$policy['minimums'][$line]
        }
        if ($minimums.Count -eq 0) { throw 'minimums is empty' }
        foreach ($key in 'packNamePattern', 'exactVersionPattern') { if ($policy[$key] -isnot [string] -or -not $policy[$key]) { throw "$key is missing" } }
        foreach ($key in 'alwaysRequired', 'requiredWhenReferenced') { if ($policy[$key] -isnot [array] -or @($policy[$key] | Where-Object { $_ -isnot [string] -or -not $_ }).Count) { throw "$key is invalid" } }
        if ($policy['alwaysRequired'].Count -eq 0) { throw 'alwaysRequired is empty' }
    } catch {
        throw "${context}: runtime pack policy could not be read ($($_.Exception.Message))."
    }
    $assetsPath = if ($ArtifactsPath) { Join-Path $ArtifactsPath "obj/$name/project.assets.json" } else { Join-Path (Split-Path -Parent $Project) 'obj/project.assets.json' }
    if (-not (Test-Path -LiteralPath $assetsPath -PathType Leaf)) { throw "${context}: restore wrote no project.assets.json." }
    $resolved = [Collections.Generic.List[string]]::new()
    try {
        $text = Get-Content -LiteralPath $assetsPath -Raw
        if ([string]::IsNullOrWhiteSpace($text)) { throw 'the file is empty' }
        $assets = $text | ConvertFrom-Json -AsHashtable
        if ($assets -isnot [System.Collections.IDictionary]) { throw 'the file is not a JSON object' }
        $frameworks = if ($assets['project'] -is [System.Collections.IDictionary]) { $assets['project']['frameworks'] } else { $null }
        if ($frameworks -isnot [System.Collections.IDictionary] -or $frameworks.Count -eq 0) { throw "${context}: restore recorded no target framework." }
        foreach ($framework in $frameworks.Keys) {
            $entry = $frameworks[$framework]
            if ($entry -isnot [System.Collections.IDictionary]) { throw "framework '$framework' is not an object" }
            $references = $entry['frameworkReferences']
            if ($null -ne $references -and $references -isnot [System.Collections.IDictionary]) { throw "frameworkReferences of '$framework' is not an object" }
            $downloads = $entry['downloadDependencies']
            if ($null -ne $downloads -and $downloads -isnot [array]) { throw "downloadDependencies of '$framework' is not an array" }
            $packs = @()
            if ($null -ne $downloads) {
                foreach ($candidate in $downloads) {
                    if ($candidate -isnot [System.Collections.IDictionary]) { throw "downloadDependencies of '$framework' has an entry that is not an object" }
                    if ([string]$candidate['name'] -match $policy['packNamePattern']) { $packs += , $candidate }
                }
            }
            $referenced = if ($null -ne $references) { @($references.Keys) } else { @() }
            $required = @($policy['alwaysRequired']) + @($policy['requiredWhenReferenced'] | Where-Object { $_ -in $referenced })
            foreach ($sharedFramework in $required) {
                if (-not ($packs | Where-Object { $_['name'] -ieq "$sharedFramework.Runtime.$RuntimeIdentifier" })) {
                    throw "${context}: $framework restored no $sharedFramework.Runtime.$RuntimeIdentifier pack."
                }
            }
            foreach ($pack in $packs) {
                if ([string]$pack['version'] -notmatch $policy['exactVersionPattern'] -or "$($Matches[1]).$($Matches[2]).$($Matches[3])" -ne $Matches[4]) {
                    throw "${context}: $($pack['name']) has no exact released version ($($pack['version']))."
                }
                $version = [version]$Matches[4]
                $minimum = $minimums["$($version.Major).$($version.Minor)"]
                if (-not $minimum) { throw "${context}: no patched minimum is recorded for runtime line $($version.Major).$($version.Minor) ($($pack['name']) $version)." }
                if ($version -lt $minimum) { throw "${context}: $($pack['name']) $version is below the patched minimum $minimum." }
                $resolved.Add("$($pack['name']) $version")
            }
        }
    } catch {
        # Any unreadable or unexpected restore record fails closed under the same context prefix.
        if ($_.Exception.Message.StartsWith($context)) { throw }
        throw "${context}: restore assets could not be evaluated ($($_.Exception.Message))."
    }
    Write-Host "Runtime packs for $name ($RuntimeIdentifier): $($resolved -join ', ')"
}
function Restore-ReleasePublishInputs {
    param(
        [Parameter(Mandatory)] [string[]]$Projects,
        [Parameter(Mandatory)] [ValidateSet('win-x64', 'linux-x64', 'osx-x64', 'osx-arm64')] [string]$RuntimeIdentifier,
        [bool]$ReadyToRun = $true,
        [switch]$SharedRuntime
    )
    $readyToRunProperty = $ReadyToRun.ToString().ToLowerInvariant()
    # The tenant validator is still a standalone executable.
    $layout = if ($SharedRuntime) {
        @('-p:SharedVsix=true', '-p:PublishSingleFile=false', '-p:IncludeNativeLibrariesForSelfExtract=false')
    } else {
        @('-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
    }
    foreach ($project in $Projects) {
        $name = [IO.Path]::GetFileNameWithoutExtension($project)
        Write-Host "Restoring publish inputs for $name ($RuntimeIdentifier)..."
        & dotnet restore $project -r $RuntimeIdentifier -p:Configuration=Release -p:SelfContained=true `
            @layout "-p:PublishReadyToRun=$readyToRunProperty" --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Publish input restore failed for $name ($RuntimeIdentifier), exit $LASTEXITCODE. No host publishing started for this platform." }
        Assert-ReleaseRuntimePacks -Project $project -RuntimeIdentifier $RuntimeIdentifier
    }
}

# Publish hosts separately. Publishing over an earlier host can silently replace its dependencies.
function Publish-ReleaseHosts {
    param(
        [Parameter(Mandatory)] [string[]]$Projects,
        [Parameter(Mandatory)] [string]$RuntimeIdentifier,
        [Parameter(Mandatory)] [string]$BinFolder,
        [bool]$ReadyToRun = $true
    )
    Restore-ReleasePublishInputs -SharedRuntime -Projects $Projects -RuntimeIdentifier $RuntimeIdentifier -ReadyToRun $ReadyToRun
    $optimization = $ReadyToRun.ToString().ToLowerInvariant()
    $bin = [IO.Path]::GetFullPath($BinFolder)
    [IO.Directory]::CreateDirectory($bin) | Out-Null
    if ([IO.Directory]::GetFileSystemEntries($bin).Length) { throw 'Shared publish requires an empty bin directory.' }
    $seen = @{}
    foreach ($project in $Projects) {
        $name = [IO.Path]::GetFileNameWithoutExtension($project)
        Write-Host "Publishing $name for $RuntimeIdentifier..."
        $stage = Join-Path (Split-Path -Parent $bin) ("host-" + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $stage -ErrorAction Stop | Out-Null
        try {
            & dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true `
                -p:SharedVsix=true -p:PublishSingleFile=false "-p:PublishReadyToRun=$optimization" -p:IncludeNativeLibrariesForSelfExtract=false `
                -o $stage --no-restore --nologo | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $name on $RuntimeIdentifier, exit $LASTEXITCODE." }
            Merge-ReleaseHost -Stage $stage -Bin $bin -Seen $seen -ProjectName $name
        } finally {
            if ((Split-Path -Parent $stage) -eq (Split-Path -Parent $bin) -and (Split-Path -Leaf $stage) -match '^host-[0-9a-f]{32}$') {
                Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction Stop
            }
        }
    }
}

function Merge-ReleaseHost {
    param([string]$Stage, [string]$Bin, [hashtable]$Seen, [string]$ProjectName)
    foreach ($entry in Get-ChildItem -LiteralPath $Stage -Recurse -Force -ErrorAction Stop) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Links are not valid publish inputs.' }
        $relative = [IO.Path]::GetRelativePath($Stage, $entry.FullName)
        # Each Web SDK host emits a different IIS launcher. No host owns the shared folder.
        if ($relative -eq 'web.config') { $relative = "$ProjectName.web.config" }
        $destination = Join-Path $Bin $relative
        if ($Seen.ContainsKey($relative)) {
            if ($Seen[$relative] -cne $relative -or $entry.PSIsContainer -ne [IO.Directory]::Exists($destination)) {
                throw "Shared publish path conflict: $relative"
            }
            if (!$entry.PSIsContainer -and ($entry.Length -ne ([IO.FileInfo]$destination).Length -or
                (Get-FileHash -LiteralPath $entry.FullName -ErrorAction Stop).Hash -cne (Get-FileHash -LiteralPath $destination -ErrorAction Stop).Hash)) {
                throw "Shared publish content conflict: $relative"
            }
            continue
        }
        $Seen[$relative] = $relative
        if ($entry.PSIsContainer) {
            [IO.Directory]::CreateDirectory($destination) | Out-Null
        } else {
            [IO.File]::Copy($entry.FullName, $destination, $false)
        }
    }
}

# A separate, self-contained CLI for deployments that copy only the executable.
function Publish-StandaloneCli {
    param(
        [Parameter(Mandatory)][string]$RepoRoot,
        [Parameter(Mandatory)][string]$RuntimeIdentifier,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$ReleaseRoot,
        [bool]$ReadyToRun = $true
    )
    if ([Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier -ne $RuntimeIdentifier) {
        throw 'The standalone CLI must be verified on its native runner.'
    }
    $project = Join-Path $RepoRoot 'src/ETL-SQL.App/ETL-SQL.App.csproj'
    $optimization = $ReadyToRun.ToString().ToLowerInvariant()
    $name = if ($RuntimeIdentifier -eq 'win-x64') { 'ETL-SQL.exe' } else { 'ETL-SQL' }
    $sha = (& git -C $RepoRoot rev-parse HEAD).Trim()
    if ($LASTEXITCODE -or $sha -cnotmatch '^[a-f0-9]{40}$') { throw 'Cannot identify standalone CLI source.' }
    $scratch = [IO.Directory]::CreateTempSubdirectory('etl-sql-cli-')
    try {
        $publish = Join-Path $scratch.FullName 'publish'
        $package = Join-Path $scratch.FullName 'package'
        $probe = Join-Path $scratch.FullName 'probe'
        Restore-ReleasePublishInputs -Projects @($project) -RuntimeIdentifier $RuntimeIdentifier -ReadyToRun $ReadyToRun
        & dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true `
            -p:PublishSingleFile=true "-p:PublishReadyToRun=$optimization" -p:IncludeNativeLibrariesForSelfExtract=true `
            -o $publish --no-restore --nologo | Out-Host
        if ($LASTEXITCODE) { throw 'Standalone CLI publish failed.' }
        [IO.Directory]::CreateDirectory($package) | Out-Null
        [IO.File]::Copy((Join-Path $publish $name), (Join-Path $package $name))
        foreach ($notice in 'LICENSE.md', 'NOTICE.md', 'THIRD-PARTY-NOTICES.md') {
            [IO.File]::Copy((Join-Path $RepoRoot $notice), (Join-Path $package $notice))
        }
        $zip = Join-Path $ReleaseRoot "ETL-SQL-CLI-v$Version-$RuntimeIdentifier.zip"
        New-VerifiedArchive -SourceDirectory $package -DestinationPath $zip
        # Production publishes run on the target OS. Check the extracted executable in isolation.
        [IO.Directory]::CreateDirectory($probe) | Out-Null
        $exe = Join-Path $probe $name
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            $entry = $archive.GetEntry($name)
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $exe)
            if (!$IsWindows) {
                # Use the ZIP permissions so a lost executable bit fails the probe.
                [IO.File]::SetUnixFileMode($exe, [IO.UnixFileMode](($entry.ExternalAttributes -shr 16) -band 0x1ff))
            }
        } finally { $archive.Dispose() }
        Push-Location $probe
        try {
            $reported = & $exe --version
            if ($LASTEXITCODE -or @($reported | ForEach-Object { $_.Trim() }) -cnotcontains "$Version+$sha") {
                throw 'Standalone CLI did not report the expected version and commit.'
            }
        } finally { Pop-Location }
        Write-Host "Standalone CLI verified for $RuntimeIdentifier at $sha"
    } finally {
        if ($scratch.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) -or
            $scratch.Name -notlike 'etl-sql-cli-*') { throw 'Invalid CLI staging directory.' }
        Remove-Item -LiteralPath $scratch.FullName -Recurse -Force -ErrorAction Stop
    }
}
