#!/bin/sh
# idnet client GitHub Release installer (spec #386) — self-contained, safe to pipe to `sh`.
#
#   curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install.sh | sudo sh
#   ... | sudo sh -s -- --join 'https://<server>/join/<token>'   # enrol straight away
#
# Reads the official signed release manifest (GitHub Releases, stable channel — releases/latest skips prereleases),
# picks the artifact for this machine's platform, downloads and SHA-256 verifies it, then hands over to the client's
# own `install-service` (systemd unit, LaunchDaemon or Windows service + restart). Re-running the command updates the
# client in place.
set -eu

MANIFEST_URL='https://github.com/idchrono/id-network/releases/latest/download/manifest.json'
RELEASES_URL='https://github.com/idchrono/id-network/releases/latest'

fail() {
    printf 'error: %s — see %s\n' "$*" "$RELEASES_URL" >&2
    exit 1
}

PLATFORM=''
case "$(uname -s 2>/dev/null || echo unknown)" in
    Linux*)
        case "$(uname -m 2>/dev/null || echo unknown)" in
            x86_64|amd64) PLATFORM='linux-x64' ;;
            aarch64|arm64) PLATFORM='linux-arm64' ;;
        esac
        ;;
    Darwin*)
        case "$(uname -m 2>/dev/null || echo unknown)" in
            arm64|aarch64) PLATFORM='osx-arm64' ;;
        esac
        ;;
esac

if [ -z "$PLATFORM" ]; then
    fail "this machine's OS/architecture is not supported by idnet's GitHub Release installer — download a build manually."
fi

if [ "$(id -u)" != '0' ]; then
    fail "installing idnet needs root — re-run this command with sudo."
fi

if ! command -v curl >/dev/null 2>&1 && ! command -v wget >/dev/null 2>&1; then
    fail "neither curl nor wget is available to download from GitHub Releases."
fi

fetch() { # $1 = url, $2 = output path
    if command -v curl >/dev/null 2>&1; then
        curl -fsSL --connect-timeout 30 -o "$2" "$1"
    else
        wget -qO "$2" "$1"
    fi
}

MANIFEST_TMP="$(mktemp "${TMPDIR:-/tmp}/idnet-manifest.XXXXXX")"
TMP="$(mktemp "${TMPDIR:-/tmp}/idnet-client.XXXXXX")"
trap 'rm -f "$MANIFEST_TMP" "$TMP"' EXIT HUP INT TERM

if ! fetch "$MANIFEST_URL" "$MANIFEST_TMP"; then
    fail "could not fetch the official release manifest from $MANIFEST_URL — check your connection."
fi

# Parse the canonical manifest JSON with POSIX awk only: latest release stamp, then the artifact object for this
# platform inside that version's artifacts array. Exit codes tell the caller why parsing failed.
PARSED=''
PARSE_RC=0
PARSED="$(awk -v want="$PLATFORM" '
    { buf = buf $0 "\n" }
    END {
        gsub(/\r/, "", buf)
        if (!match(buf, /"latest"[ \t]*:[ \t]*"[^"]*"/)) exit 2
        tok = substr(buf, RSTART, RLENGTH)
        sub(/^"latest"[ \t]*:[ \t]*"/, "", tok)
        sub(/"$/, "", tok)
        latest = tok
        if (latest == "") exit 2

        pat = "\"version\"[ \t]*:[ \t]*\"" latest "\""
        if (!match(buf, pat)) exit 3
        rest = substr(buf, RSTART)
        if (!match(rest, /"artifacts"[ \t]*:[ \t]*\[/)) exit 2
        rest = substr(rest, RSTART)
        end = index(rest, "]")
        if (end == 0) exit 2
        artifacts = substr(rest, 1, end - 1)

        marker = "\"platform\"[ \t]*:[ \t]*\"" want "\""
        if (!match(artifacts, marker)) exit 4
        before = substr(artifacts, 1, RSTART - 1)
        p = 0
        obj_start = 0
        while (1) {
            q = index(substr(before, p + 1), "{")
            if (q == 0) break
            p = p + q
            obj_start = p
        }
        closerel = index(substr(artifacts, RSTART), "}")
        if (obj_start == 0 || closerel == 0) exit 2
        obj = substr(artifacts, obj_start, (RSTART + closerel - 1) - obj_start + 1)

        url = field(obj, "url")
        sha = field(obj, "sha256")
        file = field(obj, "file")
        printf "VERSION=%s\nURL=%s\nSHA256=%s\nFILE=%s\n", latest, url, sha, file
    }
    function field(obj, name,    pat, tok) {
        pat = "\"" name "\"[ \t]*:[ \t]*\"[^\"]*\""
        if (!match(obj, pat)) return ""
        tok = substr(obj, RSTART, RLENGTH)
        sub("^\"" name "\"[ \t]*:[ \t]*\"", "", tok)
        sub(/"$/, "", tok)
        return tok
    }
' "$MANIFEST_TMP")" || PARSE_RC=$?

case "$PARSE_RC" in
    0) ;;
    4) fail "no idnet client artifact for $PLATFORM in the latest release manifest — download a build manually." ;;
    3) fail "malformed release manifest from $MANIFEST_URL: the latest release entry is missing." ;;
    *) fail "malformed release manifest from $MANIFEST_URL." ;;
esac

VERSION=''
URL=''
SHA256=''
FILE=''
while IFS='=' read -r key value; do
    case "$key" in
        VERSION) VERSION="$value" ;;
        URL) URL="$value" ;;
        SHA256) SHA256="$value" ;;
        FILE) FILE="$value" ;;
    esac
done <<EOF
$PARSED
EOF

if [ -z "$VERSION" ] || [ -z "$URL" ] || [ -z "$SHA256" ] || [ -z "$FILE" ]; then
    fail "malformed release manifest from $MANIFEST_URL: the $PLATFORM artifact is missing its url, file or sha256."
fi

case "$URL" in
    https://*) ;;
    *) fail "refusing to download $PLATFORM from a non-https URL ($URL)." ;;
esac

SHA256="$(printf '%s' "$SHA256" | tr 'A-F' 'a-f')"
case "$SHA256" in
    *[!0-9a-f]*|'') fail "malformed sha256 for $PLATFORM in the release manifest." ;;
esac
if [ "${#SHA256}" -ne 64 ]; then
    fail "malformed sha256 for $PLATFORM in the release manifest."
fi

echo "installing idnet v$VERSION for $PLATFORM from GitHub Releases"
if ! fetch "$URL" "$TMP"; then
    fail "could not download $URL — check your connection."
fi

if command -v sha256sum >/dev/null 2>&1; then
    ACTUAL="$(sha256sum "$TMP" | cut -d' ' -f1)"
elif command -v shasum >/dev/null 2>&1; then
    ACTUAL="$(shasum -a 256 "$TMP" | cut -d' ' -f1)"
else
    fail "neither sha256sum nor shasum is available to verify the download."
fi
ACTUAL="$(printf '%s' "$ACTUAL" | tr 'A-F' 'a-f')"

if [ "$ACTUAL" != "$SHA256" ]; then
    fail "checksum mismatch for $URL (expected $SHA256, got $ACTUAL) — nothing was installed."
fi

chmod 0755 "$TMP"
# Not `exec`: the EXIT trap above must still remove the downloaded file after install-service returns.
"$TMP" install-service "$@"
