#!/usr/bin/env bash
# Install idnet as a systemd service on Debian/Ubuntu (and other systemd distros).
# The SAME binary serves either role; pick one with the first argument:
#   scripts/install-service.sh server [options]     coordination + relay server (VPS)
#   scripts/install-service.sh client --server HOST [options]    mesh node agent (needs CAP_NET_ADMIN)
#
# It installs the binary, writes a unit under /etc/systemd/system/, enables and starts it.
# Re-running updates the service in place. Use --dry-run to preview without touching the system.

set -euo pipefail

ROLE=""
BIN="${IDNET_BIN:-}"                 # path to a built idnet; default ./artifacts/idnet (built if missing)
PREFIX="/usr/local/bin"              # where the binary is installed
UNIT=""                              # unit name; defaults per role: idnet-server | idnet-node
RUN_AS=""                            # service user; server default 'idnet', client default 'root'

# Server options
TCP_PORT=7443
UDP_PORT=7443
PSK_FILE=""                          # PSK file the service reads (default /etc/idnet/psk.hex)

# Client options
SERVER_HOST=""
CLIENT_TCP_PORT=7443
CLIENT_UDP_PORT=7443
KEY_PATH="/var/lib/idnet/key.json"   # node keypair, created via `idnet init` if absent
EXIT_NODE=false                      # client acts as an internet exit gateway (forwards + NATs peer traffic)
FULL_TUNNEL_CLIENT=false             # client routes ALL its own traffic through the mesh's advertised exit

DRY_RUN=false
REMOVE=false
PURGE_DATA=false                     # with --remove: also delete /etc/idnet secret + client state

usage() { sed -n '2,10p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; cat <<'USAGE'

Options (both roles):
  --bin PATH        built idnet binary (default ./artifacts/idnet; runs scripts/build.sh if absent)
  --prefix DIR      install dir for the binary (default /usr/local/bin)
  --unit NAME       systemd unit name (default: idnet-server | idnet-node)
  --run-as USER     service account (server default 'idnet', client default 'root')
  -n, --dry-run     print what would happen; make no changes and need no root
      --remove      stop/disable/remove the unit (add --purge-data to also delete secrets/state)
      --purge-data  with --remove: delete /etc/idnet and client keypair too
Server options:
  --tcp PORT        control TCP port (default 7443)
  --udp PORT        data UDP port (default 7443)
Client options:
  --server HOST     coordination server host to join (REQUIRED for the client role)
  --tcp-port PORT   that server's control port (default 7443)
  --udp-port PORT   that server's data/UDP port (default 7443)
  --key PATH        node keypair path (default /var/lib/idnet/key.json; created if missing)
  --exit-node       act as an internet exit gateway: enables IP forwarding + MASQUERADE so other members can reach the web through it (server role embeds the gateway in `serve`; runs as root)
  --full-tunnel     route ALL of this host's traffic through the mesh's advertised exit node (needs one present)

PSK: both roles read the shared network secret from a file via IDNET_PSK_FILE. The installer uses
/etc/idnet/psk.hex by default — for 'server' it generates one if absent, for 'client' you must copy
the server's secret there (or pass --psk-file). It is never auto-generated on the client side.

Examples:
  sudo scripts/install-service.sh server
  sudo scripts/install-service.sh client --server vps.example.com
  # exit gateway on the VPS, and a full-tunnel member elsewhere:
  sudo scripts/install-service.sh client --server vps.example.com --exit-node      # on the egress host
  sudo scripts/install-service.sh client --server vps.example.com --full-tunnel    # on a tunneling member
  sudo scripts/install-service.sh server --exit-node                               # VPS: coordination + internet exit in one process
USAGE
}

# ---- argument parsing --------------------------------------------------------------
[[ $# -gt 0 ]] || { usage; exit 2; }
case "$1" in
  server|client) ROLE="$1"; shift ;;
  -h|--help)     usage; exit 0 ;;
  *) echo "first argument must be 'server' or 'client'" >&2; usage; exit 2 ;;
esac

while [[ $# -gt 0 ]]; do
  case "$1" in
    --bin)        BIN="$2"; shift 2 ;;
    --prefix)     PREFIX="$2"; shift 2 ;;
    --unit)       UNIT="$2"; shift 2 ;;
    --run-as)     RUN_AS="$2"; shift 2 ;;
    -n|--dry-run) DRY_RUN=true; shift ;;
    --remove)     REMOVE=true; shift ;;
    --purge-data) PURGE_DATA=true; shift ;;
    --tcp)        TCP_PORT="$2"; shift 2 ;;
    --udp)        UDP_PORT="$2"; shift 2 ;;
    --psk-file)   PSK_FILE="$2"; shift 2 ;;
    --server)     SERVER_HOST="$2"; shift 2 ;;
    --tcp-port)   CLIENT_TCP_PORT="$2"; shift 2 ;;
    --udp-port)   CLIENT_UDP_PORT="$2"; shift 2 ;;
    --key)        KEY_PATH="$2"; shift 2 ;;
    --exit-node)   EXIT_NODE=true; shift ;;
    --full-tunnel) FULL_TUNNEL_CLIENT=true; shift ;;
    -h|--help)    usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

# ---- role defaults -----------------------------------------------------------------
[[ "$ROLE" == server ]] && UNIT="${UNIT:-idnet-server}" || UNIT="${UNIT:-idnet-node}"
RUN_AS="${RUN_AS:-$([[ "$ROLE" == server ]] && echo idnet || echo root)}"
PSK_FILE="${PSK_FILE:-/etc/idnet/psk.hex}"

INSTALLED_BIN="$PREFIX/idnet"
UNIT_PATH="/etc/systemd/system/${UNIT}.service"
[[ "$ROLE" == client ]] && MODULES_LOAD=/etc/modules-load.d/idnet.conf || MODULES_LOAD=""

# ---- helpers -----------------------------------------------------------------------
run() { if $DRY_RUN; then echo "+ $*"; else "$@"; fi; }   # guarded argv command (systemctl, cp, mkdir, ...)

require_root() { [[ "$(id -u)" == "0" ]] || { echo "error: must run as root (use sudo), or --dry-run to preview." >&2; exit 1; }; }
[[ "$DRY_RUN" == true ]] || require_root

# Resolve a usable binary path, building it if necessary and possible.
resolve_binary() {
  [[ -n "$BIN" && ! -f "$BIN" ]] && { echo "error: --bin '$BIN' not found." >&2; exit 1; }
  if [[ -z "$BIN" ]]; then
    local repo_root candidate default="./artifacts/idnet"
    repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
    for candidate in "./artifacts/idnet" "$repo_root/artifacts/idnet"; do [[ -f "$candidate" ]] && { BIN="$candidate"; break; }; done
  fi
  if [[ ! -f "$BIN" ]]; then
    command -v dotnet >/dev/null || { echo "error: no idnet binary found and 'dotnet' not present to build one. Pass --bin PATH." >&2; exit 1; }
    echo "== building idnet (no prebuilt binary) =="
    "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/build.sh" >/dev/null
    BIN="${BIN:-./artifacts/idnet}"
  fi
}

ensure_user() { # create the dedicated service account if it does not exist and we are not root-only
  [[ "$RUN_AS" == "root" ]] && return 0
  id -u "$RUN_AS" >/dev/null 2>&1 || run useradd --system --no-create-home --shell /usr/sbin/nologin "$RUN_AS"
}

# ---- remove path -------------------------------------------------------------------
if $REMOVE; then
  echo "== removing ${UNIT}.service =="
  if ! $DRY_RUN && systemctl list-unit-files "${UNIT}.service" >/dev/null 2>&1; then :; fi
  run systemctl disable --now "$UNIT.service" || true
  run rm -f "$UNIT_PATH"
  [[ -n "$MODULES_LOAD" ]] && run rm -f "$MODULES_LOAD"
  if $PURGE_DATA; then
    echo "--purge-data: deleting /etc/idnet and client state under /var/lib/idnet"
    run rm -rf /etc/idnet /var/lib/idnet
  else
    echo "(kept /etc/idnet secret and keypair — pass --purge-data to delete them)"
  fi
  run systemctl daemon-reload
  echo "removed."
  exit 0
fi

# ---- install path ------------------------------------------------------------------
resolve_binary
[[ "$ROLE" == client && -z "$SERVER_HOST" ]] && { echo "error: 'client' role requires --server <host>." >&2; usage; exit 2; }

echo "== installing idnet ($ROLE) =="
run mkdir -p "$PREFIX"
if ! $DRY_RUN; then install -m 0755 "$BIN" "$INSTALLED_BIN"; else echo "+ install -m 0755 '$BIN' '$INSTALLED_BIN'"; fi

ensure_user

# Shared secret file (mode 600, owned by the service account).
run mkdir -p "$(dirname "$PSK_FILE")"
if [[ ! -e "$PSK_FILE" ]]; then
  if [[ "$ROLE" == server ]]; then
    echo "no PSK at $PSK_FILE — generating a new one (keep it secret; copy to every client)" >&2
    if $DRY_RUN; then echo "+ openssl rand -hex 32 > '$PSK_FILE'"; else umask 077; openssl rand -hex 32 > "$PSK_FILE"; fi
  else
    echo "error: PSK file '$PSK_FILE' not found. Copy the server's secret there (or pass --psk-file)." >&2
    exit 1
  fi
fi

# Client keypair persistence.
if [[ "$ROLE" == client ]]; then
  run mkdir -p "$(dirname "$KEY_PATH")"
  if $DRY_RUN; then echo "+ '$INSTALLED_BIN' init --key '$KEY_PATH'   (only if missing)"
  elif [[ ! -f "$KEY_PATH" ]]; then "$INSTALLED_BIN" init --key "$KEY_PATH"; fi
fi

# Exit gateway duty (any role): persist IP forwarding so it survives reboot even before the service starts.
if $EXIT_NODE; then
  echo "-- enabling IPv4 forwarding for exit-gateway duty (/etc/sysctl.d/90-idnet.conf)"
  if ! $DRY_RUN; then printf 'net.ipv4.ip_forward=1\n' > /etc/sysctl.d/90-idnet.conf && sysctl -w net.ipv4.ip_forward=1 >/dev/null 2>&1 || true; else echo "+ write /etc/sysctl.d/90-idnet.conf -> net.ipv4.ip_forward=1"; fi
fi

# Ownership: service account reads its secret/key.
if [[ "$(id -u)" == "0" && "$DRY_RUN" != true ]]; then
  chown "$RUN_AS":"$(id -gn "$RUN_AS")" "$PSK_FILE" 2>/dev/null || chmod 644 "$PSK_FILE"
  chmod 600 "$PSK_FILE"
  [[ "$ROLE" == client && -f "$(dirname "$KEY_PATH")" ]] && chown -R "$RUN_AS":"$(id -gn "$RUN_AS")" "$(dirname "$KEY_PATH")" 2>/dev/null || true
fi

# ---- unit file ---------------------------------------------------------------------
# Client role extras.
CLIENT_EXTRA_FLAGS=""
$EXIT_NODE && CLIENT_EXTRA_FLAGS+=" --as-gateway"
$FULL_TUNNEL_CLIENT && CLIENT_EXTRA_FLAGS+=" --full-tunnel"

# Server-as-exit-node: `serve --exit-node` embeds the gateway (TUN + NAT) in the server process, which needs root.
SERVER_EXTRA_FLAGS=""
if [[ "$ROLE" == server ]] && $EXIT_NODE; then SERVER_EXTRA_FLAGS=" --exit-node"; RUN_AS=root; fi

GW_PRE=""   # exit gateway: enable forwarding + idempotent NAT/forward rules before the agent starts
if $EXIT_NODE; then
  GW_PRE="ExecStartPre=/bin/sh -c 'sysctl -w net.ipv4.ip_forward=1 >/dev/null 2>&1 || true; iptables -t nat -N IDNET 2>/dev/null; iptables -t nat -F IDNET; iptables -t nat -A IDNET -s 100.64.0.0/16 -j MASQUERADE; iptables -t nat -C POSTROUTING -g IDNET 2>/dev/null || iptables -t nat -A POSTROUTING -g IDNET; iptables -N IDFWD 2>/dev/null; iptables -F IDFWD; iptables -A IDFWD -s 100.64.0.0/16 -j ACCEPT; iptables -A IDFWD -d 100.64.0.0/16 -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT; iptables -C FORWARD -g IDFWD 2>/dev/null || iptables -A FORWARD -g IDFWD'"
fi

FT_POST=""   # full tunnel: remove policy-routing rules on stop/crash (belt-and-suspenders with the CLI's own teardown)
$FULL_TUNNEL_CLIENT && FT_POST="ExecStopPost=${INSTALLED_BIN} cleanup-routing"

if [[ "$ROLE" == server ]]; then
  read -r -d '' UNIT_CONTENT <<EOF || true
[Unit]
Description=idnet coordination + relay server
Wants=network-online.target
After=network-online.target

[Service]
Type=simple
ExecStart=${INSTALLED_BIN} serve --tcp ${TCP_PORT} --udp ${UDP_PORT} --psk-file ${PSK_FILE}${SERVER_EXTRA_FLAGS}
Restart=always
RestartSec=2
User=${RUN_AS}
Group=$(id -gn "$RUN_AS" 2>/dev/null || echo nobody)
NoNewPrivileges=true
ProtectSystem=full
ProtectHome=true
# The CLI handles Ctrl+C (SIGINT); ask systemd to send SIGINT so shutdown is graceful.
KillSignal=SIGINT
TimeoutStopSec=10

[Install]
WantedBy=multi-user.target
EOF
else
  read -r -d '' UNIT_CONTENT <<EOF || true
[Unit]
Description=idnet mesh node agent
Wants=network-online.target
After=network-online.target network.target

[Service]
Type=simple
ExecStart=${INSTALLED_BIN} up --server ${SERVER_HOST} --tcp-port ${CLIENT_TCP_PORT} --udp-port ${CLIENT_UDP_PORT} --key ${KEY_PATH}${CLIENT_EXTRA_FLAGS}
Environment=IDNET_PSK_FILE=${PSK_FILE}
Restart=always
RestartSec=3
User=${RUN_AS}
Group=$(id -gn "$RUN_AS" 2>/dev/null || echo root)
# The agent creates a TUN device and edits routes (needs CAP_NET_ADMIN). Running as root is the simple,
# correct default. To run unprivileged instead, set User= to a non-root account and uncomment:
#   AmbientCapabilities=CAP_NET_ADMIN
${GW_PRE}
KillSignal=SIGINT
TimeoutStopSec=10
${FT_POST}

[Install]
WantedBy=multi-user.target
EOF
fi

echo "-- writing $UNIT_PATH"
if $DRY_RUN; then printf '%s\n' "$UNIT_CONTENT" | sed 's/^/    /'; else printf '%s\n' "$UNIT_CONTENT" > "$UNIT_PATH"; fi

# Load the tun module at boot (client only).
if [[ -n "$MODULES_LOAD" ]]; then
  echo "-- ensuring $MODULES_LOAD loads the 'tun' module at boot"
  if ! $DRY_RUN; then printf 'tun\n' > "$MODULES_LOAD"; else echo "+ write '$MODULES_LOAD' -> tun"; fi
fi

run systemctl daemon-reload
run systemctl enable --now "$UNIT.service"
# restart (not just start) so re-installs pick up the new binary/unit even if already running.
if ! $DRY_RUN && systemctl is-active --quiet "$UNIT.service"; then run systemctl restart "$UNIT.service"; fi

echo "done."
cat <<EOF

  status : systemctl status ${UNIT}.service
  logs   : journalctl -u ${UNIT}.service -f
  stop   : sudo systemctl stop ${UNIT}.service
  remove : sudo $0 ${ROLE} --remove
$( [[ "$ROLE" == server ]] && echo "  NOTE: open TCP/UDP ${TCP_PORT}/${UDP_PORT} in your firewall, and copy ${PSK_FILE} to every client." )
EOF
