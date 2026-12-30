<#
.SYNOPSIS
    Lists the NuGet packages (direct and transitive) with a known vulnerability.

.DESCRIPTION
    Runs `dotnet list package --vulnerable --include-transitive` across the solution using the shared
    dependency-audit helpers in scripts/lib/DependencyAudit.ps1 (solution-level audit with per-project
    fallback for the .NET 10.0.300 SDK + CPM NullReferenceException). The dependency graph must already
    be restored (`dotnet restore ETL-SQL.slnx`) — the audit runs with --no-restore.

    Exit code 0 = no known-vulnerable packages; non-zero = vulnerable packages found, or no
    authoritative audit could run (never silently skipped). With -ReportPath the findings are written
    as JSON for scripts/library-advisories.mjs, and only an audit that could not run is a failure.
    See SECURITY.md section 14.1 for the response procedure.
#>
[CmdletBinding()]
param(
    [string]$Solution = "ETL-SQL.slnx",
    [string]$Root,
    [string]$ReportPath
)

$ErrorActionPreference = "Stop"
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
$RepoRoot = (Resolve-Path ($Root ? $Root : (Join-Path $ScriptRoot ".."))).Path
$Solution = Join-Path $RepoRoot $Solution
. (Join-Path $ScriptRoot "lib/DependencyAudit.ps1")

try {
    $projectFallback = Get-SolutionProjectPaths -RepoRoot $RepoRoot
    $audit = Invoke-NuGetPackageAudit -Mode "--vulnerable" -Solution $Solution -ProjectFallback $projectFallback
    $findings = @(Get-NuGetAuditFindings -AuditResult $audit -Kind "vulnerable")
}
catch {
    Write-Host "FAIL  $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

Write-Host ("Vulnerable NuGet packages (direct + transitive): {0}" -f $findings.Count)
foreach ($finding in $findings) {
    Write-Host ("  - {0}" -f (Format-NuGetFinding -Finding $finding -RepoRoot $RepoRoot)) -ForegroundColor Red
    foreach ($vulnerability in @($finding.vulnerabilities)) {
        if ($vulnerability.advisoryurl) {
            Write-Host ("      {0} {1}" -f $vulnerability.severity, $vulnerability.advisoryurl)
        }
    }
}

if ($ReportPath) {
    ConvertTo-Json -InputObject $findings -Depth 8 | Set-Content -LiteralPath $ReportPath -Encoding utf8NoBOM
    exit 0
}

if ($findings.Count -gt 0) {
    Write-Host "Known-vulnerable packages block a release. Follow the response procedure in SECURITY.md section 14.1." -ForegroundColor Red
    exit 1
}

Write-Host "No known-vulnerable NuGet packages." -ForegroundColor Green
exit 0
