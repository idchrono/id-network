#!/usr/bin/env bash
# Install idnet-client-mac as a root launchd LaunchDaemon on macOS (the idnet-client-linux service-mode analogue).
# The config is the whole setup (node key + network PSK inside) — nothing else to configure; --config takes
# a saved config FILE or a one-time join link URL from the server's web UI (the link burns on first fetch).
#
#   scripts/install-service-macos.sh --config FILE [options]     install + start the LaunchDaemon
#   scripts/install-service-macos.sh --remove                    stop + remove it
#
# Re-running updates the service in place. Use --dry-run to preview without touching the system.

set -euo pipefail

UNIT="network.idnet.mac"
BIN="${IDNET_MAC_BIN:-}"                 # explicit binary override; default ./artifacts/idnet-client-mac (osx-arm64; built if missing)
PREFIX="/usr/local/bin"
PLIST="/Library/LaunchDaemons/${UNIT}.plist"
CONFIG=""                                 # REQUIRED: web-UI-generated client config (carries node key + network PSK)
WEB_PORT=""                               # web UI port; empty = default 8788; "off" = disabled
WEB_HOST=""                               # web UI bind address (default 127.0.0.1)
WEB_TOKEN=""                              # UI token; empty = generated + printed to the console log on start
STEALTH=false
EXIT_NODE=false                     # desktop role: run this device as the advertised internet exit gateway for the mesh (pf NAT)
DRY_RUN=false
REMOVE=false
PURGE_DATA=false

usage() { cat <<'USAGE'
Options:
  --config FILE|URL REQUIRED: the server web UI's one-time join link, or a saved client config file
                    (either carries the device key + network PSK)
  --bin PATH        built idnet-client-mac binary (default ./artifacts/idnet-client-mac, osx-arm64; runs scripts/build.sh if absent)
  --prefix DIR      install dir for the binary (default /usr/local/bin)
  --web [PORT]      embedded web UI (default on, 127.0.0.1:8788); --web off disables it
  --web-host HOST   web UI bind address (default 127.0.0.1)
   --web-token CODE  UI token (default: generated and printed to the console log on start)
   --stealth         force anti-DPI obfuscation on
    --exit-node       run this device as an advertised internet exit gateway for the mesh (NATs the overlay space out via pf; persists IP forwarding)

Every connection routes ALL of this host's traffic through the mesh's advertised exit node (full tunnel).
  -n, --dry-run     print what would happen; make no changes and need no root
      --remove      stop/disable/remove the LaunchDaemon (add --purge-data to also delete secrets/state)
      --purge-data  with --remove: delete /etc/idnet and client state under ~/.config/idnet too
  -h, --help        show this help

Examples:
  sudo scripts/install-service-macos.sh --config 'http://vps.example.com:8787/join/AbC…'
  sudo scripts/install-service-macos.sh --config /etc/idnet/office.json
  sudo scripts/install-service-macos.sh --remove
USAGE
}

# ---- argument parsing ------------------------------------------------------------------
[[ $# -gt 0 ]] || { usage; exit 2; }
while [[ $# -gt 0 ]]; do
  case "$1" in
    --config)     CONFIG="$2"; shift 2 ;;
    --bin)        BIN="$2"; shift 2 ;;
    --prefix)     PREFIX="$2"; shift 2 ;;
    --web)        if [[ "${2:-}" == off ]]; then WEB_PORT=off; shift 2; elif [[ "${2:-}" =~ ^[0-9]+$ ]]; then WEB_PORT="$2"; shift 2; else shift; fi ;;
    --web-host)   WEB_HOST="$2"; shift 2 ;;
    --web-token)  WEB_TOKEN="$2"; shift 2 ;;
    --stealth)    STEALTH=true; shift ;;
    --exit-node)  EXIT_NODE=true; shift ;;
    -n|--dry-run) DRY_RUN=true; shift ;;
    --remove)     REMOVE=true; shift ;;
    --purge-data) PURGE_DATA=true; shift ;;
    -h|--help)    usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

run() { if $DRY_RUN; then echo "+ $*"; else "$@"; fi; }   # guarded argv command

require_root() { [[ "$(id -u)" == "0" ]] || { echo "error: must run as root (use sudo), or --dry-run to preview." >&2; exit 1; }; }
[[ "$DRY_RUN" == true ]] || require_root

# ---- remove path -----------------------------------------------------------------------
if $REMOVE; then
  echo "== removing ${UNIT} LaunchDaemon =="
  launchctl_stop() {
    if launchctl bootout "system/$UNIT" 2>/dev/null; then return 0; fi
    launchctl bootout "$PLIST" 2>/dev/null || launchctl unload "$PLIST" 2>/dev/null || true
  }
  if $DRY_RUN; then echo "+ launchctl bootout system/$UNIT"; else launchctl_stop || true; fi
  run rm -f "$PLIST"
  if $PURGE_DATA; then
    echo "--purge-data: deleting /etc/idnet and client state under /var/root/.config/idnet"
    run rm -rf /etc/idnet /var/root/.config/idnet
  else
    echo "(kept /etc/idnet and /var/root/.config/idnet — pass --purge-data to delete them)"
  fi
  echo "removed."
  exit 0
fi

[[ -n "$CONFIG" ]] || { echo "error: --config FILE|URL is required (the join link / client config carries the key + PSK)." >&2; usage; exit 2; }

# ---- resolve the binary (osx-arm64 only) ------------------------------------------------
ARCH="$(uname -m)"
case "$ARCH" in
  arm64|aarch64) : ;;
  *) echo "error: idnet-client-mac is built for osx-arm64 only (this Mac reports '$ARCH')." >&2; exit 1 ;;
esac
if [[ -z "$BIN" ]]; then
  repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
  for candidate in "./artifacts/idnet-client-mac" "$repo_root/artifacts/idnet-client-mac"; do [[ -f "$candidate" ]] && { BIN="$candidate"; break; }; done
fi
if [[ ! -f "$BIN" ]]; then
  command -v dotnet >/dev/null || { echo "error: no idnet-client-mac (osx-arm64) binary found and 'dotnet' not present to build one. Run scripts/build.sh or pass --bin PATH." >&2; exit 1; }
  echo "== building idnet (no prebuilt binary) =="
  "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/build.sh" >/dev/null
  BIN="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/artifacts/idnet-client-mac"
  [[ -f "$BIN" ]] || { echo "error: idnet-client-mac not found after build." >&2; exit 1; }
fi

INSTALLED_BIN="$PREFIX/idnet-client-mac"

# ---- program arguments -----------------------------------------------------------------
ARGS=("$INSTALLED_BIN" "--config" "$CONFIG")
$STEALTH && ARGS+=("--stealth")
$EXIT_NODE && ARGS+=("--exit-node")
if [[ "$WEB_PORT" != off ]]; then
  [[ -n "$WEB_PORT" ]] && ARGS+=("--web" "$WEB_PORT") || ARGS+=("--web")
  [[ -n "$WEB_HOST" ]] && ARGS+=("--web-host" "$WEB_HOST")
  [[ -n "$WEB_TOKEN" ]] && ARGS+=("--web-token" "$WEB_TOKEN")
fi

# Exit gateway duty: persist IP forwarding so it survives reboot even before the service starts. macOS has no sysctl.d — /etc/sysctl.conf is read at boot; append rather than clobber (it's a shared system file).
if $EXIT_NODE; then
  echo "-- enabling IPv4 forwarding for exit-gateway duty (/etc/sysctl.conf)"
  if ! $DRY_RUN; then grep -q '^net.inet.ip.forwarding=1' /etc/sysctl.conf 2>/dev/null || printf 'net.inet.ip.forwarding=1\n' >> /etc/sysctl.conf; sysctl -w net.inet.ip.forwarding=1 >/dev/null 2>&1 || true; else echo "+ append /etc/sysctl.conf -> net.inet.ip.forwarding=1"; fi
fi

plist_escape() { local s="$1"; s="${s//&/&amp;}"; s="${s//</&lt;}"; s="${s//>/&gt;}"; s="${s//\"/&quot;}"; printf '%s' "$s"; }

ARGS_XML=""
for a in "${ARGS[@]}"; do ARGS_XML+="    <string>$(plist_escape "$a")</string>"$'\n'; done

# ---- install path ----------------------------------------------------------------------
echo "== installing idnet-client-mac ($UNIT) =="
run mkdir -p "$PREFIX"
if $DRY_RUN; then echo "+ install -m 0755 '$BIN' '$INSTALLED_BIN'"; else install -m 0755 "$BIN" "$INSTALLED_BIN"; fi
run mkdir -p /Library/LaunchDaemons

echo "-- writing $PLIST"
PLIST_CONTENT="$(cat <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key>
    <string>$UNIT</string>
    <key>ProgramArguments</key>
    <array>
$(printf '%s' "$ARGS_XML")    </array>
    <key>RunAtLoad</key>
    <true/>
    <key>KeepAlive</key>
    <true/>
    <key>ProcessType</key>
    <string>Background</string>
    <key>ExitTimeOut</key>
    <integer>10</integer>
    <key>StandardOutPath</key>
    <string>/var/log/idnet-client-mac.out.log</string>
    <key>StandardErrorPath</key>
    <string>/var/log/idnet-client-mac.err.log</string>
</dict>
</plist>
EOF
)"
if $DRY_RUN; then printf '%s\n' "$PLIST_CONTENT" | sed 's/^/    /'; else printf '%s\n' "$PLIST_CONTENT" > "$PLIST"; fi
# A root LaunchDaemon runs as root (utun + routes need it); the token is printed to the console log on start.
if ! $DRY_RUN; then chmod 0644 "$PLIST"; chown root:wheel "$PLIST" 2>/dev/null || true; fi

launchctl_start() {
  # Re-running updates the service in place: a daemon left loaded by an earlier install would make both
  # bootstrap and legacy load fail, so unload it first — then re-register with the updated plist + binary.
  if launchctl bootout "system/$UNIT" >/dev/null 2>&1; then echo "-- ${UNIT} was already running — restarting with the new binary/plist"; fi
  # modern (Big Sur+) first, legacy as fallback
  if launchctl bootstrap "system" "$PLIST" 2>/dev/null; then return 0; fi
  launchctl load -w "$PLIST"
}
if $DRY_RUN; then echo "+ launchctl bootstrap system $PLIST"; else launchctl_start; fi

echo "done."
cat <<EOF

  status : launchctl print system/$UNIT   (or: sudo tail -f /var/log/idnet-client-mac.err.log)
  logs   : sudo tail -f /var/log/idnet-client-mac.err.log
  stop   : sudo launchctl bootout system/$UNIT
  remove : sudo $0 --remove
$( [[ "$WEB_PORT" != off ]] && echo "  web ui : the token is printed to /var/log/idnet-client-mac.err.log on start (or pass --web-token)." )
EOF
