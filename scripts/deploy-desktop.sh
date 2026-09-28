#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TARGET=""
REMOTE_DIR="/opt/idnet"
SSH_PORT=""
SSH_OPTS=()
FIREWALL=false
WEB_PORT=8788
WEB_TOKEN=""
DRY_RUN=false
REMOVE=false
PURGE_DATA=false

usage() {
  cat <<'USAGE'
Deploy idnet-client-linux to a remote Ubuntu host over SSH with web UI enabled.

Usage: scripts/deploy-desktop.sh [options] <user@host>

Builds the standalone binary locally, rsyncs it to the target and installs a systemd unit
via scripts/install-service-linux.sh desktop — no .NET needed on the target.
The client starts without a config: open the web UI in a browser and upload one there.

Options:
  --remote-dir DIR  remote staging dir for the binary/installer (default /opt/idnet)
  --port N          SSH port (default: from ssh config)
  --ssh-opt OPT     extra ssh option, repeatable (e.g. -i ~/.ssh/vps_key)
  --firewall        also open the web UI port on the target (ufw or firewalld, if present)
  --web-port PORT   web UI port for the desktop client (default 8788)
  --web-token CODE  REQUIRED: admin code for the web UI (persists across updates).
                    Sent over ssh stdin — never in argv, process lists or logs.
  -n, --dry-run     print the commands; change nothing
  --remove          uninstall from the target
  --purge-data      with --remove: also delete the client state (/etc/idnet, /var/lib/idnet)
  -h, --help        show this help

Examples:
  scripts/deploy-desktop.sh my-vps --web-token MY_SECRET
  scripts/deploy-desktop.sh root@1.2.3.4 --web-token MY_SECRET --firewall
  scripts/deploy-desktop.sh my-vps --web-port 9000 --web-token MY_SECRET
  scripts/deploy-desktop.sh my-vps --remove --purge-data
USAGE
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --remote-dir) REMOTE_DIR="$2"; shift 2 ;;
    --port)       SSH_PORT="$2"; shift 2 ;;
    --ssh-opt)    SSH_OPTS+=("$2"); shift 2 ;;
    --firewall)   FIREWALL=true; shift ;;
    --web-port)   WEB_PORT="$2"; shift 2 ;;
    --web-token)  WEB_TOKEN="$2"; shift 2 ;;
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
if ! $REMOVE && [[ -z "$WEB_TOKEN" ]]; then
  echo "error: --web-token CODE is required (persists across updates)." >&2
  exit 2
fi

SSH=(ssh)
[[ -n "$SSH_PORT" ]] && SSH+=(-p "$SSH_PORT")
SSH+=("${SSH_OPTS[@]}")
RSYNC_SSH="ssh"
[[ -n "$SSH_PORT" ]] && RSYNC_SSH+=" -p ${SSH_PORT}"
[[ ${#SSH_OPTS[@]} -gt 0 ]] && RSYNC_SSH+=" ${SSH_OPTS[*]}"

rsh() { if $DRY_RUN; then echo "+ ssh $TARGET $*"; else "${SSH[@]}" "$TARGET" "$@"; fi; }

REMOTE_USER=""
REMOTE_ARCH=""
SUDO=""

probe_target() {
  $DRY_RUN && return
  REMOTE_USER="$(rsh 'id -un')"
  REMOTE_ARCH="$(rsh 'uname -m')"
  if ! rsh 'command -v systemctl >/dev/null 2>&1 && test -d /run/systemd/system'; then
    echo "error: no systemd on $TARGET — idnet-client-linux is installed as a systemd service." >&2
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
  if $DRY_RUN; then echo "+ (remote) ensure dir $REMOTE_DIR is user-writable"; return; fi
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
      *) local_arch="" ;;
    esac
  fi
  local bin="$REPO_ROOT/artifacts/idnet-client-linux"
  if ! $DRY_RUN && [[ ! -f "$bin" || "$local_arch" != "$rid" ]]; then
    echo "== building idnet-client-linux for $rid (this machine: ${local_arch:-unknown}) =="
    "$REPO_ROOT/scripts/build.sh" -r "$rid" --no-android
  fi
  if ! $DRY_RUN; then
    [[ -f "$bin" ]] || { echo "error: no binary at $bin and the build produced none." >&2; exit 1; }
  fi

  prepare_remote_dir
  echo "-- syncing idnet-client-linux binary + installer to $TARGET:$REMOTE_DIR/"
  if $DRY_RUN; then
    echo "+ rsync -az $bin $TARGET:$REMOTE_DIR/idnet-client-linux"
    echo "+ rsync -az $REPO_ROOT/scripts/install-service-linux.sh $TARGET:$REMOTE_DIR/"
  else
    rsync -az -e "$RSYNC_SSH" "$bin" "$TARGET:$REMOTE_DIR/idnet-client-linux"
    rsync -az -e "$RSYNC_SSH" "$REPO_ROOT/scripts/install-service-linux.sh" "$TARGET:$REMOTE_DIR/"
  fi

  local remote_cmd=(bash "$REMOTE_DIR/install-service-linux.sh" desktop \
                    --bin "$REMOTE_DIR/idnet-client-linux" \
                    --web "$WEB_PORT" \
                    --web-token '"$t"')
  echo "-- installing systemd unit on the target (role=desktop, web-ui on port $WEB_PORT)"
  if $DRY_RUN; then
    echo "+ ssh $TARGET 'read -r t; ${remote_cmd[*]}'   (web token via stdin)"
  else
    printf '%s\n' "$WEB_TOKEN" | "${SSH[@]}" "$TARGET" "read -r t; $SUDO ${remote_cmd[*]}"
  fi
}

open_firewall() {
  echo "-- opening firewall ports on the target"
  rsh "sh -c 'if command -v ufw >/dev/null 2>&1; then $SUDO ufw allow ${WEB_PORT}/tcp; \
elif command -v firewall-cmd >/dev/null 2>&1; then $SUDO firewall-cmd --permanent --add-port=${WEB_PORT}/tcp && $SUDO firewall-cmd --reload; \
else echo \"note: neither ufw nor firewalld on the target — open ${WEB_PORT}/tcp manually.\" >&2; fi'"
}

remove_remote() {
  echo "== removing idnet-client-linux from $TARGET =="
  rsh "if [ -e /etc/systemd/system/idnet-client-linux.service ]; then $SUDO systemctl disable --now idnet-client-linux.service 2>/dev/null || true; $SUDO rm -f /etc/systemd/system/idnet-client-linux.service; $SUDO systemctl daemon-reload || true; fi"
  rsh "$SUDO rm -f /usr/local/bin/idnet-client-linux"
  rsh "$SUDO rm -rf '$REMOTE_DIR'"
  $PURGE_DATA && rsh "$SUDO rm -rf /etc/idnet /var/lib/idnet"
  if $PURGE_DATA; then echo "removed (state purged)."; else
    echo "removed. (client state kept: /etc/idnet and /var/lib/idnet — pass --purge-data to delete them.)"; fi
}

if $REMOVE; then
  probe_target
  remove_remote
  exit 0
fi

probe_target
deploy
$FIREWALL && open_firewall

cat <<EOF

== idnet-client-linux deployed to $TARGET (systemd) ==
  status : ssh $TARGET '$SUDO systemctl status idnet-client-linux'
  logs   : ssh $TARGET '$SUDO journalctl -u idnet-client-linux -f'
  update : re-run this script with the same --web-token to update in place
  remove : scripts/deploy-desktop.sh $TARGET --remove
  web ui : tunnel in with
           ssh -L ${WEB_PORT}:127.0.0.1:${WEB_PORT} $TARGET
           then open http://127.0.0.1:${WEB_PORT}/?token=<your-token>
           upload your client config through the web UI
EOF
echo "  ports  : open ${WEB_PORT}/tcp in your firewall$([[ "$FIREWALL" == true ]] && echo ' (done via --firewall)')."
