#!/bin/sh
# idnet OpenWrt client GitHub Release installer (spec #386) — self-contained, safe to pipe to `sh`.
#
#   curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-openwrt.sh | sh
#   ... | sh -s -- --join 'https://<server>/join/<token>' --web-host 192.168.1.1
#
# Reads the official signed release manifest (GitHub Releases, stable channel — releases/latest skips prereleases),
# checks the router (OpenWrt 24.10+, aarch64, root, ip-full/iproute2, iptables-nft, TUN, ca-bundle and the .NET
# runtime libraries) BEFORE any download or host change, picks the artifact for this router, downloads and SHA-256
# verifies it, then hands over to the client's own `install-service` (procd init + UCI lifecycle section + start).
# Re-running the command updates the client in place. Every refusal happens before host state changes — never a
# silent half-install.
set -eu

MANIFEST_URL='https://github.com/idchrono/id-network/releases/latest/download/manifest.json'
RELEASES_URL='https://github.com/idchrono/id-network/releases/latest'

# Test-only seam: an empty value means the real host root; a directory prefix lets the shell test exercise the
# absolute host probes (/etc/openwrt_release, /dev/net/tun, /etc/ssl/certs, /usr/lib/...) against a fixture tree.
TEST_ROOT="${IDNET_INSTALL_TEST_ROOT:-}"
TEST_ROOT="${TEST_ROOT%/}"

fail() {
    printf 'error: %s — see %s\n' "$*" "$RELEASES_URL" >&2
    exit 1
}

# ---- OpenWrt floor: 24.10+ (firewall4/nftables), refused with an actionable message before anything is touched ----
if [ ! -f "${TEST_ROOT}/etc/openwrt_release" ]; then
    fail "this is not an OpenWrt router (/etc/openwrt_release is missing) — idnet-client-openwrt targets OpenWrt 24.10+ on powerful aarch64 hardware only."
fi

DISTRIB_RELEASE=''
. "${TEST_ROOT}/etc/openwrt_release" || fail "could not read /etc/openwrt_release."
REL_BAD=''
case "$DISTRIB_RELEASE" in
    *.*) ;;
    *) REL_BAD=1 ;;
esac
REL_MAJOR="${DISTRIB_RELEASE%%.*}"
REL_REST="${DISTRIB_RELEASE#*.}"
REL_MINOR="${REL_REST%%.*}"
case "$REL_MAJOR" in
    ''|*[!0-9]*) REL_BAD=1 ;;
esac
case "$REL_MINOR" in
    ''|*[!0-9]*) REL_BAD=1 ;;
esac
if [ -n "$REL_BAD" ]; then
    fail "could not read an OpenWrt release number from /etc/openwrt_release (DISTRIB_RELEASE='$DISTRIB_RELEASE') — idnet-client-openwrt needs OpenWrt 24.10+; upgrade the router to a stable release first."
fi
if [ "$REL_MAJOR" -lt 24 ] || { [ "$REL_MAJOR" -eq 24 ] && [ "$REL_MINOR" -lt 10 ]; }; then
    fail "OpenWrt $DISTRIB_RELEASE is too old — idnet-client-openwrt needs OpenWrt 24.10+ (mature firewall4/nftables). Upgrade the router first; nothing was installed."
fi

# ---- hardware: powerful aarch64 only (no x86_64, no MIPS, no small-flash targets) --------------------------------
case "$(uname -m 2>/dev/null || echo unknown)" in
    aarch64|arm64) PLATFORM='openwrt-arm64' ;;
    x86_64|amd64)
        fail "this router is x86_64 — x86_64 targets are no longer published, arm64 only. Use an aarch64 router; nothing was installed."
        ;;
    *)
        fail "this router's architecture ($(uname -m 2>/dev/null || echo unknown)) is not supported — idnet-client-openwrt targets powerful aarch64 hardware only (>=256 MB RAM, flash/extroot for the ~100 MB install)."
        ;;
esac

# ---- root + dependencies: verified before any download or host state change -------------------------------------
if [ "$(id -u)" != '0' ]; then
    fail "installing the idnet client needs root — re-run this command as root."
fi

if ! command -v ip >/dev/null 2>&1; then
    fail "ip-full is required (busybox ip lacks full policy-routing support) — opkg update && opkg install ip-full"
fi
case "$(ip -V 2>/dev/null || echo unknown)" in
    *iproute2*) ;;
    *)
        fail "the 'ip' tool must be iproute2 (ip-full), not busybox — opkg update && opkg install ip-full"
        ;;
esac

if ! command -v iptables >/dev/null 2>&1; then
    fail "iptables-nft is required — opkg update && opkg install iptables-nft kmod-nft-nat"
fi
case "$(iptables --version 2>/dev/null || echo unknown)" in
    *nf_tables*) ;;
    *)
        fail "iptables must use the nft backend — opkg update && opkg install iptables-nft kmod-nft-nat"
        ;;
esac

if [ ! -c "${TEST_ROOT}/dev/net/tun" ]; then
    fail "the TUN device is missing — opkg update && opkg install kmod-tun"
fi

if [ ! -d "${TEST_ROOT}/etc/ssl/certs" ]; then
    fail "ca-bundle is required for the https download — opkg update && opkg install ca-bundle"
fi

# The .NET musl apphost links the C++ runtime — without it the binary cannot start. OpenWrt's packages split the
# two across the loader's search path: libgcc1 ships /lib/libgcc_s.so.1, libstdcpp6 ships /usr/lib/libstdc++.so.6,
# so each is probed in both directories and only the packages actually missing are named.
has_lib() {
    [ -e "${TEST_ROOT}/lib/$1" ] || [ -e "${TEST_ROOT}/usr/lib/$1" ]
}
MISSING_LIBS=''
has_lib libstdc++.so.6 || MISSING_LIBS='libstdcpp6'
has_lib libgcc_s.so.1 || MISSING_LIBS="${MISSING_LIBS:+$MISSING_LIBS }libgcc1"
if [ -n "$MISSING_LIBS" ]; then
    fail "the .NET runtime needs $MISSING_LIBS (not found in /lib or /usr/lib) — opkg update && opkg install $MISSING_LIBS"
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
    4) fail "no idnet OpenWrt client artifact for $PLATFORM in the latest release manifest — download a build manually." ;;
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
