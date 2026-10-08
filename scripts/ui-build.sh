#!/usr/bin/env bash
# Regenerate the client web UI single-file bundle: src/IdNet.Client.Core/Web/ui (React + Vite sources)
# -> src/IdNet.Client.Core/Web/static/index.html (one self-contained file, committed to git and embedded
# into every client binary by the csproj's Web/static/** EmbeddedResource glob).
# Needs Node.js 20+ with npm; dotnet builds (scripts/build.sh) never need Node — they embed the
# already-generated index.html. Run this after ANY change under Web/ui and commit the regenerated
# index.html together with the source change, otherwise binaries keep shipping the old UI.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
UI_DIR="$REPO_ROOT/src/IdNet.Client.Core/Web/ui"

command -v npm >/dev/null || { echo "error: 'npm' not found on PATH (Node.js 20+ required)" >&2; exit 1; }

cd "$UI_DIR"
if [[ ! -d node_modules ]]; then
  echo "==> installing UI dependencies (npm ci)"
  npm ci
fi
echo "==> building single-file bundle"
npm run build

echo "done: src/IdNet.Client.Core/Web/static/index.html regenerated — commit it together with your Web/ui changes."
