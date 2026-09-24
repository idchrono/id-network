# shellcheck shell=bash
# scripts/lib/deploy-common.sh — shared foundation for the container deploys (plan container-deploy):
#   scripts/deploy-container.sh           (the idnet SERVER, unit idnet-server.service)
#   scripts/deploy-client-container.sh    (the idnet CLIENT, unit idnet-client.service)
#
# SOURCED by those front-ends, never executed. The front-end sets before calling in:
#   REPO_ROOT   absolute repo path          TARGET   the ssh target (user@host or alias)
#   SSH_PORT    optional ssh port           SSH_OPTS optional extra ssh options (array)
#   DRY_RUN     true|false
# After `dc_init` the library provides (all DC_-prefixed state + the `rsh` convention of the
# existing deploy scripts):
#   dc_init            build the ssh array
#   rsh CMD…           run one command on the target (dry-run: print, change nothing)
#   dc_probe           systemd required; sudo resolution; engine detect docker → podman, install
#                      docker via apt/dnf/yum when neither is present; sets DC_SUDO/DC_ENGINE/DC_ENGINE_BIN
#   dc_ensure_tun [forward]   /dev/net/tun present (mknod) + /etc/modules-load.d/idnet.conf; with
#                      "forward" also persists net.ipv4.ip_forward=1 (/etc/sysctl.d/90-idnet.conf)
#   dc_build_image DF  NAME   local build with a fixed stamp (BUILD_VERSION or the date), tagged
#                      <stamp> + latest; reuse when the stamped image already exists; sets DC_STAMP
#   dc_transfer_image NAME    save | gzip | ssh '<engine> load' — only when the target's env tag
#                      differs or the stamped image is missing there
#   dc_write_file PATH MODE   write a remote file from stdin (0600 secrets convention)
#   dc_resolve_token VAR CONTAINER ENV_FILE   pin the web token (passed > running > env file > new)
#   dc_install_unit NAME      install a unit (content on stdin): write, daemon-reload, enable
#   dc_wait_healthy UNIT PORTS…   the image's healthcheck (when it has one) or a /dev/tcp probe,
#                      journal tail on failure
#   dc_banner_extra …   the cloud-firewall reminder block for the final output
#
# Conventions (same as the existing scripts/deploy-*.sh): secrets travel over ssh stdin only — never
# in argv or logs; the engine is just the runtime, systemd is the supervisor; the container is
# ephemeral (--rm), the state is host directories.

# shellcheck disable=SC2034 # DC_* state is read by the front-ends

DC_SUDO=""
DC_ENGINE=""
DC_ENGINE_BIN=""
DC_STAMP=""

dc_init() {
  SSH=(ssh)
  if [[ -n "${SSH_PORT:-}" ]]; then SSH+=(-p "$SSH_PORT"); fi
  if ((${#SSH_OPTS[@]})); then SSH+=("${SSH_OPTS[@]}"); fi
}

# Run one command on the target. Dry-run: print it, change nothing.
rsh() { if $DRY_RUN; then echo "+ ssh $TARGET $*"; else "${SSH[@]}" "$TARGET" "$@"; fi; }

dc_probe() {
  # Dry-run: no ssh at all — assume the docker defaults so the generated artifacts read sanely.
  $DRY_RUN && { DC_SUDO=""; DC_ENGINE="docker"; DC_ENGINE_BIN="/usr/bin/docker"; return 0; }
  # systemd is the supervisor for every container deploy — refuse targets without it up front.
  rsh '[ -d /run/systemd/system ]' >/dev/null 2>&1 \
    || { echo "error: systemd is not running on $TARGET — the deploy installs a systemd unit." >&2; return 1; }
  DC_REMOTE_USER="$(rsh 'id -un')"
  if [[ "$DC_REMOTE_USER" != "root" ]]; then
    if rsh 'command -v sudo >/dev/null 2>&1 && sudo -n true' >/dev/null 2>&1; then DC_SUDO="sudo"
    else echo "error: ssh user '$DC_REMOTE_USER' on $TARGET is not root and has no passwordless sudo." >&2; return 1; fi
  else DC_SUDO=""; fi
  # Engine: docker → podman (only when already installed) → install docker.
  if rsh 'command -v docker >/dev/null 2>&1'; then DC_ENGINE="docker"
  elif rsh 'command -v podman >/dev/null 2>&1'; then DC_ENGINE="podman"
  else
    echo "-- no container engine on $TARGET — installing docker"
    rsh "$DC_SUDO sh -c '\
      if command -v apt-get >/dev/null 2>&1; then apt-get update -y && apt-get install -y docker.io; \
      elif command -v dnf >/dev/null 2>&1; then dnf install -y docker; \
      elif command -v yum >/dev/null 2>&1; then yum install -y docker-moby; \
      else echo no-package-manager >&2; exit 1; fi'" \
      || { echo "error: could not install docker on $TARGET (no apt/dnf/yum?)." >&2; return 1; }
    DC_ENGINE="docker"
  fi
  DC_ENGINE_BIN="$(rsh "command -v $DC_ENGINE")"
  echo "-- target: $TARGET  user=$DC_REMOTE_USER  engine=$DC_ENGINE ($DC_ENGINE_BIN)"
}

# TUN availability for the exit/client variants: the node (mknod when missing) + the module at boot.
# With the optional "forward" argument (exit-node / full-tunnel-forwarding deploys) it also persists
# net.ipv4.ip_forward=1 exactly like scripts/install-service.sh:156-159.
dc_ensure_tun() { # $1 = "forward" (optional) → also persist net.ipv4.ip_forward=1
  local forward=""
  if [[ "${1:-}" == "forward" ]]; then
    forward='
    grep -qs net.ipv4.ip_forward /etc/sysctl.d/90-idnet.conf || echo net.ipv4.ip_forward=1 >> /etc/sysctl.d/90-idnet.conf
    sysctl -w net.ipv4.ip_forward=1 2>/dev/null || true'
  fi
  if $DRY_RUN; then echo "+ (remote) ensure /dev/net/tun + modules-load.d${forward:+ + ip_forward}"; return 0; fi
  rsh "$DC_SUDO sh -c 'set -e
    [ -c /dev/net/tun ] || { mkdir -p /dev/net; mknod /dev/net/tun c 10 200; }
    printf tun > /etc/modules-load.d/idnet.conf
    $forward'"
}

# Pin the web token (sets the named shell variable; the value never appears in argv or logs):
# an already-passed value > the running container's IDNET_WEB_TOKEN (an update must not break admin
# access) > the pinned env file's (a reinstall without a running container) > a freshly generated
# code (the front-end prints it once at the end).
dc_resolve_token() { # $1 = variable name, $2 = container name, $3 = remote env file
  local -n _tok_var="$1"
  if $DRY_RUN; then return 0; fi
  if [[ -n "$_tok_var" ]]; then return 0; fi
  local existing
  # $2 (the container name) stays unquoted inside the remote string — names have no spaces.
  existing="$(rsh "$DC_ENGINE inspect -f '{{range .Config.Env}}{{println .}}{{end}}' $2 2>/dev/null | sed -n 's/^IDNET_WEB_TOKEN=//p' | head -1 || true")"
  if [[ -n "$existing" ]]; then _tok_var="$existing"; echo "-- web token: keeping the running container's"; return 0; fi
  existing="$(rsh "$DC_SUDO grep -s '^IDNET_WEB_TOKEN=' '$3' | cut -d= -f2-" || true)"
  if [[ -n "$existing" ]]; then _tok_var="$existing"; echo "-- web token: keeping the env file's"; return 0; fi
  _tok_var="$(openssl rand -hex 16)"
  echo "-- web token: generated (printed at the end — store it)"
}

# Local image with a fixed stamp: BUILD_VERSION (the YYYY.MM.DD.HHMMSS convention of scripts/build.sh)
# or the date. Stamps are fixed-width, so string comparison == chronological. The stamped tag is what
# the target compares against; :latest follows it. Reuse: a same-stamp re-run transfers nothing.
dc_build_image() { # $1 = Dockerfile (repo-relative), $2 = image name
  local df="$1" name="$2"
  DC_STAMP="${BUILD_VERSION:-$(date +%Y.%m.%d.%H%M%S)}"
  if $DRY_RUN; then echo "+ build $name:$DC_STAMP (v$DC_STAMP) from $df"; return 0; fi
  command -v docker >/dev/null 2>&1 || { echo "error: 'docker' not found locally (needed to build the image)." >&2; return 1; }
  if docker image inspect "$name:$DC_STAMP" >/dev/null 2>&1; then
    echo "-- image $name:$DC_STAMP already built (reuse; pass a new BUILD_VERSION to force a fresh build)"
  else
    echo "== building $name:$DC_STAMP (v$DC_STAMP) =="
    docker build -f "$df" --build-arg BUILD_VERSION="$DC_STAMP" -t "$name:$DC_STAMP" "$REPO_ROOT"
  fi
  docker tag "$name:$DC_STAMP" "$name:latest"
}

# save | gzip | ssh '<engine> load' — the transfer is idempotent: it runs only when the target's env
# file tag differs from the stamp or the stamped image is missing on the target.
dc_transfer_image() { # $1 = image name, $2 = remote env file path
  local name="$1" env_file="$2"
  if $DRY_RUN; then echo "+ (transfer) $name:$DC_STAMP → $TARGET via 'save | gzip | $DC_ENGINE load'"; return 0; fi
  local remote_tag remote_has
  # The env file is 0600 root:root — read it with the same privilege the deploy uses everywhere.
  remote_tag="$(rsh "$DC_SUDO grep -s '^IDNET_IMAGE_TAG=' '$env_file' | cut -d= -f2-" || true)"
  remote_has="$(rsh "$DC_ENGINE image inspect '$name:$DC_STAMP' >/dev/null 2>&1 && echo yes || echo no")"
  if [[ "$remote_tag" == "$DC_STAMP" && "$remote_has" == "yes" ]]; then
    echo "-- image $name:$DC_STAMP already on $TARGET (env tag matches) — nothing to transfer"
    return 0
  fi
  echo "-- transferring $name:$DC_STAMP to $TARGET (save | gzip | $DC_ENGINE load)…"
  docker save "$name:$DC_STAMP" | gzip -1 | "${SSH[@]}" "$TARGET" "$DC_SUDO $DC_ENGINE load"
  echo "-- transferred $name:$DC_STAMP"
}

# Write a remote file from stdin: the env files (0600 — image tag + pinned web token) and the
# generated units travel this way, never as argv.
dc_write_file() { # $1 = remote path, $2 = mode
  local path="$1" mode="$2"
  if $DRY_RUN; then echo "+ (remote) write $path (mode $mode, via stdin)"; return 0; fi
  "${SSH[@]}" "$TARGET" "$DC_SUDO sh -c 'cat > $path && chmod $mode $path && chown root:root $path 2>/dev/null || true'"
}

# Install a unit (content on stdin): write it, daemon-reload, enable. The unit is generated per
# install by the front-end — this is the transport, not the template. $1 is the FULL unit name
# (idnet-server.service / idnet-server-update.timer — the timer needs the .timer suffix).
dc_install_unit() { # $1 = full unit name (with suffix)
  local unit="$1"
  if $DRY_RUN; then echo "+ (remote) install unit $unit (via stdin), daemon-reload, enable"; return 0; fi
  "${SSH[@]}" "$TARGET" "$DC_SUDO sh -c 'cat > /etc/systemd/system/$unit && chown root:root /etc/systemd/system/$unit 2>/dev/null || true'"
  rsh "$DC_SUDO systemctl daemon-reload && $DC_SUDO systemctl enable $unit"
}

# Stop + remove a unit and its container; --purge-data extensions are the front-end's call.
dc_remove_unit() { # $1 = unit name (without suffix)
  if $DRY_RUN; then echo "+ (remote) disable --now $1.service, rm unit + container"; return 0; fi
  rsh "$DC_SUDO systemctl disable --now $1.service 2>/dev/null || true
       $DC_SUDO rm -f /etc/systemd/system/$1.service
       $DC_SUDO systemctl daemon-reload 2>/dev/null || true
       $DC_SUDO $DC_ENGINE rm -f $1 2>/dev/null || true"
}

# Wait for the deployed container: the container must come up (a dead container is a failure even
# if something else answers on the ports — e.g. an old compose server holding 7443), then the
# image's healthcheck when it declares one (the server image does), otherwise a /dev/tcp probe on
# the given ports (the no-curl convention). On failure the journal tail is shown — that is where
# the answer lives.
dc_wait_healthy() { # $1 = container/unit name, $2 = remote log unit, $3… = fallback probe ports
  local unit="$1" log_unit="$2"; shift 2
  local ports=("$@")
  if $DRY_RUN; then echo "+ (remote) wait for $unit to be healthy (fallback ports: ${ports[*]:-none})"; return 0; fi
  echo "-- waiting for $unit to be healthy (up to ~90 s)…"
  # bash -c: /dev/tcp is a bashism — the remote ssh shell may be dash.
  local probe=""
  for p in "${ports[@]}"; do probe+="bash -c 'exec 3<>/dev/tcp/127.0.0.1/$p' 2>/dev/null && "; done
  rsh "
    fail() { echo 'error: $unit did not come up' >&2; journalctl -u $log_unit --no-pager -n 30 >&2 || true; exit 1; }
    up=false
    for i in \$(seq 1 15); do
      st=\$($DC_ENGINE_BIN inspect -f '{{.State.Status}}' $unit 2>/dev/null || echo missing)
      case \"\$st\" in
        running) up=true; break ;;
        missing) : ;;
        *) break ;;
      esac
      sleep 2
    done
    \$up || fail
    has_health=\$($DC_ENGINE_BIN inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' $unit 2>/dev/null || echo none)
    [ \"\$has_health\" = none ] && has_health=''
    if [ -z \"\$has_health\" ] && [ -z \"$probe\" ]; then fail; fi
    ok=false
    for i in \$(seq 1 30); do
      if [ -n \"\$has_health\" ]; then
        st=\$($DC_ENGINE_BIN inspect -f '{{.State.Health.Status}}' $unit 2>/dev/null || echo starting)
        [ \"\$st\" = healthy ] && { ok=true; break; }
      else
        ${probe}true && { ok=true; break; }
      fi
      sleep 2
    done
    \$ok || fail
  "
}

# The reminder block every deploy prints last: cloud-provider firewalls are out of scope, the web UI
# is loopback-only (ssh -L), and the mesh needs OUTBOUND TCP+UDP to the server.
dc_banner_reminder() { # $1 = ssh target
  cat <<EOF
  cloud fw: open the mesh ports in your CLOUD provider's firewall too (the script only does
             ufw/firewalld on the host) — and the mesh needs OUTBOUND tcp+udp to the server
  web ui   : loopback-only — reach it with ssh -L (see the command above)
EOF
}
