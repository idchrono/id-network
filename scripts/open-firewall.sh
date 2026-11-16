#!/bin/sh
# Default-deny host firewall for an idnet server, streamed to the target over ssh stdin:
# which pipes this file to the target over ssh stdin (POSIX sh: no bash needed on the target).
#
#   sh scripts/open-firewall.sh --tcp PORT --udp PORT [options]
#   ssh host 'sh -s -- --tcp 7443 --udp 7443' < scripts/open-firewall.sh
#
# ufw (preferred): SSH is allowed FIRST — a plain allow, not `ufw limit`: a deploy opens dozens of short
# ssh sessions and would trip the rate limit; brute force is handled by key-only auth + fail2ban (see
# knowledge-base/guides/deploy-run.md "Host hardening") — then the idnet ports, `in on` every mesh TUN
# (idnetE*), the trusted reverse proxies -> web port, then default deny incoming / allow outgoing and
# enable LAST — so the ssh session running it is never cut off. The routed policy is left untouched
# (FORWARD is already DROP with idnet/Docker jumps). firewalld: the same allow-set as permanent rules
# (the public zone is already default-deny), then --reload. Neither: print what to open, exit 0.
# Re-runs are idempotent (ufw/firewalld skip duplicate rules). Runs as root, else prefixes sudo.
# Client downloads are served under the web port's /downloads/ (mesh TUN or a trusted proxy), so there
# is no downloads-port rule; an old caller's --dl [PORT] is accepted and ignored with a note.
# --tls additionally allows 80/tcp + 443/tcp — the server's built-in Let's Encrypt https host (#233):
# :443 serves the web admin, /downloads/ and /join/ over https; :80 answers the ACME HTTP-01 challenge
# and 301-redirects everything else to https.

set -eu

TCP_PORT=""
UDP_PORT=""
WEB_PORT=8787                           # admin web UI port (reached by the trusted proxies)
SSH_PORT=""                             # empty = server port of the current ssh connection, fallback 22
TRUST_PROXY=""                          # space-separated --trust-proxy values (IP|CIDR; validated below)
WEB_ALLOW=""                            # space-separated --web-allow values (IP|CIDR; validated below)
TLS=false                               # --tls: also open 80/443 for the built-in Let's Encrypt https host
SYSFS_NET="${IDNET_SYSFS_NET:-/sys/class/net}"   # env override is a test seam
TUN_DEFAULT="idnetE0"                   # the embedded server node's first TUN (pattern idnetE%d)
DRY_RUN=false
SUDO=""

usage() {
  printf '%s\n' "Usage: scripts/open-firewall.sh --tcp PORT --udp PORT [options]

Default-deny host firewall for an idnet server (ufw, else firewalld, else a manual note).

Options:
  --tcp PORT            idnet control TCP port (required)
  --udp PORT            idnet data UDP port (required)
  --dl [PORT]           ignored (old option): client downloads are served on the web port's /downloads/
  --web-port PORT       admin web UI port the trusted proxies reach (default 8787)
  --trust-proxy IP|CIDR allow this reverse proxy to the web port (repeatable), e.g. a dockerized
                        Nginx Proxy Manager subnet whose traffic is DNATed to the loopback admin
  --web-allow IP|CIDR   allow this network to reach the admin web port directly (repeatable) — for a
                        non-loopback --web-host bind; unlike --trust-proxy it grants no header trust
  --tls                 also allow 80/tcp + 443/tcp — the server's built-in Let's Encrypt https host:
                        :443 serves the web admin, /downloads/ and /join/, :80 answers the ACME
                        HTTP-01 challenge and redirects to https
  --ssh-port PORT       SSH port to keep open (default: the server port of the current ssh
                        connection from \$SSH_CONNECTION, else 22)
  -n, --dry-run         print the commands; run nothing
  -h, --help            show this help"
}

die_usage() { echo "error: $1" >&2; usage >&2; exit 2; }

# need_port NAME VALUE — VALUE must be a port number.
need_port() {
  case "$2" in
    ''|*[!0-9]*) die_usage "$1 needs a numeric port (got '$2')" ;;
  esac
  [ "$2" -ge 1 ] && [ "$2" -le 65535 ] || die_usage "$1 port out of range: $2"
}

# ---- argument parsing --------------------------------------------------------------
while [ $# -gt 0 ]; do
  case "$1" in
    --tcp)         [ $# -ge 2 ] || die_usage "--tcp needs a value"; TCP_PORT="$2"; shift 2 ;;
    --udp)         [ $# -ge 2 ] || die_usage "--udp needs a value"; UDP_PORT="$2"; shift 2 ;;
    --dl)          echo "note: --dl is ignored — client downloads are served on the web port's /downloads/, no separate port is opened." >&2
                   case "${2:-}" in ''|*[!0-9]*) shift ;; *) shift 2 ;; esac ;;
    --web-port)    [ $# -ge 2 ] || die_usage "--web-port needs a value"; WEB_PORT="$2"; shift 2 ;;
    --ssh-port)    [ $# -ge 2 ] || die_usage "--ssh-port needs a value"; SSH_PORT="$2"; shift 2 ;;
    --trust-proxy) [ $# -ge 2 ] || die_usage "--trust-proxy needs an IP or CIDR value"
                   case "$2" in
                     ''|*[!0-9A-Fa-f.:/]*) die_usage "--trust-proxy: not an IP or CIDR: '$2'" ;;
                   esac
                   TRUST_PROXY="$TRUST_PROXY $2"; shift 2 ;;
    --web-allow)   [ $# -ge 2 ] || die_usage "--web-allow needs an IP or CIDR value"
                   case "$2" in
                     ''|*[!0-9A-Fa-f.:/]*) die_usage "--web-allow: not an IP or CIDR: '$2'" ;;
                   esac
                   WEB_ALLOW="$WEB_ALLOW $2"; shift 2 ;;
    --tls)         TLS=true; shift ;;
    -n|--dry-run)  DRY_RUN=true; shift ;;
    -h|--help)     usage; exit 0 ;;
    *)             die_usage "unknown option: $1" ;;
  esac
done

[ -n "$TCP_PORT" ] || die_usage "--tcp is required"
[ -n "$UDP_PORT" ] || die_usage "--udp is required"
if [ -z "$SSH_PORT" ]; then
  SSH_PORT="${SSH_CONNECTION:-}"
  SSH_PORT="${SSH_PORT##* }"            # last field = the server-side port of this ssh session
  case "$SSH_PORT" in ''|*[!0-9]*) SSH_PORT=22 ;; esac
fi
need_port --tcp "$TCP_PORT"
need_port --udp "$UDP_PORT"
need_port --web-port "$WEB_PORT"
need_port --ssh-port "$SSH_PORT"

if [ "$(id -u)" != 0 ]; then SUDO="sudo"; fi

# Run one command as root. Dry-run: print it, run nothing.
as_root() {
  if [ -n "$SUDO" ]; then set -- "$SUDO" "$@"; fi
  if $DRY_RUN; then echo "+ $*"; else "$@"; fi
}

# The mesh TUN interfaces present now; the default one (plus a note) when none exists yet.
TUNS=""
for dev in "$SYSFS_NET"/idnetE*; do
  [ -e "$dev" ] || continue
  TUNS="$TUNS ${dev##*/}"
done
if [ -z "$TUNS" ]; then
  echo "note: no idnetE* interface on this host yet — allowing the default mesh TUN $TUN_DEFAULT." >&2
  TUNS="$TUN_DEFAULT"
fi

# ---- ufw ---------------------------------------------------------------------------
if command -v ufw >/dev/null 2>&1; then
  echo "-- ufw: default-deny incoming; allowing ssh ${SSH_PORT}/tcp, ${TCP_PORT}/tcp, ${UDP_PORT}/udp, the mesh TUN(s)"
  as_root ufw allow "${SSH_PORT}/tcp"   # FIRST: never lock out the session running this
  as_root ufw allow "${TCP_PORT}/tcp"
  as_root ufw allow "${UDP_PORT}/udp"
  if $TLS; then
    echo "-- ufw: plus 80/tcp + 443/tcp for the built-in Let's Encrypt https host"
    as_root ufw allow 80/tcp            # ACME HTTP-01 challenge + redirect to https
    as_root ufw allow 443/tcp           # the https host itself (web admin, /downloads/, /join/)
  fi
  for tun in $TUNS; do as_root ufw allow in on "$tun"; done
  for cidr in $TRUST_PROXY; do as_root ufw allow proto tcp from "$cidr" to any port "$WEB_PORT"; done
  for cidr in $WEB_ALLOW; do as_root ufw allow proto tcp from "$cidr" to any port "$WEB_PORT"; done
  as_root ufw default deny incoming
  as_root ufw default allow outgoing
  as_root ufw --force enable            # LAST: everything above is already in place
  exit 0
fi

# ---- firewalld ---------------------------------------------------------------------
if command -v firewall-cmd >/dev/null 2>&1; then
  echo "-- firewalld: permanent rules for ssh ${SSH_PORT}/tcp, ${TCP_PORT}/tcp, ${UDP_PORT}/udp, the mesh TUN(s)"
  as_root firewall-cmd --permanent --add-port="${SSH_PORT}/tcp" --add-port="${TCP_PORT}/tcp" --add-port="${UDP_PORT}/udp"
  if $TLS; then
    echo "-- firewalld: plus 80/tcp + 443/tcp for the built-in Let's Encrypt https host"
    as_root firewall-cmd --permanent --add-port=80/tcp --add-port=443/tcp
  fi
  for tun in $TUNS; do as_root firewall-cmd --permanent --zone=trusted --add-interface="$tun"; done
  for cidr in $TRUST_PROXY $WEB_ALLOW; do
    case "$cidr" in *:*) family=ipv6 ;; *) family=ipv4 ;; esac
    as_root firewall-cmd --permanent \
      --add-rich-rule="rule family=\"$family\" source address=\"$cidr\" port port=\"$WEB_PORT\" protocol=\"tcp\" accept"
  done
  as_root firewall-cmd --reload
  exit 0
fi

# ---- neither -----------------------------------------------------------------------
{
  echo "note: neither ufw nor firewalld on this host — open these manually (default-deny incoming):"
  echo "  ${SSH_PORT}/tcp (ssh), ${TCP_PORT}/tcp, ${UDP_PORT}/udp"
  echo "  all incoming on the mesh TUN interface(s): ${TUNS# }"
  if $TLS; then echo "  80/tcp, 443/tcp (built-in Let's Encrypt https host: ACME challenge + https)"; fi
  for cidr in $TRUST_PROXY; do echo "  ${WEB_PORT}/tcp from $cidr (trusted reverse proxy)"; done
  for cidr in $WEB_ALLOW; do echo "  ${WEB_PORT}/tcp from $cidr (web allow)"; done
} >&2
exit 0
