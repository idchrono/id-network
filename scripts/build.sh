#!/usr/bin/env bash
# Build ONE standalone idnet binary (used for BOTH server and client via subcommands) for Linux.
# Output is self-contained single-file — no .NET install needed on target.
# Output is self-contained single-file named simply ./artifacts/idnet. The build version (YYYY.MM.DD.HHMMSS)
# is stamped inside the binary via InformationalVersion, not in the file name.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-$(command -v dotnet || true)}"
PROJ="src/IdNet.Cli/IdNet.Cli.csproj"   # single project: server + client in one executable
CONFIG="Release"
OUT="$REPO_ROOT/artifacts"
VERSION=""                 # computed below if unset
SELF_CONTAINED=true        # default: fully standalone binary
TRIM=false                 # optional size reduction (see caveat)
RID="${RUNTIME_ID:-}"      # target platform; auto-detected when empty

usage() {
  cat <<'USAGE'
Build a single self-contained idnet binary into ./artifacts/.
The same file runs as server (`idnet serve`) or client (`idnet up`). Linux only.

Usage: scripts/build.sh [options]
  --framework-dependent   Emit portable (smaller) output that needs .NET installed on the host.
  -r, --runtime RID       Target runtime identifier (default auto-detected for this machine).
  --trim                  IL-trim to shrink the binary (CAUTION: verify at runtime; JSON/crypto may need testing).
  --out DIR               Output directory (default ./artifacts).
  --version V             Pin the version string instead of using the current date.
  -h, --help              Show this help.

Output file: ./artifacts/idnet  (version is stamped inside via InformationalVersion; precedence --version > $BUILD_VERSION env > $(date +%Y.%m.%d.%H%M%S))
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

VERSION="${VERSION:-${BUILD_VERSION:-$(date +%Y.%m.%d.%H%M%S)}}"

# Auto-detect a Linux RID when self-contained and none was given.
if [[ -z "$RID" ]]; then
  case "$(uname -m)" in
    x86_64|amd64) RID="linux-x64" ;;
    aarch64|arm64) RID="linux-arm64" ;;
    *) echo "error: cannot auto-detect runtime id for '$(uname -m)'; pass --runtime <RID>" >&2; exit 1 ;;
  esac
fi

# Final artifact is named simply `idnet` (the apphost name from AssemblyName). The build version is still
# stamped inside the binary via InformationalVersion; it just isn't part of the file name.

extra=()
if [[ "$SELF_CONTAINED" == true ]]; then
  extra+=(--self-contained -r "$RID" \
          -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true)
  [[ "$TRIM" == true ]] && extra+=(-p:PublishTrimmed=true)
else
  extra+=(--no-self-contained)
fi

echo "==> publishing $PROJ -> ${OUT}/idnet (v${VERSION})"
# Version lives in InformationalVersion; we avoid -p:Version because its HHMMSS part exceeds the UInt16
# limit enforced on AssemblyVersion/FileVersion. IncludeSourceRevisionInInformationalVersion=false keeps the
# string EXACTLY YYYY.MM.DD.HHMMSS (no +<gitsha> suffix). DebugType=none drops .pdb files.
"$DOTNET" publish "$PROJ" -c "$CONFIG" -o "$OUT" --nologo \
  -p:InformationalVersion="$VERSION" \
  -p:IncludeSourceRevisionInInformationalVersion=false \
  -p:DebugType=none \
  "${extra[@]}"

echo "done."
if [[ "$SELF_CONTAINED" == true ]]; then echo "standalone binary (no .NET required on target):"; else echo "portable binary (.NET runtime required on target):"; fi
echo "  $OUT/idnet"
echo "run:   $OUT/idnet serve --help | up --server HOST ..."
