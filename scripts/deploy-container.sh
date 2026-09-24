#!/usr/bin/env bash
# Deploy the idnet SERVER as a systemd-supervised container to a remote host over SSH (plan
# container-deploy) — the container-only replacement for the removed scripts/deploy-server.sh
# (standalone binary + systemd) and for scripts/deploy-server-container.sh (bare `docker run -d`,
# no systemd, no update lifecycle).
#
#   scripts/deploy-container.sh [options] <user@host>     # or an ssh-config alias
#
# Model: one generated systemd unit (idnet-server.service) drives an ephemeral container (--rm);
# the state is the host directory /var/lib/idnet (mounted at /data — every client keeps working
# across container removal / reinstall / update). The image travels as `docker save | gzip | ssh
# load`, tagged <stamp> (the YYYY.MM.DD.HHMMSS build convention) + latest; the unit reads the
# image tag from a 0600 env file, so an UPDATE only rewrites the env file and restarts. Re-running
# this script is the update (idempotent: same stamp → nothing transferred or restarted).
#
# Secrets over ssh stdin only (never argv or logs): the PSK and the pinned web token.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=lib/deploy-common.sh
source "$REPO_ROOT/scripts/lib/deploy-common.sh"

IMAGE="idnet-server"
REMOTE_ENV_FILE="/etc/idnet/container.env"
DATA_DIR="/var/lib/idnet"
STAGING_DIR="/opt/idnet"
UNIT="idnet-server"

TARGET=""
EXIT_NODE=false
DNS=false
DNS_PORT=53
TCP_PORT=7443
UDP_PORT=7443
WEB_PORT=8787
PSK_FILE=""
WEB_TOKEN=""
REGISTRY=""
AUTO_UPDATE=false
NO_BACKUP=false
NO_FIREWALL=false
UPDATE=false
REMOVE=false
PURGE_DATA=false
RESTORE_FILE=""
SSH_PORT=""
SSH_OPTS=()
DRY_RUN=false

usage() {
  cat <<'USAGE'
Deploy the idnet server (container, systemd-supervised) to a remote host over SSH.

Usage: scripts/deploy-container.sh [options] <user@host>

The image is built locally (stamp = $BUILD_VERSION or the date), transferred with
`docker save | gzip | ssh load` and run under a generated systemd unit (idnet-server.service,
Restart=always). State lives in /var/lib/idnet on the host — an update or a container removal
never touches it. Re-running the script is the update: same stamp → nothing changes.

Options:
  --exit-node       the server also joins its own mesh as the internet exit gateway (host network,
                    root, NET_ADMIN, /dev/net/tun, host ip_forward persisted)
  --dns             additionally open the DNS listen port in the target firewall (default 53/udp;
                    foreign names are REFUSED, so exposing it is safe)
  --tcp PORT        control TCP port (default 7443)
  --udp PORT        data UDP port (default 7443)
  --web-port PORT   web UI port on the host loopback (default 8787)
  --psk-file PATH   with --exit-node: the local PSK file to install when the target has none
                    (otherwise a new PSK is generated on the target). An existing target PSK is
                    never overwritten. Sent over ssh stdin. The plain (non-exit) server mints its
                    own PSK into the data dir — no file needed.
  --web-token CODE  admin code for the web UI (default: the running container's, else generated
                    and printed once). Sent over ssh stdin — never in argv, process lists or logs.
  --registry REG    push the stamped image to REG/idnet-server (<registry>/<org>); enables the
                    registry source for --auto-update
  --auto-update     install the target-side daily timer (idnet-server-update.timer →
                    /opt/idnet/idnet-update.sh): pull the registry's latest (or scan the local
                    image store), bump the env tag, restart, prune older images (keeps the last 2)
  --no-backup       seed <data>/backups.json with enabled:false (the in-server backup feature is
                    off until the web ui turns it on)
  --no-firewall     skip opening the mesh ports on the target (ufw/firewalld) — on by default
  --update          explicit update run (same as a plain re-run: transfer only when the stamp
                    changed, rewrite the env tag, restart)
  --remove          stop/disable the unit (+ timers), remove the container, delete unit + env
                    file + staging (/opt/idnet)
  --purge-data      with --remove: also delete the state dir, the PSK and the images
  --restore FILE    upload a web-UI backup archive over ssh stdin and run it through
                    /opt/idnet/idnet-restore (stop, safety-copy the data dir, extract, start)
  --port N          SSH port (default: from ssh config)
  --ssh-opt OPT     extra ssh option, repeatable (e.g. -i ~/.ssh/vps_key)
  -n, --dry-run     print the commands; change nothing
  -h, --help        show this help

Examples:
  scripts/deploy-container.sh root@1.2.3.4 --exit-node
  scripts/deploy-container.sh vps --registry ghcr.io/me --auto-update
  scripts/deploy-container.sh vps --restore ./idnet-backup-2026.09.23-120000.tar.gz
  scripts/deploy-container.sh vps --remove --purge-data
USAGE
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --exit-node)   EXIT_NODE=true; shift ;;
    --dns)         if [[ "${2:-}" =~ ^[0-9]+$ ]]; then DNS_PORT="$2"; shift 2; else shift; fi; DNS=true ;;
    --tcp)         TCP_PORT="$2"; shift 2 ;;
    --udp)         UDP_PORT="$2"; shift 2 ;;
    --web-port)    WEB_PORT="$2"; shift 2 ;;
    --psk-file)    PSK_FILE="$2"; shift 2 ;;
    --web-token)   WEB_TOKEN="$2"; shift 2 ;;
    --registry)    REGISTRY="$2"; shift 2 ;;
    --auto-update) AUTO_UPDATE=true; shift ;;
    --no-backup)   NO_BACKUP=true; shift ;;
    --no-firewall) NO_FIREWALL=true; shift ;;
    --update)      UPDATE=true; shift ;;
    --remove)      REMOVE=true; shift ;;
    --purge-data)  PURGE_DATA=true; shift ;;
    --restore)     RESTORE_FILE="$2"; shift 2 ;;
    --port)        SSH_PORT="$2"; shift 2 ;;
    --ssh-opt)     SSH_OPTS+=("$2"); shift 2 ;;
    -n|--dry-run)  DRY_RUN=true; shift ;;
    -h|--help)     usage; exit 0 ;;
    -*)            echo "unknown argument: $1" >&2; usage; exit 2 ;;
    *) [[ -z "$TARGET" ]] || { echo "error: only one target (got '$TARGET' and '$1')" >&2; usage; exit 2; }
       TARGET="$1"; shift ;;
  esac
done
[[ -n "$TARGET" ]] || { usage; exit 2; }
[[ -z "$RESTORE_FILE" || ( "$REMOVE" != true && "$UPDATE" != true ) ]] \
  || { echo "error: --restore combines with neither --remove nor --update." >&2; exit 2; }
if [[ -n "$PSK_FILE" ]]; then
  [[ -s "$PSK_FILE" ]] || { echo "error: --psk-file '$PSK_FILE' is missing or empty." >&2; exit 2; }
  $EXIT_NODE || { echo "error: --psk-file is only meaningful with --exit-node (the plain server mints its own PSK into the data dir)." >&2; exit 2; }
fi
if [[ -n "$RESTORE_FILE" ]]; then [[ -s "$RESTORE_FILE" ]] || { echo "error: --restore '$RESTORE_FILE' is missing or empty." >&2; exit 2; }; fi

dc_init

# ---- remove path ----------------------------------------------------------------------------
if $REMOVE; then
  $DRY_RUN && { echo "+ (remove) idnet-server on $TARGET$([[ "$PURGE_DATA" == true ]] && echo ' + data + psk + images')"; exit 0; }
  dc_probe
  echo "== removing idnet-server (container deploy) from $TARGET"
  rsh "$DC_SUDO systemctl disable --now idnet-server-update.timer 2>/dev/null || true"
  dc_remove_unit idnet-server
  rsh "$DC_SUDO rm -f $REMOTE_ENV_FILE $STAGING_DIR/idnet-update.sh $STAGING_DIR/idnet-restore \
        /etc/systemd/system/idnet-server-update.service /etc/systemd/system/idnet-server-update.timer \
        && $DC_SUDO systemctl daemon-reload 2>/dev/null || true"
  if $PURGE_DATA; then
    echo "--purge-data: deleting $DATA_DIR, /etc/idnet/psk.hex and the images"
    # The $(...) is escaped so the image list is resolved ON THE TARGET, not locally.
    rsh "$DC_SUDO rm -rf $DATA_DIR /etc/idnet/psk.hex && $DC_SUDO $DC_ENGINE rmi -f \$($DC_ENGINE images $IMAGE --format '{{.Repository}}:{{.Tag}}' 2>/dev/null | tr '\n' ' ') 2>/dev/null || true"
  else
    echo "(kept $DATA_DIR and /etc/idnet/psk.hex — pass --purge-data to delete them)"
  fi
  echo "removed."
  exit 0
fi

# ---- restore path ---------------------------------------------------------------------------
# The archive travels over ssh stdin (like the PSK — never in argv or logs); on the target the
# installed /opt/idnet/idnet-restore does stop → safety-copy → extract → chown → start.
if [[ -n "$RESTORE_FILE" ]]; then
  dc_probe
  $DRY_RUN && { echo "+ (restore) $RESTORE_FILE → $TARGET via stdin → /opt/idnet/idnet-restore"; exit 0; }
  # 750 root:root — the test must run with the same privilege the restore will.
  rsh "$DC_SUDO test -x $STAGING_DIR/idnet-restore" \
    || { echo "error: $STAGING_DIR/idnet-restore is not installed on $TARGET — deploy the server first." >&2; exit 1; }
  local_arch="restore-$(date +%Y.%m.%d-%H%M%S).tar.gz"
  echo "-- uploading the backup archive to $TARGET:$STAGING_DIR/$local_arch (ssh stdin)"
  "${SSH[@]}" "$TARGET" "$DC_SUDO sh -c 'mkdir -p $STAGING_DIR && cat > $STAGING_DIR/$local_arch && chmod 600 $STAGING_DIR/$local_arch'" < "$RESTORE_FILE"
  echo "-- restoring (stop, safety-copy the data dir, extract, start)…"
  rsh "$DC_SUDO $STAGING_DIR/idnet-restore $STAGING_DIR/$local_arch"
  rsh "$DC_SUDO rm -f $STAGING_DIR/$local_arch"
  cat <<EOF

== restore finished on $TARGET ==
  the previous state dir was kept as a safety copy: $DATA_DIR.pre-restore-<stamp>
  logs : ssh $TARGET 'journalctl -u $UNIT -f'
EOF
  exit 0
fi

# ---- image ----------------------------------------------------------------------------------
dc_probe
dc_build_image Dockerfile.server "$IMAGE"

push_registry() {
  [[ -n "$REGISTRY" ]] || return 0
  if $DRY_RUN; then echo "+ tag+push $REGISTRY/$IMAGE:$DC_STAMP (+latest)"; return 0; fi
  echo "-- pushing $REGISTRY/$IMAGE:$DC_STAMP (+latest)"
  docker tag "$IMAGE:$DC_STAMP" "$REGISTRY/$IMAGE:$DC_STAMP"
  docker push "$REGISTRY/$IMAGE:$DC_STAMP"
  docker tag "$IMAGE:$DC_STAMP" "$REGISTRY/$IMAGE:latest"
  docker push "$REGISTRY/$IMAGE:latest"
}
push_registry

dc_transfer_image "$IMAGE" "$REMOTE_ENV_FILE"

# ---- host setup ------------------------------------------------------------------------------
setup_host() {
  if $DRY_RUN; then
    echo "+ (remote) mkdir $DATA_DIR (chown 1654)$([[ "$EXIT_NODE" == true ]] && echo ', /etc/idnet + PSK, tun + ip_forward')"
    return 0
  fi
  echo "-- host setup: $DATA_DIR (chown 1654)$([[ "$EXIT_NODE" == true ]] && echo ', /etc/idnet + PSK, tun + ip_forward')"
  # Plain: no PSK file — the server (uid 1654, non-root) mints its own for the default network and
  # persists it in <data>/networks.json; a file 0600 root:root would be unreadable to it. The exit
  # variant runs as root and mounts the file.
  rsh "$DC_SUDO mkdir -p $DATA_DIR && $DC_SUDO chown 1654:1654 $DATA_DIR"
  if $EXIT_NODE; then
    dc_ensure_tun forward
    # PSK: install the local one when the target has none (ssh stdin); an existing target PSK always
    # wins; a missing local file means generate on the target.
    rsh "$DC_SUDO mkdir -p /etc/idnet"
    local have_psk
    have_psk="$(rsh "[ -s /etc/idnet/psk.hex ] && echo yes || echo no")"
    if [[ "$have_psk" == "no" ]]; then
      if [[ -n "$PSK_FILE" ]]; then
        echo "-- installing PSK from $PSK_FILE (ssh stdin)"
        "${SSH[@]}" "$TARGET" "$DC_SUDO sh -c 'cat > /etc/idnet/psk.hex && chmod 600 /etc/idnet/psk.hex'" < "$PSK_FILE"
      else
        rsh "$DC_SUDO sh -c 'openssl rand -hex 32 > /etc/idnet/psk.hex && chmod 600 /etc/idnet/psk.hex' && echo '  PSK generated on the target (keep /etc/idnet/psk.hex safe)'"
      fi
    else
      echo "-- PSK: keeping the target's existing /etc/idnet/psk.hex"
    fi
  fi
  # A legacy binary install shares the unit name — remove it first (the container takes over).
  rsh "if [ -e /etc/systemd/system/$UNIT.service ] && ! grep -qs 'idnet-server:' /etc/systemd/system/$UNIT.service; then
         $DC_SUDO systemctl disable --now $UNIT.service 2>/dev/null || true
         $DC_SUDO rm -f /etc/systemd/system/$UNIT.service /usr/local/bin/idnet-server
         $DC_SUDO systemctl daemon-reload 2>/dev/null || true
         echo '  legacy binary install removed (idnet-server.service)'
       fi"
}
setup_host

# Seed the in-server backup config BEFORE the first start (the server creates the file itself when
# absent — seeding makes the --no-backup intent the first-boot default). Never overwrites: an
# update re-run keeps the operator's web-UI settings.
seed_backups() {
  local enabled=true
  $NO_BACKUP && enabled=false
  if $DRY_RUN; then echo "+ (remote) seed $DATA_DIR/backups.json (enabled:$enabled) when absent"; return 0; fi
  printf '{ "enabled": %s, "intervalHours": 24, "keep": 14, "directory": "", "entries": [] }\n' "$enabled" \
    | rsh "$DC_SUDO sh -c 'if [ -f $DATA_DIR/backups.json ]; then echo \"  backups.json present — keeping it\"; else cat > $DATA_DIR/backups.json && chown 1654:1654 $DATA_DIR/backups.json; fi'"
}
seed_backups

# ---- firewall (on by default; the web port is NEVER opened — loopback only, ssh -L) ----------
open_firewall() {
  $NO_FIREWALL && { echo "-- firewall: skipped (--no-firewall)"; return 0; }
  # DNS is a true/false command, not a set/unset variable — ${DNS:+…} would treat "false" as set.
  local dns_suffix=""
  if $DNS; then dns_suffix=" ${DNS_PORT}/udp"; fi
  if $DRY_RUN; then echo "+ (remote) firewall: allow ${TCP_PORT}/tcp ${UDP_PORT}/udp${dns_suffix}"; return 0; fi
  # Resolve the port list LOCALLY — the remote command stays flat (no quoting gymnastics).
  local ufw_cmds="$DC_SUDO ufw allow ${TCP_PORT}/tcp && $DC_SUDO ufw allow ${UDP_PORT}/udp"
  local fw_cmds="$DC_SUDO firewall-cmd --permanent --add-port=${TCP_PORT}/tcp && $DC_SUDO firewall-cmd --permanent --add-port=${UDP_PORT}/udp"
  if $DNS; then
    ufw_cmds="$ufw_cmds && $DC_SUDO ufw allow ${DNS_PORT}/udp"
    fw_cmds="$fw_cmds && $DC_SUDO firewall-cmd --permanent --add-port=${DNS_PORT}/udp"
  fi
  echo "-- opening firewall ports on the target (${TCP_PORT}/tcp ${UDP_PORT}/udp${dns_suffix})"
  rsh "sh -c 'if command -v ufw >/dev/null 2>&1; then $ufw_cmds; \
elif command -v firewall-cmd >/dev/null 2>&1; then $fw_cmds && $DC_SUDO firewall-cmd --reload; \
else echo \"note: neither ufw nor firewalld on the target — open ${TCP_PORT}/tcp+udp$([[ "$DNS" == true ]] && echo " and ${DNS_PORT}/udp") manually.\" >&2; fi'"
}
open_firewall

# ---- web token -------------------------------------------------------------------------------
# --web-token > the running container's IDNET_WEB_TOKEN (an update must not break admin access)
# > the pinned env file's (a reinstall without a running container) > a freshly generated code,
# printed once at the end.
dc_resolve_token WEB_TOKEN "$UNIT" "$REMOTE_ENV_FILE"

# ---- env file + unit -------------------------------------------------------------------------
write_env_file() {
  local content
  content="IDNET_IMAGE_TAG=$DC_STAMP
IDNET_WEB_TOKEN=$WEB_TOKEN"
  if [[ -n "$REGISTRY" ]]; then content="$content
IDNET_REGISTRY=$REGISTRY"; fi
  if $DRY_RUN; then echo "+ (remote) write $REMOTE_ENV_FILE (0600: image tag + pinned web token$([[ -n "$REGISTRY" ]] && echo ' + registry'))"; return 0; fi
  printf '%s\n' "$content" | dc_write_file "$REMOTE_ENV_FILE" 600
}

write_unit() {
  local run_args
  if $EXIT_NODE; then
    # Exit-node variant (the compose `exit` profile's shape): host network, root (the image's
    # default user is overridden), NET_ADMIN + TUN, the host's ip_forward is set by setup_host,
    # the network PSK is the mounted file (root can read it).
    run_args="--network host --cap-add NET_ADMIN --device /dev/net/tun --user root \
  --volume $DATA_DIR:/data \
  --volume /etc/idnet/psk.hex:/etc/idnet/psk.hex:ro \
  --security-opt no-new-privileges \
  -e IDNET_TCP_PORT=$TCP_PORT -e IDNET_UDP_PORT=$UDP_PORT -e IDNET_WEB_PORT=$WEB_PORT \
  -e IDNET_WEB_TOKEN=\${IDNET_WEB_TOKEN} \
  -e IDNET_PSK_FILE=/etc/idnet/psk.hex -e IDNET_EXIT_NODE=1 -e IDNET_GATEWAY_KEY=/data/server-gateway-key.json"
  else
    # Plain: non-root, no PSK file (the server mints + persists its own — see setup_host).
    # Host network (not bridge + --publish): the server's web UI binds 127.0.0.1 ONLY (a
    # deliberate security property) — a bridge publish forwards to the container IP and could
    # never reach it. On host net the web UI is the host's loopback and the mesh ports are the
    # host's, exactly like the binary deploy.
    run_args="--network host \
  --volume $DATA_DIR:/data \
  --security-opt no-new-privileges \
  -e IDNET_TCP_PORT=$TCP_PORT -e IDNET_UDP_PORT=$UDP_PORT -e IDNET_WEB_PORT=$WEB_PORT \
  -e IDNET_WEB_TOKEN=\${IDNET_WEB_TOKEN}"
  fi
  local unit_desc="idnet coordination server (container)"
  $EXIT_NODE && unit_desc="idnet coordination server (container, exit node)"
  cat <<EOF
[Unit]
Description=$unit_desc
After=network-online.target docker.service
Requires=docker.service

[Service]
EnvironmentFile=-$REMOTE_ENV_FILE
ExecStart=$DC_ENGINE_BIN run --rm --init --name $UNIT \\
  $run_args \\
  $IMAGE:\${IDNET_IMAGE_TAG}
ExecStopPost=$DC_ENGINE_BIN rm -f $UNIT
Restart=always
RestartSec=3

[Install]
WantedBy=multi-user.target
EOF
}
write_env_file
UNIT_CONTENT="$(write_unit)"
if $DRY_RUN; then
  echo "+ (remote) install unit $UNIT.service:"
  printf '%s\n' "$UNIT_CONTENT" | sed 's/^/    /'
else
  printf '%s\n' "$UNIT_CONTENT" | dc_install_unit "$UNIT.service"
fi

# ---- auto-update (opt-in) ---------------------------------------------------------------------
install_auto_update() {
  $AUTO_UPDATE || return 0
  if $DRY_RUN; then
    echo "+ (remote) install $STAGING_DIR/idnet-update.sh + idnet-server-update.{service,timer}"
    return 0
  fi
  echo "-- installing the auto-update timer (daily, $STAGING_DIR/idnet-update.sh)"
  rsh "$DC_SUDO mkdir -p $STAGING_DIR"
  cat <<'EOS' | dc_write_file "$STAGING_DIR/idnet-update.sh" 750
#!/bin/sh
# idnet-update — the target-side auto-update check (installed by deploy-container.sh --auto-update):
# a newer image (registry pull when IDNET_REGISTRY is set, else a newer local stamp) bumps the env
# tag and restarts; the last 2 stamps are kept for rollback. Any failure keeps the running image
# and logs why. Runs from idnet-server-update.timer (daily, randomized).
set -u
ENV=/etc/idnet/container.env
UNIT=idnet-server
log() { echo "[idnet-update] $*"; }
[ -r "$ENV" ] || { log "no $ENV — nothing to update"; exit 0; }
# shellcheck disable=SC1090 # the runtime env file — its contents are the contract
. "$ENV"
current="$IDNET_IMAGE_TAG"
engine="$(command -v docker || command -v podman)"
[ -n "$engine" ] || { log "no container engine"; exit 1; }
# Fixed-width stamps (YYYY.MM.DD.HHMMSS): lexicographic order == chronological order. POSIX [ has
# no string comparison, so sort decides.
newer() { [ "$1" = "$(printf '%s\n%s\n' "$1" "$2" | sort | head -n 1)" ] && [ "$1" != "$2" ]; }
candidate=""
src=""
if [ -n "${IDNET_REGISTRY:-}" ]; then
  if "$engine" pull "$IDNET_REGISTRY/idnet-server:latest" >/dev/null 2>&1; then
    v="$("$engine" inspect -f '{{index .Config.Labels "org.opencontainers.image.version"}}' "$IDNET_REGISTRY/idnet-server:latest" 2>/dev/null || true)"
    if [ -n "$v" ] && [ "$v" != "container" ] && newer "$current" "$v"; then
      "$engine" tag "$IDNET_REGISTRY/idnet-server:latest" "idnet-server:$v"
      candidate="$v"; src="registry $IDNET_REGISTRY"
    fi
  else
    log "registry pull failed — keeping $current"
    exit 0
  fi
else
  for t in $($engine images idnet-server --format '{{.Tag}}'); do
    case "$t" in *[!0-9.]*|latest) continue ;; esac
    newer "$current" "$t" && { [ -z "$candidate" ] || newer "$candidate" "$t"; } && candidate="$t"
  done
  [ -n "$candidate" ] && src="local store"
fi
[ -n "$candidate" ] || { log "nothing newer than $current — done"; exit 0; }
log "updating $current → $candidate ($src)"
sed -i "s/^IDNET_IMAGE_TAG=.*/IDNET_IMAGE_TAG=$candidate/" "$ENV"
systemctl restart "$UNIT" || { log "restart failed — keeping $current"; sed -i "s/^IDNET_IMAGE_TAG=.*/IDNET_IMAGE_TAG=$current/" "$ENV"; exit 1; }
# Prune: keep the 2 newest stamps (the running one + the one below it for rollback).
keep=2
for t in $($engine images idnet-server --format '{{.Tag}}' | sort -r); do
  case "$t" in *[!0-9.]*|latest) continue ;; esac
  if [ "$keep" -gt 0 ]; then keep=$((keep-1)); continue; fi
  "$engine" rmi "idnet-server:$t" >/dev/null 2>&1 || true
done
log "updated to $candidate"
exit 0
EOS
  UNIT_SVC='[Unit]
Description=idnet server auto-update check
After=network-online.target docker.service
Wants=docker.service

[Service]
Type=oneshot
ExecStart=/opt/idnet/idnet-update.sh

[Install]
WantedBy=multi-user.target'
  printf '%s\n' "$UNIT_SVC" | dc_install_unit idnet-server-update.service
  UNIT_TIMER='[Unit]
Description=idnet server auto-update (daily)

[Timer]
OnCalendar=daily
RandomizedDelaySec=4h
Persistent=true

[Install]
WantedBy=timers.target'
  printf '%s\n' "$UNIT_TIMER" | dc_install_unit idnet-server-update.timer
  # enable alone leaves it inactive until the next boot — start it for this deploy.
  rsh "$DC_SUDO systemctl start idnet-server-update.timer"
}
install_auto_update

# ---- target-side scripts (restore) ------------------------------------------------------------
# Installed on every deploy: --restore runs it, and a bare host can `ssh <host> sudo idnet-restore
# <file>` once an archive has been copied over by other means.
install_restore() {
  if $DRY_RUN; then echo "+ (remote) install $STAGING_DIR/idnet-restore"; return 0; fi
  rsh "$DC_SUDO mkdir -p $STAGING_DIR"
  cat <<'EOS' | dc_write_file "$STAGING_DIR/idnet-restore" 750
#!/bin/sh
# idnet-restore — in-place restore of a web-UI backup archive (installed by deploy-container.sh):
# stop the server, safety-copy the current data dir, extract, chown, start. Restoring an OLDER
# backup is supported (the stores are plain JSON); a backup from a NEWER server may carry fields
# an older build ignores (forward-compatible by convention). The archive is a full credential
# dump — remove it from the host once the restore is verified.
set -eu
ARCHIVE="${1:?usage: idnet-restore <backup.tar.gz>}"
DATA=/var/lib/idnet
UNIT=idnet-server.service
[ -f "$ARCHIVE" ] || { echo "no such archive: $ARCHIVE" >&2; exit 1; }
STAMP="$(date +%Y.%m.%d-%H%M%S)"
echo "[idnet-restore] stopping $UNIT"
systemctl stop "$UNIT" 2>/dev/null || true
if [ -d "$DATA" ]; then
  echo "[idnet-restore] safety copy: $DATA → $DATA.pre-restore-$STAMP"
  cp -a "$DATA" "$DATA.pre-restore-$STAMP"
fi
mkdir -p "$DATA"
echo "[idnet-restore] extracting $ARCHIVE → $DATA"
tar xzf "$ARCHIVE" -C "$DATA"
chown -R 1654:1654 "$DATA" 2>/dev/null || true
echo "[idnet-restore] starting $UNIT"
systemctl start "$UNIT"
echo "[idnet-restore] done — previous state kept at $DATA.pre-restore-$STAMP; remove $ARCHIVE once verified"
EOS
}
install_restore

# ---- start + verify ----------------------------------------------------------------------------
# --update is an explicit alias of a plain re-run: the transfer above already skipped itself when
# the stamp matched, and the restart below is what applies the new tag.
$UPDATE && echo "-- --update: explicit update run (transfer skipped when the stamp matched; restart applies the new tag)"
if $DRY_RUN; then
  echo "+ (remote) systemctl enable --now $UNIT; wait for healthy"
  cat <<EOF

== dry run: idnet server would be deployed to $TARGET ==
  stamp $DC_STAMP · $([[ "$EXIT_NODE" == true ]] && echo 'exit node' || echo 'plain')$([[ "$AUTO_UPDATE" == true ]] && echo ' · auto-update timer')
EOF
  exit 0
fi

echo "-- starting $UNIT"
rsh "$DC_SUDO systemctl enable $UNIT && $DC_SUDO systemctl restart $UNIT"
dc_wait_healthy "$UNIT" "$UNIT" "$TCP_PORT" "$WEB_PORT"

# name=/NAME is the EXACT-match filter (a bare name= would also match compose leftovers like
# idnet-server-1).
rsh "$DC_ENGINE ps --filter name=/$UNIT --format '  status : {{.Status}}'"
rsh "$DC_ENGINE logs $UNIT 2>&1 | grep -E '^(web ui|exit-node ON|server ip|backups  )' | tail -4 | sed 's/^/  /' || true"

cat <<EOF

== idnet server deployed to $TARGET ==
  stamp   : $DC_STAMP  (update: re-run this script — data + PSK + token survive)
  control : tcp :$TCP_PORT   data : udp :$UDP_PORT   (open BOTH in your firewall if --no-firewall)
$([[ "$EXIT_NODE" == true ]] && echo "  exit    : gateway on the default network — the overlay IP is in the logs")
  web ui  : http://127.0.0.1:$WEB_PORT on the host   (ssh -L $WEB_PORT:127.0.0.1:$WEB_PORT $TARGET)
  admin   : $WEB_TOKEN
  backups : in-server (web ui → backups) — seed: $([[ "$NO_BACKUP" == true ]] && echo 'off' || echo 'every 24 h, keep 14')
  logs    : ssh $TARGET 'journalctl -u $UNIT -f'
  remove  : scripts/deploy-container.sh $TARGET --remove$([[ "$PURGE_DATA" == true ]] && echo ' --purge-data')
$([[ -n "$REGISTRY" ]] && echo "  registry: pushed $REGISTRY/$IMAGE:$DC_STAMP$([[ "$AUTO_UPDATE" == true ]] && echo ' + daily auto-update timer')")
$(dc_banner_reminder "$TARGET")
EOF
