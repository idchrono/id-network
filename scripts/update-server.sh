#!/usr/bin/env bash
# Update a deployed idnet server and publish a client release — the thin one-command transport over the product's own
# commands (spec #215): build a release here with `scripts/build.sh --release`, copy it to the target, then run
# `<remote>/idnet-server install-service` (in-place update; state, unit and web.env survive) and
# `idnet-server publish-release` (per-platform retention, merged manifest, hot reload) there.
#
#   scripts/update-server.sh [options] <user@host|ssh-alias>
#
# A first update of a host installed by the retired shell installer works the same way: the freshly copied binary is
# the one that runs `install-service` (never the old binary in PATH). The target must run systemd; the ssh user is
# root or a passwordless sudoer. Nothing here writes a unit or a manifest itself — those are the product's jobs, which
# is why this script carries no jq, no client-artifact logic and no unit templates.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TARGET=""
REMOTE_DIR="/opt/idnet"
STAGE=""
VERSION=""
RIDS="linux-x64"          # target RIDs to include in the release (space-separated); the host's own RID is added
NO_CLIENTS=false
KEEP_STAGE=false
FORCE=false
DRY_RUN=false
SSH_PORT=""
SSH_OPTS=()
INSTALL_FLAGS=()          # forwarded verbatim to `install-service` (first install, or with --force on a re-run)
WEB_TOKEN=""
REMOTE_USER=""
REMOTE_ARCH=""
TARGET_RID=""
SUDO=""
SSH=()
RSYNC_SSH=""

usage() {
  cat <<'USAGE'
Update a deployed idnet server and publish the client release.

Usage: scripts/update-server.sh [options] <user@host|ssh-alias>

Builds a release with scripts/build.sh --release, copies it to the target's staging dir (default /opt/idnet), runs
`idnet-server install-service` there (in-place: the binary is replaced, the service restarted, /var/lib/idnet, the unit
and /etc/idnet/web.env are kept) and then `idnet-server publish-release` (one latest artifact per platform + merged
manifest.json; a byte-identical release prints "nothing changed"). The running server hot-reloads the catalog and
announces the release, so connected clients update themselves.

Options:
  --version V            release stamp (default: current date-time, YYYY.MM.DD.HHMMSS)
  --out DIR              local staging dir (default: artifacts/release-<version>)
  --rids "RID …"         extra Linux target RIDs for the client artifacts (default: linux-x64; the host's RID is
                         added automatically). Keys: linux-x64 linux-arm64 (macOS/Windows/Android ride the first pass).
  --remote-dir DIR       target staging dir (default /opt/idnet)
  --no-clients           server-only update: build just the server binary, skip publish-release
  --keep-stage           keep the staging artifacts after a successful publish-release: by default the released
                         files this run staged are deleted by name from the target dir (idnet-server,
                         idnet-server.prev and .release-stamp stay; nothing else in the dir is touched) and the
                         local artifacts/release-<version>/ dir is removed — the published copies in the server's
                         downloads dir are the single canonical store (spec #236)
  --force                rewrite the service definition from the flags below (on a re-run the existing unit wins
                         without it); required to change --web-port/--dl/--trust-proxy on an installed host
  --tcp PORT             control TCP port (forwarded to install-service)
  --udp PORT             data UDP port (forwarded to install-service)
  --web-port PORT|off    embedded web UI port or off (forwarded to install-service)
  --trust-proxy IP|CIDR  trusted reverse proxy (repeatable, forwarded)
  --dl-dir DIR           client-artifact downloads dir (forwarded to install-service; publish-release then reads it
                         from the unit, so a re-run without --force keeps the existing dir)
  --no-dl                disable client downloads (forwarded)
  --web-token CODE       pin the admin code; sent over ssh stdin, never in the target's argv (a re-run always
                         replaces /etc/idnet/web.env)
  --port N               SSH port
  --ssh-opt OPT          extra ssh option (repeatable)
  -n, --dry-run          print the commands; build, copy and change nothing
  -h, --help             show this help

Examples:
  scripts/update-server.sh root@vps
  scripts/update-server.sh vps --rids "linux-x64 linux-arm64"          # publish both Linux client arches
  scripts/update-server.sh vps --force --web-port 8787 --trust-proxy 172.31.99.0/24
  printf '%s\n' "$TOKEN" | scripts/update-server.sh vps --web-token-stdin
  scripts/update-server.sh vps --no-clients -n
USAGE
}

die() { echo "error: $*" >&2; exit 1; }
usage_die() { echo "error: $*" >&2; echo "see --help" >&2; exit 2; }
say() { echo "-- $*"; }

# Run a local command, or print it in dry-run.
run() {
  if $DRY_RUN; then
    printf '+ %s\n' "$*"
  else
    "$@"
  fi
}

# Run a command on the target through ssh, or print it in dry-run.
rsh() {
  if $DRY_RUN; then
    echo "+ ssh $TARGET $*"
    return 0
  fi
  "${SSH[@]}" "$TARGET" "$@"
}

# Capture a read-only target probe (never used in dry-run: no network there).
rsh_out() { "${SSH[@]}" "$TARGET" "$@"; }

# ---- argument parsing ---------------------------------------------------------------------
[[ $# -gt 0 ]] || { usage; exit 2; }
while [[ $# -gt 0 ]]; do
  case "$1" in
    --version)   [[ -n "${2:-}" ]] || usage_die "--version needs a VALUE"; VERSION="$2"; shift 2 ;;
    --out)       [[ -n "${2:-}" ]] || usage_die "--out needs a DIRECTORY"; STAGE="$2"; shift 2 ;;
    --rids)      [[ -n "${2:-}" ]] || usage_die "--rids needs a space-separated RID list"; RIDS="$2"; shift 2 ;;
    --remote-dir) [[ -n "${2:-}" ]] || usage_die "--remote-dir needs a DIRECTORY"; REMOTE_DIR="$2"; shift 2 ;;
    --no-clients) NO_CLIENTS=true; shift ;;
    --keep-stage) KEEP_STAGE=true; shift ;;
    --force)     FORCE=true; shift ;;
    --tcp)       [[ -n "${2:-}" ]] || usage_die "--tcp needs a PORT"; INSTALL_FLAGS+=(--tcp "$2"); shift 2 ;;
    --udp)       [[ -n "${2:-}" ]] || usage_die "--udp needs a PORT"; INSTALL_FLAGS+=(--udp "$2"); shift 2 ;;
    --web-port)  [[ -n "${2:-}" ]] || usage_die "--web-port needs a PORT or 'off'"; INSTALL_FLAGS+=(--web-port "$2"); shift 2 ;;
    --trust-proxy) [[ -n "${2:-}" ]] || usage_die "--trust-proxy needs an IP or CIDR"; INSTALL_FLAGS+=(--trust-proxy "$2"); shift 2 ;;
    --dl-dir)    [[ -n "${2:-}" ]] || usage_die "--dl-dir needs a DIRECTORY"; INSTALL_FLAGS+=(--dl-dir "$2"); shift 2 ;;
    --no-dl)     INSTALL_FLAGS+=(--no-dl); shift ;;
    --web-token) [[ -n "${2:-}" ]] || usage_die "--web-token needs a CODE"; WEB_TOKEN="$2"; shift 2 ;;
    --web-token-stdin)
                 [[ -z "${WEB_TOKEN}" ]] || usage_die "--web-token and --web-token-stdin are mutually exclusive"
                 WEB_TOKEN="$(head -n 1)"; [[ -n "$WEB_TOKEN" ]] || usage_die "--web-token-stdin: no token on stdin"; shift ;;
    --port)      [[ -n "${2:-}" ]] || usage_die "--port needs a NUMBER"; SSH_PORT="$2"; shift 2 ;;
    --ssh-opt)   [[ -n "${2:-}" ]] || usage_die "--ssh-opt needs an OPTION"; SSH_OPTS+=("$2"); shift 2 ;;
    -n|--dry-run) DRY_RUN=true; shift ;;
    -h|--help)   usage; exit 0 ;;
    --*)         usage_die "unknown option '$1' (see --help)" ;;
    *)
      [[ -z "$TARGET" ]] || usage_die "exactly one target is expected (got '$TARGET' and '$1')"
      TARGET="$1"; shift ;;
  esac
done
[[ -n "$TARGET" ]] || usage_die "the target (user@host or an ssh alias) is required"
[[ ${#INSTALL_FLAGS[@]} -eq 0 || "$FORCE" == true ]] || say "note: install flags matter on a first install; on an existing host they are used only with --force"

SSH=(ssh)
if [[ -n "$SSH_PORT" ]]; then SSH+=(-p "$SSH_PORT"); fi
SSH+=("${SSH_OPTS[@]}")
RSYNC_SSH="ssh"
if [[ -n "$SSH_PORT" ]]; then RSYNC_SSH+=" -p ${SSH_PORT}"; fi
if [[ ${#SSH_OPTS[@]} -gt 0 ]]; then RSYNC_SSH+=" ${SSH_OPTS[*]}"; fi

# ---- target facts -------------------------------------------------------------------------
SUDO_PREFIX=""
if $DRY_RUN; then
  TARGET_RID="linux-x64"
  REMOTE_USER='<ssh-user>'
  say "dry run: not probing the target, assuming $TARGET_RID (pass --rids with the host's arch if it differs)"
else
  REMOTE_USER="$(rsh_out 'id -un')"
  REMOTE_ARCH="$(rsh_out 'uname -m')"
  rsh_out 'command -v systemctl >/dev/null 2>&1 && test -d /run/systemd/system' >/dev/null 2>&1 \
    || die "no systemd on $TARGET (the server is installed as a systemd service)"
  if [[ "$REMOTE_USER" != "root" ]]; then
    rsh_out 'sudo -n true' >/dev/null 2>&1 \
      || die "ssh user '$REMOTE_USER' on $TARGET is not root and has no passwordless sudo"
    SUDO="sudo"
  fi
  SUDO_PREFIX="${SUDO:+$SUDO }"
  case "$REMOTE_ARCH" in
    x86_64|amd64)   TARGET_RID="linux-x64" ;;
    aarch64|arm64)  TARGET_RID="linux-arm64" ;;
    *) die "unsupported target architecture '$REMOTE_ARCH' (x86_64 / aarch64 only)" ;;
  esac
  say "target: $TARGET  user=$REMOTE_USER  arch=$REMOTE_ARCH  rid=$TARGET_RID"
fi

# ---- build the release --------------------------------------------------------------------
VERSION="${VERSION:-$(date +%Y.%m.%d.%H%M%S)}"
STAGE="${STAGE:-$REPO_ROOT/artifacts/release-$VERSION}"
if [[ " $RIDS " != *" $TARGET_RID "* ]]; then RIDS="$RIDS $TARGET_RID"; fi

client_flags=()
if $NO_CLIENTS; then
  client_flags=(--no-macos --no-windows --no-android)
fi

say "building release v$VERSION for $TARGET_RID into $STAGE"
run "$REPO_ROOT/scripts/build.sh" -r "$TARGET_RID" --release --version "$VERSION" --out "$STAGE" "${client_flags[@]}"
for rid in $RIDS; do
  if [[ "$rid" == "$TARGET_RID" ]]; then continue; fi
  say "building the additional $rid client into the same staging dir"
  run "$REPO_ROOT/scripts/build.sh" -r "$rid" --release --no-macos --no-windows --no-android --version "$VERSION" --out "$STAGE"
done
if ! $DRY_RUN; then
  [[ -f "$STAGE/idnet-server" ]] || die "the build produced no $STAGE/idnet-server"
  [[ -f "$STAGE/.release-stamp" ]] || die "the build produced no $STAGE/.release-stamp"
fi

# ---- copy to the target -------------------------------------------------------------------
say "staging into $TARGET:$REMOTE_DIR"
rsh "test -d '$REMOTE_DIR' || { ${SUDO_PREFIX}mkdir -p '$REMOTE_DIR' && ${SUDO_PREFIX}chown '$REMOTE_USER' '$REMOTE_DIR'; }"
if $DRY_RUN; then
  echo "+ rsync -az $STAGE/. $TARGET:$REMOTE_DIR/"
else
  rsync -az -e "$RSYNC_SSH" "$STAGE/." "$TARGET:$REMOTE_DIR/"
fi
# Keep a rollback copy of the installed binary before the new one replaces it.
rsh "${SUDO_PREFIX}cp -f /usr/local/bin/idnet-server '$REMOTE_DIR/idnet-server.prev' 2>/dev/null || true"

# ---- install / update on the target -------------------------------------------------------
install_cmd="cd '$REMOTE_DIR' && ${SUDO_PREFIX}./idnet-server install-service"
if $FORCE; then install_cmd+=" --force"; fi
if [[ ${#INSTALL_FLAGS[@]} -gt 0 ]]; then install_cmd+=" ${INSTALL_FLAGS[*]}"; fi
say "installing/updating the service on $TARGET"
if [[ -n "$WEB_TOKEN" ]]; then
  if $DRY_RUN; then
    echo "+ (token piped over ssh stdin) ssh $TARGET $install_cmd --web-token-stdin"
  else
    printf '%s\n' "$WEB_TOKEN" | "${SSH[@]}" "$TARGET" "$install_cmd --web-token-stdin"
  fi
else
  rsh "$install_cmd"
fi

# ---- publish the client release -----------------------------------------------------------
if $NO_CLIENTS; then
  say "--no-clients: skipping publish-release"
else
  say "publishing the client release on $TARGET"
  rsh "cd '$REMOTE_DIR' && ${SUDO_PREFIX}./idnet-server publish-release '$REMOTE_DIR'"
  # Post-publish prune (spec #236): the published copies in the server's downloads dir are the single canonical
  # store — drop the staged release artifacts from the target dir, keeping the running binary and its rollback
  # copy. Only ever after a SUCCESSFUL publish-release (a failed one aborts above via set -e).
  if ! $KEEP_STAGE; then
    # `.release-stamp` stays: the documented manual re-publish (`idnet-server publish-release <dir>` without
    # --version) reads it from the target dir (ReleasePublishCommand), and a future update re-uploads it anyway.
    # Delete by explicit name only what this run staged: --remote-dir is operator-chosen, so a wildcard prune
    # would take unrelated files with it (spec #320).
    prune_args=""
    prune_refused=""
    for f in "$STAGE"/* "$STAGE"/.[!.]*; do
      [ -f "$f" ] || continue
      name="${f##*/}"
      case "$name" in
        idnet-server|idnet-server.prev|.release-stamp) continue ;;
        *"'"*) prune_refused="$name"; break ;;
      esac
      prune_args+=" '$name'"
    done
    if [[ -n "$prune_refused" ]]; then
      say "WARN: not pruning $TARGET:$REMOTE_DIR — the staged name '$prune_refused' contains a quote; the deploy itself succeeded"
    elif [[ -n "$prune_args" ]]; then
      say "pruning the staged release files from $TARGET:$REMOTE_DIR (keeping idnet-server, idnet-server.prev, .release-stamp)"
      { rsh "cd '$REMOTE_DIR' && ${SUDO_PREFIX}rm -f --$prune_args" \
        || say "WARN: the remote prune failed — the deploy itself succeeded; stale files under $REMOTE_DIR are harmless"; }
    elif $DRY_RUN; then
      say "pruning the staged release files from $TARGET:$REMOTE_DIR (keeping idnet-server, idnet-server.prev, .release-stamp)"
      rsh "cd '$REMOTE_DIR' && ${SUDO_PREFIX}rm -f -- <each staged top-level file except idnet-server, idnet-server.prev, .release-stamp>"
    else
      say "nothing to prune on $TARGET:$REMOTE_DIR (the staging dir held no release files besides the kept ones)"
    fi
    # …and the local release dir — same reasoning, it is fully superseded by the published copies.
    case "$STAGE" in
      "$REPO_ROOT/artifacts/release-"*)
        say "removing the local release dir $STAGE"
        { run rm -rf "$STAGE" || say "WARN: could not remove $STAGE — harmless, delete it by hand"; }
        ;;
      *)
        say "keeping the local staging dir $STAGE (only artifacts/release-* dirs are pruned)"
        ;;
    esac
  fi
fi

# ---- status -------------------------------------------------------------------------------
if ! $DRY_RUN; then
  say "service: $(rsh_out 'systemctl is-active idnet-server' 2>/dev/null || true)"
  cat <<EOF

done — v$VERSION is installed on $TARGET (previous binary kept at $REMOTE_DIR/idnet-server.prev).
  status : ssh $TARGET 'systemctl status idnet-server'
  logs   : ssh $TARGET 'journalctl -u idnet-server -f'
  clients: connected clients hear the announcement and update themselves; new devices install with the
           static GitHub Release bootstraps in INSTALL.md (https://raw.githubusercontent.com/idchrono/id-network/master/install/).
  rollback: ssh $TARGET 'sudo cp $REMOTE_DIR/idnet-server.prev /usr/local/bin/idnet-server && sudo systemctl restart idnet-server'
EOF
else
  say "dry run: nothing was built, copied or changed"
fi
