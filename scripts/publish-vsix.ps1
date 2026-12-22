# Package validated standalone tools or build the shared VSIX payload from source.
param(
    [Parameter(Mandatory = $true)][string]$Platform,
    [Parameter(Mandatory = $true, ParameterSetName = 'Standalone')][string]$BinSourceDir,
    [Parameter(Mandatory = $true, ParameterSetName = 'Shared')][switch]$SharedRuntime,
    [string]$Version,
    [string]$OutputDir
)
$ErrorActionPreference = 'Stop'
$nodeArguments = @((Join-Path $PSScriptRoot 'package-vsix.mjs'))
if ($SharedRuntime) {
    $nodeArguments += @('shared', '--platform', $Platform)
} else {
    $nodeArguments += @('publish', '--platform', $Platform, '--bin-dir', $BinSourceDir)
}
if ($Version) { $nodeArguments += @('--version', $Version) }
if ($OutputDir) { $nodeArguments += @('--out-dir', $OutputDir) }
& node @nodeArguments
if ($LASTEXITCODE -ne 0) { throw "VSIX packaging failed with exit code $LASTEXITCODE." }
