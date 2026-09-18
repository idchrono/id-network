#!/usr/bin/env bash
# Run the idnet coordination + relay server (typically on a VPS with a public IP).
# Turnkey: builds once, ensures a network PSK exists, then runs in the foreground with the
# web UI enabled (clients are added/revoked there — the admin code is printed on startup).
#
#   ./scripts/run-server.sh [--tcp PORT] [--udp PORT] [--psk-file PATH] [--data DIR] [--web [PORT]] [-h|--help]
#
# Network secret resolution (first match wins):
#   1) env IDNET_PSK_HEX            — explicit hex string, highest priority
#   2) --psk-file / ./idnet-psk.hex — a file whose CONTENT is an ASCII-hex PSK
#   3) auto-generated into ./idnet-psk.hex (chmod 600) on first run
# The PSK serves LEGACY default-network clients and the built-in exit node, and is that network's authorization
# + stealth key. New clients join by their node key (minted in the web UI) — no manual distribution.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-$(command -v dotnet || true)}"
PSK_FILE="$REPO_ROOT/idnet-psk.hex"
TCP_PORT=7443
UDP_PORT=7443
DATA_DIR=""
WEB_ARGS=()

usage() { sed -n '2,13p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    --tcp)      TCP_PORT="$2"; shift 2 ;;
    --udp)      UDP_PORT="$2"; shift 2 ;;
    --psk-file) PSK_FILE="$2"; shift 2 ;;
    --data)     DATA_DIR="$2"; shift 2 ;;
    --web)      if [[ "${2:-}" =~ ^[0-9]+$ ]]; then WEB_ARGS=(--web "$2"); shift 2; else WEB_ARGS=(--web); shift; fi ;;
    -h|--help)  usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

[[ -n "$DOTNET" ]] || { echo "error: 'dotnet' not found on PATH (set DOTNET=/path/to/dotnet)" >&2; exit 1; }
cd "$REPO_ROOT"

# --- resolve the network PSK as a hex string -----------------------------------------
if [[ -n "${IDNET_PSK_HEX:-}" ]]; then
  PSK_HEX="$IDNET_PSK_HEX"
else
  if [[ ! -s "$PSK_FILE" ]]; then
    echo "no PSK found — generating a new one at $PSK_FILE (keep it secret!)" >&2
    umask 077
    openssl rand -hex 32 > "$PSK_FILE"
  fi
  PSK_HEX="$(tr -d '[:space:]' < "$PSK_FILE")"   # file content is ASCII hex; strip newlines
fi

[[ "$PSK_HEX" =~ ^[0-9a-fA-F]+$ && $(( ${#PSK_HEX} % 2 )) -eq 0 ]] \
  || { echo "error: PSK must be an even-length hex string (got '${PSK_HEX:0:4}…')" >&2; exit 1; }

echo "== building idnet-server =="
"$DOTNET" build src/IdNet.Server -c Release --nologo -v quiet

# Web UI on by default in dev (clients are added/revoked there; --web with no port = 8787).
[[ ${#WEB_ARGS[@]} -gt 0 ]] || WEB_ARGS=(--web)

cat <<EOF

== starting server ==
  control TCP :$TCP_PORT   data UDP :$UDP_PORT   (open BOTH in your firewall)

add a client: open the web ui (address + admin code printed below), "Add device",
  copy the generated config to the device and run there:  idnet-desktop --config <file>
legacy clients (shared PSK, default network only):
  ./scripts/join-mesh.sh --server <this-host-public-ip-or-dns> --tcp-port $TCP_PORT --udp-port $UDP_PORT
  # and copy this host's idnet-psk.hex to that machine, or export the same IDNET_PSK_HEX

Ctrl+C to stop.
EOF

exec "$DOTNET" run --project src/IdNet.Server -c Release --no-build \
     -- serve --tcp "$TCP_PORT" --udp "$UDP_PORT" --psk-hex "$PSK_HEX" ${DATA_DIR:+"--data" "$DATA_DIR"} "${WEB_ARGS[@]}"
