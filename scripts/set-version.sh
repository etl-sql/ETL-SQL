#!/bin/bash
# set-version.sh - Update the ETL-SQL version across all canonical locations.
# Usage: ./scripts/set-version.sh <version>
#   version: Target version in Major.Minor.Patch format, e.g. 0.9.0
#
# NOTE: On Windows, use Set-Version.ps1 instead. Running this script via
# Git Bash on Windows will strip CRLF line endings from the files it touches.
# That is harmless (git restores CRLF on checkout) but produces noisy diffs.

set -e

usage() {
    echo "Usage: $0 <version>"
    echo "  version: e.g. 0.9.0"
    exit 1
}

VERSION="${1:-}"
if [[ -z "$VERSION" ]]; then usage; fi
if ! [[ "$VERSION" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]; then
    echo "ERROR: version must be Major.Minor.Patch, got: $VERSION"
    exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(dirname "$SCRIPT_DIR")"

# Portable in-place sed (macOS requires an empty-string backup argument)
sedi() {
    if [[ "$OSTYPE" == "darwin"* ]]; then
        sed -i '' "$@"
    else
        sed -i "$@"
    fi
}

# Replace pattern in file; report UPDATED or OK
update_file() {
    local rel="$1"
    local pattern="$2"
    local replacement="$3"
    local full="$ROOT/$rel"

    if [[ ! -f "$full" ]]; then
        printf "  SKIP     %s (not found)\n" "$rel"
        return
    fi

    local tmp
    tmp=$(mktemp)
    cp "$full" "$tmp"
    sedi -E "s|$pattern|$replacement|g" "$full"

    if ! cmp -s "$tmp" "$full"; then
        printf "  UPDATED  %s\n" "$rel"
    else
        printf "  OK       %s\n" "$rel"
    fi
    rm "$tmp"
}

# Special handler for package-lock.json: only replace the two root-level
# "version" fields that follow a "name": "etl-sql-vscode" line.
update_lock_file() {
    local rel="src/etl-sql-vscode/package-lock.json"
    local full="$ROOT/$rel"

    if [[ ! -f "$full" ]]; then
        printf "  SKIP     %s (not found)\n" "$rel"
        return
    fi

    local tmp
    tmp=$(mktemp)
    cp "$full" "$tmp"
    # When a line matches the package name, advance to next line and replace version
    sedi -E '/\"name\": \"etl-sql-vscode\"/{n; s/\"version\": \"[0-9]+\.[0-9]+\.[0-9]+\"/\"version\": \"'"$VERSION"'\"/;}' "$full"

    if ! cmp -s "$tmp" "$full"; then
        printf "  UPDATED  %s\n" "$rel"
    else
        printf "  OK       %s\n" "$rel"
    fi
    rm "$tmp"
}

echo ""
echo "======================================================="
echo " ETL-SQL Version Bump -> $VERSION"
echo "======================================================="
echo ""

# .NET version
update_file "Directory.Build.props" \
    "(<VersionPrefix>)[0-9]+\.[0-9]+\.[0-9]+(</VersionPrefix>)" \
    "\1${VERSION}\2"

# VS Code extension manifest
update_file "src/etl-sql-vscode/package.json" \
    "(\"version\": \")[0-9]+\.[0-9]+\.[0-9]+(\")" \
    "\1${VERSION}\2"

# VS Code extension README version badge (static: shields.io retired its Marketplace badges)
update_file "src/etl-sql-vscode/README.md" \
    "(VS%20Marketplace-v)[0-9]+\.[0-9]+\.[0-9]+(-007ACC)" \
    "\1${VERSION}\2"


# VS Code extension lock file (context-aware)
update_lock_file

# README badge and release example
update_file "README.md" \
    "(ETL--SQL-v)[0-9]+\.[0-9]+\.[0-9]+(-blue)" \
    "\1${VERSION}\2"

update_file "README.md" \
    "(publish the )[0-9]+\.[0-9]+\.[0-9]+( artifacts)" \
    "\1${VERSION}\2"

update_file "README.md" \
    "(Master-Release\.ps1 -Version \")[0-9]+\.[0-9]+\.[0-9]+(\")" \
    "\1${VERSION}\2"

# Release scripts
update_file "scripts/Master-Release.ps1" \
    "(\[string\]\\\$Version = \")[0-9]+\.[0-9]+\.[0-9]+(\")" \
    "\1${VERSION}\2"

update_file "scripts/Master-Release.ps1" \
    "(Master-Release\.ps1 -Version \")[0-9]+\.[0-9]+\.[0-9]+(\")" \
    "\1${VERSION}\2"

update_file "scripts/build-msi.ps1" \
    "(\} else \{ \")[0-9]+\.[0-9]+\.[0-9]+(\" \})" \
    "\1${VERSION}\2"

update_file "scripts/build-mac-dmg.sh" \
    "(VERSION=\\\$\{1:-\")[0-9]+\.[0-9]+\.[0-9]+(\"\\})" \
    "\1${VERSION}\2"

update_file "scripts/build-linux-packages.sh" \
    "(VERSION=\\\$\{1:-\")[0-9]+\.[0-9]+\.[0-9]+(\"\\})" \
    "\1${VERSION}\2"

# User-facing docs (post-IA-restructure locations under docs/)
# Release checklist target-version pointer. Single copy: the checklist is a maintainer procedure
# and lives with the release notes it produces, not among the user-facing guides.
update_file "docs/releases/release-checklist.md" \
    "(current target: \*\*)[0-9]+\.[0-9]+\.[0-9]+(\*\*)" \
    "\1${VERSION}\2"

update_file "docs/guides/onboarding/migration-guide.md" \
    "(ETL-SQL Migration Guide \(v)[0-9]+\.[0-9]+\.[0-9]+(\))" \
    "\1${VERSION}\2"

update_file "docs/reference/performance/performance.md" \
    "(\*\*Applies to ETL-SQL )[0-9]+\.[0-9]+\.[0-9]+(\*\*)" \
    "\1${VERSION}\2"

update_file "docs/syntax-index.md" \
    "(\*\*Applies to ETL-SQL )[0-9]+\.[0-9]+\.[0-9]+(\*\*)" \
    "\1${VERSION}\2"

update_file "docs/administration/platform/installation.md" \
    "(ETL-SQL-Enterprise-v)[0-9]+\.[0-9]+\.[0-9]+(\.msi)" \
    "\1${VERSION}\2"

update_file "docs/administration/platform/installation.md" \
    "(etl-sql_)[0-9]+\.[0-9]+\.[0-9]+(_amd64\.deb)" \
    "\1${VERSION}\2"

# Security policy
update_file "SECURITY.md" \
    "(\*\*Policy Version\*\*: )[0-9]+\.[0-9]+\.[0-9]+" \
    "\1${VERSION}"

# Architecture docs (each carries a per-doc "Applies to" baseline). The index
# README mirrors those baselines in a table, so it is bumped in one pass too.
# NOTE: standards/*.md deliberately pin the version a standard was *established*
# ("Applies to ETL-SQL 0.7.0 — Established with ...") and must NOT be bumped.
update_file "docs/architecture/connectors.md" \
    "(\*\*Applies to ETL-SQL )[0-9]+\.[0-9]+\.[0-9]+(\*\*)" \
    "\1${VERSION}\2"

update_file "docs/architecture/orchestrator.md" \
    "(\*\*Applies to ETL-SQL )[0-9]+\.[0-9]+\.[0-9]+(\*\*)" \
    "\1${VERSION}\2"

update_file "docs/architecture/lineage.md" \
    "(\*\*Applies to ETL-SQL )[0-9]+\.[0-9]+\.[0-9]+(\*\*)" \
    "\1${VERSION}\2"

update_file "docs/architecture/presentation.md" \
    "(\*\*Applies to ETL-SQL )[0-9]+\.[0-9]+\.[0-9]+(\*\*)" \
    "\1${VERSION}\2"

# Architecture index table rows: "**Applies to ETL-SQL X.Y.Z**" (4 rows)
update_file "docs/architecture/README.md" \
    "(\*\*Applies to ETL-SQL )[0-9]+\.[0-9]+\.[0-9]+(\*\*)" \
    "\1${VERSION}\2"

# Portal page cache-busting query strings ("?v=X.Y.Z"); a stale value lets an upgraded browser
# keep the previous release's scripts.
for page in "$ROOT"/src/ETL-SQL.Portal/wwwroot/*.html; do
    update_file "src/ETL-SQL.Portal/wwwroot/$(basename "$page")" \
        "(\?v=)[0-9]+\.[0-9]+\.[0-9]+" \
        "\1${VERSION}"
done
# The Portal builds its report frame document in TypeScript, so its stamps live in source too.
if [ -d "$ROOT/src/ETL-SQL.Portal/BrowserSources" ]; then
    while IFS= read -r source; do
        update_file "${source#"$ROOT"/}" "(\?v=)[0-9]+\.[0-9]+\.[0-9]+" "\1${VERSION}"
    done < <(grep -rlE --include='*.ts' '\?v=[0-9]+\.[0-9]+\.[0-9]+' "$ROOT/src/ETL-SQL.Portal/BrowserSources" || true)
fi

echo ""
echo "Done."
echo ""
echo "Next steps:"
echo "  1. Add a ## [$VERSION] entry to CHANGELOG.md"
echo "  2. Commit: git commit -am \"Bump version to $VERSION\""
echo "  3. Do not tag from this machine. When the release is certified, run the Tag Release"
echo "     workflow (tag-release.yml) on the release branch with candidate_sha = the certified HEAD;"
echo "     it creates v$VERSION after its checks and owner approval. See docs/releases/release-checklist.md."
echo ""
