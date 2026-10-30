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
# Internet exit is BUILT IN: the deployed server always joins its own mesh as the `exit-node` device —
# it NATs members' internet traffic out this host (ip_forward persisted in /etc/sysctl.d/90-idnet.conf)
# and serves mesh DNS on its overlay IP:53. No exit flags exist; a separate exit host is optional.
#
# Migration: if the target runs the legacy container deploy (idnet-server.service whose ExecStart
# drives docker/podman), it is replaced in place — unit + update timer stopped, container removed,
# /var/lib/idnet kept and re-owned by the service user, the pinned web token from
# /etc/idnet/container.env reused unless --web-token overrides it.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TARGET=""
TCP_PORT=7443
UDP_PORT=7443
PSK_FILE=""
WEB_TOKEN=""
WEB_TOKEN_SRC=""                        # where the effective token came from: passed / container env / current unit ExecStart
TRUST_PROXY=()                          # repeatable --trust-proxy IP|CIDR (trusted reverse proxies); non-secret, forwarded to the installer as-is
REMOTE_DIR="/opt/idnet"
SSH_PORT=""
SSH_OPTS=()
FIREWALL=false
RESTORE_FILE=""
UNIT="idnet-server"                 # the binary and the legacy container deploy share this unit name
DATA_DIR="/var/lib/idnet"           # same for both — that is what makes the in-place migration lossless
WEB_PORT=8787                       # installer default (web UI on by default, loopback-only)
DL_PORT=""                          # client downloads endpoint port; empty = 8789 (default-on). Forwarded to the installer as --dl PORT.
DL_DIR="/var/lib/idnet-downloads"   # target-side dir holding published client artifacts + manifest.json (--dl-dir DIR); outside $DATA_DIR so backups stay small
CLIENT_RIDS="${CLIENT_RIDS:-linux-x64 linux-arm64 osx-arm64 win-x64}"   # env override: narrow the staged RID set on a constrained host (missing runtime packs / no network); android rides on the x64 pass when its toolchain is present
PUBLISH_CLIENTS_DIR=""              # local-only maintenance mode: publish the staged release into this LOCAL dir instead of over ssh (CI / offline verification; no server sync)
VERSION=""                          # one shared release stamp for all staged artifacts (set below when clients are involved)
STAGE=""                            # staging dir for one release: $REPO_ROOT/artifacts/release-$VERSION
DRY_RUN=false
REMOVE=false
PURGE_DATA=false
SKIP_CLIENTS=false

usage() {
  cat <<'USAGE'
Deploy the idnet coordination server to a remote host over SSH.

Usage: scripts/deploy-server.sh [options] <user@host>

No container involved: the standalone binary is built here, rsynced to the target and installed as
a systemd service via scripts/install-service-linux.sh (no .NET needed on the target; systemd required).
A legacy container deploy of the server (idnet-server.service driving docker/podman) is replaced in
place — state (/var/lib/idnet) and the pinned web token survive.

The server IS the mesh's internet exit out of the box: an always-on embedded exit node joins its own
mesh (device `exit-node`), NATs members' traffic out the host and serves mesh DNS — no exit flags, no
separate exit host needed. An external `idnet-client-linux --exit-node` on another host still works
alongside it as just another gateway.

Artifact reuse: a re-run uploads what was already built instead of rebuilding — the staged client release
in artifacts/release-<stamp>/ and the idnet-server binary are reused while HEAD matches their recorded
commit (artifacts/.release-stamp, .idnet-server.built) and the working tree is clean. Commit your changes
to force a rebuild; uncommitted edits always rebuild (safety). Env: BUILD_VERSION=... pins the release
stamp explicitly, CLIENT_RIDS="linux-x64 ..." narrows the staged RID set.

Options:
  --tcp PORT        control TCP port (default 7443)
  --udp PORT        data UDP port (default 7443)
  --psk-file PATH   local PSK file to install as the default network's PSK. Default: ./idnet-psk.hex if
                    present; otherwise the target keeps its existing one or mints a private one into
                    networks.json. An existing target PSK is never overwritten.
  --web-token CODE  admin code for the web UI. Without it an existing pinned token is reused (a legacy
                    container deploy's, else one found in the installed unit's ExecStart); if there is none
                    the server generates one on first start and logs it MASKED only. Tokens persist in
                    /etc/idnet/web.env on the target. Sent over ssh stdin — never in argv, process lists or logs.
  --trust-proxy IP|CIDR
                    trusted reverse-proxy address whose X-Forwarded-* headers the web UI may trust, e.g. the
                    proxy's mesh/loopback/source IP or CIDR. Repeatable. Only meaningful with a reverse proxy
                    in front of the web UI — see knowledge-base/guides/web-admin-public-exposure.md.
  --remote-dir DIR  remote staging dir for the binary/installer (default /opt/idnet)
  --dl [PORT]       client downloads endpoint on the target (default: on, port 8789); forwarded to the
                    installer as --dl PORT. The unit gets IDNET_DL=1 + IDNET_DL_PORT/IDNET_DL_DIR.
  --dl-dir DIR      target-side downloads dir for published client artifacts + manifest.json
                    (default /var/lib/idnet-downloads; outside the data dir so backups stay small)
  --publish-clients DIR   local-only maintenance mode: stage all desktop clients under ONE release stamp
                    and publish them to this LOCAL downloads dir (artifacts + merged root manifest.json + prune
                    to the newest 3) — no ssh, no server sync. For CI / offline verification; needs no target.
                    Client publishing needs 'jq' locally (manifest merge). Env CLIENT_RIDS="linux-x64 ..." narrows
                    the staged RID set on a host that cannot build them all (default: linux-x64 linux-arm64 osx-arm64 win-x64).
  --no-clients     server-only deploy: skip staging + publishing the desktop clients. A normal remote
                    deploy publishes them too (same machinery as --publish-clients, into the target's
                    <dl-dir>/<stamp>/ + manifest.json) so one command sets the whole thing up.
  --port N          SSH port (default: from ssh config)
  --ssh-opt OPT     extra ssh option, repeatable (e.g. -i ~/.ssh/vps_key)
  --firewall        also enable a default-deny host firewall on the target (ufw, else firewalld) allowing
                    only SSH (the deploy's own port; a plain allow, not `ufw limit` — see scripts/open-firewall.sh),
                    the TCP/UDP ports, the client downloads port, the mesh TUN and — per --trust-proxy —
                    proxy -> web port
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
  scripts/deploy-server.sh root@1.2.3.4 --web-token '...'   # server + desktop clients, one command
  scripts/deploy-server.sh vps --restore ./idnet-backup-2026.09.23-120000.tar.gz
  scripts/deploy-server.sh vps --remove --purge-data
USAGE
}

# ---- argument parsing --------------------------------------------------------------
while [[ $# -gt 0 ]]; do
  case "$1" in
    --tcp)        TCP_PORT="$2"; shift 2 ;;
    --udp)        UDP_PORT="$2"; shift 2 ;;
    --psk-file)   PSK_FILE="$2"; shift 2 ;;
    --web-token)  WEB_TOKEN="$2"; WEB_TOKEN_SRC="passed with --web-token"; shift 2 ;;
    --trust-proxy) [[ -n "${2:-}" ]] || { echo "error: --trust-proxy needs an IP or CIDR value" >&2; exit 2; }
                   TRUST_PROXY+=("$2"); shift 2 ;;
    --remote-dir) REMOTE_DIR="$2"; shift 2 ;;
    --dl)         if [[ "${2:-}" =~ ^[0-9]+$ ]]; then DL_PORT="$2"; shift 2; else shift; fi ;;
    --dl-dir)     DL_DIR="$2"; shift 2 ;;
    --publish-clients) PUBLISH_CLIENTS_DIR="$2"; shift 2 ;;
    --no-clients) SKIP_CLIENTS=true; shift ;;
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
[[ -n "$TARGET" || -n "$PUBLISH_CLIENTS_DIR" ]] || { usage; exit 2; }   # --publish-clients is local-only: no target needed
if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then
  $REMOVE && { echo "error: --publish-clients combines with neither --remove nor --restore." >&2; exit 2; }
  [[ -z "$RESTORE_FILE" ]] || { echo "error: --publish-clients combines with neither --remove nor --restore." >&2; exit 2; }
fi
if [[ -n "$RESTORE_FILE" ]]; then
  $REMOVE && { echo "error: --restore combines with neither --remove." >&2; exit 2; }
  [[ -s "$RESTORE_FILE" ]] || { echo "error: --restore '$RESTORE_FILE' is missing or empty." >&2; exit 2; }
fi
DL_PORT="${DL_PORT:-8789}"          # the downloads endpoint defaults ON (installer-side default too)

# Client publishing on a remote deploy: ON by default — the same one command stages all desktop
# clients under the release stamp and publishes them into the target's <dl-dir>/<stamp>/ after the
# server is up. --no-clients opts out; --remove / --restore never touch client artifacts.
PUBLISH_REMOTE=false
if [[ -n "$TARGET" && -z "$PUBLISH_CLIENTS_DIR" ]]; then
  if ! $SKIP_CLIENTS && ! $REMOVE && [[ -z "$RESTORE_FILE" ]]; then PUBLISH_REMOTE=true; fi
fi

# ---- artifact reuse -------------------------------------------------------------------
# Repeated deploys upload what was already built — a rebuild happens only when the tracked sources changed.
# HEAD and the stamp of the last staged release are recorded in artifacts/.release-stamp ("rev version"):
# while HEAD matches that rev AND the working tree is clean, its staging dir (and the server binary) are
# reused as-is. Uncommitted edits or a missing git repo disable reuse: every such run mints a fresh
# timestamped stamp and rebuilds — shipping stale binaries from edited-but-uncommitted sources is worse.
GIT_REV="$(command -v git >/dev/null 2>&1 && git -C "$REPO_ROOT" rev-parse HEAD 2>/dev/null || true)"
GIT_DIRTY=false
[[ -n "$GIT_REV" ]] && [[ -n "$(git -C "$REPO_ROOT" status --porcelain 2>/dev/null | head -n1)" ]] && GIT_DIRTY=true
RELEASE_REUSED=false                # set when the stamp below was reused, so stage_clients does not repeat it

if [[ -n "$PUBLISH_CLIENTS_DIR" || $PUBLISH_REMOTE == true ]]; then
  if [[ -n "${BUILD_VERSION:-}" ]]; then
    VERSION="$BUILD_VERSION"                                   # an explicit pin wins over reuse
  elif [[ -z "$GIT_REV" ]] || $GIT_DIRTY; then
    VERSION="$(date +%Y.%m.%d.%H%M%S)"                         # no trustworthy key: fresh stamp, full rebuild
  else
    PREV_REV=""; VERSION=""
    if [[ -f "$REPO_ROOT/artifacts/.release-stamp" ]]; then read -r PREV_REV VERSION <"$REPO_ROOT/artifacts/.release-stamp" || true; fi
    if [[ -n "$VERSION" && "$PREV_REV" == "$GIT_REV" \
          && "$(cat "$REPO_ROOT/artifacts/release-$VERSION/.stamped" 2>/dev/null)" == "$CLIENT_RIDS" ]]; then
      echo "-- reusing staged client release v$VERSION (git ${GIT_REV:0:7} unchanged — delete artifacts/release-$VERSION to rebuild)"; RELEASE_REUSED=true
    else
      VERSION="$(date +%Y.%m.%d.%H%M%S)"                       # new commit or changed RID set → fresh stamp
    fi
  fi
  STAGE="$REPO_ROOT/artifacts/release-$VERSION"
fi

# ---- ssh plumbing -------------------------------------------------------------------
SSH=(ssh)
[[ -n "$SSH_PORT" ]] && SSH+=(-p "$SSH_PORT")
SSH+=("${SSH_OPTS[@]}")
RSYNC_SSH="ssh"
[[ -n "$SSH_PORT" ]] && RSYNC_SSH+=" -p ${SSH_PORT}"
[[ ${#SSH_OPTS[@]} -gt 0 ]] && RSYNC_SSH+=" ${SSH_OPTS[*]}"

# Upload progress for the rsync transfers below: a combined total bar on rsync >= 3.1 (--info=progress2),
# per-file bars on older versions; silent when stderr is not a terminal (CI logs stay clean).
ver_ge() { [ "$(printf '%s\n%s\n' "$2" "$1" | sort -V | head -n1)" = "$2" ]; }   # $1 >= $2 ? dotted versions
RSYNC_PROGRESS=()
if [[ -t 2 ]]; then
  if command -v rsync >/dev/null 2>&1 \
     && ver_ge "$(rsync --version 2>/dev/null | awk 'NR==1 { print $3 }')" "3.1"; then
    RSYNC_PROGRESS=(--info=progress2)
  else
    RSYNC_PROGRESS=(--progress)
  fi
fi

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
    if [[ -n "$legacy_token" ]]; then WEB_TOKEN="$legacy_token"; WEB_TOKEN_SRC="reused from the container deploy"; echo "  reusing the container deploy's pinned web token (pass --web-token to override)"; fi
  fi
  rsh "$SUDO rm -f /etc/idnet/container.env $REMOTE_DIR/idnet-update.sh $REMOTE_DIR/idnet-restore \
        /etc/systemd/system/${UNIT}-update.service /etc/systemd/system/${UNIT}-update.timer && $SUDO systemctl daemon-reload"
}

# Migrate a pinned token that lives in the CURRENT unit's ExecStart (older binary deploys passed
# --web-token on argv). The installer now stores the token in /etc/idnet/web.env, so after this
# redeploy it appears in no argv anymore. Precedence: explicit --web-token > legacy container.env
# (above) > current-unit ExecStart (here) > none (server generates one, logged masked only).
migrate_unit_token() {
  $DRY_RUN && return 0
  [[ -n "$WEB_TOKEN" ]] && return 0
  # systemctl cat also concatenates drop-ins — desirable, the token may live there; take the first match.
  local t=""
  t="$(rsh "$SUDO systemctl cat $UNIT 2>/dev/null" | grep -oE -- '--web-token [^ "]+' | head -n1 | cut -d' ' -f2 || true)"
  if [[ -n "$t" ]]; then
    WEB_TOKEN="$t"; WEB_TOKEN_SRC="migrated from the current unit's ExecStart"
    echo "  reusing the web token from the current unit (now stored in /etc/idnet/web.env)"
  fi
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

# ---- client artifacts (plan client-auto-update) ---------------------------------------
# One release stamp -> one staging dir -> <dl-dir>/<stamp>/ on the target + a root manifest.json that
# matches DownloadsManifest.cs ({latest, versions[{version, artifacts[{platform,file,sha256,size}]}]},
# camelCase). The last 3 version dirs are kept for rollback; pruning sorts by stamp name (chronological)
# and never touches the just-uploaded one. --publish-clients DIR runs all of this against a LOCAL dir —
# no ssh target needed (CI / offline verification).

ARTIFACT_NAMES=(idnet-client-linux-x64 idnet-client-linux-arm64 idnet-client-mac idnet-client-win.exe idnet-android.apk)   # staged file names; the APK is optional (toolchain)

platform_of() { case "$1" in
  idnet-client-linux-x64) echo linux-x64 ;;
  idnet-client-linux-arm64) echo linux-arm64 ;;
  idnet-client-mac)       echo osx-arm64 ;;
  idnet-client-win.exe)   echo win-x64 ;;
  idnet-android.apk)      echo android ;;
esac; }

sha256_of() { # lowercase hex sha256 (GNU coreutils, BSD/macOS fallback)
  if command -v sha256sum >/dev/null; then sha256sum "$1" | cut -d' ' -f1
  else shasum -a 256 "$1" | cut -d' ' -f1; fi
}

prune_sh() { # body run via `bash -s -- <dl-dir> <keep-version>`: drop version dirs beyond the 3 newest by name, never $keep
  cat <<'PRUNE'
dl="$1"; keep="$2"
cd "$dl" 2>/dev/null || exit 0
ls -1d */ 2>/dev/null | sed 's|/$||' | sort -r | tail -n +4 | while IFS= read -r d; do
  [ "$d" = "$keep" ] && continue
  rm -rf -- "$d" && echo "pruned $dl/$d"
done
PRUNE
}

write_manifest() { # root manifest.json for the staged release in $STAGE (shape of DownloadsManifest.cs)
  local name plat sha size arts=()
  for name in "${ARTIFACT_NAMES[@]}"; do
    [[ -f "$STAGE/$name" ]] || continue
    plat="$(platform_of "$name")"
    sha="$(sha256_of "$STAGE/$name")"
    size="$(wc -c <"$STAGE/$name" | tr -d '[:space:]')"
    arts+=("{\"platform\":\"$plat\",\"file\":\"$name\",\"sha256\":\"$sha\",\"size\":$size}")
  done
  local IFS=,
  printf '{"latest":"%s","versions":[{"version":"%s","artifacts":[%s]}]}\n' "$VERSION" "$VERSION" "${arts[*]}" > "$STAGE/manifest.json"
}

stage_clients() { # build every desktop artifact with ONE stamp into $STAGE (skipped when the release is reused — see "artifact reuse" above)
  if $DRY_RUN; then echo "-- staging client artifacts for v$VERSION into $STAGE/ via scripts/build.sh per RID [CLIENT_RIDS='$CLIENT_RIDS'] (skipped in dry run)"; return 0; fi
  command -v jq >/dev/null || { echo "error: 'jq' is required to merge the downloads manifest — install it and retry." >&2; exit 1; }
  local token rid
  for token in $CLIENT_RIDS; do case "$token" in linux-x64|linux-arm64|osx-arm64|win-x64) ;; *) echo "error: CLIENT_RIDS contains unknown RID '$token' (valid: linux-x64 linux-arm64 osx-arm64 win-x64)." >&2; exit 2 ;; esac; done
  [[ -f "$STAGE/.stamped" && "$(cat "$STAGE/.stamped")" == "$CLIENT_RIDS" ]] \
    && { $RELEASE_REUSED || echo "-- reusing staged release $STAGE (v$VERSION, CLIENT_RIDS='$CLIENT_RIDS' — delete the dir to rebuild)"; return 0; }

  want() { [[ " $CLIENT_RIDS " == *" $1 "* ]]; }   # membership test for the RID set being staged this run
  echo "== staging client artifacts for release v$VERSION (rids: $CLIENT_RIDS) =="
  local scratch="$REPO_ROOT/artifacts/.stage-scratch" name n=0
  rm -rf "$scratch"; mkdir -p "$STAGE"

  # TWO build.sh invocations share the one stamp (plan Approach): pass A builds the linux-x64 pair and — mac/win being plain cross-compiles — also the macOS + Windows clients (+ Android APK when its toolchain is present); pass B adds the linux-arm64 pair.
  # build.sh always emits idnet-server too; it rides in staging as release evidence (deploy() syncs its own target-arch server separately). A failed pass aborts: a partial release must never ship silently — narrow deliberately via CLIENT_RIDS instead.
  local xflags=(); want osx-arm64 || xflags+=(--no-macos); want win-x64 || xflags+=(--no-windows)
  if want linux-x64 || want osx-arm64 || want win-x64; then
    echo "-- build pass A: linux-x64 pair + macOS/Windows cross (stamp v$VERSION)"
    "$REPO_ROOT/scripts/build.sh" -r linux-x64 "${xflags[@]}" --version "$VERSION" --out "$scratch/a" \
      || { rm -rf "$scratch"; echo "error: staging build pass A failed — narrow the RID set via CLIENT_RIDS and re-run." >&2; exit 1; }
    want linux-x64 && cp "$scratch/a/idnet-client-linux" "$STAGE/idnet-client-linux-x64"
    [[ -f "$scratch/a/idnet-server" ]] && cp "$scratch/a/idnet-server" "$STAGE/" || true
    if want osx-arm64; then [[ -f "$scratch/a/idnet-client-mac" ]] || { echo "error: build pass A produced no idnet-client-mac." >&2; exit 1; }; cp "$scratch/a/idnet-client-mac" "$STAGE/"; fi
    if want win-x64;   then [[ -f "$scratch/a/idnet-client-win.exe" ]] || { echo "error: build pass A produced no idnet-client-win.exe." >&2; exit 1; }; cp "$scratch/a/idnet-client-win.exe" "$STAGE/"; fi
    [[ -f "$scratch/a/idnet-android.apk" ]] && cp "$scratch/a/idnet-android.apk" "$STAGE/" || true   # android rides on pass A's toolchain auto-detect (not a CLIENT_RIDS token)
  fi
  if want linux-arm64; then
    echo "-- build pass B: linux-arm64 pair (stamp v$VERSION)"
    "$REPO_ROOT/scripts/build.sh" -r linux-arm64 --no-macos --no-windows --no-android --version "$VERSION" --out "$scratch/b" \
      || { rm -rf "$scratch"; echo "error: staging build pass B failed — narrow the RID set via CLIENT_RIDS and re-run." >&2; exit 1; }
    cp "$scratch/b/idnet-client-linux" "$STAGE/idnet-client-linux-arm64"
    [[ ! -f "$STAGE/idnet-server" && -f "$scratch/b/idnet-server" ]] && cp "$scratch/b/idnet-server" "$STAGE/" || true
  fi

  for name in "${ARTIFACT_NAMES[@]}"; do [[ -f "$STAGE/$name" ]] && n=$((n+1)); done
  [[ $n -gt 0 ]] || { rm -rf "$scratch"; echo "error: CLIENT_RIDS='$CLIENT_RIDS' staged zero artifacts — nothing to publish." >&2; exit 1; }

  rm -rf "$scratch"
  write_manifest
  printf '%s' "$CLIENT_RIDS" > "$STAGE/.stamped"   # reuse marker carries the RID set so a narrowed re-run never silently reuses a wider (or vice versa) staging dir
  printf '%s %s\n' "${GIT_REV:-}" "$VERSION" > "$REPO_ROOT/artifacts/.release-stamp"   # remember this release: reused while HEAD stays at $GIT_REV and the tree is clean
}

ensure_dl_dir() { # the downloads dir must be writable by the ssh user (the installer also creates it, owned by the service user)
  if $DRY_RUN; then echo "+ (remote) ensure dir $DL_DIR is user-writable"; return 0; fi
  local parent; parent="$(dirname "$DL_DIR")"
  if ! rsh "test -d '$DL_DIR'"; then
    if rsh "test -w '$parent'"; then
      rsh "mkdir -p '$DL_DIR'"
    else
      rsh "$SUDO mkdir -p '$DL_DIR' && $SUDO chown '$REMOTE_USER' '$DL_DIR'"
    fi
  elif ! rsh "test -w '$DL_DIR'"; then
    rsh "$SUDO chown '$REMOTE_USER' '$DL_DIR'"
  fi
}

publish_clients() { # upload the staged release into <dl-dir>/<version>/, prune to the newest 3, then write a MERGED root manifest.json (this release + retained older versions)
  local dest="$DL_DIR/$VERSION" name files=() shown=""
  for name in "${ARTIFACT_NAMES[@]}"; do [[ -f "$STAGE/$name" ]] && files+=("$STAGE/$name"); done
  if $DRY_RUN; then
    echo "-- publishing client artifacts v$VERSION to ${PUBLISH_CLIENTS_DIR:-$TARGET:$dest}/ (dry run)"
    for name in "${ARTIFACT_NAMES[@]}"; do shown+=" $name($(platform_of "$name"))"; done
    [[ -z "$PUBLISH_CLIENTS_DIR" ]] && echo "+ (remote) ensure dir $DL_DIR is user-writable"
    echo "+ rsync -az$shown -> ${PUBLISH_CLIENTS_DIR:-$TARGET:$dest}/   (staged files present in $STAGE)"
    if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then echo "+ (local) prune $PUBLISH_CLIENTS_DIR to the newest 3 version dirs by name (never v$VERSION)"
    else echo "+ ssh $TARGET 'bash -s -- $DL_DIR $VERSION' <<prune   # keep the newest 3 version dirs, never v$VERSION"; fi
    echo "+ merge manifest.json -> ${PUBLISH_CLIENTS_DIR:-$TARGET:$DL_DIR/manifest.json}   {latest: v$VERSION + entries of retained older versions; sha256 per artifact}"
    return 0
  fi
  if [[ ${#files[@]} -eq 0 ]]; then echo "note: no client artifacts staged — nothing to publish."; return 0; fi
  echo "-- publishing client artifacts v$VERSION (${#files[@]} files) -> ${PUBLISH_CLIENTS_DIR:-$TARGET:$dest/}"

  local old_json='{"versions":[]}' retained='' merged tmp
  if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then
    mkdir -p "$PUBLISH_CLIENTS_DIR/$VERSION"
    rsync -az "${RSYNC_PROGRESS[@]}" "${files[@]}" "$PUBLISH_CLIENTS_DIR/$VERSION/"
    echo "-- pruning old releases in $PUBLISH_CLIENTS_DIR (keep the newest 3, never v$VERSION)"
    bash -s -- "$PUBLISH_CLIENTS_DIR" "$VERSION" <<<"$(prune_sh)"
    [[ -f "$PUBLISH_CLIENTS_DIR/manifest.json" ]] && old_json="$(cat "$PUBLISH_CLIENTS_DIR/manifest.json")"
    retained="$(cd "$PUBLISH_CLIENTS_DIR" && ls -1d */ 2>/dev/null | sed 's|/$||')"
  else
    ensure_dl_dir
    rsync -az "${RSYNC_PROGRESS[@]}" -e "$RSYNC_SSH" "${files[@]}" "$TARGET:$dest/"
    echo "-- pruning old releases on $TARGET:$DL_DIR (keep the newest 3, never v$VERSION)"
    rsh "bash -s -- '$DL_DIR' '$VERSION'" <<<"$(prune_sh)"
    old_json="$(rsh "cat '$DL_DIR/manifest.json' 2>/dev/null || true")"
    retained="$(rsh "cd '$DL_DIR' && ls -1d */ 2>/dev/null | sed 's|/\$||'")"
  fi

  # The root manifest is the truth of what is published (the server catalog only serves listed versions): this release's entry PLUS entries for older releases whose dirs survived pruning — rollback stays announced and served. A corrupt/absent old doc degrades to just the new one; retained names come from the post-prune dir listing, so pruned versions drop out automatically.
  printf '%s' "$old_json" | jq -e '.versions | type == "array"' >/dev/null 2>&1 || { echo "-- note: existing manifest.json unreadable/corrupt — replacing it with this release only"; old_json='{"versions":[]}'; }
  merged="$(jq -n --arg latest "$VERSION" \
      --slurpfile new "$STAGE/manifest.json" \
      --slurpfile old <(printf '%s\n' "$old_json") \
      --argjson retained "$(if [[ -n "$retained" ]]; then printf '%s\n' $retained | jq -Rn '[inputs]'; else echo '[]'; fi)" \
      '{latest: $latest, versions: ((($new[0].versions // [])[0:1]) + ([ ($old[0].versions // [])[] | select(.version != $latest and (.version as $v | $retained | index($v))) ])) | sort_by(.version) | reverse}')" \
    || { echo "error: manifest merge failed (jq)" >&2; exit 1; }
  tmp="$STAGE/manifest.merged.json"; printf '%s\n' "$merged" > "$tmp"

  if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then cp "$tmp" "$PUBLISH_CLIENTS_DIR/manifest.json"
  else rsync -az -e "$RSYNC_SSH" "$tmp" "$TARGET:$DL_DIR/manifest.json"; fi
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
  local bin="$REPO_ROOT/artifacts/idnet-server" marker="$REPO_ROOT/artifacts/.idnet-server.built" rev_key="" build=true
  { [[ -n "$GIT_REV" ]] && ! $GIT_DIRTY; } && rev_key="$GIT_REV"   # reuse key: only a clean HEAD is trustworthy

  if ! $DRY_RUN; then
    # Reuse the previously built binary only when it was produced for this exact target RID from this
    # exact clean HEAD commit (the marker records both). Without git / with a dirty tree there is no
    # trustworthy key, so every such run rebuilds — matching the header rule that uncommitted edits
    # always rebuild. The marker is therefore only written when rev_key is non-empty.
    if [[ -f "$bin" && -n "$rev_key" && "$(cat "$marker" 2>/dev/null)" == "$rid $rev_key" ]]; then
      echo "-- reusing idnet-server binary for $rid (git ${GIT_REV:0:7} unchanged — delete artifacts/idnet-server to rebuild)"; build=false
    fi
    if $build; then
      echo "== building idnet for $rid (this machine: ${local_arch:-unknown}) =="
      "$REPO_ROOT/scripts/build.sh" -r "$rid" --no-android
      if [[ -n "$rev_key" ]]; then printf '%s %s\n' "$rid" "$rev_key" > "$marker"; fi   # no clean-HEAD key → no marker → next run rebuilds too
    fi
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
    rsync -az "${RSYNC_PROGRESS[@]}" -e "$RSYNC_SSH" "$bin" "$TARGET:$REMOTE_DIR/idnet-server"
    rsync -az "${RSYNC_PROGRESS[@]}" -e "$RSYNC_SSH" "$REPO_ROOT/scripts/install-service-linux.sh" "$TARGET:$REMOTE_DIR/"
  fi

  upload_psk

  local remote_cmd=(bash "$REMOTE_DIR/install-service-linux.sh" server --bin "$REMOTE_DIR/idnet-server" \
                    --tcp "$TCP_PORT" --udp "$UDP_PORT")
  # Downloads endpoint: always forwarded (default-on); the unit gets IDNET_DL=1 + port + dir.
  remote_cmd+=(--dl "$DL_PORT" --dl-dir "$DL_DIR")
  # Trusted reverse proxies (repeatable): plain network config, not secret — fine in argv/ssh command.
  if [[ ${#TRUST_PROXY[@]} -gt 0 ]]; then local v; for v in "${TRUST_PROXY[@]}"; do remote_cmd+=(--trust-proxy "$v"); done; fi
  [[ ${#PSK_ARGS[@]} -gt 0 ]] && remote_cmd+=("${PSK_ARGS[@]}")
  # The --web-token value is injected on the target from stdin (the remote shell reads it into $t),
  # so the code itself never appears in any argv, process list or log.
  [[ -n "$WEB_TOKEN" ]] && remote_cmd+=(--web-token '"$t"')   # literal "$t": expanded by the TARGET shell
  echo "-- installing systemd unit on the target (role=server$([[ ${#PSK_ARGS[@]} -gt 0 ]] && echo ' + psk file')$([[ -n "$WEB_TOKEN" ]] && echo ' + web token'))"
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

# Default-deny host firewall: scripts/open-firewall.sh is streamed to the target over ssh stdin (`sh -s`).
# The SSH port comes from $SSH_CONNECTION, expanded by the TARGET's login shell before sudo (sudo strips
# it), so it stays right behind ssh-config aliases and --port.
open_firewall() {
  local script="$REPO_ROOT/scripts/open-firewall.sh"
  local remote="$SUDO sh -s -- --tcp $TCP_PORT --udp $UDP_PORT --dl $DL_PORT --web-port $WEB_PORT"
  if [[ ${#TRUST_PROXY[@]} -gt 0 ]]; then local v; for v in "${TRUST_PROXY[@]}"; do remote+=" --trust-proxy $v"; done; fi
  remote+=" --ssh-port \"\${SSH_CONNECTION##* }\""   # escaped: expanded by the TARGET shell, not here
  echo "-- enabling the default-deny host firewall on the target (scripts/open-firewall.sh over ssh stdin)"
  if $DRY_RUN; then echo "+ ssh $TARGET '$remote' < $script"; return 0; fi
  "${SSH[@]}" "$TARGET" "$remote" < "$script"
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
if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then   # local-only client publishing: no ssh, no server sync (CI / offline verification)
  stage_clients
  publish_clients
  echo "published release v$VERSION to $PUBLISH_CLIENTS_DIR (manifest.json + newest-3 versions)."
  exit 0
fi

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
migrate_unit_token
resolve_psk

if $PUBLISH_REMOTE; then   # desktop clients ship with the server by default — one command, one stamp
  stage_clients
  # deploy() reuses the server binary from this very staging pass when HEAD is unchanged and clean —
  # pre-seed its reuse marker so the linux-x64 pair is not compiled twice.
  if [[ -f "$STAGE/idnet-server" && "$GIT_DIRTY" == false && -n "$GIT_REV" ]]; then
    cp "$STAGE/idnet-server" "$REPO_ROOT/artifacts/idnet-server"
    printf '%s %s\n' linux-x64 "$GIT_REV" > "$REPO_ROOT/artifacts/.idnet-server.built"
  fi
fi

deploy
$FIREWALL && open_firewall

if $PUBLISH_REMOTE; then
  publish_clients
fi

ADMIN_NOTE="the generated admin code is logged masked only — set/pin one via --web-token or manage /etc/idnet/web.env on the target"
[[ -n "$WEB_TOKEN" ]] && ADMIN_NOTE="admin code is the pinned token (${WEB_TOKEN_SRC:-passed with --web-token}) — it now lives in /etc/idnet/web.env on the target"
if $PUBLISH_REMOTE; then
  CLIENTS_NOTE="desktop clients v$VERSION published to $DL_DIR on the target (newest-3 rollback kept) — clients download from http://<target>:$DL_PORT/manifest.json; skip with --no-clients"
else
  CLIENTS_NOTE="this run did not publish client artifacts (--no-clients) — the server serves whatever is already in $DL_DIR; re-run without --no-clients to stage + publish a fresh release"
fi
cat <<EOF

== idnet server deployed to $TARGET (systemd) ==
  status : ssh $TARGET '$SUDO systemctl status $UNIT'
  logs   : ssh $TARGET '$SUDO journalctl -u $UNIT -f'
  update : re-run this script — binary and unit are replaced in place (data + PSK + token survive)
  remove : scripts/deploy-server.sh $TARGET --remove$([[ "$PURGE_DATA" == true ]] && echo ' --purge-data')
  exit   : built in — the server is the mesh's internet exit (embedded exit-node device; NAT + mesh dns out of the box, forwarding persisted in /etc/sysctl.d/90-idnet.conf)
  clients: add them in the web UI on the target's loopback — tunnel in with
            ssh -L ${WEB_PORT}:127.0.0.1:${WEB_PORT} $TARGET   ($ADMIN_NOTE)
  ports  : $(if [[ "$FIREWALL" == true ]]; then echo "host firewall is default-deny (--firewall): only ssh, ${TCP_PORT}/tcp + ${UDP_PORT}/udp + ${DL_PORT}/tcp, the mesh TUN$([[ ${#TRUST_PROXY[@]} -gt 0 ]] && echo " and the trusted proxies -> :${WEB_PORT}") are allowed in — open the idnet ports in your CLOUD provider's firewall too"; else echo "open ${TCP_PORT}/tcp + ${UDP_PORT}/udp in your firewall — and in your CLOUD provider's firewall too"; fi); the web UI is loopback-only, never opened to the internet.
  clients: $CLIENTS_NOTE
EOF
if [[ ${#PSK_ARGS[@]} -gt 0 ]]; then
  echo "  PSK    : installed at $REMOTE_PSK on the target (the default network's PSK)."
else
  echo "  PSK    : managed on the target — minted into networks.json when absent; clients join with configs from the web UI."
fi
