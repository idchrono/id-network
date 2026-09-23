#!/usr/bin/env bash
# Run idnet in a container — works with EITHER Docker or Podman (auto-detected).
# Thin wrapper over compose.yaml (engine + PSK handling in one place).
#
#   ./scripts/container.sh build  [--tag TAG] [--server|--client] [--push]  build image(s) (default: both)
#   ./scripts/container.sh serve  [--tcp P] [--udp P] [--exit-node]  run the coordination server (+ web UI)
#   ./scripts/container.sh logs   [service]                         follow container logs
#   ./scripts/container.sh ps                                       list idnet containers
#   ./scripts/container.sh down                                     stop everything
#
# Engine: $CONTAINER_ENGINE, else docker, else podman. Compose: `<engine> compose`, falling back to
# docker-compose / podman-compose binaries. Image tags also via $IDNET_IMAGE_TAG (idnet / idnet-server).
# The SERVER needs no shared secret — clients are added in its web UI (each gets a server-minted node key).
# The --exit-node flow uses the default network's PSK: --psk-file or ./idnet-psk.hex (auto-generated if
# absent; IDNET_PSK_HEX is honored too). A containerized mesh node runs the desktop client joined from the
# web-UI's one-time join link: IDNET_NODE_CONFIG=<url> IDNET_NODE_CONFIG_FILE=/dev/null, then `up --profile node`
# (a config file works too: IDNET_NODE_CONFIG_FILE=<host file>).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PSK_FILE="$REPO_ROOT/idnet-psk.hex"
IMAGE_TAG="${IDNET_IMAGE_TAG:-latest}"
DOCKER_USER="idchrono"
ALL_PROFILES=(--profile server --profile exit --profile node)

usage() { sed -n '2,16p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

# --- engine + compose detection -----------------------------------------------------------------
detect_engine() {
  if [[ -n "${CONTAINER_ENGINE:-}" ]]; then ENGINE="$CONTAINER_ENGINE"
  elif command -v docker >/dev/null; then ENGINE="docker"
  elif command -v podman >/dev/null; then ENGINE="podman"
  else echo "error: no container engine found (install docker or podman, or set CONTAINER_ENGINE)." >&2; exit 1; fi
  if "$ENGINE" compose version >/dev/null 2>&1; then COMPOSE=("$ENGINE" compose)
  elif command -v "${ENGINE}-compose" >/dev/null; then COMPOSE=("${ENGINE}-compose")
  else echo "error: '$ENGINE' found but no compose plugin/binary (need '$ENGINE compose', ${ENGINE}-compose, or docker-compose)." >&2; exit 1; fi
}

# --- PSK resolution (exit profile only: the default network's PSK) ------------------------------
require_psk() { # leaves absolute $PSK_FILE ready for the bind-mount (the default network's PSK)
  if [[ -n "${IDNET_PSK_HEX:-}" && ! -s "$PSK_FILE" ]]; then
    echo "materializing IDNET_PSK_HEX into $PSK_FILE (keep it secret!)" >&2
    umask 077; printf '%s' "$(tr -d '[:space:]' <<<"$IDNET_PSK_HEX")" > "$PSK_FILE"
  fi
  if [[ ! -s "$PSK_FILE" ]]; then
    echo "no PSK found — generating a new one at $PSK_FILE (keep it secret!)" >&2
    umask 077; openssl rand -hex 32 > "$PSK_FILE"
  fi
  PSK_FILE="$(realpath "$PSK_FILE")"
}

compose_up() { # $@ = top-level compose args (profiles) ; runs detached with one profile active
  # (--profile must come BEFORE the subcommand on compose v2: `up --profile X` is an unknown flag)
  IDNET_PSK_HOST_FILE="$PSK_FILE" IDNET_IMAGE_TAG="$IMAGE_TAG" "${COMPOSE[@]}" "$@" up -d
}

build_image() { # $1 = dockerfile, $2 = image name ; $BUILD_VERSION already set
  echo "== building $2:$IMAGE_TAG (v$BUILD_VERSION) with $ENGINE =="
  "$ENGINE" build -f "$1" --build-arg BUILD_VERSION="$BUILD_VERSION" -t "$2:$IMAGE_TAG" "$REPO_ROOT"
  echo "done: $2:$IMAGE_TAG"
}

push_image() { # $1 = local image name
  local remote="${DOCKER_USER}/$1:${IMAGE_TAG}"
  echo "== pushing $remote =="
  "$ENGINE" tag "$1:$IMAGE_TAG" "$remote"
  "$ENGINE" push "$remote"
  echo "pushed: $remote"
}

# --- subcommands -----------------------------------------------------------------------------------
cmd_build() {
  local target=both push=false
  while [[ $# -gt 0 ]]; do case "$1" in
    --tag) IMAGE_TAG="$2"; shift 2 ;; --server) target=server; shift ;; --client) target=client; shift ;;
    --push) push=true; shift ;;
    -h|--help) usage; exit 0 ;; *) echo "unknown argument: $1" >&2; usage; exit 2 ;; esac
  done
  BUILD_VERSION="${BUILD_VERSION:-$(date +%Y.%m.%d.%H%M%S)}"   # same stamp as scripts/build.sh
  [[ "$target" != client ]] && build_image Dockerfile.server "idnet-server"
  [[ "$target" != server ]] && build_image Dockerfile "idnet"
  if [[ "$push" == true ]]; then
    [[ "$target" != client ]] && push_image "idnet-server"
    [[ "$target" != server ]] && push_image "idnet"
  fi
}

cmd_serve() {
  local profile=server tcp=7443 udp=7443
  while [[ $# -gt 0 ]]; do case "$1" in
    --tcp) tcp="$2"; shift 2 ;; --udp) udp="$2"; shift 2 ;;
    --psk-file) PSK_FILE="$2"; shift 2 ;; --exit-node) profile=exit; shift ;;
    -h|--help) usage; exit 0 ;; *) echo "unknown argument: $1" >&2; usage; exit 2 ;; esac
  done
  [[ "$profile" == exit ]] && require_psk   # the exit gateway registers into the default network (needs that network's PSK)
  export IDNET_TCP_PORT="$tcp" IDNET_UDP_PORT="$udp"
  compose_up --profile "$profile"
  cat <<EOF

== idnet server up ($ENGINE, profile=$profile) ==
  control TCP :$tcp   data UDP :$udp   (open BOTH in your firewall; the container uses the host network)
  web ui    : http://127.0.0.1:${IDNET_WEB_PORT:-8787}   (admin code: ./scripts/container.sh logs)
$( [[ "$profile" == exit ]] \
   && echo "             + the exit gateway's overlay IP (mesh members only; the address is in the logs)"
     echo "  (exit gateway on the default network — PSK from ${PSK_FILE})" \
    || true )
  add a client: 'Add device' → open/scan the one-time join link (or 'Download config'), then on the device:
  idnet-desktop --config <link|file>
logs:  ./scripts/container.sh logs
EOF
}

cmd_logs() { "${COMPOSE[@]}" "${ALL_PROFILES[@]}" logs -f "$@"; }
cmd_ps()    { "${COMPOSE[@]}" "${ALL_PROFILES[@]}" ps -a; }
cmd_down()  { IDNET_IMAGE_TAG="$IMAGE_TAG" "${COMPOSE[@]}" "${ALL_PROFILES[@]}" down "$@"; }

[[ $# -gt 0 ]] || { usage; exit 2; }
ACTION="$1"; shift
case "$ACTION" in
  build|serve|logs|ps|down) detect_engine ;;
  -h|--help) usage; exit 0 ;;
  *) echo "unknown command: $ACTION" >&2; usage; exit 2 ;;
esac
cd "$REPO_ROOT"
case "$ACTION" in
  build) cmd_build "$@" ;; serve) cmd_serve "$@" ;;
  logs)  cmd_logs "$@" ;; ps)     cmd_ps "$@"    ;; down) cmd_down "$@"  ;;
esac
