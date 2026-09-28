#!/usr/bin/env bash
# Deploy the idnet coordination SERVER to a remote host over SSH — the "send it to the VPS" step.
# No container: builds the standalone binary HERE (scripts/build.sh), rsyncs it to the target and
# installs a systemd unit there via scripts/install-service-linux.sh server — no .NET needed on the target.
#
#   scripts/deploy-server.sh [options] <user@host>     # or an ssh-config alias, e.g. `vps`
#
# The target must run systemd. The server needs NO shared secret up front — clients are added in its
# web UI (each gets a server-minted node key); without --psk-file the target keeps/generates its own
# PSK for the default network. A supplied PSK travels over ssh stdin — never in argv, process lists
# or logs; an existing target PSK is never overwritten. sudo is used on the target only when the ssh
# user is not root (the ssh user must then be a passwordless sudoer).
#
# Migration: if the target runs the legacy container deploy (idnet-server.service whose ExecStart
# drives docker/podman), it is replaced in place — unit + update timer stopped, container removed,
# /var/lib/idnet kept and re-owned by the service user, the pinned web token from
# /etc/idnet/container.env reused unless --web-token overrides it.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TARGET=""
EXIT_NODE=false
TCP_PORT=7443
UDP_PORT=7443
PSK_FILE=""
WEB_TOKEN=""
REMOTE_DIR="/opt/idnet"
SSH_PORT=""
SSH_OPTS=()
FIREWALL=false
RESTORE_FILE=""
UNIT="idnet-server"                 # the binary and the legacy container deploy share this unit name
DATA_DIR="/var/lib/idnet"           # same for both — that is what makes the in-place migration lossless
WEB_PORT=8787                       # installer default (web UI on by default, loopback-only)
DRY_RUN=false
REMOVE=false
PURGE_DATA=false

usage() {
  cat <<'USAGE'
Deploy the idnet coordination server to a remote host over SSH.

Usage: scripts/deploy-server.sh [options] <user@host>

No container involved: the standalone binary is built here, rsynced to the target and installed as
a systemd service via scripts/install-service-linux.sh (no .NET needed on the target; systemd required).
A legacy container deploy of the server (idnet-server.service driving docker/podman) is replaced in
place — state (/var/lib/idnet) and the pinned web token survive.

Options:
  --exit-node       run the server as the internet exit gateway too (registers into the default network; runs root)
  --tcp PORT        control TCP port (default 7443)
  --udp PORT        data UDP port (default 7443)
  --psk-file PATH   local PSK file to install as the default network's PSK (built-in exit gateway).
                    Default: ./idnet-psk.hex if present; otherwise the target keeps its existing one or
                    mints a private one into networks.json. An existing target PSK is never overwritten.
  --web-token CODE  admin code for the web UI (default: the legacy container deploy's pinned token, else
                    generated on the target and printed to the journal once). Sent over ssh stdin —
                    never in argv, process lists or logs.
  --remote-dir DIR  remote staging dir for the binary/installer (default /opt/idnet)
  --port N          SSH port (default: from ssh config)
  --ssh-opt OPT     extra ssh option, repeatable (e.g. -i ~/.ssh/vps_key)
  --firewall        also open the TCP/UDP ports on the target (ufw or firewalld, if present)
  --restore FILE    upload a web-UI backup archive over ssh stdin and restore it in place: stop the unit,
                    safety-copy /var/lib/idnet to /var/lib/idnet.pre-restore-<stamp>, extract, start.
                    The server must already be deployed on the target.
  -n, --dry-run     print the commands; change nothing
  --remove          uninstall from the target (a leftover container deploy is cleaned up too, best effort)
  --purge-data      with --remove: also delete the PSK and state (/etc/idnet, /var/lib/idnet)
  -h, --help        show this help

Examples:
  scripts/deploy-server.sh vps                          # ssh alias
  scripts/deploy-server.sh root@1.2.3.4 --tcp 7443 --udp 7443 --firewall
  scripts/deploy-server.sh vps --exit-node
  scripts/deploy-server.sh vps --restore ./idnet-backup-2026.09.23-120000.tar.gz
  scripts/deploy-server.sh vps --remove --purge-data
USAGE
}

# ---- argument parsing --------------------------------------------------------------
while [[ $# -gt 0 ]]; do
  case "$1" in
    --exit-node)  EXIT_NODE=true; shift ;;
    --tcp)        TCP_PORT="$2"; shift 2 ;;
    --udp)        UDP_PORT="$2"; shift 2 ;;
    --psk-file)   PSK_FILE="$2"; shift 2 ;;
    --web-token)  WEB_TOKEN="$2"; shift 2 ;;
    --remote-dir) REMOTE_DIR="$2"; shift 2 ;;
    --port)       SSH_PORT="$2"; shift 2 ;;
    --ssh-opt)    SSH_OPTS+=("$2"); shift 2 ;;
    --firewall)   FIREWALL=true; shift ;;
    --restore)    RESTORE_FILE="$2"; shift 2 ;;
    -n|--dry-run) DRY_RUN=true; shift ;;
    --remove)     REMOVE=true; shift ;;
    --purge-data) PURGE_DATA=true; shift ;;
    -h|--help)    usage; exit 0 ;;
    -*)           echo "unknown argument: $1" >&2; usage; exit 2 ;;
    *) [[ -z "$TARGET" ]] || { echo "error: only one target (got '$TARGET' and '$1')" >&2; exit 2; }
       TARGET="$1"; shift ;;
  esac
done
[[ -n "$TARGET" ]] || { usage; exit 2; }
if [[ -n "$RESTORE_FILE" ]]; then
  $REMOVE && { echo "error: --restore combines with neither --remove." >&2; exit 2; }
  [[ -s "$RESTORE_FILE" ]] || { echo "error: --restore '$RESTORE_FILE' is missing or empty." >&2; exit 2; }
fi

# ---- ssh plumbing -------------------------------------------------------------------
SSH=(ssh)
[[ -n "$SSH_PORT" ]] && SSH+=(-p "$SSH_PORT")
SSH+=("${SSH_OPTS[@]}")
RSYNC_SSH="ssh"
[[ -n "$SSH_PORT" ]] && RSYNC_SSH+=" -p ${SSH_PORT}"
[[ ${#SSH_OPTS[@]} -gt 0 ]] && RSYNC_SSH+=" ${SSH_OPTS[*]}"

# Run one command on the target. Dry-run: print it, change nothing.
rsh() { if $DRY_RUN; then echo "+ ssh $TARGET $*"; else "${SSH[@]}" "$TARGET" "$@"; fi; }

# ---- target state (probed once) ------------------------------------------------------
REMOTE_USER=""
REMOTE_ARCH=""
SUDO=""

probe_target() {
  $DRY_RUN && return
  REMOTE_USER="$(rsh 'id -un')"
  REMOTE_ARCH="$(rsh 'uname -m')"
  if ! rsh 'command -v systemctl >/dev/null 2>&1 && test -d /run/systemd/system'; then
    echo "error: no systemd on $TARGET — the server is installed as a systemd service." >&2
    exit 1
  fi
  if [[ "$REMOTE_USER" != "root" ]]; then
    if rsh 'command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null'; then
      SUDO="sudo"
    else
      echo "error: ssh user '$REMOTE_USER' on $TARGET is not root and has no passwordless sudo." >&2
      exit 1
    fi
  fi
  echo "-- target: $TARGET  user=$REMOTE_USER arch=$REMOTE_ARCH"
}

prepare_remote_dir() {
  if $DRY_RUN; then echo "+ (remote) ensure dir $REMOTE_DIR is user-writable"; return 0; fi
  local parent; parent="$(dirname "$REMOTE_DIR")"
  if ! rsh "test -d '$REMOTE_DIR'"; then
    if rsh "test -w '$parent'"; then
      rsh "mkdir -p '$REMOTE_DIR'"
    else
      rsh "$SUDO mkdir -p '$REMOTE_DIR' && $SUDO chown '$REMOTE_USER' '$REMOTE_DIR'"
    fi
  elif ! rsh "test -w '$REMOTE_DIR'"; then
    rsh "$SUDO chown '$REMOTE_USER' '$REMOTE_DIR'"
  fi
}

# ---- legacy container deploy (migration) ---------------------------------------------
# The container and the binary deploys share the unit name idnet-server.service — classify by
# ExecStart: a docker/podman `run` is the container form. Replacing it in place keeps /var/lib/idnet
# (the state both forms use) and reuses the pinned web token, so existing clients keep working.
LEGACY_CONTAINER=false

detect_legacy_container() {
  $DRY_RUN && return
  rsh "grep -qsE '^ExecStart=.*(docker|podman)' /etc/systemd/system/$UNIT.service" \
    && LEGACY_CONTAINER=true || true
}

migrate_container_server() {
  [[ "$LEGACY_CONTAINER" == true ]] || return 0
  echo "-- replacing the container server install (idnet-server.service) with the binary server"
  if $DRY_RUN; then
    echo "+ ssh $TARGET 'stop idnet-server + update timer, rm -f the container, read/reuse IDNET_WEB_TOKEN from /etc/idnet/container.env, remove env file + timer units'"
    return 0
  fi
  rsh "$SUDO systemctl disable --now ${UNIT}-update.timer 2>/dev/null || true"
  rsh "$SUDO systemctl disable --now $UNIT.service 2>/dev/null || true"
  # The container is ephemeral (--rm) but may still be running; the engine is docker or podman.
  rsh "sh -c 'command -v docker >/dev/null 2>&1 && $SUDO docker rm -f $UNIT 2>/dev/null; command -v podman >/dev/null 2>&1 && $SUDO podman rm -f $UNIT 2>/dev/null; true'"
  # Reuse the pinned web token unless --web-token was given (an update must not break admin access).
  if [[ -z "$WEB_TOKEN" ]]; then
    local legacy_token=""
    legacy_token="$(rsh "$SUDO grep -s '^IDNET_WEB_TOKEN=' /etc/idnet/container.env | cut -d= -f2-" || true)"
    if [[ -n "$legacy_token" ]]; then WEB_TOKEN="$legacy_token"; echo "  reusing the container deploy's pinned web token (pass --web-token to override)"; fi
  fi
  rsh "$SUDO rm -f /etc/idnet/container.env $REMOTE_DIR/idnet-update.sh $REMOTE_DIR/idnet-restore \
        /etc/systemd/system/${UNIT}-update.service /etc/systemd/system/${UNIT}-update.timer && $SUDO systemctl daemon-reload"
}

# ---- PSK (optional) -------------------------------------------------------------------
# The server itself needs no shared secret up front (clients are added in its web UI). Upload one
# only when the user has it: --psk-file > ./idnet-psk.hex. An existing target PSK always wins — an
# installed server's default-network PSK lives in networks.json and must not be clobbered mid-mesh.
PSK_SOURCE=""
REMOTE_PSK="/etc/idnet/psk.hex"
PSK_ARGS=()                       # installer args for the PSK: () or (--psk-file /etc/idnet/psk.hex)

resolve_psk() {
  if [[ -n "$PSK_FILE" ]]; then
    [[ -s "$PSK_FILE" ]] || { echo "error: --psk-file '$PSK_FILE' is missing or empty." >&2; exit 1; }
    PSK_SOURCE="$PSK_FILE"
  elif [[ -s "$REPO_ROOT/idnet-psk.hex" ]]; then
    PSK_SOURCE="$REPO_ROOT/idnet-psk.hex"
  fi
}

upload_psk() { # fills PSK_ARGS for the installer call when a target-side PSK file applies
  if [[ -z "$PSK_SOURCE" ]]; then
    echo "-- PSK: none supplied — the target keeps its existing one at $REMOTE_PSK, else mints a private one into networks.json"
    return 0
  fi
  local have_psk="no"
  $DRY_RUN || have_psk="$(rsh "[ -s '$REMOTE_PSK' ] && echo yes || echo no")"
  if [[ "$have_psk" == "yes" ]]; then
    echo "-- PSK: keeping the target's existing $REMOTE_PSK (never overwritten)"
    PSK_ARGS=(--psk-file "$REMOTE_PSK")
    return 0
  fi
  echo "-- uploading PSK to $REMOTE_PSK (over ssh stdin — never in argv or logs)"
  if $DRY_RUN; then echo "+ ssh $TARGET '<tee > $REMOTE_PSK>' < $PSK_SOURCE"; PSK_ARGS=(--psk-file "$REMOTE_PSK"); return 0; fi
  rsh "$SUDO mkdir -p /etc/idnet"
  "${SSH[@]}" "$TARGET" "$SUDO tee '$REMOTE_PSK' >/dev/null && $SUDO chmod 600 '$REMOTE_PSK'" < "$PSK_SOURCE"
  PSK_ARGS=(--psk-file "$REMOTE_PSK")
}

# ---- deploy --------------------------------------------------------------------------
deploy() {
  local rid="" local_arch=""
  if ! $DRY_RUN; then
    case "$REMOTE_ARCH" in
      x86_64|amd64)   rid="linux-x64" ;;
      aarch64|arm64)  rid="linux-arm64" ;;
      *) echo "error: unsupported target architecture '$REMOTE_ARCH' (x86_64 / aarch64 only)." >&2; exit 1 ;;
    esac
    case "$(uname -m)" in
      x86_64|amd64)   local_arch="linux-x64" ;;
      aarch64|arm64)  local_arch="linux-arm64" ;;
      *) local_arch="" ;;   # building for a Linux RID from a non-Linux machine is fine
    esac
  fi
  local bin="$REPO_ROOT/artifacts/idnet-server"
  if ! $DRY_RUN && [[ ! -f "$bin" || "$local_arch" != "$rid" ]]; then
    echo "== building idnet for $rid (this machine: ${local_arch:-unknown}) =="
    "$REPO_ROOT/scripts/build.sh" -r "$rid" --no-android
  fi
  if ! $DRY_RUN; then
    [[ -f "$bin" ]] || { echo "error: no binary at $bin and the build produced none." >&2; exit 1; }
  fi

  prepare_remote_dir
  echo "-- syncing idnet-server binary + installer to $TARGET:$REMOTE_DIR/"
  if $DRY_RUN; then
    echo "+ rsync -az $bin $TARGET:$REMOTE_DIR/idnet-server"
    echo "+ rsync -az $REPO_ROOT/scripts/install-service-linux.sh $TARGET:$REMOTE_DIR/"
  else
    rsync -az -e "$RSYNC_SSH" "$bin" "$TARGET:$REMOTE_DIR/idnet-server"
    rsync -az -e "$RSYNC_SSH" "$REPO_ROOT/scripts/install-service-linux.sh" "$TARGET:$REMOTE_DIR/"
  fi

  upload_psk

  local remote_cmd=(bash "$REMOTE_DIR/install-service-linux.sh" server --bin "$REMOTE_DIR/idnet-server" \
                    --tcp "$TCP_PORT" --udp "$UDP_PORT")
  $EXIT_NODE && remote_cmd+=(--exit-node)
  [[ ${#PSK_ARGS[@]} -gt 0 ]] && remote_cmd+=("${PSK_ARGS[@]}")
  # The --web-token value is injected on the target from stdin (the remote shell reads it into $t),
  # so the code itself never appears in any argv, process list or log.
  [[ -n "$WEB_TOKEN" ]] && remote_cmd+=(--web-token '"$t"')   # literal "$t": expanded by the TARGET shell
  echo "-- installing systemd unit on the target (role=server$([[ "$EXIT_NODE" == true ]] && echo ' + exit-node')$([[ ${#PSK_ARGS[@]} -gt 0 ]] && echo ' + psk file')$([[ -n "$WEB_TOKEN" ]] && echo ' + web token'))"
  if $DRY_RUN; then
    if [[ -n "$WEB_TOKEN" ]]; then echo "+ ssh $TARGET 'read -r t; ${remote_cmd[*]}'   (web token via stdin)"
    else echo "+ ssh $TARGET $SUDO ${remote_cmd[*]}"; fi
  elif [[ -n "$WEB_TOKEN" ]]; then
    printf '%s\n' "$WEB_TOKEN" | "${SSH[@]}" "$TARGET" "read -r t; $SUDO ${remote_cmd[*]}"
  else
    rsh "$SUDO" "${remote_cmd[@]}"
  fi

  wait_healthy
}

# Wait for the deployed server: a TCP probe on the web port (bash /dev/tcp — no curl dependency),
# journal tail on failure. The installer already started the unit; this is the end-to-end check.
wait_healthy() {
  if $DRY_RUN; then echo "+ (remote) wait for tcp :$WEB_PORT on the target (~60 s budget)"; return 0; fi
  echo "-- waiting for idnet-server to be healthy (web tcp :${WEB_PORT}, up to ~60 s)…"
  rsh "ok=false; for i in \$(seq 1 30); do bash -c 'exec 3<>/dev/tcp/127.0.0.1/${WEB_PORT}' 2>/dev/null && { ok=true; break; }; sleep 2; done; \$ok || { echo 'error: idnet-server did not come up (web port ${WEB_PORT} unreachable)' >&2; journalctl -u $UNIT --no-pager -n 30 >&2 || true; exit 1; }"
  rsh "$SUDO systemctl is-active $UNIT.service | sed 's/^/  status : /'"
}

open_firewall() {
  echo "-- opening firewall ports on the target"
  rsh "sh -c 'if command -v ufw >/dev/null 2>&1; then $SUDO ufw allow ${TCP_PORT}/tcp && $SUDO ufw allow ${UDP_PORT}/udp; \
elif command -v firewall-cmd >/dev/null 2>&1; then $SUDO firewall-cmd --permanent --add-port=${TCP_PORT}/tcp --add-port=${UDP_PORT}/udp && $SUDO firewall-cmd --reload; \
else echo \"note: neither ufw nor firewalld on the target — open ${TCP_PORT}/tcp+udp manually.\" >&2; fi'"
}

# ---- restore ---------------------------------------------------------------------------
restore_remote() { # $1 = local archive path (a web-UI backup tar.gz)
  local file="$1" stamp remote_arch user=""
  if ! $DRY_RUN && ! rsh "[ -e /etc/systemd/system/$UNIT.service ]"; then
    echo "error: no idnet-server unit on $TARGET — deploy the server first." >&2; exit 1
  fi
  stamp="$(date +%Y.%m.%d-%H%M%S)"
  remote_arch="$REMOTE_DIR/restore-$stamp.tar.gz"
  if $DRY_RUN; then
    echo "+ ssh $TARGET '<cat > $remote_arch>' < $file   (archive over stdin — never in argv or logs)"
    echo "+ (remote) stop $UNIT, safety-copy $DATA_DIR -> ${DATA_DIR}.pre-restore-$stamp, extract, chown, start"
    return 0
  fi
  rsh "$SUDO mkdir -p '$REMOTE_DIR'"
  echo "-- uploading the backup archive to $TARGET:$remote_arch (ssh stdin)"
  "${SSH[@]}" "$TARGET" "$SUDO sh -c 'cat > $remote_arch && chmod 600 $remote_arch'" < "$file"
  echo "-- restoring (stop, safety-copy the data dir, extract, start)…"
  rsh "$SUDO systemctl stop $UNIT.service 2>/dev/null || true"
  rsh "$SUDO sh -c 'set -e; [ -d $DATA_DIR ] && cp -a $DATA_DIR ${DATA_DIR}.pre-restore-$stamp; mkdir -p $DATA_DIR; tar xzf $remote_arch -C $DATA_DIR'"
  user="$(rsh "grep -s '^User=' /etc/systemd/system/$UNIT.service | cut -d= -f2" || true)"
  [[ -n "$user" ]] || user=root
  rsh "$SUDO chown -R '$user:$user' $DATA_DIR 2>/dev/null || true"
  rsh "$SUDO systemctl start $UNIT.service"
  wait_healthy
  rsh "$SUDO rm -f '$remote_arch'"
  cat <<EOF

== restore finished on $TARGET ==
  the previous state dir was kept as a safety copy: ${DATA_DIR}.pre-restore-$stamp
  logs : ssh $TARGET 'journalctl -u $UNIT -f'
  (remove the uploaded archive from $REMOTE_DIR once verified — it is a full credential dump)
EOF
}

# ---- remove --------------------------------------------------------------------------
remove_remote() {
  echo "== removing idnet server from $TARGET =="
  # Leftover container deploy, best effort: update timer + staging scripts, env file, the ephemeral
  # container (engine docker or podman). The shared unit name is handled below either way.
  rsh "$SUDO systemctl disable --now ${UNIT}-update.timer 2>/dev/null || true"
  rsh "sh -c 'command -v docker >/dev/null 2>&1 && $SUDO docker rm -f $UNIT 2>/dev/null; command -v podman >/dev/null 2>&1 && $SUDO podman rm -f $UNIT 2>/dev/null; true'"
  rsh "$SUDO rm -f /etc/idnet/container.env $REMOTE_DIR/idnet-update.sh $REMOTE_DIR/idnet-restore \
        /etc/systemd/system/${UNIT}-update.service /etc/systemd/system/${UNIT}-update.timer && $SUDO systemctl daemon-reload || true"
  # systemd service + installed binary + staging dir.
  rsh "if [ -e /etc/systemd/system/$UNIT.service ]; then $SUDO systemctl disable --now $UNIT.service 2>/dev/null || true; $SUDO rm -f /etc/systemd/system/$UNIT.service; $SUDO systemctl daemon-reload || true; fi"
  rsh "$SUDO rm -f /usr/local/bin/idnet-server"
  rsh "$SUDO rm -rf '$REMOTE_DIR'"
  if $PURGE_DATA; then
    echo "--purge-data: deleting /etc/idnet and the state dir"
    rsh "$SUDO rm -rf /etc/idnet /var/lib/idnet"
    echo "removed (PSK and state purged)."
  else
    echo "removed. (PSK/state kept: $REMOTE_PSK and $DATA_DIR — pass --purge-data to delete them.)"
  fi
}

# ---- main ----------------------------------------------------------------------------
if $REMOVE; then
  probe_target
  remove_remote
  exit 0
fi

probe_target
detect_legacy_container

if [[ -n "$RESTORE_FILE" ]]; then
  # A restore targets an installed BINARY server — the legacy container form must be migrated first.
  if ! $DRY_RUN && $LEGACY_CONTAINER; then
    echo "error: $TARGET runs the legacy container deploy — migrate it first (re-run without --restore), then restore." >&2
    exit 1
  fi
  restore_remote "$RESTORE_FILE"
  exit 0
fi

$LEGACY_CONTAINER && migrate_container_server
resolve_psk
deploy
$FIREWALL && open_firewall

ADMIN_NOTE="admin code is printed to the logs (journalctl -u idnet-server | grep 'admin code')"
[[ -n "$WEB_TOKEN" ]] && ADMIN_NOTE="admin code is the one you passed with --web-token$([[ "$LEGACY_CONTAINER" == true ]] && echo ' (reused from the container deploy)')"
cat <<EOF

== idnet server deployed to $TARGET (systemd) ==
  status : ssh $TARGET '$SUDO systemctl status $UNIT'
  logs   : ssh $TARGET '$SUDO journalctl -u $UNIT -f'
  update : re-run this script — binary and unit are replaced in place (data + PSK + token survive)
  remove : scripts/deploy-server.sh $TARGET --remove$([[ "$PURGE_DATA" == true ]] && echo ' --purge-data')
  clients: add them in the web UI on the target's loopback — tunnel in with
            ssh -L ${WEB_PORT}:127.0.0.1:${WEB_PORT} $TARGET   ($ADMIN_NOTE)
            (with --exit-node the web UI also binds the overlay IP, reachable by mesh members)
  ports  : open ${TCP_PORT}/tcp + ${UDP_PORT}/udp in your firewall$([[ "$FIREWALL" == true ]] && echo ' (done via --firewall)') — and in your CLOUD provider's firewall too; the web UI is loopback-only, never opened.
EOF
if [[ ${#PSK_ARGS[@]} -gt 0 ]]; then
  echo "  PSK    : installed at $REMOTE_PSK on the target (default network + built-in exit gateway)."
else
  echo "  PSK    : managed on the target — minted into networks.json when absent; clients join with configs from the web UI."
fi
