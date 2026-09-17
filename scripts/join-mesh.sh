#!/usr/bin/env bash
# Join an idnet mesh from a Linux host (LEGACY shared-PSK flow): create/load this node's keypair
# and bring up the TUN interface. Needs privileges to create the TUN device (root or CAP_NET_ADMIN).
#
#   ./scripts/join-mesh.sh --server HOST [--tcp-port PORT] [--udp-port PORT] [--key PATH] [-h|--help]
#
# The network PSK MUST match the server's default network. Provide it via env IDNET_PSK_HEX, or
# copy the server host's idnet-psk.hex next to this repo (the script reads ./idnet-psk.hex). It is
# NOT auto-generated here — a fresh secret would not match the mesh.
#
# NEW clients (plan SPLIT): generate a per-client config in the server's web UI ("Add device") and
# run `idnet up --config <file>` instead — no PSK/key distribution, no local keypair needed.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-$(command -v dotnet || true)}"
PSK_FILE="$REPO_ROOT/idnet-psk.hex"
KEY_PATH="${HOME}/.config/idnet/key.json"
SERVER=""
TCP_PORT=7443
UDP_PORT=7443

usage() { sed -n '2,10p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    --server)   SERVER="$2"; shift 2 ;;
    --tcp-port) TCP_PORT="$2"; shift 2 ;;
    --udp-port) UDP_PORT="$2"; shift 2 ;;
    --key)      KEY_PATH="$2"; shift 2 ;;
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
echo "== building idnet (client) =="
"$DOTNET" build src/IdNet.Client -c Release --nologo -v quiet

# Create/load the keypair as the CURRENT user so it lives in $HOME and stays user-owned.
echo "== ensuring this node's identity (keypair, legacy) =="
"$DOTNET" run --project src/IdNet.Client -c Release --no-build -- init || true

cat <<EOF

== joining mesh at ${SERVER}:${TCP_PORT} ==
  data UDP :${UDP_PORT}   interface: idnetN = <assigned>/16
Ctrl+C to leave the mesh.
(Advanced: instead of sudo you can 'setcap cap_net_admin+ep' a published binary and run it unprivileged.)

EOF

# Bring up with elevated privileges; pass PSK + absolute dotnet path through sudo's env,
# and point --key at the user-owned keypair so root doesn't create one under /root.
$SUDO env IDNET_PSK_HEX="$PSK_HEX" "$DOTNET" run \
    --project src/IdNet.Client -c Release --no-build -- \
    up --server "$SERVER" --tcp-port "$TCP_PORT" --udp-port "$UDP_PORT" --key "$KEY_PATH"
