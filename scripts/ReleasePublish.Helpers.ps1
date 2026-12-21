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
        [bool]$ReadyToRun = $true
    )
    $readyToRunProperty = $ReadyToRun.ToString().ToLowerInvariant()
    foreach ($project in $Projects) {
        $name = [IO.Path]::GetFileNameWithoutExtension($project)
        Write-Host "Restoring publish inputs for $name ($RuntimeIdentifier)..."
        & dotnet restore $project -r $RuntimeIdentifier -p:Configuration=Release -p:SelfContained=true `
            -p:PublishSingleFile=true "-p:PublishReadyToRun=$readyToRunProperty" -p:IncludeNativeLibrariesForSelfExtract=true --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Publish input restore failed for $name ($RuntimeIdentifier), exit $LASTEXITCODE. No host publishing started for this platform." }
        Assert-ReleaseRuntimePacks -Project $project -RuntimeIdentifier $RuntimeIdentifier
    }
}
