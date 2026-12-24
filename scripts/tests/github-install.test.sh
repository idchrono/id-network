#!/usr/bin/env bash
# Test for the static GitHub Release install bootstraps install/install.sh, install/install-server.sh and
# install/install-openwrt.sh (spec #386).
#
#   bash scripts/tests/github-install.test.sh
#
# Each script is run with a PATH made of fake uname/id/curl/sha256sum/ip/iptables tools plus a manifest/artifact fixture;
# the artifact is a tiny script that records how it was invoked. The assertions cover the whole contract: choosing the
# platform entry from the official manifest, forwarding caller arguments after `sh -s --`, refusing unsupported
# hosts/arches, missing platforms, non-root runs, malformed/unfetchable manifests, non-https URLs and checksum
# mismatches before executing anything, plus OpenWrt's host/dependency checks against the test-root seam.
# Prints PASS/FAIL per check; exits non-zero when any check fails.

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
INSTALL_SH="$REPO_ROOT/install/install.sh"
INSTALL_SERVER_SH="$REPO_ROOT/install/install-server.sh"
INSTALL_OPENWRT_SH="$REPO_ROOT/install/install-openwrt.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
REAL_SHA256SUM="$(command -v sha256sum)"
SH_BIN="$(command -v sh)"
# shellcheck disable=SC2034 # read by the install.sh checks' eval strings below — shellcheck does not scan eval'd text
MANIFEST_URL='https://github.com/idchrono/id-network/releases/latest/download/manifest.json'
# shellcheck disable=SC2034 # read by the install.sh checks' eval strings below — shellcheck does not scan eval'd text
RELEASES_URL='https://github.com/idchrono/id-network/releases/latest'
VERSION='2026.12.01.120000'

FAILS=0
CASE=0
MARKER=""
CALLS=""
OUT=""
ERR=""
RC=0

pass() { echo "PASS  $*"; }
fail() { echo "FAIL  $*"; FAILS=$((FAILS + 1)); }
check() { if eval "$2"; then pass "$1"; else fail "$1"; fi; }
out_has() { printf '%s' "$OUT" | grep -q -- "$1"; }
err_has() { printf '%s' "$ERR" | grep -q -- "$1"; }
marker_has() { grep -qx -- "$1" "$MARKER"; }
calls_has() { grep -qx -- "$1" "$CALLS"; }
calls_count() { wc -l < "$CALLS" | tr -d ' '; }
marker_empty() { [ ! -s "$MARKER" ]; }

# ---- artifact fixture -----------------------------------------------------------------------
ARTIFACT="$WORK/idnet-artifact"
cat > "$ARTIFACT" <<'SH'
#!/bin/sh
printf '%s\n' "$*" >> "${MARKER:?}"
exit 0
SH
chmod +x "$ARTIFACT"
ARTIFACT_HASH="$("$REAL_SHA256SUM" "$ARTIFACT" | cut -d' ' -f1)"

# ---- minimal system PATH (everything the bootstraps call except the fakes) -------------------
SYSDIR="$WORK/sysbin"
mkdir -p "$SYSDIR" "$WORK/tmp"
for tool in sh awk sed tr cut mktemp rm chmod cp cat; do
  src="$(command -v "$tool")"
  ln -s "$src" "$SYSDIR/$tool"
done

# ---- fake tools -----------------------------------------------------------------------------
FAKE_ALL="$WORK/fakes"
mkdir -p "$FAKE_ALL"
cat > "$FAKE_ALL/uname" <<'SH'
#!/bin/sh
case "${1:-}" in
  -s) echo "${FAKE_OS:-Linux}" ;;
  -m) echo "${FAKE_ARCH:-x86_64}" ;;
  *)  echo unknown ;;
esac
SH
cat > "$FAKE_ALL/id" <<'SH'
#!/bin/sh
echo "${FAKE_UID:-0}"
SH
cat > "$FAKE_ALL/sha256sum" <<'SH'
#!/bin/sh
echo "${FAKE_HASH:?}  $1"
SH
cat > "$FAKE_ALL/curl" <<'SH'
#!/bin/sh
out=""
url=""
while [ $# -gt 0 ]; do
  case "$1" in
    -o) out="$2"; shift 2 ;;
    --connect-timeout) shift 2 ;;
    -*) shift ;;
    *) url="$1"; shift ;;
  esac
done
[ -n "$out" ] || { echo "fake curl: no -o" >&2; exit 2; }
[ -z "${FAKE_CURL_LOG:-}" ] || printf '%s\n' "$url" >> "$FAKE_CURL_LOG"
case "$url" in
  */manifest.json)
    if [ "${FAKE_MANIFEST_MODE:-ok}" = "fail" ]; then
      echo "curl: (22) The requested URL returned error: 404" >&2
      exit 22
    fi
    cp "${FAKE_MANIFEST:?}" "$out"
    ;;
  *)
    if [ "${FAKE_ARTIFACT_MODE:-ok}" = "fail" ]; then
      echo "curl: (22) The requested URL returned error: 404" >&2
      exit 22
    fi
    cp "${FAKE_ARTIFACT:?}" "$out"
    ;;
esac
SH
cat > "$FAKE_ALL/ip" <<'SH'
#!/bin/sh
case "${1:-}" in
  -V|--version)
    case "${FAKE_IP_KIND:-ok}" in
      busybox) echo "BusyBox v1.36.0 (2024-01-01) multi-call binary" ;;
      *)       echo "ip utility, iproute2-6.1.0" ;;
    esac
    ;;
  *) echo "fake ip" ;;
esac
SH
cat > "$FAKE_ALL/iptables" <<'SH'
#!/bin/sh
case "${1:-}" in
  --version)
    case "${FAKE_IPTABLES_KIND:-ok}" in
      legacy) echo "iptables v1.8.7 (legacy)" ;;
      *)      echo "iptables v1.8.7 (nf_tables)" ;;
    esac
    ;;
  *) echo "fake iptables" ;;
esac
SH
chmod +x "$FAKE_ALL"/*

make_fakes_without() { # $1 = output dir, rest = excluded fake names
  local dir="$1"; shift
  local f base ex skip
  mkdir -p "$dir"
  for f in "$FAKE_ALL"/*; do
    base="$(basename "$f")"
    skip=0
    for ex in "$@"; do
      [ "$base" = "$ex" ] && skip=1
    done
    [ "$skip" -eq 0 ] && cp "$f" "$dir/$base"
  done
}
FAKE_NO_IP="$WORK/fakes-no-ip"
FAKE_NO_IPTABLES="$WORK/fakes-no-iptables"
make_fakes_without "$FAKE_NO_IP" ip
make_fakes_without "$FAKE_NO_IPTABLES" iptables

# ---- manifest fixtures ----------------------------------------------------------------------
MAIN_MANIFEST="$WORK/manifest.json"
# The current official release shape (spec #378/#386/#394): no linux-arm64, no server-linux-arm64 and no openwrt-x64.
cat > "$MAIN_MANIFEST" <<EOF
{"latest":"$VERSION","versions":[{"version":"$VERSION","artifacts":[
{"platform":"linux-x64","file":"idnet-client-linux-x64","sha256":"$ARTIFACT_HASH","size":123,"url":"https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-client-linux-x64"},
{"platform":"osx-arm64","file":"idnet-client-mac","sha256":"$ARTIFACT_HASH","size":123,"url":"https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-client-mac"},
{"platform":"win-x64","file":"idnet-client-win.exe","sha256":"$ARTIFACT_HASH","size":123,"url":"https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-client-win.exe"},
{"platform":"android","file":"idnet-client-android.apk","sha256":"$ARTIFACT_HASH","size":123,"url":"https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-client-android.apk"},
{"platform":"openwrt-arm64","file":"idnet-client-openwrt-arm64","sha256":"$ARTIFACT_HASH","size":123,"url":"https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-client-openwrt-arm64"},
{"platform":"server-linux-x64","file":"idnet-server-linux-x64","sha256":"$ARTIFACT_HASH","size":123,"url":"https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-server-linux-x64"}
]}]}
EOF

single_artifact_manifest() { # $1 out, $2 platform, $3 file, [$4 scheme = https]
  local scheme="${4:-https}"
  cat > "$1" <<EOF
{"latest":"$VERSION","versions":[{"version":"$VERSION","artifacts":[{"platform":"$2","file":"$3","sha256":"$ARTIFACT_HASH","size":123,"url":"$scheme://github.com/idchrono/id-network/releases/download/$VERSION/$3"}]}]}
EOF
}

BAD_MANIFEST="$WORK/bad.json"
printf '{"latest":"%s","versions":[{"version":' "$VERSION" > "$BAD_MANIFEST"

HTTP_MANIFEST="$WORK/http.json"
single_artifact_manifest "$HTTP_MANIFEST" linux-x64 idnet-client-linux-x64 http

SERVER_ARM64_MANIFEST="$WORK/server-arm64.json"
single_artifact_manifest "$SERVER_ARM64_MANIFEST" server-linux-arm64 idnet-server-linux-arm64

SERVER_X64_ONLY_MANIFEST="$WORK/server-x64-only.json"
single_artifact_manifest "$SERVER_X64_ONLY_MANIFEST" server-linux-x64 idnet-server-linux-x64

NO_SERVER_MANIFEST="$WORK/no-server.json"
single_artifact_manifest "$NO_SERVER_MANIFEST" linux-x64 idnet-client-linux-x64

OPENWRT_ARM64_ONLY_MANIFEST="$WORK/openwrt-arm64-only.json"
single_artifact_manifest "$OPENWRT_ARM64_ONLY_MANIFEST" openwrt-arm64 idnet-client-openwrt-arm64

OPENWRT_HTTP_MANIFEST="$WORK/openwrt-http.json"
single_artifact_manifest "$OPENWRT_HTTP_MANIFEST" openwrt-arm64 idnet-client-openwrt-arm64 http

OPENWRT_NO_ARM64_MANIFEST="$WORK/openwrt-no-arm64.json"
single_artifact_manifest "$OPENWRT_NO_ARM64_MANIFEST" linux-x64 idnet-client-linux-x64

MALFORMED_SHA_MANIFEST="$WORK/malformed-sha.json"
cat > "$MALFORMED_SHA_MANIFEST" <<EOF
{"latest":"$VERSION","versions":[{"version":"$VERSION","artifacts":[{"platform":"linux-x64","file":"idnet-client-linux-x64","sha256":"not-a-sha256","size":123,"url":"https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-client-linux-x64"}]}]}
EOF

# ---- test harness helpers -------------------------------------------------------------------
reset_state() {
  FAKE_OS=Linux
  FAKE_ARCH=x86_64
  FAKE_UID=0
  FAKE_HASH="$ARTIFACT_HASH"
  FAKE_MANIFEST="$MAIN_MANIFEST"
  FAKE_MANIFEST_MODE=ok
  FAKE_ARTIFACT_MODE=ok
  FAKE_IP_KIND=ok
  FAKE_IPTABLES_KIND=ok
  RUN_FAKE_DIR="$FAKE_ALL"
  TEST_ROOT=""
}

new_case() {
  CASE=$((CASE + 1))
  MARKER="$WORK/marker-$CASE"
  : > "$MARKER"
  CALLS="$WORK/calls-$CASE"
  : > "$CALLS"
  reset_state
  OUT=""
  ERR=""
  RC=0
}

run_script() { # $1 = script path, rest = arguments after sh -s --
  local script="$1"
  shift
  rm -f "$WORK/stdout" "$WORK/stderr"
  env -i \
    PATH="$RUN_FAKE_DIR:$SYSDIR" \
    TMPDIR="$WORK/tmp" \
    MARKER="$MARKER" \
    FAKE_OS="$FAKE_OS" \
    FAKE_ARCH="$FAKE_ARCH" \
    FAKE_UID="$FAKE_UID" \
    FAKE_HASH="$FAKE_HASH" \
    FAKE_MANIFEST="$FAKE_MANIFEST" \
    FAKE_MANIFEST_MODE="$FAKE_MANIFEST_MODE" \
    FAKE_ARTIFACT_MODE="$FAKE_ARTIFACT_MODE" \
    FAKE_ARTIFACT="$ARTIFACT" \
    FAKE_CURL_LOG="$CALLS" \
    FAKE_IP_KIND="$FAKE_IP_KIND" \
    FAKE_IPTABLES_KIND="$FAKE_IPTABLES_KIND" \
    IDNET_INSTALL_TEST_ROOT="$TEST_ROOT" \
    "$SH_BIN" -s -- "$@" < "$script" >"$WORK/stdout" 2>"$WORK/stderr"
  # shellcheck disable=SC2034 # RC is the global the checks read in their eval strings
  RC=$?
  OUT="$(cat "$WORK/stdout")"
  ERR="$(cat "$WORK/stderr")"
}

make_openwrt_root() { # $1 = DISTRIB_RELEASE
  TEST_ROOT="$WORK/openwrt-root"
  rm -rf "$TEST_ROOT"
  mkdir -p "$TEST_ROOT/etc/ssl/certs" "$TEST_ROOT/dev/net" "$TEST_ROOT/lib" "$TEST_ROOT/usr/lib"
  printf "DISTRIB_RELEASE='%s'\n" "$1" > "$TEST_ROOT/etc/openwrt_release"
  ln -s /dev/null "$TEST_ROOT/dev/net/tun"
  # OpenWrt's real layout: libstdcpp6 ships /usr/lib/libstdc++.so.6, libgcc1 ships /lib/libgcc_s.so.1.
  : > "$TEST_ROOT/usr/lib/libstdc++.so.6"
  : > "$TEST_ROOT/lib/libgcc_s.so.1"
}

# =============================================================================================
# install.sh — client bootstrap
# =============================================================================================
new_case
run_script "$INSTALL_SH" --join 'https://vpn.example.com/join/abc'
check "install.sh: matching sha256 runs install-service with the caller's arguments" '[ $RC -eq 0 ] && marker_has "install-service --join https://vpn.example.com/join/abc"'
check "install.sh: reports the version and platform from GitHub Releases" 'out_has "installing idnet v$VERSION for linux-x64 from GitHub Releases"'
check "install.sh: fetched the official manifest then the linux-x64 artifact URL" 'calls_has "$MANIFEST_URL" && calls_has "https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-client-linux-x64" && [ "$(calls_count)" -eq 2 ]'

new_case
FAKE_OS=Darwin FAKE_ARCH=arm64
run_script "$INSTALL_SH"
check "install.sh: macOS arm64 selects osx-arm64 and executes install-service" '[ $RC -eq 0 ] && marker_has "install-service" && out_has "for osx-arm64 from GitHub Releases" && calls_has "https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-client-mac"'

new_case
FAKE_OS=Linux FAKE_ARCH=aarch64
run_script "$INSTALL_SH"
check "install.sh: a platform absent from the manifest aborts before artifact download, naming the platform and releases URL" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && calls_has "$MANIFEST_URL" && err_has "linux-arm64" && err_has "$RELEASES_URL"'

new_case
FAKE_OS=FreeBSD FAKE_ARCH=amd64
run_script "$INSTALL_SH"
check "install.sh: an unsupported OS aborts before any download or execution" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "not supported" && err_has "$RELEASES_URL"'

new_case
FAKE_OS=Linux FAKE_ARCH=mips
run_script "$INSTALL_SH"
check "install.sh: an unsupported architecture aborts before any download or execution" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "not supported" && err_has "$RELEASES_URL"'

new_case
FAKE_UID=1000
run_script "$INSTALL_SH"
check "install.sh: a non-root run aborts before downloading anything" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "needs root" && err_has "$RELEASES_URL"'

new_case
FAKE_MANIFEST_MODE=fail
run_script "$INSTALL_SH"
check "install.sh: an unfetchable manifest aborts with cause and releases URL" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "could not fetch" && err_has "$RELEASES_URL"'

new_case
FAKE_MANIFEST="$BAD_MANIFEST"
run_script "$INSTALL_SH"
check "install.sh: a malformed manifest aborts before artifact download" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "malformed" && err_has "$RELEASES_URL"'

new_case
FAKE_ARTIFACT_MODE=fail
run_script "$INSTALL_SH"
check "install.sh: an unfetchable artifact aborts with cause and releases URL" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 2 ] && err_has "could not download" && err_has "$RELEASES_URL"'

new_case
FAKE_MANIFEST="$MALFORMED_SHA_MANIFEST"
run_script "$INSTALL_SH"
check "install.sh: a malformed sha256 in the manifest aborts before artifact download" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "malformed sha256" && err_has "$RELEASES_URL"'

new_case
FAKE_HASH="$(printf '0%.0s' $(seq 1 64))"
run_script "$INSTALL_SH"
check "install.sh: a sha256 mismatch aborts before executing anything" '[ $RC -ne 0 ] && marker_empty && err_has "checksum mismatch" && err_has "$RELEASES_URL"'

new_case
FAKE_MANIFEST="$HTTP_MANIFEST"
run_script "$INSTALL_SH"
check "install.sh: a non-https artifact URL is refused before downloading it" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "non-https" && err_has "$RELEASES_URL"'

# =============================================================================================
# install-server.sh — server bootstrap
# =============================================================================================
new_case
run_script "$INSTALL_SERVER_SH" --web-port 8787 --dry-run
check "install-server.sh: linux-x64 success hands over to install-service with forwarded flags" '[ $RC -eq 0 ] && marker_has "install-service --web-port 8787 --dry-run"'
check "install-server.sh: reports the server version and platform from GitHub Releases" 'out_has "installing idnet server v$VERSION for server-linux-x64 from GitHub Releases"'
check "install-server.sh: fetched the official manifest then the server-linux-x64 artifact" 'calls_has "$MANIFEST_URL" && calls_has "https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-server-linux-x64" && [ "$(calls_count)" -eq 2 ]'

new_case
FAKE_ARCH=aarch64
FAKE_MANIFEST="$SERVER_ARM64_MANIFEST"
run_script "$INSTALL_SERVER_SH" --dry-run
check "install-server.sh: a future manifest carrying server-linux-arm64 selects it on arm64" '[ $RC -eq 0 ] && marker_has "install-service --dry-run" && out_has "for server-linux-arm64 from GitHub Releases" && calls_has "https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-server-linux-arm64"'

new_case
FAKE_OS=Darwin FAKE_ARCH=arm64
run_script "$INSTALL_SERVER_SH"
check "install-server.sh: a non-Linux host aborts with a manual-install pointer" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "not supported" && err_has "install-service" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=mips
run_script "$INSTALL_SERVER_SH"
check "install-server.sh: an unsupported architecture aborts before any download" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "not supported" && err_has "$RELEASES_URL"'

new_case
FAKE_MANIFEST="$NO_SERVER_MANIFEST"
run_script "$INSTALL_SERVER_SH" --dry-run
check "install-server.sh: a missing server-linux-x64 entry aborts before artifact download" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "server-linux-x64" && err_has "$RELEASES_URL"'

new_case
FAKE_UID=1000
run_script "$INSTALL_SERVER_SH"
check "install-server.sh: a non-root run aborts before downloading anything" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "needs root" && err_has "$RELEASES_URL"'

new_case
FAKE_HASH="$(printf '0%.0s' $(seq 1 64))"
run_script "$INSTALL_SERVER_SH"
check "install-server.sh: a sha256 mismatch aborts before executing anything" '[ $RC -ne 0 ] && marker_empty && err_has "checksum mismatch" && err_has "$RELEASES_URL"'

new_case
FAKE_MANIFEST_MODE=fail
run_script "$INSTALL_SERVER_SH"
check "install-server.sh: an unfetchable manifest aborts with cause and releases URL" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "could not fetch" && err_has "$RELEASES_URL"'

new_case
FAKE_MANIFEST="$BAD_MANIFEST"
run_script "$INSTALL_SERVER_SH"
check "install-server.sh: a malformed manifest aborts before artifact download" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "malformed" && err_has "$RELEASES_URL"'

# =============================================================================================
# install-openwrt.sh — OpenWrt router bootstrap
# =============================================================================================
new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
run_script "$INSTALL_OPENWRT_SH" --join 'https://vpn.example.com/join/abc' --web-host 192.168.1.1
check "install-openwrt.sh: openwrt-arm64 success forwards arguments to install-service" '[ $RC -eq 0 ] && marker_has "install-service --join https://vpn.example.com/join/abc --web-host 192.168.1.1"'
check "install-openwrt.sh: reports version and platform from GitHub Releases" 'out_has "installing idnet v$VERSION for openwrt-arm64 from GitHub Releases"'
check "install-openwrt.sh: fetched the manifest then the openwrt-arm64 artifact" 'calls_has "$MANIFEST_URL" && calls_has "https://github.com/idchrono/id-network/releases/download/$VERSION/idnet-client-openwrt-arm64" && [ "$(calls_count)" -eq 2 ]'

new_case
FAKE_ARCH=x86_64
FAKE_MANIFEST="$OPENWRT_ARM64_ONLY_MANIFEST"
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: an x86_64 router is refused explicitly — arm64-only publish, before any download or marker" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "no longer published" && err_has "arm64 only" && err_has "$RELEASES_URL"'

new_case
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
rm -f "$TEST_ROOT/etc/openwrt_release"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a non-OpenWrt host aborts before downloading or touching state" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "/etc/openwrt_release" && err_has "$RELEASES_URL"'

new_case
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.09.1"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: OpenWrt older than 24.10 aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "24.09.1" && err_has "24.10" && err_has "$RELEASES_URL"'

new_case
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "23.05.4"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: an older OpenWrt release aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "too old" && err_has "24.10" && err_has "$RELEASES_URL"'

new_case
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
printf 'DISTRIB_ID=OpenWrt\n' > "$TEST_ROOT/etc/openwrt_release"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a missing DISTRIB_RELEASE aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "could not read an OpenWrt release number" && err_has "$RELEASES_URL"'

new_case
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root ""
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: an empty DISTRIB_RELEASE aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "could not read an OpenWrt release number" && err_has "$RELEASES_URL"'

new_case
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24."
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a malformed DISTRIB_RELEASE (24.) aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "could not read an OpenWrt release number" && err_has "$RELEASES_URL"'

new_case
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a DISTRIB_RELEASE with no minor aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "could not read an OpenWrt release number" && err_has "$RELEASES_URL"'

new_case
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.x"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a non-numeric DISTRIB_RELEASE aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "could not read an OpenWrt release number" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=mipsel
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: an unsupported router architecture aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "not supported" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
FAKE_UID=1000
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a non-root run aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "needs root" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
RUN_FAKE_DIR="$FAKE_NO_IP"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: missing ip-full aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "ip-full" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
FAKE_IP_KIND=busybox
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: busybox ip is refused before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "iproute2" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
RUN_FAKE_DIR="$FAKE_NO_IPTABLES"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: missing iptables-nft aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "iptables-nft" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
FAKE_IPTABLES_KIND=legacy
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a legacy iptables backend is refused before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "nft backend" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
rm -f "$TEST_ROOT/dev/net/tun"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a missing TUN device aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "TUN device" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
rm -rf "$TEST_ROOT/etc/ssl/certs"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: missing ca-bundle aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "ca-bundle" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
rm -f "$TEST_ROOT/usr/lib/libstdc++.so.6"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: missing libstdcpp6 aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "opkg install libstdcpp6 — see" && ! err_has "libgcc1" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
rm -f "$TEST_ROOT/lib/libgcc_s.so.1"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: missing libgcc1 aborts before downloading" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "opkg install libgcc1 — see" && ! err_has "libstdcpp6" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
rm -f "$TEST_ROOT/usr/lib/libstdc++.so.6" "$TEST_ROOT/lib/libgcc_s.so.1"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: both C++ runtime packages missing are named together" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 0 ] && err_has "opkg install libstdcpp6 libgcc1" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
mv "$TEST_ROOT/lib/libgcc_s.so.1" "$TEST_ROOT/usr/lib/libgcc_s.so.1"
mv "$TEST_ROOT/usr/lib/libstdc++.so.6" "$TEST_ROOT/lib/libstdc++.so.6"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: the C++ runtime is accepted from either /lib or /usr/lib" '[ $RC -eq 0 ] && ! err_has "libstdcpp6" && ! err_has "libgcc1"'

new_case
FAKE_ARCH=aarch64
FAKE_MANIFEST="$OPENWRT_NO_ARM64_MANIFEST"
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a missing openwrt-arm64 manifest entry aborts before artifact download" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "openwrt-arm64" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
FAKE_MANIFEST="$OPENWRT_HTTP_MANIFEST"
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a non-https artifact URL is refused before downloading it" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "non-https" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
FAKE_HASH="$(printf '0%.0s' $(seq 1 64))"
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a sha256 mismatch aborts before executing anything" '[ $RC -ne 0 ] && marker_empty && err_has "checksum mismatch" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
FAKE_MANIFEST_MODE=fail
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: an unfetchable manifest aborts with cause and releases URL" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "could not fetch" && err_has "$RELEASES_URL"'

new_case
FAKE_ARCH=aarch64
FAKE_MANIFEST="$BAD_MANIFEST"
TEST_ROOT="$WORK/openwrt-root"
make_openwrt_root "24.10.0"
run_script "$INSTALL_OPENWRT_SH"
check "install-openwrt.sh: a malformed manifest aborts before artifact download" '[ $RC -ne 0 ] && marker_empty && [ "$(calls_count)" -eq 1 ] && err_has "malformed" && err_has "$RELEASES_URL"'

echo
if [ "$FAILS" -eq 0 ]; then
  echo "all GitHub install checks passed ($CASE cases)"
  exit 0
fi

echo "$FAILS check(s) failed"
exit 1
