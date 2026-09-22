#!/usr/bin/env bash
# Install the idnet desktop client (the Linux mesh client) as a systemd service on Debian/Ubuntu
# (and other systemd distros).
#
#   scripts/install-service.sh desktop --config FILE|URL [options]   the Linux mesh client as a headless
#                                                                    service (web UI + tunnel; needs CAP_NET_ADMIN)
#
# It installs the binary, writes a unit under /etc/systemd/system/, enables and starts it.
# Re-running updates the service in place. Use --dry-run to preview without touching the system.
# The server role is gone — the server now ships as a container (scripts/container.sh, Dockerfile.server).

set -euo pipefail

ROLE=""
BIN="${IDNET_BIN:-}"                 # explicit binary override; default ./artifacts/idnet-desktop (built if missing)
PREFIX="/usr/local/bin"              # where the binary is installed
UNIT=""                              # unit name; default idnet-desktop
RUN_AS=""                            # service user; desktop default 'root' (TUN + route edits need CAP_NET_ADMIN)

# Desktop options
CLIENT_CONFIG=""                     # web-UI-generated client config (carries the device key + network PSK)
EXIT_NODE=false                      # the client also joins the mesh as the advertised internet exit gateway
FULL_TUNNEL_CLIENT=false             # desktop routes ALL its own traffic through the mesh's advertised exit
WEB_PORT=""                          # web UI port; empty = enabled on the default (8788); "off" = disabled
WEB_HOST=""                          # web UI bind address (default 127.0.0.1)
WEB_TOKEN=""                         # admin/UI code; empty = generated + printed to the journal on start

DRY_RUN=false
REMOVE=false
PURGE_DATA=false                     # with --remove: also delete client state

usage() { sed -n '2,10p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; cat <<'USAGE'

Options:
  --bin PATH        built idnet-desktop binary (default ./artifacts/idnet-desktop; runs scripts/build.sh if absent)
  --prefix DIR      install dir for the binary (default /usr/local/bin)
  --unit NAME       systemd unit name (default: idnet-desktop)
  --run-as USER     service account (default 'root' — TUN + route edits need CAP_NET_ADMIN)
  -n, --dry-run     print what would happen; make no changes and need no root
      --remove      stop/disable/remove the unit (add --purge-data to also delete client state)
      --purge-data  with --remove: delete /etc/idnet and client state under /var/lib/idnet too
  --config FILE|URL REQUIRED: the web-UI's one-time join link (URL; fetched + burned at service start) or a
                      client config FILE (carries the device key + network PSK)
  --full-tunnel     route ALL of this host's traffic through the mesh's advertised exit node (needs one present)
  --exit-node       this client also joins the mesh as the advertised internet exit gateway (embedded
                    gateway node; enables IP forwarding + MASQUERADE)
  --web [PORT]      embedded web UI (default: on, bound to 127.0.0.1, port 8788); --web off disables it
  --web-host HOST   web UI bind address (default 127.0.0.1; reach it from elsewhere via SSH tunnel)
  --web-token CODE  admin/UI code (default: generated and printed to the journal on start)

'desktop' needs no PSK file — its --config carries the node key + network PSK.

Examples:
  sudo scripts/install-service.sh desktop --config /etc/idnet/office.json
  # full-tunnel member:
  sudo scripts/install-service.sh desktop --config /etc/idnet/office.json --full-tunnel
USAGE
}

# ---- argument parsing --------------------------------------------------------------
[[ $# -gt 0 ]] || { usage; exit 2; }
case "$1" in
  desktop)  ROLE="$1"; shift ;;
  server)   echo "error: the 'server' role is gone — the server now ships as a container (scripts/container.sh, Dockerfile.server)." >&2; exit 2 ;;
  -h|--help)     usage; exit 0 ;;
  *) echo "first argument must be 'desktop'" >&2; usage; exit 2 ;;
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
    --web)        if [[ "${2:-}" == off ]]; then WEB_PORT=off; shift 2; elif [[ "${2:-}" =~ ^[0-9]+$ ]]; then WEB_PORT="$2"; shift 2; else shift; fi ;;
    --web-host)   WEB_HOST="$2"; shift 2 ;;
    --web-token)  WEB_TOKEN="$2"; shift 2 ;;
    --config)     CLIENT_CONFIG="$2"; shift 2 ;;
    --exit-node)   EXIT_NODE=true; shift ;;
    --full-tunnel) FULL_TUNNEL_CLIENT=true; shift ;;
    -h|--help)    usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

# ---- role defaults -----------------------------------------------------------------
UNIT="${UNIT:-idnet-desktop}"
RUN_AS="${RUN_AS:-root}"
BIN_NAME=idnet-desktop
INSTALLED_BIN="$PREFIX/$BIN_NAME"
UNIT_PATH="/etc/systemd/system/${UNIT}.service"
# the desktop client creates TUN devices; make sure the kernel module loads at boot
MODULES_LOAD=/etc/modules-load.d/idnet.conf

# ---- helpers -----------------------------------------------------------------------
run() { if $DRY_RUN; then echo "+ $*"; else "$@"; fi; }   # guarded argv command (systemctl, cp, mkdir, ...)

require_root() { [[ "$(id -u)" == "0" ]] || { echo "error: must run as root (use sudo), or --dry-run to preview." >&2; exit 1; }; }
[[ "$DRY_RUN" == true ]] || require_root

# Resolve a usable binary path, building it if necessary and possible.
resolve_binary() {
  [[ -n "$BIN" && ! -f "$BIN" ]] && { echo "error: --bin '$BIN' not found." >&2; exit 1; }
  if [[ -z "$BIN" ]]; then
    local repo_root candidate
    repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
    for candidate in "./artifacts/$BIN_NAME" "$repo_root/artifacts/$BIN_NAME"; do [[ -f "$candidate" ]] && { BIN="$candidate"; break; }; done
  fi
  if [[ ! -f "$BIN" ]]; then
    command -v dotnet >/dev/null || { echo "error: no $BIN_NAME binary found and 'dotnet' not present to build one. Pass --bin PATH." >&2; exit 1; }
    echo "== building idnet (no prebuilt binary) =="
    "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/build.sh" >/dev/null
    BIN="$repo_root/artifacts/$BIN_NAME"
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
    echo "(kept /etc/idnet — pass --purge-data to delete it)"
  fi
  run systemctl daemon-reload
  echo "removed."
  exit 0
fi

# ---- install path ------------------------------------------------------------------
resolve_binary
if [[ -z "$CLIENT_CONFIG" && "$WEB_PORT" == off ]]; then
  echo "error: 'desktop' role requires --config FILE|URL (or enable web UI to import one later)." >&2; usage; exit 2
fi

echo "== installing idnet (desktop) =="
run mkdir -p "$PREFIX"
if ! $DRY_RUN; then install -m 0755 "$BIN" "$INSTALLED_BIN"; else echo "+ install -m 0755 '$BIN' '$INSTALLED_BIN'"; fi

ensure_user

# Exit gateway duty: persist IP forwarding so it survives reboot even before the service starts.
if $EXIT_NODE; then
  echo "-- enabling IPv4 forwarding for exit-gateway duty (/etc/sysctl.d/90-idnet.conf)"
  if ! $DRY_RUN; then printf 'net.ipv4.ip_forward=1\n' > /etc/sysctl.d/90-idnet.conf && sysctl -w net.ipv4.ip_forward=1 >/dev/null 2>&1 || true; else echo "+ write /etc/sysctl.d/90-idnet.conf -> net.ipv4.ip_forward=1"; fi
fi

# Ownership: the service account reads its config.
if [[ "$(id -u)" == "0" && "$DRY_RUN" != true ]]; then
  [[ -n "$CLIENT_CONFIG" && -f "$CLIENT_CONFIG" ]] && chown "$RUN_AS":"$(id -gn "$RUN_AS")" "$CLIENT_CONFIG" 2>/dev/null || true
fi

# ---- unit file ---------------------------------------------------------------------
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

FT_POST=""   # full tunnel: remove policy-routing rules on stop/crash (belt-and-suspenders with the client's own teardown)
$FULL_TUNNEL_CLIENT && FT_POST="ExecStopPost=${INSTALLED_BIN} cleanup-routing"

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

echo "-- writing $UNIT_PATH"
if $DRY_RUN; then printf '%s\n' "$UNIT_CONTENT" | sed 's/^/    /'; else printf '%s\n' "$UNIT_CONTENT" > "$UNIT_PATH"; fi

# Load the tun module at boot.
echo "-- ensuring $MODULES_LOAD loads the 'tun' module at boot"
if ! $DRY_RUN; then printf 'tun\n' > "$MODULES_LOAD"; else echo "+ write '$MODULES_LOAD' -> tun"; fi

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
$( [[ "$WEB_PORT" != off ]] && echo "  web ui : journalctl -u ${UNIT}.service | grep 'web ui' — the token is printed there (or pass --web-token)." )
EOF
