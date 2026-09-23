#!/usr/bin/env bash
# Deploy the idnet SERVER container to a remote host over SSH — the container-only replacement for the
# removed scripts/deploy-server.sh (standalone binary + systemd).
#
#   scripts/deploy-server-container.sh [options] <user@host>     # or an ssh-config alias
#
# The idnet-server image is built locally when missing (scripts/container.sh build --server), pushed to
# the target (docker save | engine load) and started as a host-networked container: control/data bind
# the host ports, the web UI binds the host loopback only — plus the exit gateway's overlay IP with
# --exit-node — and never a public interface. The target is configured as needed: host ip_forward, the
# default-network PSK (/etc/idnet/psk.hex), the data dir (/var/lib/idnet), and a legacy binary install
# is migrated away from.
#
# Re-running updates in place: /var/lib/idnet and /etc/idnet/psk.hex survive, the gateway identity key
# is reused (stable overlay IP / DNS endpoint), and the running container's web token is kept when
# --web-token is not given.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
IMAGE_TAG="${IDNET_IMAGE_TAG:-latest}"
DOCKER_USER="idchrono"
TARGET=""
EXIT_NODE=false
TCP_PORT=7443
UDP_PORT=7443
WEB_PORT=8787
PSK_FILE=""
WEB_TOKEN=""
SSH_PORT=""
SSH_OPTS=()
FIREWALL=false
DRY_RUN=false

usage() {
  cat <<'USAGE'
Deploy the idnet server (container) to a remote host over SSH.

Usage: scripts/deploy-server-container.sh [options] <user@host>

The idnet-server image is built locally when missing, pushed to the target and started as a
host-networked container. The web UI binds the host loopback only — plus the exit gateway's overlay IP
with --exit-node — and never a public interface. On first start the admin code is printed (or set via
--web-token); on an update the running container's token is kept unless --web-token is given.

Options:
  --exit-node       run the server as the internet exit gateway too (registers into the default network)
  --tcp PORT        control TCP port (default 7443)
  --udp PORT        data UDP port (default 7443)
  --web-port PORT   web UI port on the host loopback (default 8787)
  --psk-file PATH   local PSK file to install when the target has none (default: ./idnet-psk.hex if
                    present; otherwise a new PSK is generated on the target). An existing target PSK is
                    never overwritten.
  --web-token CODE  admin code for the web UI (default: the running container's, else generated and
                    printed once). Sent over ssh stdin — never in argv, process lists or logs.
  --firewall        also open the TCP/UDP ports on the target (ufw or firewalld, if present)
  --port N          SSH port (default: from ssh config)
  --ssh-opt OPT     extra ssh option, repeatable (e.g. -i ~/.ssh/vps_key)
  -n, --dry-run     print the commands; change nothing
  -h, --help        show this help

Examples:
  scripts/deploy-server-container.sh root@1.2.3.4 --exit-node --firewall
  scripts/deploy-server-container.sh vps --exit-node --web-token SECRET
USAGE
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --exit-node)  EXIT_NODE=true; shift ;;
    --tcp)        TCP_PORT="$2"; shift 2 ;;
    --udp)        UDP_PORT="$2"; shift 2 ;;
    --web-port)   WEB_PORT="$2"; shift 2 ;;
    --psk-file)   PSK_FILE="$2"; shift 2 ;;
    --web-token)  WEB_TOKEN="$2"; shift 2 ;;
    --firewall)   FIREWALL=true; shift ;;
    --port)       SSH_PORT="$2"; shift 2 ;;
    --ssh-opt)    SSH_OPTS+=("$2"); shift 2 ;;
    -n|--dry-run) DRY_RUN=true; shift ;;
    -h|--help)    usage; exit 0 ;;
    -*)           echo "unknown argument: $1" >&2; usage; exit 2 ;;
    *) [[ -z "$TARGET" ]] || { echo "error: only one target (got '$TARGET' and '$1')" >&2; usage; exit 2; }
       TARGET="$1"; shift ;;
  esac
done
[[ -n "$TARGET" ]] || { usage; exit 2; }

# ---- ssh plumbing ---------------------------------------------------------------------------
SSH=(ssh)
[[ -n "$SSH_PORT" ]] && SSH+=(-p "$SSH_PORT")
SSH+=("${SSH_OPTS[@]}")

# Run one command on the target. Dry-run: print it, change nothing.
rsh() { if $DRY_RUN; then echo "+ ssh $TARGET $*"; else "${SSH[@]}" "$TARGET" "$@"; fi; }

# ---- target state (probed once) --------------------------------------------------------------
REMOTE_USER=""
SUDO=""
REMOTE_ENGINE=""

probe_target() {
  $DRY_RUN && return
  REMOTE_USER="$(rsh 'id -un')"
  if [[ "$REMOTE_USER" != "root" ]]; then
    if rsh 'command -v sudo >/dev/null 2>&1 && sudo -n true' >/dev/null 2>&1; then SUDO="sudo"
    else echo "error: ssh user '$REMOTE_USER' on $TARGET is not root and has no passwordless sudo." >&2; exit 1; fi
  fi
  if rsh 'command -v docker >/dev/null 2>&1'; then REMOTE_ENGINE="docker"
  elif rsh 'command -v podman >/dev/null 2>&1'; then REMOTE_ENGINE="podman"
  else echo "error: no container engine (docker or podman) on $TARGET." >&2; exit 1; fi
  echo "-- target: $TARGET  user=$REMOTE_USER  engine=$REMOTE_ENGINE"
}

# ---- local image -----------------------------------------------------------------------------
IMAGE="idnet-server:$IMAGE_TAG"
REMOTE_IMAGE="${DOCKER_USER}/idnet-server:${IMAGE_TAG}"

ensure_image() {
  if $DRY_RUN; then echo "+ ensure image $REMOTE_IMAGE (pull from hub or build+push)"; return; fi
  if docker pull "$REMOTE_IMAGE" >/dev/null 2>&1; then
    echo "-- pulled $REMOTE_IMAGE from hub"
    docker tag "$REMOTE_IMAGE" "$IMAGE"
  else
    command -v docker >/dev/null 2>&1 || { echo "error: 'docker' not found locally." >&2; exit 1; }
    if ! docker image inspect "$IMAGE" >/dev/null 2>&1; then
      echo "== image $IMAGE missing locally — building (scripts/container.sh build --server)"
      "$REPO_ROOT/scripts/container.sh" build --server
    fi
  fi
}

push_image() {
  if $DRY_RUN; then echo "+ ssh $TARGET '$REMOTE_ENGINE pull $REMOTE_IMAGE'"; return; fi
  echo "-- pulling $REMOTE_IMAGE on $TARGET"
  rsh "$REMOTE_ENGINE pull $REMOTE_IMAGE"
}

# ---- host setup -------------------------------------------------------------------------------
# Everything the target needs: host ip_forward (container sysctls are rejected in the host network
# namespace), /etc/idnet + the default-network PSK (generated when absent, never overwritten), the
# data dir, /dev/net/tun for the exit gateway, and a legacy binary install removed.

PSK_SOURCE=""
resolve_psk() {
  if [[ -n "$PSK_FILE" ]]; then
    [[ -s "$PSK_FILE" ]] || { echo "error: --psk-file '$PSK_FILE' is missing or empty." >&2; exit 1; }
    PSK_SOURCE="$PSK_FILE"
  elif [[ -s "$REPO_ROOT/idnet-psk.hex" ]]; then
    PSK_SOURCE="$REPO_ROOT/idnet-psk.hex"
  fi
}

setup_host() {
  if $DRY_RUN; then
    echo "+ (remote) ip_forward, /etc/idnet + PSK, /var/lib/idnet, /dev/net/tun, legacy binary removal"
    return
  fi
  echo "-- host setup: ip_forward, PSK, data dir$([[ "$EXIT_NODE" == true ]] && echo ', /dev/net/tun'), legacy binary"
  rsh "
    $SUDO sysctl -w net.ipv4.ip_forward=1 >/dev/null
    $SUDO sh -c 'grep -qs net.ipv4.ip_forward /etc/sysctl.d/90-idnet.conf || echo net.ipv4.ip_forward=1 >> /etc/sysctl.d/90-idnet.conf'
    $SUDO mkdir -p /etc/idnet /var/lib/idnet
    $([[ "$EXIT_NODE" == true ]] && echo "$SUDO sh -c '[ -c /dev/net/tun ] || { mkdir -p /dev/net; mknod /dev/net/tun c 10 200; }'")
    if [ -e /etc/systemd/system/idnet-server.service ]; then
      $SUDO systemctl disable --now idnet-server.service 2>/dev/null || true
      $SUDO rm -f /etc/systemd/system/idnet-server.service /usr/local/bin/idnet-server
      $SUDO systemctl daemon-reload 2>/dev/null || true
      echo \"  legacy binary install removed (idnet-server.service)\"
    fi
    if $SUDO test -d /etc/systemd/resolved.conf.d; then
      if ! $SUDO grep -qs '^DNSStubListener=no' /etc/systemd/resolved.conf.d/idnet-nostub.conf 2>/dev/null; then
        $SUDO sh -c 'printf \"[Resolve]\\nDNSStubListener=no\\n\" > /etc/systemd/resolved.conf.d/idnet-nostub.conf'
        $SUDO systemctl restart systemd-resolved 2>/dev/null || true
        echo \"  systemd-resolved stub disabled (freeing UDP :53 for DNS)\"
      fi
    fi
  "
  # PSK: install the local one when the target has none (over ssh stdin — never in argv or logs);
  # an existing target PSK always wins, a missing local file means generate on the target.
  local have_psk
  have_psk="$(rsh '[ -s /etc/idnet/psk.hex ] && echo yes || echo no')"
  if [[ "$have_psk" == "no" ]]; then
    if [[ -n "$PSK_SOURCE" ]]; then
      echo "-- installing PSK from $PSK_SOURCE (ssh stdin)"
      "${SSH[@]}" "$TARGET" "$SUDO tee /etc/idnet/psk.hex >/dev/null && $SUDO chmod 600 /etc/idnet/psk.hex" < "$PSK_SOURCE"
    else
      rsh "$SUDO sh -c 'openssl rand -hex 32 > /etc/idnet/psk.hex && chmod 600 /etc/idnet/psk.hex' && echo \"  PSK generated on the target (keep /etc/idnet/psk.hex safe)\""
    fi
  else
    echo "-- PSK: keeping the target's existing /etc/idnet/psk.hex"
  fi
}

open_firewall() {
  $FIREWALL || return 0
  echo "-- opening firewall ports on the target"
  rsh "sh -c 'if command -v ufw >/dev/null 2>&1; then $SUDO ufw allow ${TCP_PORT}/tcp && $SUDO ufw allow ${UDP_PORT}/udp; \
elif command -v firewall-cmd >/dev/null 2>&1; then $SUDO firewall-cmd --permanent --add-port=${TCP_PORT}/tcp && $SUDO firewall-cmd --permanent --add-port=${UDP_PORT}/udp && $SUDO firewall-cmd --reload; \
else echo \"note: neither ufw nor firewalld on the target — open ${TCP_PORT}/tcp+udp manually.\" >&2; fi'"
}

# ---- web token --------------------------------------------------------------------------------
# --web-token > the running container's IDNET_WEB_TOKEN (an update must not break admin access)
# > a freshly generated code, printed once at the end.

resolve_token() {
  $DRY_RUN && return
  [[ -n "$WEB_TOKEN" ]] && return
  local existing
  existing="$(rsh "$REMOTE_ENGINE inspect -f '{{range .Config.Env}}{{println .}}{{end}}' idnet-server 2>/dev/null | sed -n 's/^IDNET_WEB_TOKEN=//p' | head -1 || true")"
  if [[ -n "$existing" ]]; then
    WEB_TOKEN="$existing"
    echo "-- web token: keeping the running container's"
  else
    WEB_TOKEN="$(openssl rand -hex 16)"
    echo "-- web token: generated (printed at the end — store it)"
  fi
}

# ---- start ------------------------------------------------------------------------------------
start_container() {
  local gw_key=""
  # --user root: the host-mounted /var/lib/idnet + /etc/idnet/psk.hex are root-owned, and the exit
  # gateway needs root for NAT/iptables. Same posture as the legacy binary install (root unit).
  local user_flag="--user root"
  if $DRY_RUN; then
    echo "+ ssh $TARGET 'docker rm -f idnet-server; docker run -d --name idnet-server … ($([[ "$EXIT_NODE" == true ]] && echo exit node) )'"
    return
  fi
  if [[ "$EXIT_NODE" == true ]]; then
    # Reuse the legacy install's gateway key when present, so the gateway identity (and its overlay
    # IP / DNS endpoint) stay stable across the binary → container migration and across updates.
    gw_key="$(rsh '[ -f /var/lib/idnet/server-gateway-key.json ] && echo /data/server-gateway-key.json || echo /data/gateway-key.json')"
  fi
  echo "-- starting the server container ($REMOTE_ENGINE, $([[ "$EXIT_NODE" == true ]] && echo 'exit node' || echo 'plain'))"
  # The token travels over ssh stdin and is read into $t on the target, so the code itself never
  # appears in any argv, process list or log.
  printf '%s\n' "$WEB_TOKEN" | "${SSH[@]}" "$TARGET" "read -r t; $REMOTE_ENGINE rm -f idnet-server 2>/dev/null || true; $REMOTE_ENGINE run -d --name idnet-server \
    --restart unless-stopped $user_flag --network host $([[ "$EXIT_NODE" == true ]] && echo '--cap-add NET_ADMIN --device /dev/net/tun') \
    -v /var/lib/idnet:/data -v /etc/idnet:/etc/idnet \
    -e IDNET_TCP_PORT=$TCP_PORT -e IDNET_UDP_PORT=$UDP_PORT -e IDNET_WEB_PORT=$WEB_PORT \
    -e IDNET_PSK_FILE=/etc/idnet/psk.hex -e IDNET_DNS_PORT=53 $([[ "$EXIT_NODE" == true ]] && echo "-e IDNET_EXIT_NODE=1 -e IDNET_GATEWAY_KEY=$gw_key") \
    -e IDNET_WEB_TOKEN=\"\$t\" \
    ${DOCKER_USER}/idnet-server:$IMAGE_TAG"
}

# ---- verify -----------------------------------------------------------------------------------
verify() {
  if $DRY_RUN; then echo "+ (remote) wait for :$TCP_PORT (control) and :$WEB_PORT (web ui), show status"; return; fi
  echo "-- verifying"
  rsh "
    for i in \$(seq 1 30); do
      (exec 3<>/dev/tcp/127.0.0.1/$TCP_PORT) 2>/dev/null && (exec 3<>/dev/tcp/127.0.0.1/$WEB_PORT) 2>/dev/null && exit 0
      sleep 2
    done
    echo 'error: ports :$TCP_PORT / :$WEB_PORT are not accepting connections' >&2
    $REMOTE_ENGINE logs --tail 30 idnet-server >&2 || true
    exit 1
  "
  local code
  code="$(printf '%s\n' "$WEB_TOKEN" | "${SSH[@]}" "$TARGET" 'read -r t; curl -s -o /dev/null -w "%{http_code}" -H "Authorization: Bearer $t" http://127.0.0.1:'"$WEB_PORT"'/api/networks')"
  [[ "$code" == "200" ]] || { echo "error: web api answered $code (expected 200)" >&2; exit 1; }
  rsh "$REMOTE_ENGINE ps --filter name=idnet-server --format '  status : {{.Status}}'"
  rsh "$REMOTE_ENGINE logs idnet-server 2>&1 | grep -E '^web ui|exit-node ON|server ip' | sed 's/^/  /' || true"
}

# ---- main -------------------------------------------------------------------------------------
probe_target
ensure_image
push_image
resolve_psk
setup_host
open_firewall
resolve_token
start_container
verify

cat <<EOF

== idnet server deployed to $TARGET ==
  control TCP :$TCP_PORT   data UDP :$UDP_PORT   (open BOTH in your firewall if --firewall did not)
  web ui    : http://127.0.0.1:$WEB_PORT on the VPS  (ssh -L $WEB_PORT:127.0.0.1:$WEB_PORT $TARGET)
$([[ "$EXIT_NODE" == true ]] && echo "             + the exit gateway's overlay IP (mesh members only — see the logs)")
  admin code: ${WEB_TOKEN}
  update  : re-run this script (image is replaced, data + PSK + token survive)
  logs    : ssh $TARGET '$REMOTE_ENGINE logs -f idnet-server'
EOF
