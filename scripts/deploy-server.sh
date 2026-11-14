#!/usr/bin/env bash
# Deploy the idnet coordination SERVER to a remote host over SSH — the "send it to the VPS" step.
# Builds the standalone binary HERE (scripts/build.sh), rsyncs it to the target and
# installs a systemd unit there via scripts/install-service-linux.sh server — no .NET needed on the target.
#
#   scripts/deploy-server.sh [options] <user@host>     # or an ssh-config alias, e.g. `vps`
#
# The target must run systemd. The server needs NO shared secret up front — clients are added in its
# web UI (each gets a server-minted node key); the server mints its own static key into
# <data>/server-key.json on first start (kept on re-deploys, logged as a public key at startup). sudo is
# used on the target only when the ssh user is not root (the ssh user must then be a passwordless sudoer).
#
# The deployed server always joins its own mesh as its own node (device `server`) — that overlay address is where
# the web ui and the proxies answer. It is NOT an internet exit: no gateway role, no NAT here, no exit flags. The
# mesh's internet exits are external `idnet-client-linux --exit-node` hosts, deployed separately.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TARGET=""
TCP_PORT=7443
UDP_PORT=7443
WEB_TOKEN=""
TRUST_PROXY=()                          # repeatable --trust-proxy IP|CIDR (trusted reverse proxies); non-secret, forwarded to the installer as-is
WEB_ALLOW=()                            # repeatable --web-allow IP|CIDR (firewall-only: reach the web port; forwarded to open-firewall.sh)
REMOTE_DIR="/opt/idnet"
SSH_PORT=""
SSH_OPTS=()
FIREWALL=false
RESTORE_FILE=""
UNIT="idnet-server"                 # systemd unit name on the target
DATA_DIR="/var/lib/idnet"           # server state dir on the target (networks.json, clients.json)
WEB_PORT=8787                       # installer default (web UI on by default, loopback-only)
WEB_HOST=""                         # target admin UI bind address (--web-host; empty = the server default 127.0.0.1)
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

The standalone binary is built here, rsynced to the target and installed as a systemd service via
scripts/install-service-linux.sh (no .NET needed on the target; systemd required). A re-run replaces
it in place — state (/var/lib/idnet) and the pinned web token survive.

The server always joins its own mesh as its own node (device `server`): that overlay address is where the web ui
and the proxies answer. It is NOT an internet exit — no gateway role and no NAT on this host. The mesh's internet
exits are external `idnet-client-linux --exit-node` hosts you add alongside; nothing here enables or needs one.

Artifact reuse: a re-run uploads what was already built instead of rebuilding — the staged client release
in artifacts/release-<stamp>/ and the idnet-server binary are reused while HEAD matches their recorded
commit (artifacts/.release-stamp, .idnet-server.built) and the working tree is clean. The server marker
records the EXACT target RID it was built for — reuse satisfies only a target of that RID. Commit your
changes to force a rebuild; uncommitted edits always rebuild (safety). Env: BUILD_VERSION=... pins the release
stamp explicitly, CLIENT_RIDS="linux-x64 ..." narrows the staged RID set.

Options:
  --tcp PORT        control TCP port (default 7443)
  --udp PORT        data UDP port (default 7443)
  --web-token CODE  admin code for the web UI. Without it the token already stored in /etc/idnet/web.env on
                    the target is kept; if there is none the server generates one on first start and logs it
                    MASKED only. Sent over ssh stdin — never in argv, process lists or logs.
  --web-host HOST   target admin UI bind address (default 127.0.0.1; an IP literal, e.g. 192.168.1.10 or
                    0.0.0.0). Forwarded to the installer's --web-host. Plain HTTP — front it with TLS and keep
                    2FA on. A default-deny firewall (--firewall) still keeps the port closed unless you open it.
  --trust-proxy IP|CIDR
                    trusted reverse-proxy address whose X-Forwarded-* headers the web UI may trust, e.g. the
                    proxy's mesh/loopback/source IP or CIDR. Repeatable. Only meaningful with a reverse proxy
                    in front of the web UI — see knowledge-base/guides/web-admin-public-exposure.md.
  --web-allow IP|CIDR
                    with --firewall: also open the web port to this network (repeatable), for a non-loopback
                    --web-host bind. Firewall-only — unlike --trust-proxy it grants no forwarded-header trust.
  --remote-dir DIR  remote staging dir for the binary/installer (default /opt/idnet)
  --dl              client downloads on the target (default: on), served by the web UI under /downloads/ —
                    no own port (a PORT after --dl is an old option: accepted and ignored with a note).
                    Forwarded to the installer as --dl; the unit gets IDNET_DL=1 + IDNET_DL_DIR.
  --dl-dir DIR      target-side downloads dir for published client artifacts + manifest.json
                    (default /var/lib/idnet-downloads; outside the data dir so backups stay small)
  --publish-clients DIR   local-only maintenance mode: stage all desktop clients under ONE release stamp
                    and publish them to this LOCAL downloads dir (artifacts + merged root manifest.json + one
                    latest artifact retained per platform; a byte-identical re-publish is skipped) — no ssh, no
                    server sync. For CI / offline verification; needs no target.
                    Client publishing needs 'jq' locally (manifest merge). Env CLIENT_RIDS="linux-x64 ..." narrows
                    the staged RID set on a host that cannot build them all (default: linux-x64 linux-arm64 osx-arm64 win-x64).
  --no-clients     server-only deploy: skip staging + publishing the desktop clients. A normal remote
                    deploy publishes them too (same machinery as --publish-clients, into the target's
                    <dl-dir>/<stamp>/ + manifest.json) so one command sets the whole thing up.
  --port N          SSH port (default: from ssh config)
  --ssh-opt OPT     extra ssh option, repeatable (e.g. -i ~/.ssh/vps_key)
  --firewall        also enable a default-deny host firewall on the target (ufw, else firewalld) allowing
                    only SSH (the deploy's own port; a plain allow, not `ufw limit` — see scripts/open-firewall.sh),
                    the TCP/UDP ports, the mesh TUN and — per --trust-proxy —
                    proxy -> web port
  --restore FILE    upload a web-UI backup archive over ssh stdin and restore it in place: stop the unit,
                    safety-copy /var/lib/idnet to /var/lib/idnet.pre-restore-<stamp>, extract, start.
                    The server must already be deployed on the target.
  -n, --dry-run     print the commands; change nothing
  --remove          uninstall from the target
  --purge-data      with --remove: also delete the state incl. the server key (/etc/idnet, /var/lib/idnet)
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
    --web-token)  WEB_TOKEN="$2"; shift 2 ;;
    --web-host)   [[ -n "${2:-}" ]] || { echo "error: --web-host needs a HOST value" >&2; exit 2; }
                  WEB_HOST="$2"; shift 2 ;;
    --trust-proxy) [[ -n "${2:-}" ]] || { echo "error: --trust-proxy needs an IP or CIDR value" >&2; exit 2; }
                   TRUST_PROXY+=("$2"); shift 2 ;;
    --web-allow)  [[ -n "${2:-}" ]] || { echo "error: --web-allow needs an IP or CIDR value" >&2; exit 2; }
                  WEB_ALLOW+=("$2"); shift 2 ;;
    --remote-dir) REMOTE_DIR="$2"; shift 2 ;;
    --dl)         if [[ "${2:-}" =~ ^[0-9]+$ ]]; then
                    echo "note: --dl $2: the port is ignored — downloads are served on the web UI port under /downloads/." >&2
                    shift 2
                  else shift; fi ;;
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
  # A restore reuses the installed unit and never re-runs the installer/firewall, so these would be silently ignored.
  [[ -z "$WEB_HOST" ]] || { echo "error: --web-host applies to a deploy, not --restore — re-run without --restore, or edit the target's unit and restart." >&2; exit 2; }
  [[ ${#WEB_ALLOW[@]} -eq 0 ]] || { echo "error: --web-allow applies with --firewall on a deploy, not --restore." >&2; exit 2; }
fi

# Client publishing on a remote deploy: ON by default — the same one command stages all desktop
# clients under the release stamp and publishes them into the target's <dl-dir>/<stamp>/ after the
# server is up. --no-clients opts out; --remove / --restore never touch client artifacts.
PUBLISH_REMOTE=false
CLIENTS_SKIPPED=false               # set by publish_clients when the nothing-changed gate skipped the publish (plan #132)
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

# ---- client artifacts (plan client-auto-update) ---------------------------------------
# One release stamp -> one staging dir -> <dl-dir>/<stamp>/ on the target + a root manifest.json that
# matches DownloadsManifest.cs ({latest, versions[{version, artifacts[{platform,file,sha256,size}]}]},
# camelCase). Retention is PER PLATFORM (plan #132): across the downloads root exactly one copy of each
# artifact name survives — inside the newest version dir that carries it — so a partial publish replaces
# only the platforms it carries and every client still finds its platform's latest bytes. Stamps sort
# chronologically by name; the just-uploaded dir is the newest and never loses its own bytes. A publish
# whose staged artifacts are all byte-identical (SHA-256) to the retained per-platform latest is SKIPPED
# (nothing changed → no publish — the mirror of the server's 409 NothingChangedToPublishException).
# --publish-clients DIR runs all of this against a LOCAL dir — no ssh target needed (CI / offline verification).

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

prune_sh() { # body run via `bash -s -- <dl-dir> <keep-version> <artifact names…>`: per-platform retention (plan #132, the ReleasePublisher.RetainPerPlatform port) — walk the version dirs newest→oldest; for every whitelisted artifact name only the copy inside the NEWEST dir carrying it survives, older copies are deleted, and a dir left without files is removed. The just-uploaded $keep dir is never emptied (its bytes stay even in the pathological case of an old stamp, mirroring the kernel's stale-stamp rejection). Echoes `pruned …` per removal, like the old keep-3 prune.
  cat <<'PRUNE'
dl="$1"; keep="$2"; shift 2
cd "$dl" 2>/dev/null || exit 0
claimed=" "
for d in $(ls -1d */ 2>/dev/null | sed 's|/$||' | sort -r); do
  [ -d "$d" ] || continue
  for f in "$@"; do
    [ -f "$d/$f" ] || continue
    case "$claimed" in
      *" $f "*) if [ "$d" != "$keep" ]; then rm -f -- "$d/$f" && echo "pruned $d/$f"; fi ;;
      *) claimed="$claimed$f " ;;
    esac
  done
  if [ "$d" != "$keep" ] && [ -z "$(find "$d" -type f 2>/dev/null | head -n1)" ]; then
    rm -rf -- "$d" && echo "pruned $d"
  fi
done
PRUNE
}

dl_manifest() { # the target downloads dir's root manifest.json (local --publish-clients dir or over ssh), empty when absent/unreadable
  if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then
    { [[ -f "$PUBLISH_CLIENTS_DIR/manifest.json" ]] && cat "$PUBLISH_CLIENTS_DIR/manifest.json"; } || true
  else
    rsh "cat '$DL_DIR/manifest.json' 2>/dev/null || true"
  fi
}

dl_files() { # every "<version dir>/<file>" pair on the target's disk — the file-existence half of the manifest ∩ disk view the merge trims by
  if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then
    { (cd "$PUBLISH_CLIENTS_DIR" && find . -mindepth 2 -maxdepth 2 -type f 2>/dev/null | sed 's|^\./||'); } || true
  else
    rsh "{ cd '$DL_DIR' && find . -mindepth 2 -maxdepth 2 -type f 2>/dev/null | sed 's|^\./||'; } || true"
  fi
}

nothing_changed() { # 0 = every staged artifact is byte-identical (SHA-256) to its platform's retained latest — $1 root manifest.json, $2 "<dir>/<file>" disk pairs;
                    # 1 = publish. The mirror of ReleasePublisher.NothingChanged: retained latest = newest manifest entry whose artifact file still exists on disk;
                    # a staged platform with no retained copy counts as a difference; missing/corrupt manifest = treat as changed.
  local json="$1" files_json name plat want sha
  printf '%s' "$json" | jq -e '.versions | type == "array"' >/dev/null 2>&1 || return 1
  files_json="$(if [[ -n "$2" ]]; then printf '%s\n' "$2" | jq -Rn '[inputs]'; else echo '[]'; fi)"
  for name in "${ARTIFACT_NAMES[@]}"; do
    [[ -f "$STAGE/$name" ]] || continue
    plat="$(platform_of "$name")"
    sha="$(sha256_of "$STAGE/$name")"
    want="$(printf '%s' "$json" | jq -r --arg plat "$plat" --argjson files "$files_json" \
      '[ (.versions // []) | sort_by(.version) | reverse | .[] | . as $e | ($e.artifacts // [])[]
         | select(.platform == $plat)
         | select(((($e.version // "") + "/" + (.file // ""))) as $f | $files | index($f)) ]
       | (.[0].sha256 // "") | ascii_downcase')" || want=''
    [[ -n "$want" && "$want" == "$sha" ]] || return 1
  done
  return 0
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
  # build.sh always emits idnet-server too; it rides in staging as release evidence, plus a per-RID hidden stash (.server.<rid>) the deploy pre-seed reuses for a matching target RID. A failed pass aborts: a partial release must never ship silently — narrow deliberately via CLIENT_RIDS instead.
  local xflags=(); want osx-arm64 || xflags+=(--no-macos); want win-x64 || xflags+=(--no-windows)
  if want linux-x64 || want osx-arm64 || want win-x64; then
    echo "-- build pass A: linux-x64 pair + macOS/Windows cross (stamp v$VERSION)"
    "$REPO_ROOT/scripts/build.sh" -r linux-x64 "${xflags[@]}" --version "$VERSION" --out "$scratch/a" \
      || { rm -rf "$scratch"; echo "error: staging build pass A failed — narrow the RID set via CLIENT_RIDS and re-run." >&2; exit 1; }
    want linux-x64 && cp "$scratch/a/idnet-client-linux" "$STAGE/idnet-client-linux-x64"
    [[ -f "$scratch/a/idnet-server" ]] && cp "$scratch/a/idnet-server" "$STAGE/" || true
    # Per-RID server stash: the deploy pre-seed reuses ONLY the binary built for the target's own RID
    # (an arm64 binary can never satisfy an x86_64 target, no matter which pass produced it). Hidden
    # dot-files: publish rsyncs/manifests ARTIFACT_NAMES only, so they never reach the target.
    [[ -f "$scratch/a/idnet-server" ]] && cp "$scratch/a/idnet-server" "$STAGE/.server.linux-x64" || true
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
    [[ -f "$scratch/b/idnet-server" ]] && cp "$scratch/b/idnet-server" "$STAGE/.server.linux-arm64" || true   # per-RID stash (see pass A)
  fi

  for name in "${ARTIFACT_NAMES[@]}"; do [[ -f "$STAGE/$name" ]] && n=$((n+1)); done
  [[ $n -gt 0 ]] || { rm -rf "$scratch"; echo "error: CLIENT_RIDS='$CLIENT_RIDS' staged zero artifacts — nothing to publish." >&2; exit 1; }

  rm -rf "$scratch"
  write_manifest
  printf '%s' "$CLIENT_RIDS" > "$STAGE/.stamped"   # reuse marker carries the RID set so a narrowed re-run never silently reuses a wider (or vice versa) staging dir
  # The reuse stamp is recorded only for a TRUSTWORTHY key: a release staged from dirty (or non-git) sources
  # must never match a later clean run at the same rev — that would silently ship the stale dirty staging.
  if [[ -n "$GIT_REV" ]] && ! $GIT_DIRTY; then printf '%s %s\n' "$GIT_REV" "$VERSION" > "$REPO_ROOT/artifacts/.release-stamp"; fi   # remember this release: reused while HEAD stays at $GIT_REV and the tree is clean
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

publish_clients() { # upload the staged release into <dl-dir>/<version>/, retain one latest artifact per platform, then write a MERGED root manifest.json (this release + retained older entries trimmed to surviving files)
  local dest="$DL_DIR/$VERSION" name files=() shown=""
  CLIENTS_SKIPPED=false   # set when the nothing-changed gate skips the whole publish (plan #132) — callers' summaries say so honestly
  for name in "${ARTIFACT_NAMES[@]}"; do [[ -f "$STAGE/$name" ]] && files+=("$STAGE/$name"); done
  if $DRY_RUN; then
    echo "-- publishing client artifacts v$VERSION to ${PUBLISH_CLIENTS_DIR:-$TARGET:$dest}/ (dry run)"
    echo "--   skipped entirely when every staged artifact hashes equal to its platform's retained latest (nothing changed → no publish)"
    for name in "${ARTIFACT_NAMES[@]}"; do shown+=" $name($(platform_of "$name"))"; done
    [[ -z "$PUBLISH_CLIENTS_DIR" ]] && echo "+ (remote) ensure dir $DL_DIR is user-writable"
    echo "+ rsync -az$shown -> ${PUBLISH_CLIENTS_DIR:-$TARGET:$dest}/   (staged files present in $STAGE)"
    if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then echo "+ (local) retain one latest artifact per platform in $PUBLISH_CLIENTS_DIR (newest dir wins per name, never v$VERSION's bytes)"
    else echo "+ ssh $TARGET 'bash -s -- $DL_DIR $VERSION ${ARTIFACT_NAMES[*]}' <<prune   # per-platform retention: the newest copy of every artifact name survives, never v$VERSION's bytes"; fi
    echo "+ merge manifest.json -> ${PUBLISH_CLIENTS_DIR:-$TARGET:$DL_DIR/manifest.json}   {latest: v$VERSION + retained older entries trimmed to their surviving files; sha256 per artifact}"
    return 0
  fi
  if [[ ${#files[@]} -eq 0 ]]; then echo "note: no client artifacts staged — nothing to publish."; return 0; fi

  # The nothing-changed gate (plan #132, mirroring the kernel's NothingChangedToPublishException): the target's CURRENT
  # manifest ∩ disk is read before anything is touched — byte-identical staged artifacts mean no rsync, no version dir,
  # no manifest rewrite; the whole publish is skipped with a clear line.
  local old_json pairs merged tmp
  old_json="$(dl_manifest)"
  pairs="$(dl_files)"
  if nothing_changed "$old_json" "$pairs"; then
    CLIENTS_SKIPPED=true
    echo "-- nothing changed: every staged artifact is byte-identical to its platform's retained latest — skipping publish of v$VERSION (no upload, no stamp, manifest untouched)"
    return 0
  fi

  echo "-- publishing client artifacts v$VERSION (${#files[@]} files) -> ${PUBLISH_CLIENTS_DIR:-$TARGET:$dest/}"

  if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then
    mkdir -p "$PUBLISH_CLIENTS_DIR/$VERSION"
    rsync -az "${RSYNC_PROGRESS[@]}" "${files[@]}" "$PUBLISH_CLIENTS_DIR/$VERSION/"
    echo "-- retaining the latest artifact per platform in $PUBLISH_CLIENTS_DIR (never v$VERSION's bytes)"
    bash -s -- "$PUBLISH_CLIENTS_DIR" "$VERSION" "${ARTIFACT_NAMES[@]}" <<<"$(prune_sh)"
  else
    ensure_dl_dir
    rsync -az "${RSYNC_PROGRESS[@]}" -e "$RSYNC_SSH" "${files[@]}" "$TARGET:$dest/"
    echo "-- retaining the latest artifact per platform on $TARGET:$DL_DIR (never v$VERSION's bytes)"
    rsh "$SUDO bash -s -- '$DL_DIR' '$VERSION' ${ARTIFACT_NAMES[*]}" <<<"$(prune_sh)"   # sudo: retained dirs may belong to the service user (UI publishes), and rm -rf into them needs its write bit
  fi
  pairs="$(dl_files)"   # post-retention survivors drive the merge trim

  # The root manifest is the truth of what is published (the server catalog only serves listed versions): this release's entry PLUS
  # entries for older releases TRIMMED to the artifact files retention left on disk (plan #132) — entries that lost every artifact
  # drop out, rollback stays announced and served for the platforms a newer release did not replace. A corrupt/absent old doc degrades
  # to just the new one; surviving "<dir>/<file>" pairs come from the post-retention disk listing, so superseded copies drop out automatically.
  printf '%s' "$old_json" | jq -e '.versions | type == "array"' >/dev/null 2>&1 || { echo "-- note: existing manifest.json unreadable/corrupt — replacing it with this release only"; old_json='{"versions":[]}'; }
  merged="$(jq -n --arg latest "$VERSION" \
      --slurpfile new "$STAGE/manifest.json" \
      --slurpfile old <(printf '%s\n' "$old_json") \
      --argjson files "$(if [[ -n "$pairs" ]]; then printf '%s\n' "$pairs" | jq -Rn '[inputs]'; else echo '[]'; fi)" \
      '{latest: $latest, versions: ((($new[0].versions // [])[0:1]) + ([ ($old[0].versions // [])[]
          | select(.version != $latest)
          | . as $e
          | .artifacts = [ ($e.artifacts // [])[] | select((($e.version // "") + "/" + (.file // "")) as $p | $files | index($p)) ]
          | select(.artifacts | length > 0) ])) | sort_by(.version) | reverse}')" \
    || { echo "error: manifest merge failed (jq)" >&2; exit 1; }
  tmp="$STAGE/manifest.merged.json"; printf '%s\n' "$merged" > "$tmp"

  if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then cp "$tmp" "$PUBLISH_CLIENTS_DIR/manifest.json"
  else rsync -az -e "$RSYNC_SSH" "$tmp" "$TARGET:$DL_DIR/manifest.json"; fi

  # Ownership invariant: EVERYTHING under $DL_DIR belongs to the service user (the installer creates it that way). The
  # uploads above ran as the ssh user and ensure_dl_dir may have had to chown the root once for write access — without
  # this restore the server process could no longer roll back or prune these dirs itself, and DELETE /api/downloads/<v>
  # died in a recursive delete over foreign-owned trees (raw 500 in the web UI). Also repairs pre-existing damage.
  if [[ -z "$PUBLISH_CLIENTS_DIR" ]]; then
    local svc; svc="$(rsh "systemctl cat '$UNIT.service' 2>/dev/null | sed -n 's/^User=//p' | tail -n1")"
    [[ -z "$svc" ]] && svc="idnet"   # the installer's server-role default when the unit file cannot be read
    if rsh "id '$svc' >/dev/null 2>&1"; then
      echo "-- restoring ownership of $DL_DIR to the service user '$svc'"
      rsh "$SUDO chown -R '$svc' '$DL_DIR'"
    else
      echo "note: remote user '$svc' not found — leaving $DL_DIR owned by whoever published it; the web UI's publish/rollback needs it owned by the unit's User= instead." >&2
    fi
  fi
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
      "$REPO_ROOT/scripts/build.sh" -r "$rid" --no-macos --no-windows --no-android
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

  local remote_cmd=(bash "$REMOTE_DIR/install-service-linux.sh" server --bin "$REMOTE_DIR/idnet-server" \
                    --tcp "$TCP_PORT" --udp "$UDP_PORT")
  # Downloads: always forwarded (default-on, served on the web port); the unit gets IDNET_DL=1 + dir.
  remote_cmd+=(--dl --dl-dir "$DL_DIR")
  # The admin bind address is plain config (--web-host), forwarded verbatim to the installer.
  [[ -n "$WEB_HOST" ]] && remote_cmd+=(--web-host "$WEB_HOST")
  # Trusted reverse proxies (repeatable): plain network config, not secret — fine in argv/ssh command.
  if [[ ${#TRUST_PROXY[@]} -gt 0 ]]; then local v; for v in "${TRUST_PROXY[@]}"; do remote_cmd+=(--trust-proxy "$v"); done; fi
  # The --web-token value is injected on the target from stdin (the remote shell reads it into $t),
  # so the code itself never appears in any argv, process list or log.
  [[ -n "$WEB_TOKEN" ]] && remote_cmd+=(--web-token '"$t"')   # literal "$t": expanded by the TARGET shell
  echo "-- installing systemd unit on the target (role=server$([[ -n "$WEB_TOKEN" ]] && echo ' + web token'))"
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
  local probe_host="${WEB_HOST:-127.0.0.1}"   # a LAN bind has no loopback listener; a wildcard does, so probe loopback there
  [[ "$probe_host" == "0.0.0.0" || "$probe_host" == "::" ]] && probe_host="127.0.0.1"
  if $DRY_RUN; then echo "+ (remote) wait for tcp ${probe_host}:$WEB_PORT on the target (~60 s budget)"; return 0; fi
  echo "-- waiting for idnet-server to be healthy (web tcp ${probe_host}:${WEB_PORT}, up to ~60 s)…"
  rsh "ok=false; for i in \$(seq 1 30); do bash -c 'exec 3<>/dev/tcp/${probe_host}/${WEB_PORT}' 2>/dev/null && { ok=true; break; }; sleep 2; done; \$ok || { echo 'error: idnet-server did not come up (web port ${WEB_PORT} unreachable)' >&2; journalctl -u $UNIT --no-pager -n 30 >&2 || true; exit 1; }"
  rsh "$SUDO systemctl is-active $UNIT.service | sed 's/^/  status : /'"
}

# Default-deny host firewall: scripts/open-firewall.sh is streamed to the target over ssh stdin (`sh -s`).
# The SSH port comes from $SSH_CONNECTION, expanded by the TARGET's login shell before sudo (sudo strips
# it), so it stays right behind ssh-config aliases and --port.
open_firewall() {
  local script="$REPO_ROOT/scripts/open-firewall.sh"
  local remote="$SUDO sh -s -- --tcp $TCP_PORT --udp $UDP_PORT --web-port $WEB_PORT"
  if [[ ${#TRUST_PROXY[@]} -gt 0 ]]; then local v; for v in "${TRUST_PROXY[@]}"; do remote+=" --trust-proxy $v"; done; fi
  if [[ ${#WEB_ALLOW[@]} -gt 0 ]]; then local w; for w in "${WEB_ALLOW[@]}"; do remote+=" --web-allow $w"; done; fi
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
  # systemd service + installed binary + staging dir.
  rsh "if [ -e /etc/systemd/system/$UNIT.service ]; then $SUDO systemctl disable --now $UNIT.service 2>/dev/null || true; $SUDO rm -f /etc/systemd/system/$UNIT.service; $SUDO systemctl daemon-reload || true; fi"
  rsh "$SUDO rm -f /usr/local/bin/idnet-server"
  rsh "$SUDO rm -rf '$REMOTE_DIR'"
  if $PURGE_DATA; then
    echo "--purge-data: deleting /etc/idnet and the state dir"
    rsh "$SUDO rm -rf /etc/idnet /var/lib/idnet"
    echo "removed (server key and state purged)."
  else
    echo "removed. (state kept: /etc/idnet and $DATA_DIR incl. server-key.json — pass --purge-data to delete them.)"
  fi
}

# ---- main ----------------------------------------------------------------------------
if [[ -n "$PUBLISH_CLIENTS_DIR" ]]; then   # local-only client publishing: no ssh, no server sync (CI / offline verification)
  stage_clients
  publish_clients
  if $CLIENTS_SKIPPED; then echo "skipped publish of v$VERSION to $PUBLISH_CLIENTS_DIR — nothing changed (manifest and artifacts untouched)."
  else echo "published release v$VERSION to $PUBLISH_CLIENTS_DIR (manifest.json + one latest artifact retained per platform)."; fi
  exit 0
fi

if $REMOVE; then
  probe_target
  remove_remote
  exit 0
fi

probe_target

if [[ -n "$RESTORE_FILE" ]]; then
  restore_remote "$RESTORE_FILE"
  exit 0
fi

if $PUBLISH_REMOTE; then   # desktop clients ship with the server by default — one command, one stamp
  stage_clients
  # When HEAD is unchanged and clean, deploy() can reuse a server binary from this very staging pass.
  # Only the per-RID stash for THIS target's architecture is a valid seed — pre-seeding the linux-x64
  # pass A copy for an aarch64 target would reuse the wrong-arch bytes (the old bug). Probe already set
  # REMOTE_ARCH. An unknown arch (or dry run, where staging was skipped) seeds nothing; deploy() rebuilds.
  TARGET_RID=""
  case "$REMOTE_ARCH" in
    x86_64|amd64)  TARGET_RID="linux-x64" ;;
    aarch64|arm64) TARGET_RID="linux-arm64" ;;
  esac
  if [[ -n "$TARGET_RID" && -f "$STAGE/.server.$TARGET_RID" && "$GIT_DIRTY" == false && -n "$GIT_REV" ]]; then
    cp "$STAGE/.server.$TARGET_RID" "$REPO_ROOT/artifacts/idnet-server"
    printf '%s %s\n' "$TARGET_RID" "$GIT_REV" > "$REPO_ROOT/artifacts/.idnet-server.built"
  fi
fi

deploy
$FIREWALL && open_firewall

if $PUBLISH_REMOTE; then
  publish_clients
fi

ADMIN_NOTE="the generated admin code is logged masked only — set/pin one via --web-token or manage /etc/idnet/web.env on the target"
[[ -n "$WEB_TOKEN" ]] && ADMIN_NOTE="admin code is the pinned token (passed with --web-token) — it now lives in /etc/idnet/web.env on the target"
WEB_BIND_NOTE="web UI is loopback-only, never opened to the internet"
ADMIN_ACCESS="tunnel in with
            ssh -L ${WEB_PORT}:127.0.0.1:${WEB_PORT} $TARGET"
if [[ -n "$WEB_HOST" ]]; then
  if [[ "$WEB_HOST" == "0.0.0.0" || "$WEB_HOST" == "::" ]]; then
    WEB_BIND_NOTE="web UI is bound to all interfaces (${WEB_HOST}) over plain HTTP — front it with TLS and keep 2FA on"
    ADMIN_ACCESS="open http://<this-host>:${WEB_PORT}/ (all interfaces; plain HTTP) or tunnel in with
            ssh -L ${WEB_PORT}:127.0.0.1:${WEB_PORT} $TARGET"
  else
    WEB_BIND_NOTE="web UI is bound to ${WEB_HOST} over plain HTTP — front it with TLS and keep 2FA on"
    ADMIN_ACCESS="open http://${WEB_HOST}:${WEB_PORT}/ (that address; plain HTTP) or tunnel in with
            ssh -L ${WEB_PORT}:127.0.0.1:${WEB_PORT} $TARGET"
  fi
fi
if $PUBLISH_REMOTE; then
  CLIENTS_NOTE="desktop clients v$VERSION published to $DL_DIR on the target (one latest artifact retained per platform) — clients download from the web port's /downloads/ (http://<mesh-ip>:${WEB_PORT}/downloads/ over the mesh, or the public update source behind a reverse proxy); skip with --no-clients"
else
  CLIENTS_NOTE="this run did not publish client artifacts (--no-clients) — the server serves whatever is already in $DL_DIR; re-run without --no-clients to stage + publish a fresh release"
fi
cat <<EOF

== idnet server deployed to $TARGET (systemd) ==
  status : ssh $TARGET '$SUDO systemctl status $UNIT'
  logs   : ssh $TARGET '$SUDO journalctl -u $UNIT -f'
  update : re-run this script — binary and unit are replaced in place (data + server key + token survive)
  remove : scripts/deploy-server.sh $TARGET --remove$([[ "$PURGE_DATA" == true ]] && echo ' --purge-data')
  exit   : not built in — this server is NOT an internet exit (its 'server' device only carries the web ui + proxies on the mesh); add an exit with 'idnet-client-linux --exit-node' on another host
  clients: add them in the web UI — ${ADMIN_ACCESS}   ($ADMIN_NOTE)
  ports  : $(if [[ "$FIREWALL" == true ]]; then echo "host firewall is default-deny (--firewall): only ssh, ${TCP_PORT}/tcp + ${UDP_PORT}/udp, the mesh TUN$([[ ${#TRUST_PROXY[@]} -gt 0 ]] && echo " and the trusted proxies -> :${WEB_PORT}") are allowed in — open the idnet ports in your CLOUD provider's firewall too"; else echo "open ${TCP_PORT}/tcp + ${UDP_PORT}/udp in your firewall — and in your CLOUD provider's firewall too"; fi); ${WEB_BIND_NOTE}.
  clients: $CLIENTS_NOTE
EOF
echo "  key    : the server mints its static key into $DATA_DIR/server-key.json on first start (public key in the startup log); clients join with configs from the web UI."
if $FIREWALL && [[ -n "$WEB_HOST" && "$WEB_HOST" != 127.* && "$WEB_HOST" != "::1" && ${#TRUST_PROXY[@]} -eq 0 && ${#WEB_ALLOW[@]} -eq 0 ]]; then
  echo "  bind   : the default-deny firewall does NOT open ${WEB_PORT} for ${WEB_HOST} — re-run with --web-allow <lan-cidr> (or front it with --trust-proxy)"
fi
