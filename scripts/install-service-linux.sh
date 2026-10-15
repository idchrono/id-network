#!/usr/bin/env bash
# Install idnet as a systemd service on Debian/Ubuntu (and other systemd distros).
# Pick the role with the first argument (each installs its own binary):
#   scripts/install-service-linux.sh server [options]     coordination + relay server (VPS; BUILT-IN internet exit)  -> idnet-server
#   scripts/install-service-linux.sh desktop --config FILE|URL [options]   the Linux mesh client as a headless
#                                                                    service (web UI + tunnel; needs CAP_NET_ADMIN)
#
# It installs the binary, writes a unit under /etc/systemd/system/, enables and starts it.
# Re-running updates the service in place. Use --dry-run to preview without touching the system.
# The 'desktop' role replaces a legacy container client install (idnet-client.service) in place.

set -euo pipefail

ROLE=""
BIN="${IDNET_BIN:-}"                 # explicit binary override; default per role: ./artifacts/idnet-server | ./artifacts/idnet-client-linux (built if missing)
PREFIX="/usr/local/bin"              # where the binary is installed
UNIT=""                              # unit name; defaults per role: idnet-server | idnet-client-linux
RUN_AS=""                            # service user; server default 'idnet', desktop default 'root'

# Server options
TCP_PORT=7443
UDP_PORT=7443
PSK_FILE=""                          # optional: the default network's PSK file; absent = the server mints a private one
DATA_DIR="/var/lib/idnet"            # server data dir for networks.json + clients.json
WEB_PORT=""                          # web UI port; empty = enabled on the role default (server 8787, desktop 8788); "off" = disabled
WEB_HOST=""                          # web UI bind address (default 127.0.0.1; honored by server + desktop roles)
WEB_TOKEN=""                         # admin/UI code; empty = generated + printed to the journal on start

# Server downloads-endpoint options (client-artifact hosting, plan client-auto-update). Client roles ignore them.
DL_PORT=""                           # /downloads port; empty = default 8789 (server role)
DL_DIR="/var/lib/idnet-downloads"    # dir holding published client artifacts + manifest.json — OUTSIDE $DATA_DIR so backups stay small
DL_EXPLICIT=false                    # --dl/--dl-dir were passed (client roles: noted as ignored)

# Desktop options
CLIENT_CONFIG=""                     # web-UI-generated client config (carries the device key + network PSK)
EXIT_NODE=false                      # desktop role: run this device as an ADDITIONAL external internet exit gateway for the mesh
AUTO_UPDATE=""                       # 'on'/'off': unattended self-update flag for the client binary; empty = unset (env/file decides)

DRY_RUN=false
REMOVE=false
PURGE_DATA=false                     # with --remove: also delete /etc/idnet secret + client state

usage() { sed -n '2,9p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; cat <<'USAGE'

Options (all roles):
  --bin PATH        built idnet binary (default per role: ./artifacts/idnet-server | ./artifacts/idnet-client-linux; runs scripts/build.sh if absent)
  --prefix DIR      install dir for the binary (default /usr/local/bin)
  --unit NAME       systemd unit name (default: idnet-server | idnet-client-linux)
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
  --dl [PORT]       client-artifact downloads endpoint (/downloads; default on, port 8789). Server role
                    only — other roles print a note and ignore it. The unit gets IDNET_DL=1 + the port.
  --dl-dir DIR      dir holding published client artifacts + manifest.json (default /var/lib/idnet-downloads);
                    created here and owned by the service account. Server role only, like --dl.
  --psk-file PATH   the default network's PSK file (optional — a fresh server without one mints a
                    private PSK and persists it in networks.json; an existing server keeps the PSK
                    already in its networks.json; generated at PATH if the file is absent)
Desktop options:
   --config FILE|URL the web-UI's one-time join link (URL; fetched + burned at service start) or a
                     client config FILE (carries the device key + network PSK). Without it the client
                     starts config-less (web-UI driven); a legacy container client's /etc/idnet/client.json
                     is picked up automatically. Every desktop connection routes ALL of this host's traffic
                     through the mesh's advertised exit node (full tunnel)
   --exit-node       run this device as an additional external internet exit gateway for the mesh (enables IP
                     forwarding + MASQUERADE; runs as root). The server already embeds its own always-on exit
                     node — this is for a second, external one only; the built-in exit needs no flag.
   --auto-update ON|OFF  unattended self-updates: apply newer versions announced by the server without
                     asking (desktop role only — ignored with a note on 'server'). Overrides env
                     IDNET_AUTO_UPDATE and ~/.config/idnet/update-settings.json for this service.

PSK: 'server' takes no PSK by default — a fresh server mints a private one for the default network
(persisted in networks.json) and clients join with configs minted in the web UI. Pass --psk-file to
supply the default network's PSK explicitly (it authorizes that network).
'desktop' needs no PSK file — its --config carries the node key + network PSK.

Examples:
  sudo scripts/install-service-linux.sh server
  # headless desktop client (the web-UI binary running as a service; join straight from the config):
  sudo scripts/install-service-linux.sh desktop --config /etc/idnet/office.json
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
    --web)        if [[ "${2:-}" == off ]]; then WEB_PORT=off; shift 2; elif [[ "${2:-}" =~ ^[0-9]+$ ]]; then WEB_PORT="$2"; shift 2; else shift; fi ;;
    --web-host)   WEB_HOST="$2"; shift 2 ;;
    --web-token)  WEB_TOKEN="$2"; shift 2 ;;
    --dl)         DL_EXPLICIT=true; if [[ "${2:-}" =~ ^[0-9]+$ ]]; then DL_PORT="$2"; shift 2; else shift; fi ;;
    --dl-dir)     DL_EXPLICIT=true; DL_DIR="$2"; shift 2 ;;
    --config)     CLIENT_CONFIG="$2"; shift 2 ;;
    --exit-node)   if [[ "$ROLE" == server ]]; then echo "--exit-node no longer applies to the 'server' role — the server embeds its exit node, always on (no flag). For an additional external exit run 'idnet-client-linux --exit-node' on another host." >&2; usage; exit 2; fi; EXIT_NODE=true; shift ;;
    --auto-update) [[ "${2:-}" =~ ^([Oo][Nn]|[Oo][Ff][Ff])$ ]] || { echo "error: --auto-update needs 'on' or 'off'" >&2; usage; exit 2; }
                   AUTO_UPDATE="${2,,}"; shift 2 ;;
    -h|--help)    usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

# ---- role defaults -----------------------------------------------------------------
case "$ROLE" in
  server)  UNIT="${UNIT:-idnet-server}";  RUN_AS="${RUN_AS:-idnet}"; BIN_NAME=idnet-server ;;
  desktop) UNIT="${UNIT:-idnet-client-linux}"; RUN_AS="${RUN_AS:-root}";  BIN_NAME=idnet-client-linux ;;
esac
# Downloads endpoint is a server-role feature: default the port, and ignore --dl/--dl-dir cleanly elsewhere.
if [[ "$ROLE" == server ]]; then DL_PORT="${DL_PORT:-8789}"; else
  $DL_EXPLICIT && echo "note: --dl/--dl-dir apply to the 'server' role only — ignored for '$ROLE'." >&2 || true
fi
# Unattended self-update is a client-binary feature: the server has nothing to auto-apply.
if [[ "$ROLE" == server && -n "$AUTO_UPDATE" ]]; then
  echo "note: --auto-update applies to the 'desktop' role only — ignored for '$ROLE'." >&2
fi
INSTALLED_BIN="$PREFIX/$BIN_NAME"
UNIT_PATH="/etc/systemd/system/${UNIT}.service"
# Both roles always create TUN devices now (the server's embedded self-node + exit node; the desktop client
# its tunnel) — make sure the kernel module loads at boot.
if [[ "$ROLE" == desktop || "$ROLE" == server ]]; then
  MODULES_LOAD=/etc/modules-load.d/idnet.conf
else
  MODULES_LOAD=""
fi
LEGACY_CLIENT_UNIT=/etc/systemd/system/idnet-client.service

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

# Replace a legacy container client deploy (unit idnet-client.service driving a docker/podman
# container) in place: stop + remove the unit and the container, drop its env file, migrate the
# state dir to the binary client's <home>/.config/idnet (only when the target is empty) and reuse
# the container's /etc/idnet/client.json as --config. (Symmetric to what the container client
# deploy did for the binary unit.)
migrate_container_client() {
  [[ "$ROLE" == desktop ]] || return 0
  [[ -f "$LEGACY_CLIENT_UNIT" ]] || return 0
  grep -qsE '^ExecStart=.*(docker|podman)' "$LEGACY_CLIENT_UNIT" || return 0
  echo "-- replacing the container client install (idnet-client.service) with the binary client"
  run systemctl disable --now idnet-client.service || true
  # The container is ephemeral (--rm) but may still be running; the engine is docker or podman.
  if $DRY_RUN; then
    echo "+ docker/podman rm -f idnet-client (whichever engine is present)"
  else
    command -v docker >/dev/null 2>&1 && docker rm -f idnet-client 2>/dev/null || true
    command -v podman >/dev/null 2>&1 && podman rm -f idnet-client 2>/dev/null || true
  fi
  run rm -f "$LEGACY_CLIENT_UNIT" /etc/idnet/client.env
  run systemctl daemon-reload
  local state_home state_target
  state_home="$(getent passwd "$RUN_AS" 2>/dev/null | cut -d: -f6)"
  state_target="${state_home:-/root}/.config/idnet"
  if [[ -d /var/lib/idnet-client ]]; then
    if [[ -e "$state_target" && -n "$(ls -A "$state_target" 2>/dev/null)" ]]; then
      echo "  note: $state_target is not empty — keeping /var/lib/idnet-client in place (migrate it manually)"
    else
      echo "  migrating state: /var/lib/idnet-client -> $state_target"
      run mkdir -p "$(dirname "$state_target")"
      run mv /var/lib/idnet-client "$state_target"
      run chown -R "$RUN_AS":"$(id -gn "$RUN_AS" 2>/dev/null || echo root)" "$state_target"
    fi
  fi
  if [[ -z "$CLIENT_CONFIG" && -f /etc/idnet/client.json ]]; then
    CLIENT_CONFIG=/etc/idnet/client.json
    echo "  reusing the container client's config as --config: $CLIENT_CONFIG"
  fi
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
migrate_container_client
if [[ "$ROLE" == desktop && -z "$CLIENT_CONFIG" && "$WEB_PORT" == off ]]; then
  echo "error: 'desktop' role requires --config FILE|URL (or enable web UI to import one later)." >&2; usage; exit 2
fi

echo "== installing idnet ($ROLE) =="
run mkdir -p "$PREFIX"
if ! $DRY_RUN; then install -m 0755 "$BIN" "$INSTALLED_BIN"; else echo "+ install -m 0755 '$BIN' '$INSTALLED_BIN'"; fi

ensure_user

# Server PSK file (optional): passed through as --psk-file when given. Without it a fresh server
# mints a private PSK for the default network (persisted in networks.json); an existing server keeps
# the PSK already in its networks.json — either way the clients' configs keep working.
SERVER_PSK_FLAG=""
if [[ "$ROLE" == server && -n "$PSK_FILE" ]]; then
  if [[ ! -e "$PSK_FILE" ]]; then
    echo "no PSK at $PSK_FILE — generating a new one (keep it secret; it authorizes the default network + its exit node)" >&2
    run mkdir -p "$(dirname "$PSK_FILE")"
    if $DRY_RUN; then echo "+ openssl rand -hex 32 > '$PSK_FILE'"; else umask 077; openssl rand -hex 32 > "$PSK_FILE"; fi
  fi
  SERVER_PSK_FLAG=" --psk-file ${PSK_FILE}"
fi

# Server data dir (networks.json + clients.json), owned by the service account.
if [[ "$ROLE" == server ]]; then
  run mkdir -p "$DATA_DIR"
fi

# Downloads dir for published client artifacts (+ root manifest.json), owned by the service account —
# deploy-server.sh rsyncs version dirs into it; the /downloads endpoint serves them read-only.
DL_ENV=""
if [[ "$ROLE" == server ]]; then
  run mkdir -p "$DL_DIR"
  run chown "$RUN_AS":"$(id -gn "$RUN_AS" 2>/dev/null || echo nobody)" "$DL_DIR"
  DL_ENV=$'Environment=IDNET_DL=1\nEnvironment=IDNET_DL_PORT='"${DL_PORT}"$'\nEnvironment=IDNET_DL_DIR='"${DL_DIR}"
fi

# Exit-gateway duty: persist IP forwarding so it survives reboot even before the service starts.
# The server IS the mesh's internet exit (always-on embedded exit node — plan server-embedded-exit-node);
# the desktop --exit-node role needs the same setting. Idempotent: rewriting the same one-line file is a no-op.
if [[ "$ROLE" == server ]] || $EXIT_NODE; then
  echo "-- enabling IPv4 forwarding for exit-gateway duty (/etc/sysctl.d/90-idnet.conf)"
  if ! $DRY_RUN; then printf 'net.ipv4.ip_forward=1\n' > /etc/sysctl.d/90-idnet.conf && sysctl -w net.ipv4.ip_forward=1 >/dev/null 2>&1 || true; else echo "+ write /etc/sysctl.d/90-idnet.conf -> net.ipv4.ip_forward=1"; fi
fi

# Ownership: the service account reads its secret and owns its data. The container deploys' data
# dirs are uid-1654- (server image) or root-owned (client) — chowning an existing /var/lib/idnet to
# the service user is also the data step of the container-server migration.
if [[ "$(id -u)" == "0" && "$DRY_RUN" != true ]]; then
  if [[ -n "$PSK_FILE" && -f "$PSK_FILE" ]]; then
    chown "$RUN_AS":"$(id -gn "$RUN_AS")" "$PSK_FILE" 2>/dev/null || chmod 644 "$PSK_FILE"
    chmod 600 "$PSK_FILE"
  fi
  [[ "$ROLE" == server ]] && chown -R "$RUN_AS":"$(id -gn "$RUN_AS")" "$DATA_DIR" 2>/dev/null || true
  [[ "$ROLE" == desktop && -n "$CLIENT_CONFIG" && -f "$CLIENT_CONFIG" ]] && chown "$RUN_AS":"$(id -gn "$RUN_AS")" "$CLIENT_CONFIG" 2>/dev/null || true
fi

# ---- unit file ---------------------------------------------------------------------
# Server web UI (clients are added/revoked there): on by default on 127.0.0.1:8787.
SERVER_WEB_FLAGS=""
if [[ "$ROLE" == server && "$WEB_PORT" != off ]]; then
  SERVER_WEB_FLAGS=" --web${WEB_PORT:+ ${WEB_PORT}}"
  [[ -n "$WEB_HOST" ]] && SERVER_WEB_FLAGS+=" --web-host ${WEB_HOST}"
  [[ -n "$WEB_TOKEN" ]] && SERVER_WEB_FLAGS+=" --web-token ${WEB_TOKEN}"
fi

FT_POST=""   # every desktop connection is full tunnel: remove policy-routing rules on stop/crash (belt-and-suspenders with the client's own teardown)
[[ "$ROLE" == desktop ]] && FT_POST="ExecStopPost=${INSTALLED_BIN} cleanup-routing"

# Desktop role flags: the config file is the whole setup (key + PSK inside), plus the local web UI.
DESKTOP_FLAGS=""
if [[ "$ROLE" == desktop ]]; then
  [[ -n "$CLIENT_CONFIG" ]] && DESKTOP_FLAGS="--config ${CLIENT_CONFIG}"
  $EXIT_NODE && DESKTOP_FLAGS+=" --exit-node"
  [[ -n "$AUTO_UPDATE" ]] && DESKTOP_FLAGS+=" --auto-update ${AUTO_UPDATE}"
  if [[ "$WEB_PORT" != off ]]; then
    DESKTOP_FLAGS+=" --web${WEB_PORT:+ ${WEB_PORT}}"
    [[ -n "$WEB_HOST" ]] && DESKTOP_FLAGS+=" --web-host ${WEB_HOST}"
    [[ -n "$WEB_TOKEN" ]] && DESKTOP_FLAGS+=" --web-token ${WEB_TOKEN}"
  fi
  DESKTOP_FLAGS="${DESKTOP_FLAGS# }"
fi

if [[ "$ROLE" == server ]]; then
  read -r -d '' UNIT_CONTENT <<EOF || true
[Unit]
Description=idnet coordination + relay server
Wants=network-online.target
After=network-online.target

[Service]
Type=simple
ExecStart=${INSTALLED_BIN} --tcp ${TCP_PORT} --udp ${UDP_PORT}${SERVER_PSK_FLAG} --data ${DATA_DIR}${SERVER_WEB_FLAGS}
Restart=always
RestartSec=2
User=${RUN_AS}
Group=$(id -gn "$RUN_AS" 2>/dev/null || echo nobody)
NoNewPrivileges=true
ProtectSystem=full
ProtectHome=true
# The embedded self-node (admin UI on the mesh) AND the embedded exit node (the always-on internet exit —
# plan server-embedded-exit-node) join the mesh over loopback and create TUN interfaces:
# CAP_NET_ADMIN + /dev/net/tun. Without them they degrade gracefully ("[mesh-ui] self-node unavailable").
AmbientCapabilities=CAP_NET_ADMIN
CapabilityBoundingSet=CAP_NET_ADMIN
DeviceAllow=/dev/net/tun rw
# The server handles Ctrl+C (SIGINT); ask systemd to send SIGINT so shutdown is graceful.
KillSignal=SIGINT
TimeoutStopSec=10
${DL_ENV}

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

# Load the tun module at boot (both roles — both always create TUN devices now).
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
$( [[ "$ROLE" == server ]] && echo "        exit node: BUILT IN — the server NATs the mesh's internet out of the box (forwarding persisted in /etc/sysctl.d/90-idnet.conf)" )
$( [[ "$ROLE" == server && "$WEB_PORT" != off ]] && echo "        (admin code: journalctl -u ${UNIT}.service | grep 'admin code' — or pass --web-token)." )
$( [[ "$ROLE" == desktop && "$WEB_PORT" != off ]] && echo "  web ui : journalctl -u ${UNIT}.service | grep 'web ui' — the token is printed there (or pass --web-token)." )
EOF
