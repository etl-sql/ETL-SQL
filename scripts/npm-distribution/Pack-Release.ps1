# Build local npm tarballs from release ZIPs. This command never publishes.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$Assets,
    [Parameter(Mandatory)][string]$Output,
    [string]$UnixPackImage,
    [ValidateSet('win-x64','linux-x64','osx-x64','osx-arm64')]
    [string[]]$Platforms = @('win-x64','linux-x64','osx-x64','osx-arm64')
)
$ErrorActionPreference = 'Stop'
$repo = 'etl-sql/ETL-SQL'
$assetsPath = (Resolve-Path -LiteralPath $Assets).Path
$sums = Get-Content -LiteralPath (Join-Path $assetsPath 'sha256sums.txt')
$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $outputPath) { throw 'Choose a new output directory.' }
$stage = [IO.Directory]::CreateTempSubdirectory('etl-npm-').FullName
$destination = [IO.Directory]::CreateDirectory((Join-Path $stage 'packages')).FullName
$optional = [ordered]@{}
$platformNames = @{
    'win-x64' = 'win-x64'
    'linux-x64' = 'linux-x64'
    'osx-x64' = 'darwin-x64'
    'osx-arm64' = 'darwin-arm64'
}
foreach ($target in $platformNames.Values) { $optional["@etl-sql/cli-$target"] = $Version }

function Assert-PackedTools([string]$Tarball, [hashtable]$Hashes, [bool]$Unix) {
    $stream = [IO.File]::OpenRead($Tarball)
    try {
        $gzip = [IO.Compression.GZipStream]::new($stream, [IO.Compression.CompressionMode]::Decompress)
        $reader = [System.Formats.Tar.TarReader]::new($gzip)
        try {
            $remaining = $Hashes.Clone()
            while ($null -ne ($entry = $reader.GetNextEntry())) {
                if (!$entry.Name.StartsWith('package/bin/ETL-SQL', [StringComparison]::Ordinal)) { continue }
                if (!$remaining.ContainsKey($entry.Name) -or !$entry.DataStream) { throw "Unexpected tool $($entry.Name)" }
                if ($Unix -and !($entry.Mode -band [IO.UnixFileMode]::UserExecute)) { throw "Not executable: $($entry.Name)" }
                $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entry.DataStream))
                if ($hash -cne $remaining[$entry.Name]) { throw "Packed bytes differ for $($entry.Name)" }
                $remaining.Remove($entry.Name)
            }
            if ($remaining.Count) { throw 'Packed tools missing.' }
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
}

function Write-LocalPackage([string]$Directory, [hashtable]$Manifest, [hashtable]$ToolHashes) {
    $Manifest.version = $Version
    $Manifest.license = 'Apache-2.0'
    $Manifest.repository = "git+https://github.com/$repo.git"
    $Manifest.publishConfig = @{ access = 'public' }
    $Manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Directory 'package.json') -Encoding utf8NoBOM
    Push-Location -LiteralPath $Directory
    try {
        if ($IsWindows -and $Manifest.os -and $Manifest.os[0] -ne 'win32') {
            if (!$UnixPackImage) { throw 'Pack Unix binaries on a Unix host or specify a trusted local Node image with -UnixPackImage.' }
            $result = docker run --rm --network none --pull never -v "${Directory}:/input:ro" -v "${destination}:/output" $UnixPackImage sh -ec 'cp -R /input /tmp/pkg; cd /tmp/pkg; chmod 755 bin/ETL-SQL bin/ETL-SQL-TUI; npm pack --ignore-scripts --json --pack-destination /output'
        } else {
            $result = npm pack --ignore-scripts --json --pack-destination $destination
        }
        if ($LASTEXITCODE) { throw "npm pack failed for $($Manifest.name)" }
        $pack = @($result | ConvertFrom-Json)[0]
        $expected = @(Get-ChildItem -Recurse -File | ForEach-Object { [IO.Path]::GetRelativePath($Directory, $_.FullName).Replace('\','/') })
        if ($pack.name -cne $Manifest.name -or $pack.version -cne $Version -or
            (Compare-Object $expected $pack.files.path -CaseSensitive)) { throw "Unexpected npm contents for $($Manifest.name)" }
        if ($ToolHashes) {
            Assert-PackedTools (Join-Path $destination $pack.filename) $ToolHashes ($Manifest.os[0] -ne 'win32')
        }
        Write-Host "$($pack.filename) $($pack.size) bytes"
    } finally { Pop-Location }
}

try {
    $root = [IO.Directory]::CreateDirectory((Join-Path $stage 'launcher')).FullName
    foreach ($rid in $Platforms) {
        $asset = "ETL-SQL-v$Version-$rid.zip"
        $zip = Join-Path $assetsPath $asset
        $digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
        $rows = @($sums | Where-Object { $_ -cmatch ('^[0-9a-fA-F]{64} [ *]' + [regex]::Escape($asset) + '$') })
        if ($rows.Count -ne 1 -or $rows[0].Substring(0,64) -ne $digest) { throw "Invalid release checksum for $asset" }
        gh attestation verify $zip --repo $repo --signer-workflow "$repo/.github/workflows/release.yml" --source-ref "refs/tags/v$Version"
        if ($LASTEXITCODE) { throw "Release provenance failed for $asset" }
        $target = $platformNames[$rid]
        $os, $cpu = $target.Split('-')
        $suffix = ''
        if ($os -eq 'win') { $os = 'win32'; $suffix = '.exe' }
        $package = [IO.Directory]::CreateDirectory((Join-Path $stage $target)).FullName
        $null = [IO.Directory]::CreateDirectory((Join-Path $package 'bin'))
        $hashes = @{}
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            foreach ($relative in @("bin/ETL-SQL$suffix","bin/ETL-SQL-TUI$suffix",'bin/appsettings.json','docs/LICENSE.md','docs/NOTICE.md','docs/THIRD-PARTY-NOTICES.md')) {
                $entries = @($archive.Entries | Where-Object FullName -CEQ $relative)
                if ($entries.Count -ne 1 -or !$entries[0].Length) { throw "Missing or ambiguous $relative in $asset" }
                $name = $relative -replace '^docs/', ''
                $file = Join-Path $package $name
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[0], $file)
                if ($relative.StartsWith('docs/')) {
                    $copy = Join-Path $root $name
                    if (!(Test-Path -LiteralPath $copy)) { Copy-Item -LiteralPath $file -Destination $copy }
                    elseif (![string]::Equals([IO.File]::ReadAllText($copy).ReplaceLineEndings(), [IO.File]::ReadAllText($file).ReplaceLineEndings(), [StringComparison]::Ordinal)) { throw "Release notices differ for $name" }
                } elseif ($name.StartsWith('bin/ETL-SQL')) {
                    $hashes["package/$name"] = (Get-FileHash -LiteralPath $file).Hash
                    if (!$IsWindows) { [IO.File]::SetUnixFileMode($file, [IO.UnixFileMode]493) }
                }
            }
        } finally { $archive.Dispose() }
        Write-LocalPackage $package @{name="@etl-sql/cli-$target"; os=@($os); cpu=@($cpu)} $hashes
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'launch.cjs') -Destination $root
    $bin = @{}
    foreach ($tool in 'ETL-SQL','ETL-SQL-TUI') {
        $entry = $tool.ToLowerInvariant() + '.cjs'
        [IO.File]::WriteAllText((Join-Path $root $entry), "#!/usr/bin/env node`nrequire('./launch.cjs')('$tool');`n")
        $bin[$tool.ToLowerInvariant()] = $entry
    }
    Write-LocalPackage $root @{ name='etl-sql'; bin=$bin; optionalDependencies=$optional; engines=@{node='>=18'} }
    Move-Item -LiteralPath $destination -Destination $outputPath -ErrorAction Stop
} finally {
    [IO.Directory]::Delete($stage, $true)
}
