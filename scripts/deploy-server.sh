#!/usr/bin/env bash
# Deploy the idnet coordination SERVER to a remote host over SSH — the "send it to the VPS" step.
# No container: builds the standalone binary HERE (scripts/build.sh), rsyncs it to the target and
# installs a systemd unit there via scripts/install-service.sh server — no .NET needed on the target.
#
#   scripts/deploy-server.sh [options] <user@host>     # or an ssh-config alias, e.g. `vps`
#
# The target must run systemd. The server needs NO shared secret — clients are added in its web
# UI (each gets a server-minted node key). A PSK is only uploaded when you have one (--psk-file or
# ./idnet-psk.hex): it is the default network's PSK, used by the built-in exit gateway; otherwise
# the target keeps/generates its own. When uploaded, the secret travels over ssh stdin — never in
# argv, process lists or logs.
# sudo is used on the target only when the ssh user is not root (the ssh user must then be a
# passwordless sudoer).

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
PUBLISH_UPDATES=false
WEB_PORT=8787
DNS_UPSTREAMS=()
DNS_FORWARD=""
DRY_RUN=false
REMOVE=false
PURGE_DATA=false

usage() {
  cat <<'USAGE'
Deploy the idnet coordination server to a remote host over SSH.

Usage: scripts/deploy-server.sh [options] <user@host>

No container involved: the standalone binary is built here, rsynced to the target and installed as
a systemd service via scripts/install-service.sh (no .NET needed on the target; systemd required).

Options:
  --exit-node       run the server as the internet exit gateway too (registers into the default network)
  --tcp PORT        control TCP port (default 7443)
  --udp PORT        data UDP port (default 7443)
  --psk-file PATH   local PSK file to install as the default network's PSK (built-in exit gateway)
                    (default: ./idnet-psk.hex if present; otherwise the target keeps or generates its own)
  --web-token CODE  admin code for the web UI (default: generated on the target, printed to the
                    journal once). Sent over ssh stdin — never in argv, process lists or logs.
  --remote-dir DIR  remote staging dir for the binary/installer (default /opt/idnet)
  --port N          SSH port (default: from ssh config)
  --ssh-opt OPT     extra ssh option, repeatable (e.g. -i ~/.ssh/vps_key)
  --firewall        also open the TCP/UDP ports on the target (ufw or firewalld, if present)
  --publish-updates upload the client binaries from artifacts/ (idnet-desktop, idnet-mac,
                    idnet-android.apk) to the server's update store via its web API (requires
                    --web-token; uses --web-port). The artifacts must come from the same build as
                    the server binary — the published version is read from artifacts/idnet-server.
  --web-port PORT   web UI port for --publish-updates uploads (default 8787)
  --dns-upstream H  upstream DNS resolver for foreign-name forwarding (repeatable; e.g. 8.8.8.8)
  --dns-forward M   forwarding mode: direct (plain UDP + SO_MARK) or tunnel (through exit gateway)
  -n, --dry-run     print the commands; change nothing
  --remove          uninstall from the target (a legacy container deployment is cleaned up too, best effort)
  --purge-data      with --remove: also delete the PSK and state (/etc/idnet, /var/lib/idnet)
  -h, --help        show this help

Examples:
  scripts/deploy-server.sh vps                          # ssh alias
  scripts/deploy-server.sh root@1.2.3.4 --tcp 7443 --udp 7443 --firewall
  scripts/deploy-server.sh vps --exit-node
  scripts/deploy-server.sh vps --publish-updates --web-token SECRET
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
    --publish-updates) PUBLISH_UPDATES=true; shift ;;
    --web-port)   WEB_PORT="$2"; shift 2 ;;
    --dns-upstream) DNS_UPSTREAMS+=("$2"); shift 2 ;;
    --dns-forward) DNS_FORWARD="$2"; shift 2 ;;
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
if $PUBLISH_UPDATES && [[ -z "$WEB_TOKEN" ]]; then
  echo "error: --publish-updates requires --web-token (the server's admin code for the upload API)." >&2
  exit 2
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
REMOTE_PSK="/etc/idnet/psk.hex"
resolve_psk() {
  if [[ -n "$PSK_FILE" ]]; then
    [[ -s "$PSK_FILE" ]] || { echo "error: --psk-file '$PSK_FILE' is missing or empty." >&2; exit 1; }
    PSK_SOURCE="$PSK_FILE"
  elif [[ -s "$REPO_ROOT/idnet-psk.hex" ]]; then
    PSK_SOURCE="$REPO_ROOT/idnet-psk.hex"
  fi
}

upload_psk() {
  if [[ -z "$PSK_SOURCE" ]]; then
    echo "-- PSK: none supplied — the target keeps its existing secret at $REMOTE_PSK or generates one"
    return
  fi
  echo "-- uploading PSK to $REMOTE_PSK (over ssh stdin — never in argv or logs)"
  if $DRY_RUN; then echo "+ ssh $TARGET '<tee > $REMOTE_PSK>' < $PSK_SOURCE"; return; fi
  rsh "$SUDO mkdir -p /etc/idnet"
  "${SSH[@]}" "$TARGET" "$SUDO tee '$REMOTE_PSK' >/dev/null && $SUDO chmod 600 '$REMOTE_PSK'" < "$PSK_SOURCE"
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
    if $PUBLISH_UPDATES; then
      "$REPO_ROOT/scripts/build.sh" -r "$rid"
    else
      "$REPO_ROOT/scripts/build.sh" -r "$rid" --no-android
    fi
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
  for u in "${DNS_UPSTREAMS[@]}"; do remote_cmd+=(--dns-upstream "$u"); done
  [[ -n "$DNS_FORWARD" ]] && remote_cmd+=(--dns-forward "$DNS_FORWARD")
  # --web-token value is injected on the target from stdin (the remote shell reads it into $t),
  # so the code itself never appears in any argv, process list or log.
  [[ -n "$WEB_TOKEN" ]] && remote_cmd+=(--web-token '"$t"')
  echo "-- installing systemd unit on the target (role=server$([[ "$EXIT_NODE" == true ]] && echo ' + exit-node')$([[ -n "$WEB_TOKEN" ]] && echo ' + web token'))"
  if $DRY_RUN; then
    if [[ -n "$WEB_TOKEN" ]]; then echo "+ ssh $TARGET 'read -r t; ${remote_cmd[*]}'   (web token via stdin)"
    else echo "+ ssh $TARGET $SUDO ${remote_cmd[*]}"; fi
  elif [[ -n "$WEB_TOKEN" ]]; then
    printf '%s\n' "$WEB_TOKEN" | "${SSH[@]}" "$TARGET" "read -r t; $SUDO ${remote_cmd[*]}"
  else
    rsh "$SUDO" "${remote_cmd[@]}"
  fi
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
  # Legacy container deployment (if the target was ever deployed via the old docker backend), best effort.
  rsh "cd '$REMOTE_DIR' 2>/dev/null && $SUDO bash scripts/container.sh down $vols 2>/dev/null || true"
  # systemd service + installed binary + staging dir.
  rsh "if [ -e /etc/systemd/system/idnet-server.service ]; then $SUDO systemctl disable --now idnet-server.service 2>/dev/null || true; $SUDO rm -f /etc/systemd/system/idnet-server.service; $SUDO systemctl daemon-reload || true; fi"
  rsh "$SUDO rm -f /usr/local/bin/idnet-server"
  rsh "$SUDO rm -rf '$REMOTE_DIR'"
  $PURGE_DATA && rsh "$SUDO rm -rf /etc/idnet /var/lib/idnet"
  if $PURGE_DATA; then echo "removed (PSK and state purged)."; else
    echo "removed. (PSK/state kept: /etc/idnet/psk.hex and /var/lib/idnet — pass --purge-data to delete them.)"; fi
}

# ---- publish client updates ----------------------------------------------------------
# Upload the client binaries from artifacts/ to the server's update store via POST /api/updates.
# They come from the same build as the server binary, whose InformationalVersion stamp is what
# gets published for every artifact. The web UI is on the target's 127.0.0.1, so the upload
# goes through an SSH port-forward (one tunnel for all artifacts).
WEB_TUNNEL_PID=""
WEB_LOCAL_PORT=""

free_local_port() {
  if command -v python3 >/dev/null 2>&1; then
    python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()'
  else
    echo "$WEB_PORT"
  fi
}

web_tunnel_open() {
  [[ -n "$WEB_TUNNEL_PID" ]] && return
  if $DRY_RUN; then echo "+ ssh -N -L <local>:127.0.0.1:${WEB_PORT} $TARGET   (tunnel to the web UI)"; return; fi
  WEB_LOCAL_PORT="$(free_local_port)"
  echo "-- tunneling the web UI: 127.0.0.1:${WEB_LOCAL_PORT} -> target 127.0.0.1:${WEB_PORT}"
  # ssh -f would fork beyond our control ($! would not be its pid); a shell backgrounded -N
  # tunnel keeps a killable pid in $!.
  "${SSH[@]}" -N -L "${WEB_LOCAL_PORT}:127.0.0.1:${WEB_PORT}" "$TARGET" &
  WEB_TUNNEL_PID=$!
  sleep 1
}

web_tunnel_close() {
  if [[ -z "$WEB_TUNNEL_PID" ]]; then return; fi
  kill "$WEB_TUNNEL_PID" 2>/dev/null || true
  WEB_TUNNEL_PID=""
}

# Upload one artifact: platform, version, file. A missing file is a warn + skip (the other
# platforms still publish); a transport/HTTP failure returns 1 so the caller can report it.
upload_artifact() {
  local platform="$1" file="$2" version="$3" filename
  filename="$(basename "$file")"
  if [[ ! -f "$file" ]]; then echo "warning: skipping $platform — $file not found in artifacts/"; return 0; fi
  echo "-- uploading $platform ($filename, v$version) to the server's update store"
  # Retry only transport failures (curl exits non-zero); an HTTP error is a final answer and must
  # not be retried into a repeated response.
  local resp="" attempt
  for attempt in 1 2 3 4 5 6; do
    if resp="$(curl -s -w '\n%{http_code}' --connect-timeout 5 \
        -X POST "http://127.0.0.1:${WEB_LOCAL_PORT}/api/updates" \
        -H "Authorization: Bearer $WEB_TOKEN" \
        -F "platform=$platform" \
        -F "version=$version" \
        -F "file=@$file")"; then
      break
    fi
    if [[ $attempt -eq 6 ]]; then
      echo "   error: $platform upload failed (could not reach the web UI through the tunnel)" >&2
      return 1
    fi
    sleep 1
  done
  local status="${resp##*$'\n'}"
  local body="${resp%$'\n'*}"
  if [[ "$status" == 201 ]]; then
    echo "   ok: $platform $version uploaded"
  elif [[ "$status" == 400 ]] && grep -q 'already exists' <<<"$body"; then
    echo "   skip: $platform $version already present (delete it via the web UI to re-upload)"
  else
    echo "   error: $platform upload failed (HTTP $status): $body" >&2
    return 1
  fi
}

publish_updates() {
  local artifacts_dir="$REPO_ROOT/artifacts" version="" found=0 f rc=0
  if $DRY_RUN; then
    echo "+ (upload the client binaries from $artifacts_dir to the server's update store)"
    echo "+ curl -X POST http://127.0.0.1:${WEB_PORT}/api/updates ... (for each artifact)"
    return
  fi

  [[ -f "$artifacts_dir/idnet-server" ]] || { echo "error: no server binary at $artifacts_dir/idnet-server — run scripts/build.sh first." >&2; exit 1; }

  # The server binary is the reference: every artifact of the build shares its version stamp.
  version="$(strings "$artifacts_dir/idnet-server" | grep -oE '[0-9]{4}\.[0-9]{2}\.[0-9]{2}\.[0-9]{6}' | head -1)"
  [[ -n "$version" ]] || { echo "error: could not extract version stamp from $artifacts_dir/idnet-server." >&2; exit 1; }
  echo "-- version stamp: $version"

  for f in "$artifacts_dir/idnet-desktop" "$artifacts_dir/idnet-mac" "$artifacts_dir/idnet-android.apk"; do
    if [[ -f "$f" ]]; then
      found=1
      # An artifact older than the server binary would be published under a version it does not carry.
      [[ "$f" -ot "$artifacts_dir/idnet-server" ]] && echo "   note: $(basename "$f") is older than the server binary — make sure it is from the same build"
    fi
  done
  if [[ $found -eq 0 ]]; then
    echo "error: no client artifacts to publish in $artifacts_dir (expected idnet-desktop, idnet-mac and/or idnet-android.apk)." >&2
    exit 1
  fi

  web_tunnel_open
  upload_artifact linux   "$artifacts_dir/idnet-desktop" "$version" || rc=1
  upload_artifact darwin  "$artifacts_dir/idnet-mac" "$version" || rc=1
  upload_artifact android "$artifacts_dir/idnet-android.apk" "$version" || rc=1
  web_tunnel_close
  if [[ $rc -ne 0 ]]; then echo "error: one or more uploads failed." >&2; exit 1; fi
  echo "-- update publishing complete"
}

# ---- main ----------------------------------------------------------------------------
if $REMOVE; then
  probe_target
  remove_remote
  exit 0
fi

probe_target
resolve_psk
deploy
$FIREWALL && open_firewall
$PUBLISH_UPDATES && publish_updates

ADMIN_NOTE="admin code is printed to the logs"
[[ -n "$WEB_TOKEN" ]] && ADMIN_NOTE="admin code is the one you passed with --web-token"
cat <<EOF

== idnet server deployed to $TARGET (systemd) ==
  status : ssh $TARGET '$SUDO systemctl status idnet-server'
  logs   : ssh $TARGET '$SUDO journalctl -u idnet-server -f'
  update : re-run this script — binary and unit are replaced in place
  remove : scripts/deploy-server.sh $TARGET --remove
  clients: add them in the web UI on the target's loopback — tunnel in with
           ssh -L ${WEB_PORT}:127.0.0.1:${WEB_PORT} $TARGET   ($ADMIN_NOTE)
           (with --exit-node the web UI also binds to the overlay IP, reachable by mesh members)
EOF
if [[ -n "$PSK_SOURCE" ]]; then
  echo "  PSK    : installed at $REMOTE_PSK on the target (default network + built-in exit gateway)."
else
  echo "  PSK    : managed on the target at /etc/idnet/psk.hex (generated if absent; default network + exit gateway)."
fi
echo "  ports  : open ${TCP_PORT}/tcp + ${UDP_PORT}/udp in your firewall$([[ "$FIREWALL" == true ]] && echo ' (done via --firewall)')."
if $PUBLISH_UPDATES; then
  v="$(strings "$REPO_ROOT/artifacts/idnet-server" 2>/dev/null | grep -oE '[0-9]{4}\.[0-9]{2}\.[0-9]{2}\.[0-9]{6}' | head -1 || echo '?')"
  echo "  updates: client binaries published to the server's update store (v$v)."
fi
