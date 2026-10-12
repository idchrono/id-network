#!/usr/bin/env bash
# Regenerate BOTH web UI single-file bundles (React + Vite sources -> committed static files):
#   src/IdNet.Client.Core/Web/ui -> src/IdNet.Client.Core/Web/static/index.html (one self-contained file,
#     embedded into every client binary by the csproj's Web/static/** EmbeddedResource glob)
#   src/IdNet.Server/Web/ui      -> src/IdNet.Server/Web/static/{index,join,downloads}.html (three
#     self-contained files — admin SPA, join page, downloads index — served/embedded flat by the server)
# Needs Node.js 20+ with npm; dotnet builds (scripts/build.sh) never need Node — they embed/serve the
# already-generated files. Run this after ANY change under either Web/ui and commit the regenerated
# static files together with the source changes, otherwise binaries keep shipping the old UI.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

command -v npm >/dev/null || { echo "error: 'npm' not found on PATH (Node.js 20+ required)" >&2; exit 1; }

for UI_DIR in "$REPO_ROOT/src/IdNet.Client.Core/Web/ui" "$REPO_ROOT/src/IdNet.Server/Web/ui"; do
  cd "$UI_DIR"
  if [[ ! -d node_modules ]]; then
    echo "==> installing UI dependencies (npm ci)"
    npm ci
  fi
  echo "==> building single-file bundle(s) in $UI_DIR"
  npm run build
done

echo "done: src/IdNet.Client.Core/Web/static/index.html and src/IdNet.Server/Web/static/{index,join,downloads}.html regenerated — commit them together with your Web/ui changes."
