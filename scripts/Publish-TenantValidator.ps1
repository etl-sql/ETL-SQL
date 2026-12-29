[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'linux-x64', 'osx-arm64')]
    [string[]]$Runtime = @('win-x64', 'linux-x64', 'osx-arm64'),
    [string]$OutputRoot = (Join-Path $PSScriptRoot '../artifacts/tenant-validator')
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../src/ETL-SQL.TenantValidator/ETL-SQL.TenantValidator.csproj'
$resolvedOutput = [System.IO.Path]::GetFullPath($OutputRoot)
. (Join-Path $PSScriptRoot 'ReleasePublish.Helpers.ps1')

foreach ($rid in $Runtime) {
    $destination = Join-Path $resolvedOutput $rid
    # Restore selects the embedded runtime pack. The shared helper refuses vulnerable, missing or
    # unrecognized packs (#201); each RID restores and publishes in turn because they share one obj folder.
    Restore-ReleasePublishInputs -Projects @($project) -RuntimeIdentifier $rid -ReadyToRun $true
    dotnet publish $project -c Release -r $rid --self-contained true `
        -p:PublishSingleFile=true -p:PublishReadyToRun=true `
        -p:IncludeNativeLibrariesForSelfExtract=true -o $destination --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw "Tenant validator publish failed for $rid." }
}
