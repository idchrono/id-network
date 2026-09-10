#!/usr/bin/env bash
# Build standalone, dependency-free binaries for the idnet server and node/client.
# Output is self-contained (bundles the .NET runtime) single-file executables — no .NET install needed on target.
# Version format: YYYY.MM.DD.HHMMSS  (e.g. 2026.09.10.183745), identical for both binaries of one run.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-$(command -v dotnet || true)}"
CONFIG="Release"
OUT="$REPO_ROOT/artifacts"
VERSION=""                 # computed below if unset
SELF_CONTAINED=true        # default: fully standalone binaries
TRIM=false                 # optional size reduction (see caveat in usage)
RID="${RUNTIME_ID:-}"      # target platform; auto-detected when empty

usage() {
  cat <<'USAGE'
Build self-contained idnet server + client into ./artifacts/.

Usage: scripts/build.sh [options]
  --framework-dependent   Emit portable (smaller) output that needs .NET installed on the host.
  -r, --runtime RID       Target runtime identifier (default auto-detected for Linux).
  --trim                  IL-trim to shrink binaries (CAUTION: verify at runtime; JSON/crypto may need testing).
  --out DIR               Output directory (default ./artifacts).
  --version V             Pin the version string instead of using the current date.
  -h, --help              Show this help.

Version precedence: --version > $BUILD_VERSION env > $(date +%Y.%m.%d.%H%M%S) at run time.
USAGE
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --framework-dependent) SELF_CONTAINED=false; shift ;;
    -r|--runtime)          RID="$2"; shift 2 ;;
    --trim)                TRIM=true; shift ;;
    --out)                 OUT="$2"; shift 2 ;;
    --version)             VERSION="$2"; shift 2 ;;
    -h|--help)             usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

[[ -n "$DOTNET" ]] || { echo "error: 'dotnet' not found on PATH (set DOTNET=/path/to/dotnet)" >&2; exit 1; }
cd "$REPO_ROOT"

# Date-based version, overridable via BUILD_VERSION / --version for reproducible builds.
VERSION="${VERSION:-${BUILD_VERSION:-$(date +%Y.%m.%d.%H%M%S)}}"

# Auto-detect a Linux RID when self-contained and none was given.
if [[ "$SELF_CONTAINED" == true && -z "$RID" ]]; then
  case "$(uname -m)" in
    x86_64|amd64) RID="linux-x64" ;;
    aarch64|arm64) RID="linux-arm64" ;;
    *) echo "error: cannot auto-detect runtime id for '$(uname -m)'; pass --runtime <RID>" >&2; exit 1 ;;
  esac
fi

publish() { # $1 = project dir, $2 = output subdir name, $3 = executable/assembly name
  local proj="$1" dest="$OUT/$2" asmname="$3" extra=()
  local default_asm="${proj##*/}"   # e.g. IdNet.Server (the emitted apphost file name)
  if [[ "$SELF_CONTAINED" == true ]]; then
    extra+=(--self-contained -r "$RID" \
            -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true)
    [[ "$TRIM" == true ]] && extra+=(-p:PublishTrimmed=true)
  else
    extra+=(--no-self-contained)
  fi

  echo "==> publishing $proj -> ${dest}/${asmname} (v${VERSION}${SELF_CONTAINED:+, self-contained/$RID})"
  # Version lives in InformationalVersion; we avoid -p:Version because its HHMMSS part exceeds the
  # UInt16 limit enforced on AssemblyVersion/FileVersion. IncludeSourceRevisionInInformationalVersion=false
  # keeps the string EXACTLY YYYY.MM.DD.HHMMSS (no +<gitsha> suffix). DebugType=none drops .pdb files.
  "$DOTNET" publish "$proj" -c "$CONFIG" -o "$dest" --nologo \
    -p:InformationalVersion="$VERSION" \
    -p:IncludeSourceRevisionInInformationalVersion=false \
    -p:DebugType=none \
    "${extra[@]}"

  # Rename the emitted apphost to a clean lowercase name (AssemblyName can't be set globally — it would
  # leak into referenced projects and cause an "ambiguous project name" restore error).
  [[ -f "$dest/$default_asm" ]] && mv -f "$dest/$default_asm" "$dest/$asmname"
}

publish src/IdNet.Server server idnet-server
publish src/IdNet.Node   node   idnet-node

echo "done. version ${VERSION}"
if [[ "$SELF_CONTAINED" == true ]]; then
  echo "standalone binaries (no .NET required on target):"
else
  echo "portable binaries (.NET runtime required on target):"
fi
echo "  server -> $OUT/server/idnet-server"
echo "  client -> $OUT/node/idnet-node"
