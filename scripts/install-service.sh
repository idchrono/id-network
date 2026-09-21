#!/usr/bin/env bash
# Install idnet as a systemd service on Debian/Ubuntu (and other systemd distros).
# Pick the role with the first argument (each installs its own binary):
#   scripts/install-service.sh server [options]     coordination + relay server (VPS)      -> idnet-server
#   scripts/install-service.sh desktop --config FILE|URL [options]   the Linux mesh client as a headless service
#                                                                    (web UI + tunnel; needs CAP_NET_ADMIN)
#
# It installs the binary, writes a unit under /etc/systemd/system/, enables and starts it.
# Re-running updates the service in place. Use --dry-run to preview without touching the system.

set -euo pipefail

ROLE=""
BIN="${IDNET_BIN:-}"                 # explicit binary override; default per role: ./artifacts/idnet-server | ./artifacts/idnet-desktop (built if missing)
PREFIX="/usr/local/bin"              # where the binary is installed
UNIT=""                              # unit name; defaults per role: idnet-server | idnet-desktop
RUN_AS=""                            # service user; server default 'idnet', desktop default 'root'

# Server options
TCP_PORT=7443
UDP_PORT=7443
PSK_FILE=""                          # PSK file the service reads (default /etc/idnet/psk.hex)
DATA_DIR=""                          # server data dir for networks.json + clients.json (default /var/lib/idnet)
WEB_PORT=""                          # web UI port; empty = enabled on the role default (server 8787, desktop 8788); "off" = disabled
WEB_HOST=""                          # web UI bind address (default 127.0.0.1; honored by server + desktop roles)
WEB_TOKEN=""                         # admin/UI code; empty = generated + printed to the journal on start

# Desktop options
CLIENT_CONFIG=""                     # web-UI-generated client config (carries the device key + network PSK)
EXIT_NODE=false                      # server acts as an internet exit gateway (embedded gateway node)
FULL_TUNNEL_CLIENT=false             # desktop routes ALL its own traffic through the mesh's advertised exit
DNS_UPSTREAMS=()                     # upstream DNS resolvers for foreign-name forwarding (server only)
DNS_FORWARD=""                       # forwarding mode: direct | tunnel (server only)

DRY_RUN=false
REMOVE=false
PURGE_DATA=false                     # with --remove: also delete /etc/idnet secret + client state

usage() { sed -n '2,9p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; cat <<'USAGE'

Options (all roles):
  --bin PATH        built idnet binary (default per role: ./artifacts/idnet-server | ./artifacts/idnet-desktop; runs scripts/build.sh if absent)
  --prefix DIR      install dir for the binary (default /usr/local/bin)
  --unit NAME       systemd unit name (default: idnet-server | idnet-desktop)
  --run-as USER     service account (server default 'idnet', desktop default 'root')
  -n, --dry-run     print what would happen; make no changes and need no root
      --remove      stop/disable/remove the unit (add --purge-data to also delete secrets/state)
      --purge-data  with --remove: delete /etc/idnet and client state too
  --web [PORT]      embedded web UI (server + desktop roles; default: on, bound to 127.0.0.1,
                    port 8787 for the server / 8788 for the desktop); --web off disables it
  --web-host HOST   web UI bind address (default 127.0.0.1; reach it from elsewhere via SSH tunnel)
  --web-token CODE  admin/UI code (default: generated and printed to the journal on start)
Server options:
  --tcp PORT        control TCP port (default 7443)
  --udp PORT        data UDP port (default 7443)
  --data DIR        data dir for networks.json + clients.json (default /var/lib/idnet)
  --psk-file PATH   the default network's PSK file (the built-in exit node registers into it)
                    (default /etc/idnet/psk.hex; generated if absent)
  --exit-node       the server also joins its own mesh as the advertised internet exit gateway
                    (embedded gateway node; enables IP forwarding + MASQUERADE; runs as root)
  --dns-upstream H  upstream DNS resolver for foreign-name forwarding (repeatable; e.g. 8.8.8.8)
  --dns-forward M   forwarding mode: direct (plain UDP + SO_MARK) or tunnel (through exit gateway)
Desktop options:
  --config FILE|URL REQUIRED: the web-UI's one-time join link (URL; fetched + burned at service start) or a
                     client config FILE (carries the device key + network PSK)
  --full-tunnel     route ALL of this host's traffic through the mesh's advertised exit node (needs one present)

PSK: 'server' reads the default network's PSK from a file — the installer uses /etc/idnet/psk.hex by
default and generates one if absent (it authorizes that network + its built-in exit node).
'desktop' needs no PSK file — its --config carries the node key + network PSK.

Examples:
  sudo scripts/install-service.sh server
  sudo scripts/install-service.sh server --exit-node              # VPS: coordination + internet exit in one process
  # headless desktop client (web UI + tray binary running as a service; join straight from the config):
  sudo scripts/install-service.sh desktop --config /etc/idnet/office.json
  # full-tunnel member:
  sudo scripts/install-service.sh desktop --config /etc/idnet/office.json --full-tunnel
USAGE
}

# ---- argument parsing --------------------------------------------------------------
[[ $# -gt 0 ]] || { usage; exit 2; }
case "$1" in
  server|desktop) ROLE="$1"; shift ;;
  -h|--help)     usage; exit 0 ;;
  *) echo "first argument must be 'server' or 'desktop'" >&2; usage; exit 2 ;;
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
    --data)       DATA_DIR="$2"; shift 2 ;;
    --web)        if [[ "${2:-}" == off ]]; then WEB_PORT=off; shift 2; elif [[ "${2:-}" =~ ^[0-9]+$ ]]; then WEB_PORT="$2"; shift 2; else shift; fi ;;
    --web-host)   WEB_HOST="$2"; shift 2 ;;
    --web-token)  WEB_TOKEN="$2"; shift 2 ;;
    --config)     CLIENT_CONFIG="$2"; shift 2 ;;
    --exit-node)   EXIT_NODE=true; shift ;;
    --dns-upstream) DNS_UPSTREAMS+=("$2"); shift 2 ;;
    --dns-forward) DNS_FORWARD="$2"; shift 2 ;;
    --full-tunnel) FULL_TUNNEL_CLIENT=true; shift ;;
    -h|--help)    usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

# ---- role defaults -----------------------------------------------------------------
case "$ROLE" in
  server)  UNIT="${UNIT:-idnet-server}";  RUN_AS="${RUN_AS:-idnet}"; BIN_NAME=idnet-server ;;
  desktop) UNIT="${UNIT:-idnet-desktop}"; RUN_AS="${RUN_AS:-root}";  BIN_NAME=idnet-desktop ;;
esac
PSK_FILE="${PSK_FILE:-/etc/idnet/psk.hex}"
DATA_DIR="${DATA_DIR:-/var/lib/idnet}"
INSTALLED_BIN="$PREFIX/$BIN_NAME"
UNIT_PATH="/etc/systemd/system/${UNIT}.service"
# the desktop client creates TUN devices; make sure the kernel module loads at boot
[[ "$ROLE" == desktop ]] && MODULES_LOAD=/etc/modules-load.d/idnet.conf || MODULES_LOAD=""

# ---- helpers -----------------------------------------------------------------------
run() { if $DRY_RUN; then echo "+ $*"; else "$@"; fi; }   # guarded argv command (systemctl, cp, mkdir, ...)

require_root() { [[ "$(id -u)" == "0" ]] || { echo "error: must run as root (use sudo), or --dry-run to preview." >&2; exit 1; }; }
[[ "$DRY_RUN" == true ]] || require_root

# Resolve a usable binary path, building it if necessary and possible.
resolve_binary() {
  local name
  name="$BIN_NAME"
  [[ -n "$BIN" && ! -f "$BIN" ]] && { echo "error: --bin '$BIN' not found." >&2; exit 1; }
  if [[ -z "$BIN" ]]; then
    local repo_root candidate
    repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
    for candidate in "./artifacts/$name" "$repo_root/artifacts/$name"; do [[ -f "$candidate" ]] && { BIN="$candidate"; break; }; done
  fi
  if [[ ! -f "$BIN" ]]; then
    command -v dotnet >/dev/null || { echo "error: no $name binary found and 'dotnet' not present to build one. Pass --bin PATH." >&2; exit 1; }
    echo "== building idnet (no prebuilt binary) =="
    "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/build.sh" >/dev/null
    BIN="$repo_root/artifacts/$name"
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
    echo "(kept /etc/idnet secret — pass --purge-data to delete it)"
  fi
  run systemctl daemon-reload
  echo "removed."
  exit 0
fi

# ---- install path ------------------------------------------------------------------
resolve_binary
if [[ "$ROLE" == desktop && -z "$CLIENT_CONFIG" && "$WEB_PORT" == off ]]; then
  echo "error: 'desktop' role requires --config FILE|URL (or enable web UI to import one later)." >&2; usage; exit 2
fi

echo "== installing idnet ($ROLE) =="
run mkdir -p "$PREFIX"
if ! $DRY_RUN; then install -m 0755 "$BIN" "$INSTALLED_BIN"; else echo "+ install -m 0755 '$BIN' '$INSTALLED_BIN'"; fi

ensure_user

# Default-network PSK file (mode 600, owned by the service account) — the built-in exit node registers
# into that network with it. A desktop installed with --config carries its node key + network PSK and needs none.
if [[ "$ROLE" == desktop && -n "$CLIENT_CONFIG" ]]; then :; else
  run mkdir -p "$(dirname "$PSK_FILE")"
  if [[ ! -e "$PSK_FILE" ]]; then
    if [[ "$ROLE" == server ]]; then
      echo "no PSK at $PSK_FILE — generating a new one (keep it secret; it authorizes the default network + its exit node)" >&2
      if $DRY_RUN; then echo "+ openssl rand -hex 32 > '$PSK_FILE'"; else umask 077; openssl rand -hex 32 > "$PSK_FILE"; fi
    else
      echo "error: PSK file '$PSK_FILE' not found. Copy the server's secret there (or pass --psk-file / --config)." >&2
      exit 1
    fi
  fi
fi

# Server data dir (networks.json + clients.json), owned by the service account.
if [[ "$ROLE" == server ]]; then
  run mkdir -p "$DATA_DIR"
fi

# Exit gateway duty: persist IP forwarding so it survives reboot even before the service starts.
if $EXIT_NODE; then
  echo "-- enabling IPv4 forwarding for exit-gateway duty (/etc/sysctl.d/90-idnet.conf)"
  if ! $DRY_RUN; then printf 'net.ipv4.ip_forward=1\n' > /etc/sysctl.d/90-idnet.conf && sysctl -w net.ipv4.ip_forward=1 >/dev/null 2>&1 || true; else echo "+ write /etc/sysctl.d/90-idnet.conf -> net.ipv4.ip_forward=1"; fi
fi

# Ownership: service account reads its secret/data.
if [[ "$(id -u)" == "0" && "$DRY_RUN" != true ]]; then
  if [[ "$ROLE" == desktop && -n "$CLIENT_CONFIG" ]]; then :; else
    chown "$RUN_AS":"$(id -gn "$RUN_AS")" "$PSK_FILE" 2>/dev/null || chmod 644 "$PSK_FILE"
    chmod 600 "$PSK_FILE"
  fi
  [[ "$ROLE" == server ]] && chown -R "$RUN_AS":"$(id -gn "$RUN_AS")" "$DATA_DIR" 2>/dev/null || true
  [[ "$ROLE" == desktop && -n "$CLIENT_CONFIG" && -f "$CLIENT_CONFIG" ]] && chown "$RUN_AS":"$(id -gn "$RUN_AS")" "$CLIENT_CONFIG" 2>/dev/null || true
fi

# ---- unit file ---------------------------------------------------------------------
# Server web UI (clients are added/revoked there): on by default on 127.0.0.1:8787.
SERVER_WEB_FLAGS=""
if [[ "$WEB_PORT" != off ]]; then
  SERVER_WEB_FLAGS=" --web${WEB_PORT:+ ${WEB_PORT}}"
  [[ -n "$WEB_HOST" ]] && SERVER_WEB_FLAGS+=" --web-host ${WEB_HOST}"
  [[ -n "$WEB_TOKEN" ]] && SERVER_WEB_FLAGS+=" --web-token ${WEB_TOKEN}"
fi

# Server-as-exit-node: `--exit-node` embeds the gateway (TUN + NAT) in the server process, which needs root.
SERVER_EXTRA_FLAGS=""
if [[ "$ROLE" == server ]] && $EXIT_NODE; then SERVER_EXTRA_FLAGS=" --exit-node"; RUN_AS=root; fi
for u in "${DNS_UPSTREAMS[@]}"; do SERVER_EXTRA_FLAGS+=" --dns-upstream ${u}"; done
[[ -n "$DNS_FORWARD" ]] && SERVER_EXTRA_FLAGS+=" --dns-forward ${DNS_FORWARD}"

FT_POST=""   # full tunnel: remove policy-routing rules on stop/crash (belt-and-suspenders with the client's own teardown)
$FULL_TUNNEL_CLIENT && FT_POST="ExecStopPost=${INSTALLED_BIN} cleanup-routing"

# Desktop role flags: the config file is the whole setup (key + PSK inside), plus the local web UI.
DESKTOP_FLAGS=""
[[ -n "$CLIENT_CONFIG" ]] && DESKTOP_FLAGS="--config ${CLIENT_CONFIG}"
$FULL_TUNNEL_CLIENT && DESKTOP_FLAGS+=" --full-tunnel"
$EXIT_NODE && DESKTOP_FLAGS+=" --exit-node"
if [[ "$WEB_PORT" != off ]]; then
  DESKTOP_FLAGS+=" --web${WEB_PORT:+ ${WEB_PORT}}"
  [[ -n "$WEB_HOST" ]] && DESKTOP_FLAGS+=" --web-host ${WEB_HOST}"
  [[ -n "$WEB_TOKEN" ]] && DESKTOP_FLAGS+=" --web-token ${WEB_TOKEN}"
fi
DESKTOP_FLAGS="${DESKTOP_FLAGS# }"

if [[ "$ROLE" == server ]]; then
  read -r -d '' UNIT_CONTENT <<EOF || true
[Unit]
Description=idnet coordination + relay server
Wants=network-online.target
After=network-online.target

[Service]
Type=simple
ExecStart=${INSTALLED_BIN} --tcp ${TCP_PORT} --udp ${UDP_PORT} --psk-file ${PSK_FILE} --data ${DATA_DIR}${SERVER_WEB_FLAGS}${SERVER_EXTRA_FLAGS}
Restart=always
RestartSec=2
User=${RUN_AS}
Group=$(id -gn "$RUN_AS" 2>/dev/null || echo nobody)
NoNewPrivileges=true
ProtectSystem=full
ProtectHome=true
# The server handles Ctrl+C (SIGINT); ask systemd to send SIGINT so shutdown is graceful.
KillSignal=SIGINT
TimeoutStopSec=10

[Install]
WantedBy=multi-user.target
EOF
else
  read -r -d '' UNIT_CONTENT <<EOF || true
[Unit]
Description=idnet desktop client (local web UI + mesh tunnel)
Wants=network-online.target
After=network-online.target network.target

[Service]
Type=simple
ExecStart=${INSTALLED_BIN} ${DESKTOP_FLAGS}
Restart=always
RestartSec=3
User=${RUN_AS}
Group=$(id -gn "$RUN_AS" 2>/dev/null || echo root)
# The desktop client creates a TUN device and edits routes (needs CAP_NET_ADMIN) — root is the simple
# default. It shuts down gracefully on SIGINT (full-tunnel teardown included).
KillSignal=SIGINT
TimeoutStopSec=10
${FT_POST}

[Install]
WantedBy=multi-user.target
EOF
fi

echo "-- writing $UNIT_PATH"
if $DRY_RUN; then printf '%s\n' "$UNIT_CONTENT" | sed 's/^/    /'; else printf '%s\n' "$UNIT_CONTENT" > "$UNIT_PATH"; fi

# Load the tun module at boot (desktop only).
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
$( [[ "$ROLE" == server ]] && echo "  NOTE: open TCP/UDP ${TCP_PORT}/${UDP_PORT} in your firewall; add clients via the web ui" )
$( [[ "$ROLE" == server && "$WEB_PORT" != off ]] && echo "        (admin code: journalctl -u ${UNIT}.service | grep 'admin code' — or pass --web-token)." )
$( [[ "$ROLE" == desktop && "$WEB_PORT" != off ]] && echo "  web ui : journalctl -u ${UNIT}.service | grep 'web ui' — the token is printed there (or pass --web-token)." )
EOF
