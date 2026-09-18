#!/usr/bin/env bash
# Join an idnet mesh from a Linux host (LEGACY shared-PSK flow): writes a one-off client config
# (server + ports + the shared PSK, no node key) and runs the desktop client on it — the client
# keeps using its local keypair (~/.config/idnet/key.json). Needs privileges to create the TUN
# device (root or CAP_NET_ADMIN).
#
#   ./scripts/join-mesh.sh --server HOST [--tcp-port PORT] [--udp-port PORT] [--no-web] [-h|--help]
#
# The network PSK MUST match the server's default network. Provide it via env IDNET_PSK_HEX, or
# copy the server host's idnet-psk.hex next to this repo (the script reads ./idnet-psk.hex). It is
# NOT auto-generated here — a fresh secret would not match the mesh.
#
# NEW clients (plan SPLIT): generate a per-client config in the server's web UI ("Add device") and
# run `idnet-desktop --config <file>` instead — no PSK/key distribution, no local keypair needed.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-$(command -v dotnet || true)}"
PSK_FILE="$REPO_ROOT/idnet-psk.hex"
SERVER=""
TCP_PORT=7443
UDP_PORT=7443
WEB_PORT=8788
NO_WEB=false

usage() { sed -n '2,14p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    --server)   SERVER="$2"; shift 2 ;;
    --tcp-port) TCP_PORT="$2"; shift 2 ;;
    --udp-port) UDP_PORT="$2"; shift 2 ;;
    --no-web)   NO_WEB=true; shift ;;
    -h|--help)  usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

[[ -n "$DOTNET" ]] || { echo "error: 'dotnet' not found on PATH (set DOTNET=/path/to/dotnet)" >&2; exit 1; }
[[ -n "$SERVER" ]] || { echo "error: --server <host> is required" >&2; usage; exit 2; }

# --- resolve the PSK hex (must match the server) -------------------------------------
if [[ -z "${IDNET_PSK_HEX:-}" ]]; then
  if [[ ! -s "$PSK_FILE" ]]; then
    echo "error: no network secret. Copy idnet-psk.hex from the server to $PSK_FILE," >&2
    echo "       or export IDNET_PSK_HEX=<hex>. (Not auto-generated — it must match the mesh.)" >&2
    exit 1
  fi
  PSK_HEX="$(tr -d '[:space:]' < "$PSK_FILE")"
else
  PSK_HEX="$IDNET_PSK_HEX"
fi

# --- privilege helper -----------------------------------------------------------------
if [[ "$(id -u)" == "0" ]]; then SUDO=""; elif command -v sudo >/dev/null; then SUDO="sudo"; else
  echo "error: need root or sudo to create the TUN device." >&2; exit 1; fi

cd "$REPO_ROOT"
echo "== building idnet-desktop (client) =="
"$DOTNET" build src/IdNet.Desktop -c Release --nologo -v quiet

# --- one-off config (credential: server + ports + shared PSK) -------------------------
CONFIG_FILE="$(mktemp "${TMPDIR:-/tmp}/idnet-node.XXXXXX")"
trap 'rm -f "$CONFIG_FILE"' EXIT
umask 077
cat > "$CONFIG_FILE" <<EOF
{
  "server": "$SERVER",
  "tcpPort": $TCP_PORT,
  "udpPort": $UDP_PORT,
  "pskHex": "$PSK_HEX"
}
EOF

WEB_ARGS=(--web "$WEB_PORT")
$NO_WEB && WEB_ARGS=(--web off)

cat <<EOF

== joining mesh at ${SERVER}:${TCP_PORT} ==
  data UDP :${UDP_PORT}   interface: idnetN = <assigned>/16
  identity : local keypair at $HOME/.config/idnet/key.json (legacy mode; created on first join)
Ctrl+C to leave the mesh.
$( [[ "$NO_WEB" == false ]] && echo "local web ui: http://127.0.0.1:$WEB_PORT (token printed above/below)" || true )
(Advanced: instead of sudo you can 'setcap cap_net_admin+ep' a published binary and run it unprivileged.)

EOF

# Bring up with elevated privileges; keep the caller's HOME so the local keypair and profiles
# stay user-owned (not under /root), and pass the one-off config through.
$SUDO env HOME="$HOME" "$DOTNET" run \
    --project src/IdNet.Desktop -c Release --no-build -- \
    --config "$CONFIG_FILE" "${WEB_ARGS[@]}"
