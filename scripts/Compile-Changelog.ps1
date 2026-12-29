param(
    [string]$CoverageBase = "",
    [switch]$SkipCoverageCheck,
    [switch]$CheckCoverageOnly
)

$ErrorActionPreference = "Stop"
if ($SkipCoverageCheck -and $CheckCoverageOnly) {
    throw 'SkipCoverageCheck and CheckCoverageOnly are mutually exclusive.'
}
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
$RepoRoot = (Resolve-Path -LiteralPath (Join-Path $ScriptRoot "..")).Path
$ChangelogDir = Join-Path $RepoRoot "changelog.d"
$ChangelogFile = Join-Path $RepoRoot "CHANGELOG.md"

function Get-ChangelogFragments {
    if (-not (Test-Path -LiteralPath $ChangelogDir)) {
        return @()
    }

    return @(Get-ChildItem -LiteralPath $ChangelogDir -File -Filter "*.md" | Where-Object { $_.Name -ne "README.md" })
}

function Invoke-ChangelogGit {
    param([string[]]$Arguments, [switch]$AllowFailure)

    $git = (Get-Command git -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $start = [Diagnostics.ProcessStartInfo]::new($git)
    $start.WorkingDirectory = $RepoRoot
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
    $start.StandardErrorEncoding = [Text.UTF8Encoding]::new($false, $true)
    $start.ArgumentList.Add('--no-pager')
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errorOutput = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(30000)) {
            $process.Kill()
            throw 'Git inspection timed out; changelog coverage could not be verified.'
        }
        if (-not $output.Wait(5000) -or -not $errorOutput.Wait(5000)) {
            throw 'Git inspection output did not close; changelog coverage could not be verified.'
        }
        if ($process.ExitCode -ne 0 -and -not $AllowFailure) {
            throw "Git inspection failed (exit $($process.ExitCode)); changelog coverage could not be verified."
        }
        return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output.GetAwaiter().GetResult() }
    }
    finally {
        $process.Dispose()
    }
}

function Resolve-ChangelogCoverageBase {
    if (-not [string]::IsNullOrWhiteSpace($CoverageBase)) {
        return $CoverageBase
    }

    foreach ($candidate in @("origin/main", "main")) {
        $base = Invoke-ChangelogGit -Arguments @('merge-base', 'HEAD', $candidate) -AllowFailure
        if ($base.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($base.Output)) {
            return $base.Output.Trim()
        }
    }

    $tag = Invoke-ChangelogGit -Arguments @('describe', '--tags', '--abbrev=0', 'HEAD') -AllowFailure
    if ($tag.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($tag.Output)) {
        return $tag.Output.Trim()
    }
    throw 'No changelog comparison base could be resolved. Supply CoverageBase with a valid comparison commit.'
}

function Test-RequiresChangelogCoverage {
    param([string]$Path)

    $normalized = $Path -replace '\\', '/'
    if ([string]::IsNullOrWhiteSpace($normalized)) {
        return $false
    }

    if ($normalized -eq "CHANGELOG.md" -or $normalized.StartsWith("changelog.d/")) {
        return $false
    }

    if ($normalized -eq "TODO.md" -or $normalized -eq "ROADMAP.md") {
        return $false
    }

    if ($normalized.StartsWith("docs/releases/") -or $normalized.StartsWith("docs/architecture/")) {
        return $false
    }

    return $normalized.StartsWith("src/") -or
        $normalized.StartsWith("tests/") -or
        $normalized.StartsWith("samples/") -or
        $normalized.StartsWith("docs/") -or
        $normalized.StartsWith("scripts/") -or
        $normalized.StartsWith("deploy/") -or
        $normalized.StartsWith(".github/workflows/")
}

function Get-ChangedFilesForChangelogCoverage {
    $files = New-Object System.Collections.Generic.HashSet[string]
    $prefix = Invoke-ChangelogGit -Arguments @('rev-parse', '--show-prefix')
    if (-not [string]::IsNullOrWhiteSpace($prefix.Output)) {
        throw 'Changelog coverage must inspect the compiler checkout, not a parent repository.'
    }
    $base = Resolve-ChangelogCoverageBase
    $resolved = Invoke-ChangelogGit -Arguments @('rev-parse', '--verify', '--end-of-options', "$base^{commit}") -AllowFailure
    if ($resolved.ExitCode -ne 0 -or $resolved.Output.Trim() -cnotmatch '\A[0-9a-f]{40}([0-9a-f]{24})?\z') {
        throw 'Changelog comparison base is not a valid commit.'
    }
    $queries = @(
        @('diff', '--name-only', '-z', '--no-ext-diff', '--no-renames', $resolved.Output.Trim(), 'HEAD', '--'),
        @('diff', '--name-only', '-z', '--no-ext-diff', '--no-renames', '--'),
        @('diff', '--cached', '--name-only', '-z', '--no-ext-diff', '--no-renames', '--'),
        @('ls-files', '--others', '--exclude-standard', '-z', '--')
    )
    foreach ($query in $queries) {
        $result = Invoke-ChangelogGit -Arguments $query
        foreach ($file in $result.Output.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)) {
            [void]$files.Add($file)
        }
    }

    return @($files)
}

function Test-ChangelogCoverage {
    param([array]$Fragments)

    $changedFiles = @(Get-ChangedFilesForChangelogCoverage)
    $coveredFiles = @($changedFiles | Where-Object { Test-RequiresChangelogCoverage $_ })
    if ($coveredFiles.Count -eq 0) {
        Write-Output "No changelog-covered feature surface changes detected."
        return
    }

    $hasFragment = @($Fragments | Where-Object {
        -not [string]::IsNullOrWhiteSpace((Get-Content -LiteralPath $_.FullName -Raw))
    }).Count -gt 0
    $hasChangelogChange = @($changedFiles | Where-Object { ($_ -replace '\\', '/') -eq "CHANGELOG.md" }).Count -gt 0
    if ($hasFragment -or $hasChangelogChange) {
        Write-Output "Changelog coverage present for $($coveredFiles.Count) changed feature-surface file(s)."
        return
    }

    $examples = ($coveredFiles | Select-Object -First 10) -join ", "
    throw "Feature-surface changes require changelog coverage. Add a changelog.d/<feature>.md fragment or update CHANGELOG.md. Changed files include: $examples"
}

$fragments = @(Get-ChangelogFragments)

if (-not $SkipCoverageCheck) {
    Test-ChangelogCoverage -Fragments $fragments
    if ($CheckCoverageOnly) {
        exit 0
    }
}

if (-not (Test-Path -LiteralPath $ChangelogDir)) {
    [IO.Directory]::CreateDirectory($ChangelogDir) | Out-Null
}

if ($fragments.Count -eq 0) {
    Write-Output "No changelog fragments found in changelog.d/."
    exit 0
}

Write-Output "Found $($fragments.Count) changelog fragment(s). Compiling..."

# Keep a Changelog order, with this repository's Breaking Changes first and its Documentation and
# Internal sections last. A heading outside this list keeps its first-seen position after them.
$CanonicalSections = @(
    'Breaking Changes', 'Added', 'Changed', 'Deprecated', 'Removed', 'Fixed', 'Security',
    'Documentation', 'Internal'
)

function Get-ChangelogSectionName {
    param([string]$Heading)

    $name = ($Heading -replace '^###\s+', '').Trim()
    $canonical = $CanonicalSections | Where-Object { $_ -ieq $name } | Select-Object -First 1
    if ($canonical) { return $canonical }
    return $name
}

function Add-ChangelogBlocks {
    # Splits Markdown into '### ' sections and appends each section's body to $Sections, so
    # several sources that share a heading end up under one heading.
    param(
        [string[]]$Lines,
        [System.Collections.Specialized.OrderedDictionary]$Sections,
        [System.Collections.Generic.List[string]]$Preamble,
        [string]$Source,
        [switch]$RequireHeading
    )

    $current = $null
    $body = New-Object System.Collections.Generic.List[string]
    $flush = {
        $text = (($body -join "`n").Trim("`r", "`n"))
        if ($text.Trim().Length -gt 0) {
            if ($null -eq $current) {
                if ($RequireHeading) {
                    throw "Changelog fragment '$Source' has text before its first '### ' heading. Put every entry under a heading such as '### Added' or '### Fixed'."
                }
                $Preamble.Add($text)
            }
            else {
                if (-not $Sections.Contains($current)) {
                    $Sections[$current] = New-Object System.Collections.Generic.List[string]
                }
                $Sections[$current].Add($text)
            }
        }
        $body.Clear()
    }

    foreach ($line in $Lines) {
        if ($line -match '^###\s+\S') {
            & $flush
            $current = Get-ChangelogSectionName $line
            continue
        }
        $body.Add($line)
    }
    & $flush
}

function Join-ChangelogBlocks {
    # Adjacent bullet lists stay one list; any other block is separated by a blank line.
    param([System.Collections.Generic.List[string]]$Blocks)

    $out = New-Object System.Collections.Generic.List[string]
    foreach ($block in $Blocks) {
        if ($out.Count -gt 0 -and $block -notmatch '^\s*[-*]\s') {
            $out.Add('')
        }
        foreach ($subLine in ($block -split "`r?\n")) { $out.Add($subLine) }
    }
    return $out
}

$changelogLines = @(Get-Content -LiteralPath $ChangelogFile)
$unreleasedIndexes = @(for ($i = 0; $i -lt $changelogLines.Count; $i++) {
    if ($changelogLines[$i].Trim() -eq '## [Unreleased]') { $i }
})
if ($unreleasedIndexes.Count -ne 1) {
    throw "CHANGELOG.md must contain exactly one '## [Unreleased]' section."
}

$sections = [System.Collections.Specialized.OrderedDictionary]::new([StringComparer]::OrdinalIgnoreCase)
$preamble = New-Object System.Collections.Generic.List[string]
$fragmentEntries = 0

# Entries already under [Unreleased] come first, so compiling twice never reorders them.
$sectionStart = $unreleasedIndexes[0] + 1
$sectionEnd = $sectionStart
while ($sectionEnd -lt $changelogLines.Count -and $changelogLines[$sectionEnd] -notmatch '^##\s') {
    $sectionEnd++
}
$existing = if ($sectionEnd -gt $sectionStart) { $changelogLines[$sectionStart..($sectionEnd - 1)] } else { @() }
Add-ChangelogBlocks -Lines $existing -Sections $sections -Preamble $preamble -Source 'CHANGELOG.md'

foreach ($file in $fragments) {
    Write-Output "Processing fragment: $($file.Name)"
    $content = Get-Content -LiteralPath $file.FullName -Raw
    if ([string]::IsNullOrWhiteSpace($content)) { continue }
    $before = ($sections.Values | ForEach-Object { $_.Count } | Measure-Object -Sum).Sum
    Add-ChangelogBlocks -Lines ($content -split "`r?\n") -Sections $sections -Preamble $preamble -Source $file.Name -RequireHeading
    $fragmentEntries += (($sections.Values | ForEach-Object { $_.Count } | Measure-Object -Sum).Sum - $before)
}

if ($fragmentEntries -eq 0) {
    Write-Output "All fragments were empty. Deleting them."
    foreach ($file in $fragments) {
        Remove-Item -LiteralPath $file.FullName -Force
    }
    exit 0
}

$ordered = @($CanonicalSections | Where-Object { $sections.Contains($_) }) +
    @($sections.Keys | Where-Object { $CanonicalSections -notcontains $_ })

$unreleased = New-Object System.Collections.Generic.List[string]
$unreleased.Add('## [Unreleased]')
$unreleased.Add('')
foreach ($text in $preamble) {
    foreach ($subLine in ($text -split "`r?\n")) { $unreleased.Add($subLine) }
    $unreleased.Add('')
}
foreach ($name in $ordered) {
    $unreleased.Add("### $name")
    $unreleased.Add('')
    foreach ($subLine in (Join-ChangelogBlocks $sections[$name])) { $unreleased.Add($subLine) }
    $unreleased.Add('')
}

$newLines = New-Object System.Collections.Generic.List[string]
for ($i = 0; $i -lt $unreleasedIndexes[0]; $i++) { $newLines.Add($changelogLines[$i]) }
foreach ($line in $unreleased) { $newLines.Add($line) }
for ($i = $sectionEnd; $i -lt $changelogLines.Count; $i++) { $newLines.Add($changelogLines[$i]) }

$unreleasedHeadings = @($newLines | Where-Object { $_.Trim() -eq '## [Unreleased]' }).Count
if ($unreleasedHeadings -ne 1) {
    throw "CHANGELOG.md must contain exactly one '## [Unreleased]' section."
}

# Write the updated CHANGELOG.md
$newLines | Set-Content -LiteralPath $ChangelogFile -Encoding UTF8

# Delete the processed fragments
foreach ($file in $fragments) {
    Remove-Item -LiteralPath $file.FullName -Force
    Write-Output "Deleted fragment: $($file.Name)"
}

Write-Output "Changelog fragments successfully compiled into CHANGELOG.md."
