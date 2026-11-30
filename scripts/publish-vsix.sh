#!/bin/bash
# Node.js 26/npm 11; supports Bash 3 on macOS. All progress goes to stderr.
set -e
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec node "$SCRIPT_DIR/package-vsix.mjs" publish "$@"
