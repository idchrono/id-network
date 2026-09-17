#!/usr/bin/env bash
# Deploy the idnet coordination SERVER to a remote host over SSH — the "send it to the VPS" step.
# Thin transport layer over the existing installers; the SAME two backends run on the target:
#   docker   rsync the source to the target, build the image THERE, run scripts/container.sh serve
#   systemd  build the standalone binary HERE (scripts/build.sh), rsync it, run scripts/install-service.sh server
#
#   scripts/deploy-server.sh [options] <user@host>     # or an ssh-config alias, e.g. `vps`
#
# The backend is auto-detected on the target (a container engine wins over systemd).
# The server needs NO shared secret — clients are added in its web UI. A PSK is only uploaded
# when you have one (--psk-file or ./idnet-psk.hex): legacy shared-PSK clients and the exit
# gateway still use it; otherwise the target keeps/generates its own. When uploaded, the secret
# travels over ssh stdin — never in argv, process lists or logs.
# sudo is used on the target only when the ssh user is not root and cannot already reach the
# container engine (the ssh user must then be a passwordless sudoer).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TARGET=""
ENGINE=auto                   # auto | docker | systemd
EXIT_NODE=false
TCP_PORT=7443
UDP_PORT=7443
PSK_FILE=""
REMOTE_DIR="/opt/idnet"
SSH_PORT=""
SSH_OPTS=()
FIREWALL=false
DRY_RUN=false
REMOVE=false
PURGE_DATA=false

usage() {
  cat <<'USAGE'
Deploy the idnet coordination server to a remote host over SSH.

Usage: scripts/deploy-server.sh [options] <user@host>

Backends (auto-detected on the target; a container engine wins over systemd):
  docker   rsync the source to the target, build the image there, start it via scripts/container.sh
  systemd  build the standalone binary here, rsync it over, install a unit via scripts/install-service.sh

Options:
  --engine NAME     docker | systemd (default: auto)
  --exit-node       run the server as the internet exit gateway too (uses the legacy shared PSK)
  --tcp PORT        control TCP port (default 7443)
  --udp PORT        data UDP port (default 7443)
  --psk-file PATH   local PSK file to install for legacy shared-PSK clients / the exit gateway
                    (default: ./idnet-psk.hex if present; otherwise the target keeps or generates its own)
  --remote-dir DIR  remote staging dir for the binary/source (default /opt/idnet)
  --port N          SSH port (default: from ssh config)
  --ssh-opt OPT     extra ssh option, repeatable (e.g. -i ~/.ssh/vps_key)
  --firewall        also open the TCP/UDP ports on the target (ufw or firewalld, if present)
  -n, --dry-run     print the commands; change nothing
  --remove          uninstall from the target (both backends, best effort)
  --purge-data      with --remove: also delete the PSK and state (/etc/idnet, /var/lib/idnet)
  -h, --help        show this help

Examples:
  scripts/deploy-server.sh vps                          # ssh alias, auto backend
  scripts/deploy-server.sh root@1.2.3.4 --tcp 7443 --udp 7443 --firewall
  scripts/deploy-server.sh vps --engine docker --exit-node
  scripts/deploy-server.sh vps --remove --purge-data
USAGE
}

# ---- argument parsing --------------------------------------------------------------
while [[ $# -gt 0 ]]; do
  case "$1" in
    --engine)     ENGINE="$2"; shift 2 ;;
    --exit-node)  EXIT_NODE=true; shift ;;
    --tcp)        TCP_PORT="$2"; shift 2 ;;
    --udp)        UDP_PORT="$2"; shift 2 ;;
    --psk-file)   PSK_FILE="$2"; shift 2 ;;
    --remote-dir) REMOTE_DIR="$2"; shift 2 ;;
    --port)       SSH_PORT="$2"; shift 2 ;;
    --ssh-opt)    SSH_OPTS+=("$2"); shift 2 ;;
    --firewall)   FIREWALL=true; shift ;;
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
case "$ENGINE" in auto|docker|systemd) ;; *) echo "error: --engine must be 'docker' or 'systemd' (got '$ENGINE')" >&2; exit 2 ;; esac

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

detect_engine() {
  [[ "$ENGINE" != auto ]] && return
  if $DRY_RUN; then
    ENGINE=systemd
    echo "(dry-run: assuming the systemd backend; pass --engine docker to preview that path)"
    return
  fi
  if rsh 'command -v docker >/dev/null 2>&1 || command -v podman >/dev/null 2>&1'; then
    ENGINE=docker
  elif rsh 'command -v systemctl >/dev/null 2>&1 && test -d /run/systemd/system'; then
    ENGINE=systemd
  else
    echo "error: no container engine (docker/podman) and no systemd on $TARGET — pick one with --engine." >&2
    exit 1
  fi
}

probe_target() {
  $DRY_RUN && return
  REMOTE_USER="$(rsh 'id -un')"
  REMOTE_ARCH="$(rsh 'uname -m')"
  if [[ "$REMOTE_USER" != "root" ]]; then
    if rsh 'command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null'; then
      SUDO="sudo"
    elif rsh '({ docker info || podman info; } >/dev/null 2>&1)'; then
      SUDO=""   # user already has engine access (docker group or rootless podman)
    else
      echo "error: ssh user '$REMOTE_USER' on $TARGET is not root, has no passwordless sudo and no" >&2
      echo "       direct container access — make the user a passwordless sudoer or add it to the docker group." >&2
      exit 1
    fi
  fi
  echo "-- target: $TARGET  user=$REMOTE_USER arch=$REMOTE_ARCH  engine=$ENGINE"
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

# ---- PSK (optional) -------------------------------------------------------------------
# The server itself needs no shared secret (clients are added in its web UI). Upload one only
# when the user has it: --psk-file > ./idnet-psk.hex. Otherwise the target keeps/generates its own.
PSK_SOURCE=""
REMOTE_PSK=""
resolve_psk() {
  if [[ "$ENGINE" == systemd ]]; then REMOTE_PSK="/etc/idnet/psk.hex"; else REMOTE_PSK="$REMOTE_DIR/idnet-psk.hex"; fi
  if [[ -n "$PSK_FILE" ]]; then
    [[ -s "$PSK_FILE" ]] || { echo "error: --psk-file '$PSK_FILE' is missing or empty." >&2; exit 1; }
    PSK_SOURCE="$PSK_FILE"
  elif [[ -s "$REPO_ROOT/idnet-psk.hex" ]]; then
    PSK_SOURCE="$REPO_ROOT/idnet-psk.hex"
  fi
}

upload_psk() {
  if [[ -z "$PSK_SOURCE" ]]; then
    if [[ "$ENGINE" == docker && "$EXIT_NODE" != true ]]; then
      echo "-- PSK: none needed — clients are added in the server's web UI"
    else
      echo "-- PSK: none supplied — the target keeps its existing secret at $REMOTE_PSK or generates one"
    fi
    return
  fi
  echo "-- uploading PSK to $REMOTE_PSK (over ssh stdin — never in argv or logs)"
  if $DRY_RUN; then echo "+ ssh $TARGET '<tee/cat > $REMOTE_PSK>' < $PSK_SOURCE"; return; fi
  if [[ "$ENGINE" == systemd ]]; then
    rsh "$SUDO mkdir -p /etc/idnet"
    "${SSH[@]}" "$TARGET" "$SUDO tee '$REMOTE_PSK' >/dev/null && $SUDO chmod 600 '$REMOTE_PSK'" < "$PSK_SOURCE"
  else
    "${SSH[@]}" "$TARGET" "umask 077 && cat > '$REMOTE_PSK'" < "$PSK_SOURCE"
  fi
}

# ---- backends ------------------------------------------------------------------------
deploy_systemd() {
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
    echo "+ rsync -az $REPO_ROOT/scripts/install-service.sh $TARGET:$REMOTE_DIR/"
  else
    rsync -az -e "$RSYNC_SSH" "$bin" "$TARGET:$REMOTE_DIR/idnet-server"
    rsync -az -e "$RSYNC_SSH" "$REPO_ROOT/scripts/install-service.sh" "$TARGET:$REMOTE_DIR/"
  fi

  upload_psk

  local remote_cmd=(bash "$REMOTE_DIR/install-service.sh" server --bin "$REMOTE_DIR/idnet-server" \
                    --tcp "$TCP_PORT" --udp "$UDP_PORT")
  $EXIT_NODE && remote_cmd+=(--exit-node)
  echo "-- installing systemd unit on the target (role=server$([[ "$EXIT_NODE" == true ]] && echo ' + exit-node'))"
  rsh "$SUDO" "${remote_cmd[@]}"
}

deploy_docker() {
  prepare_remote_dir
  echo "-- syncing source to $TARGET:$REMOTE_DIR/ (the image builds on the target — no .NET needed here)"
  if $DRY_RUN; then
    echo "+ rsync -az --exclude .git/artifacts/bin/obj/idnet-psk*.hex ... $REPO_ROOT/ $TARGET:$REMOTE_DIR/"
  else
    rsync -az -e "$RSYNC_SSH" \
      --exclude '.git' --exclude 'artifacts/' --exclude 'bin/' --exclude 'obj/' \
      --exclude 'idnet-psk*.hex' --exclude 'TestResults/' --exclude 'knowledge-base/' \
      "$REPO_ROOT/" "$TARGET:$REMOTE_DIR/"
  fi

  upload_psk

  local remote_cmd=(bash scripts/container.sh serve --tcp "$TCP_PORT" --udp "$UDP_PORT")
  $EXIT_NODE && remote_cmd+=(--exit-node)
  echo "-- starting the server container on the target (compose profile: $([[ "$EXIT_NODE" == true ]] && echo exit || echo server))"
  rsh "cd '$REMOTE_DIR' && $SUDO ${remote_cmd[*]}"
}

open_firewall() {
  echo "-- opening firewall ports on the target"
  rsh "sh -c 'if command -v ufw >/dev/null 2>&1; then $SUDO ufw allow ${TCP_PORT}/tcp && $SUDO ufw allow ${UDP_PORT}/udp; \
elif command -v firewall-cmd >/dev/null 2>&1; then $SUDO firewall-cmd --permanent --add-port=${TCP_PORT}/tcp --add-port=${UDP_PORT}/udp && $SUDO firewall-cmd --reload; \
else echo \"note: neither ufw nor firewalld on the target — open ${TCP_PORT}/tcp+udp manually.\" >&2; fi'"
}

# ---- remove --------------------------------------------------------------------------
remove_remote() {
  local vols=""
  $PURGE_DATA && vols="--volumes"
  echo "== removing idnet server from $TARGET =="
  # Both backends, best effort — whichever (or both) is present.
  rsh "cd '$REMOTE_DIR' 2>/dev/null && $SUDO bash scripts/container.sh down $vols 2>/dev/null || true"
  rsh "if [ -e /etc/systemd/system/idnet-server.service ]; then $SUDO systemctl disable --now idnet-server.service 2>/dev/null || true; $SUDO rm -f /etc/systemd/system/idnet-server.service; $SUDO systemctl daemon-reload || true; fi"
  rsh "$SUDO rm -rf '$REMOTE_DIR'"
  $PURGE_DATA && rsh "$SUDO rm -rf /etc/idnet /var/lib/idnet"
  if $PURGE_DATA; then echo "removed (PSK and state purged)."; else
    echo "removed. (PSK/state kept: /etc/idnet/psk.hex and compose volumes — pass --purge-data to delete them.)"; fi
}

# ---- main ----------------------------------------------------------------------------
if $REMOVE; then
  probe_target
  remove_remote
  exit 0
fi

detect_engine
probe_target
resolve_psk
case "$ENGINE" in
  docker)  deploy_docker ;;
  systemd) deploy_systemd ;;
esac
$FIREWALL && open_firewall

if [[ "$ENGINE" == systemd ]]; then
  cat <<EOF

== idnet server deployed to $TARGET (systemd) ==
  status : ssh $TARGET '$SUDO systemctl status idnet-server'
  logs   : ssh $TARGET '$SUDO journalctl -u idnet-server -f'
  update : re-run this script — binary and unit are replaced in place
  remove : scripts/deploy-server.sh $TARGET --remove
EOF
else
  cat <<EOF

== idnet server deployed to $TARGET ($ENGINE) ==
  status : ssh $TARGET 'cd $REMOTE_DIR && $SUDO bash scripts/container.sh ps'
  logs   : ssh $TARGET 'cd $REMOTE_DIR && $SUDO bash scripts/container.sh logs'
  update : re-run this script — source, image and container are updated in place
  remove : scripts/deploy-server.sh $TARGET --remove
EOF
fi
cat <<EOF
  clients: add them in the web UI on the target's loopback — tunnel in with
           ssh -L 8787:127.0.0.1:8787 $TARGET   (admin code is printed to the logs)
EOF
if [[ -n "$PSK_SOURCE" ]]; then
  echo "  PSK    : installed at $REMOTE_PSK on the target (legacy shared-PSK clients / exit gateway)."
elif [[ "$ENGINE" == systemd ]]; then
  echo "  PSK    : managed on the target at /etc/idnet/psk.hex (generated if absent; legacy clients / exit gateway)."
fi
echo "  ports  : open ${TCP_PORT}/tcp + ${UDP_PORT}/udp in your firewall$([[ "$FIREWALL" == true ]] && echo ' (done via --firewall)')."
