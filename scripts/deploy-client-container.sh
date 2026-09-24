#!/usr/bin/env bash
# Deploy the idnet CLIENT as a systemd-supervised container on a user's own Linux host (workstation
# or VPS) over SSH (plan container-deploy) — the container form of the binary flow
# (scripts/deploy-desktop.sh + install-service.sh, which stays untouched): the container runs on
# --network host with TUN + NET_ADMIN, so the mesh tunnels the WHOLE host — full-tunnel policy
# routing, system DNS redirect and exit-node NAT act on the host directly, and the web UI lands on
# the host's 127.0.0.1:<web-port>.
#
#   scripts/deploy-client-container.sh [options] <user@host>     # or an ssh-config alias
#
# Model: one generated systemd unit (idnet-client.service) drives an ephemeral container (--rm);
# the state is the host directory /var/lib/idnet-client (mounted at /root/.config/idnet). The image
# travels as `docker save | gzip | ssh load`, tagged <stamp> + latest; the unit reads the image tag
# from a 0600 env file, so an UPDATE only rewrites the env file and restarts. Re-running this script
# is the update (idempotent: same stamp → nothing transferred or restarted).
#
# Privilege class: host-net + NET_ADMIN = full control of the host's networking (it can remove the
# host's routes/rules) — the same class the native binary client already holds (cap_net_admin+ep),
# not a new one.
#
# Secrets over ssh stdin only (never argv or logs): the client config and the pinned web token.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=lib/deploy-common.sh
source "$REPO_ROOT/scripts/lib/deploy-common.sh"

IMAGE="idnet"
REMOTE_ENV_FILE="/etc/idnet/client.env"
REMOTE_CONFIG="/etc/idnet/client.json"
DATA_DIR="/var/lib/idnet-client"
UNIT="idnet-client"

TARGET=""
CONFIG_FILE=""
FULL_TUNNEL=false
EXIT_NODE=false
WEB_PORT=8788
WEB_TOKEN=""
REMOTE_DIR="/opt/idnet"
FIREWALL=false
SSH_PORT=""
SSH_OPTS=()
DRY_RUN=false
REMOVE=false
PURGE_DATA=false
UPDATE=false
CONFIG_TMP=""
trap '[[ -n "$CONFIG_TMP" ]] && rm -f "$CONFIG_TMP"' EXIT

usage() {
  cat <<'USAGE'
Deploy the idnet client (container, host network, systemd-supervised) to a remote Linux host over SSH.

Usage: scripts/deploy-client-container.sh [options] <user@host>

The container runs on --network host with TUN + NET_ADMIN, so the mesh tunnels the whole host
(full-tunnel policy routing, DNS redirect, exit-node NAT act on the host directly — the container
form of the binary flow in scripts/deploy-desktop.sh, which stays untouched). The web UI lands on
the host's 127.0.0.1:<web-port>. State lives in /var/lib/idnet-client — an update or a container
removal never touches it. Re-running the script is the update: same stamp → nothing changes.

Options:
  --config FILE|URL client config from the server's web UI (device key + network PSK). A URL is a
                    one-time join link — it is fetched ON THIS MACHINE at deploy time (burned here)
                    and the resulting JSON is what gets uploaded, so a restart never re-fetches.
                    Sent over ssh stdin — never in argv, process lists or logs. Without --config the
                    client starts config-less (web-UI driven, no mesh join until a link is burned).
  --full-tunnel     the host's default route goes via the TUN; cleanup-routing runs in ExecStopPost.
                    Caveat: with no exit node in the mesh yet, the host's internet is down.
  --exit-node       the client also joins the mesh as an internet exit gateway (host ip_forward
                    persisted + NAT chains at runtime); another mesh member can exit through it
  --web-port PORT   web UI port on the host loopback (default 8788)
  --web-token CODE  admin code for the web UI (default: the running container's, else generated and
                    printed once). Sent over ssh stdin.
  --firewall        open the web UI port on the target (ufw or firewalld, if present) — opt-in;
                    the client needs no inbound ports beyond the loopback web UI
  --remote-dir DIR  remote staging dir for the config upload (default /opt/idnet)
  --port N          SSH port (default: from ssh config)
  --ssh-opt OPT     extra ssh option, repeatable (e.g. -i ~/.ssh/vps_key)
  --update          explicit update run (same as a plain re-run: transfer only when the stamp
                    changed, rewrite the env tag, restart)
  --remove          stop/disable the unit, remove the container, delete unit + env file + config
  --purge-data      with --remove: also delete the client state dir and the images
  -n, --dry-run     print the commands; change nothing
  -h, --help        show this help

Examples:
  scripts/deploy-client-container.sh my-laptop --config ./office.json --full-tunnel
  scripts/deploy-client-container.sh exit-vps --config http://server:8787/join/abc --exit-node
  scripts/deploy-client-container.sh my-laptop --remove --purge-data
USAGE
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --config)     CONFIG_FILE="$2"; shift 2 ;;
    --full-tunnel) FULL_TUNNEL=true; shift ;;
    --exit-node)   EXIT_NODE=true; shift ;;
    --web-port)   WEB_PORT="$2"; shift 2 ;;
    --web-token)  WEB_TOKEN="$2"; shift 2 ;;
    --remote-dir) REMOTE_DIR="$2"; shift 2 ;;
    --firewall)   FIREWALL=true; shift ;;
    --port)       SSH_PORT="$2"; shift 2 ;;
    --ssh-opt)    SSH_OPTS+=("$2"); shift 2 ;;
    --update)     UPDATE=true; shift ;;
    --remove)     REMOVE=true; shift ;;
    --purge-data) PURGE_DATA=true; shift ;;
    -n|--dry-run) DRY_RUN=true; shift ;;
    -h|--help)    usage; exit 0 ;;
    -*)           echo "unknown argument: $1" >&2; usage; exit 2 ;;
    *) [[ -z "$TARGET" ]] || { echo "error: only one target (got '$TARGET' and '$1')" >&2; usage; exit 2; }
       TARGET="$1"; shift ;;
  esac
done
[[ -n "$TARGET" ]] || { usage; exit 2; }
if [[ -n "$CONFIG_FILE" ]]; then
  case "$CONFIG_FILE" in
    http://*|https://*) : ;;
    *) [[ -s "$CONFIG_FILE" ]] || { echo "error: --config '$CONFIG_FILE' is missing or empty." >&2; exit 2; } ;;
  esac
fi

# The join-link URL is burned HERE, at deploy time (the one-time link dies on first use) — the
# resulting JSON is what travels to the target, so a container restart never re-fetches it.
CONFIG_SRC=""
if [[ -n "$CONFIG_FILE" ]]; then
  case "$CONFIG_FILE" in
    http://*|https://*)
      if $DRY_RUN; then
        echo "+ fetch join link $CONFIG_FILE on this machine (burns it), upload the JSON over ssh stdin"
      else
        echo "-- fetching the join link (this burns it on the server)…"
        CONFIG_TMP="$(mktemp)"
        curl -fsSL --max-time 60 -o "$CONFIG_TMP" "$CONFIG_FILE" \
          || { echo "error: could not fetch the join link '$CONFIG_FILE'." >&2; exit 1; }
        head -c 1 "$CONFIG_TMP" | grep -q '{' \
          || { echo "error: the fetched join link is not a JSON config." >&2; exit 1; }
        CONFIG_SRC="$CONFIG_TMP"
      fi
      ;;
    *) CONFIG_SRC="$CONFIG_FILE" ;;
  esac
fi

dc_init

# ---- remove path (never touches the server deploy's paths) ----------------------------------
if $REMOVE; then
  $DRY_RUN && { echo "+ (remove) idnet-client on $TARGET$([[ "$PURGE_DATA" == true ]] && echo ' + state + images')"; exit 0; }
  dc_probe
  echo "== removing idnet-client (container deploy) from $TARGET"
  dc_remove_unit idnet-client
  rsh "$DC_SUDO rm -f $REMOTE_ENV_FILE $REMOTE_CONFIG \
        && $DC_SUDO systemctl daemon-reload 2>/dev/null || true"
  if $PURGE_DATA; then
    echo "--purge-data: deleting $DATA_DIR, the client config and the images"
    rsh "$DC_SUDO rm -rf $DATA_DIR $REMOTE_CONFIG && $DC_SUDO $DC_ENGINE rmi -f \$($DC_ENGINE images $IMAGE --format '{{.Repository}}:{{.Tag}}' 2>/dev/null | tr '\n' ' ') 2>/dev/null || true"
  else
    echo "(kept $DATA_DIR and $REMOTE_CONFIG — pass --purge-data to delete them)"
  fi
  echo "removed."
  exit 0
fi

# ---- image ----------------------------------------------------------------------------------
dc_probe
dc_build_image Dockerfile "$IMAGE"
dc_transfer_image "$IMAGE" "$REMOTE_ENV_FILE"

# ---- host setup ------------------------------------------------------------------------------
setup_host() {
  if $DRY_RUN; then
    echo "+ (remote) mkdir $DATA_DIR, /etc/idnet$([[ -n "$CONFIG_SRC" ]] && echo ' + config upload'), tun$([[ "$EXIT_NODE" == true ]] && echo ' + ip_forward')"
    return 0
  fi
  echo "-- host setup: $DATA_DIR, /etc/idnet$([[ -n "$CONFIG_SRC" ]] && echo ' + config upload'), tun$([[ "$EXIT_NODE" == true ]] && echo ' + ip_forward')"
  rsh "$DC_SUDO mkdir -p $DATA_DIR /etc/idnet"
  if $EXIT_NODE; then dc_ensure_tun forward; else dc_ensure_tun; fi
  # A legacy binary install (deploy-desktop.sh / install-service.sh) — replace it.
  rsh "if [ -e /etc/systemd/system/idnet-desktop.service ]; then
         $DC_SUDO systemctl disable --now idnet-desktop.service 2>/dev/null || true
         $DC_SUDO rm -f /etc/systemd/system/idnet-desktop.service /usr/local/bin/idnet-desktop
         $DC_SUDO systemctl daemon-reload 2>/dev/null || true
         echo '  legacy binary install removed (idnet-desktop.service) — the container client takes over'
       fi"
}
setup_host

upload_config() {
  [[ -n "$CONFIG_SRC" ]] || return 0
  if $DRY_RUN; then echo "+ (remote) stage the config in $REMOTE_DIR, install to $REMOTE_CONFIG (0600, ssh stdin)"; return 0; fi
  echo "-- uploading client config to $REMOTE_CONFIG (ssh stdin — never in argv or logs)"
  # Stage in the ssh user's writable dir, then install as root — the config never crosses argv.
  rsh "$DC_SUDO sh -c 'mkdir -p $REMOTE_DIR && chown \"$DC_REMOTE_USER\" $REMOTE_DIR'"
  "${SSH[@]}" "$TARGET" "mkdir -p '$REMOTE_DIR' && cat > '$REMOTE_DIR/client.json' && chmod 600 '$REMOTE_DIR/client.json'" < "$CONFIG_SRC"
  rsh "$DC_SUDO install -m 600 $REMOTE_DIR/client.json $REMOTE_CONFIG && $DC_SUDO rm -f $REMOTE_DIR/client.json"
}
upload_config

# ---- web token + env file ----------------------------------------------------------------------
dc_resolve_token WEB_TOKEN "$UNIT" "$REMOTE_ENV_FILE"

write_env_file() {
  local content
  content="IDNET_IMAGE_TAG=$DC_STAMP
IDNET_WEB_TOKEN=$WEB_TOKEN"
  if $DRY_RUN; then echo "+ (remote) write $REMOTE_ENV_FILE (0600: image tag + pinned web token)"; return 0; fi
  printf '%s\n' "$content" | dc_write_file "$REMOTE_ENV_FILE" 600
}
write_env_file

# ---- unit --------------------------------------------------------------------------------------
write_unit() {
  local run_args client_args
  client_args="--web $WEB_PORT --web-token \${IDNET_WEB_TOKEN}"
  local config_mount=""
  if [[ -n "$CONFIG_SRC" ]]; then
    client_args="--config /etc/idnet/node.json $client_args"
    config_mount="--volume /etc/idnet/client.json:/etc/idnet/node.json:ro,z"
  else
    run_args="-e IDNET_NODE_CONFIG=off"
  fi
  $FULL_TUNNEL && client_args="$client_args --full-tunnel"
  $EXIT_NODE && client_args="$client_args --exit-node"
  local sysctl_arg=""
  if $EXIT_NODE; then sysctl_arg="--sysctl net.ipv4.ip_forward=1"; fi
  run_args="${run_args:+$run_args }--network host \
  --device /dev/net/tun \
  --cap-add NET_ADMIN \
  --volume $DATA_DIR:/root/.config/idnet \
  ${config_mount:+$config_mount }$sysctl_arg"
  local unit_desc="idnet client (container, host network)"
  $FULL_TUNNEL && unit_desc="$unit_desc, full tunnel"
  $EXIT_NODE && unit_desc="$unit_desc, exit node"
  cat <<EOF
[Unit]
Description=$unit_desc
After=network-online.target docker.service
Requires=docker.service

[Service]
EnvironmentFile=-$REMOTE_ENV_FILE
ExecStart=$DC_ENGINE_BIN run --rm --init --name $UNIT \\
  $run_args \\
  $IMAGE:\${IDNET_IMAGE_TAG} $client_args
ExecStopPost=$DC_ENGINE_BIN rm -f $UNIT
$([[ "$FULL_TUNNEL" == true ]] && echo "ExecStopPost=$DC_ENGINE_BIN run --rm --network host --device /dev/net/tun --cap-add NET_ADMIN $IMAGE:\${IDNET_IMAGE_TAG} cleanup-routing")
Restart=always
RestartSec=3

[Install]
WantedBy=multi-user.target
EOF
}
UNIT_CONTENT="$(write_unit)"
if $DRY_RUN; then
  echo "+ (remote) install unit $UNIT.service:"
  printf '%s\n' "$UNIT_CONTENT" | sed 's/^/    /'
else
  printf '%s\n' "$UNIT_CONTENT" | dc_install_unit "$UNIT.service"
fi

# ---- firewall (opt-in, web port only — the mesh traffic is outbound + TUN) ----------------------
if $FIREWALL; then
  if $DRY_RUN; then
    echo "+ (remote) firewall: allow ${WEB_PORT}/tcp"
  else
    echo "-- opening the web UI port on the target (${WEB_PORT}/tcp)"
    rsh "sh -c 'if command -v ufw >/dev/null 2>&1; then $DC_SUDO ufw allow ${WEB_PORT}/tcp; \
elif command -v firewall-cmd >/dev/null 2>&1; then $DC_SUDO firewall-cmd --permanent --add-port=${WEB_PORT}/tcp && $DC_SUDO firewall-cmd --reload; \
else echo \"note: neither ufw nor firewalld on the target — open ${WEB_PORT}/tcp manually.\" >&2; fi'"
  fi
fi

# ---- start + verify ----------------------------------------------------------------------------
# --update is an explicit alias of a plain re-run: the transfer above already skipped itself when
# the stamp matched, and the restart below is what applies the new tag.
$UPDATE && echo "-- --update: explicit update run (transfer skipped when the stamp matched; restart applies the new tag)"
if $DRY_RUN; then
  echo "+ (remote) systemctl enable --now $UNIT; wait for the web port (tcp probe, ~30 s)"
  cat <<EOF

== dry run: idnet client would be deployed to $TARGET ==
  stamp $DC_STAMP$([[ -n "$CONFIG_SRC" ]] && echo ' · with config' || echo ' · config-less (web-UI driven)')$([[ "$FULL_TUNNEL" == true ]] && echo ' · full tunnel')$([[ "$EXIT_NODE" == true ]] && echo ' · exit node')
EOF
  exit 0
fi

echo "-- starting $UNIT"
rsh "$DC_SUDO systemctl enable $UNIT && $DC_SUDO systemctl restart $UNIT"
dc_wait_healthy "$UNIT" "$UNIT" "$WEB_PORT"

# name=/NAME is the EXACT-match filter (a bare name= would also match compose leftovers).
rsh "$DC_ENGINE ps --filter name=/$UNIT --format '  status : {{.Status}}'"
rsh "$DC_ENGINE logs $UNIT 2>&1 | grep -E '^(web ui|connected|exit-node ON|state:)' | tail -5 | sed 's/^/  /' || true"

cat <<EOF

== idnet client deployed to $TARGET ==
  stamp   : $DC_STAMP  (update: re-run this script — state + config + token survive)
$([[ -n "$CONFIG_SRC" ]] && echo "  config  : $REMOTE_CONFIG on the target (uploaded over ssh stdin)")
  web ui  : http://127.0.0.1:$WEB_PORT on the host   (ssh -L $WEB_PORT:127.0.0.1:$WEB_PORT $TARGET)
  admin   : $WEB_TOKEN
  logs    : ssh $TARGET 'journalctl -u $UNIT -f'
  remove  : scripts/deploy-client-container.sh $TARGET --remove$([[ "$PURGE_DATA" == true ]] && echo ' --purge-data')
$([[ "$FULL_TUNNEL" == true ]] && echo "  tunnel  : FULL — the host's default route goes via the TUN (internet stays down until an exit node joins)")
  privilege: host-net + NET_ADMIN — full control of the host's networking (the binary client's class)
  update  : in-app self-update is NOT the container update path — re-run this script for a new image
$(dc_banner_reminder "$TARGET")
EOF
