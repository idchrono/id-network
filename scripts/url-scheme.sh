#!/usr/bin/env bash
# Register idnet-client-linux as the handler for the idnet:// URL scheme (plan join-links).
#
# After this, the join page's "Open in idnet app" button (idnet://join?url=<config url>) is opened by the
# desktop client: a fresh instance imports + connects like --config <url>; if an instance is already running
# the URL is handed to it over ~/.config/idnet/ctl.sock and the fresh process exits.
#
# It writes ~/.local/share/applications/idnet.desktop (NoDisplay: it never shows up in the app menu), then
# refreshes the desktop database and sets idnet as the x-scheme-handler/idnet default. Re-running updates in
# place. Use --remove to unregister.

set -euo pipefail

APP_ID="idnet.desktop"
APPS_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
APPS_FILE="$APPS_DIR/$APP_ID"
BIN_NAME="idnet-client-linux"
REMOVE=false

usage() { sed -n '2,11p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; cat <<'USAGE'

Options:
  --remove    remove the scheme handler (unregister idnet:// from the desktop)
  -h, --help  show this help
USAGE
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --remove)   REMOVE=true; shift ;;
    -h|--help)  usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

MIMEAPPS="${XDG_CONFIG_HOME:-$HOME/.config}/mimeapps.list"

if $REMOVE; then
  echo "== removing the idnet:// scheme handler =="
  rm -f "$APPS_FILE"
  # drop our entry from the xdg-mime default (xdg-mime has no "unset"; the list is a plain ini file)
  if [[ -f "$MIMEAPPS" ]] && grep -q "^x-scheme-handler/idnet=$APP_ID$" "$MIMEAPPS"; then
    sed -i "\|^x-scheme-handler/idnet=$APP_ID$|d" "$MIMEAPPS"
  fi
  command -v update-desktop-database >/dev/null && update-desktop-database "$APPS_DIR" 2>/dev/null || true
  echo "removed."
  exit 0
fi

# Resolve the binary: PATH first, then the repo's artifacts (a local checkout install).
BIN="$(command -v "$BIN_NAME" 2>/dev/null || true)"
if [[ -z "$BIN" ]]; then
  repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
  [[ -f "$repo_root/artifacts/$BIN_NAME" ]] && BIN="$repo_root/artifacts/$BIN_NAME"
fi
[[ -n "$BIN" && -x "$BIN" ]] || {
  echo "error: '$BIN_NAME' not found in PATH or ./artifacts — build it with scripts/build.sh," >&2
  echo "       install it via sudo scripts/install-service-linux.sh desktop, or put the binary in PATH; then re-run." >&2
  exit 1
}

echo "== registering the idnet:// URL scheme (bin: $BIN) =="
mkdir -p "$APPS_DIR"
cat > "$APPS_FILE" <<EOF
[Desktop Entry]
Type=Application
Name=idnet
Comment=idnet mesh client — one-time join link handler
Exec=$BIN %u
MimeType=x-scheme-handler/idnet;
NoDisplay=true
Terminal=false
EOF
echo "-- wrote $APPS_FILE"

if command -v update-desktop-database >/dev/null; then
  update-desktop-database "$APPS_DIR" 2>/dev/null || echo "warning: update-desktop-database failed (some desktops refresh on their own)"
fi
xdg-mime default "$APP_ID" x-scheme-handler/idnet 2>/dev/null || {
  echo "warning: xdg-mime is not available — the desktop may still ask which app to use for idnet:// links." >&2
}

echo "done."
cat <<EOF

  check  : xdg-mime query default x-scheme-handler/idnet   (should print $APP_ID)
  try    : open a server join link in a browser -> "Open in idnet app"
  remove : $0 --remove
EOF
