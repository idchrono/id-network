#!/bin/sh
# idnet client container entrypoint (the `idnet` image's node role):
#
#   IDNET_NODE_CONFIG  a one-time join link URL (http://…/join/…) — fetched inside the container at
#                      startup, which burns the link on the server — or a path to a config FILE inside
#                      the container (compose mounts the host file named by IDNET_NODE_CONFIG_FILE at
#                      /etc/idnet/node.json). Unset: /etc/idnet/node.json (the file-flow default).
#                      "off" or "none": start WITHOUT --config (the container-client deploy's
#                      no-config mode — plan container-deploy); all args pass through as-is.
#
# All further arguments pass through to idnet-desktop (e.g. --web off) — except a leading non-dash
# word that is not a known idnet-desktop subcommand (idnet://, cleanup-routing): that is treated as
# an external command and exec'd directly (container debugging, e.g. `docker run idnet iptables -L`).
set -eu

for arg in "$@"; do
  case "$arg" in -h|--help) exec /app/idnet-desktop "$@" ;; esac
done

# The deployed full-tunnel client's ExecStopPost runs a one-shot `cleanup-routing` container — no config needed.
case "${1:-}" in
  cleanup-routing) exec /app/idnet-desktop "$@" ;;
  idnet://*) exec /app/idnet-desktop "$@" ;;
  -*) : ;;
  "") : ;;
  *) exec "$@" ;;
esac

case "${IDNET_NODE_CONFIG:-}" in
  off|none) exec /app/idnet-desktop "$@" ;;
esac

cfg="${IDNET_NODE_CONFIG:-/etc/idnet/node.json}"
case "$cfg" in
  http://*|https://*) : ;;
  *) [ -f "$cfg" ] || {
       echo "error: no config at $cfg — set IDNET_NODE_CONFIG to a join link URL, or mount a config file (IDNET_NODE_CONFIG_FILE)" >&2
       exit 1
     } ;;
esac

exec /app/idnet-desktop --config "$cfg" "$@"
