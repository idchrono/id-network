#!/usr/bin/env bash
# Test for scripts/open-firewall.sh — the target-side default-deny firewall setup, run on the
# server host over ssh stdin: ssh root@host 'sh -s -- --tcp 7443 --udp 7443' < scripts/open-firewall.sh
#
#   bash scripts/tests/open-firewall.test.sh
#
# No real firewall is touched: every case runs the script with PATH pointing ONLY at a temp dir of
# fake `ufw` / `firewall-cmd` / `sudo` / `id` executables (#!/bin/sh scripts that append their argv
# to a log), and IDNET_SYSFS_NET pointing at a temp dir standing in for /sys/class/net. The
# assertions run on the logged command sequence. Runs under Linux bash and Git Bash on Windows.
# Prints PASS/FAIL per check; exits non-zero when any check fails.

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SUT="$REPO_ROOT/scripts/open-firewall.sh"
SH="$(command -v sh)"                   # resolved before PATH is narrowed to the fakes
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
unset SSH_CONNECTION                    # the test may itself run over ssh; cases set it explicitly

FAILS=0
CASE_NO=0

# ---- per-case knobs (reset by new_case) ------------------------------------------------
CASE_TOOLS=""      # fake executables to put on PATH
CASE_TUNS=""       # fake idnetE* interfaces under IDNET_SYSFS_NET
CASE_SSHCONN=""    # SSH_CONNECTION value (new_case defaults it to a port-22 session); empty = unset
CASE_UID=0         # what the fake `id -u` prints
CASE_FAIL=""       # a fake call ("ufw allow 22/tcp", ...) whose prefix makes the fake exit 1
LOG="" OUT="" ERR="" RC=0

new_case() { CASE_TOOLS="ufw id"; CASE_TUNS=""; CASE_SSHCONN="203.0.113.9 51000 198.51.100.7 22"; CASE_UID=0; CASE_FAIL=""; }

# make_fake DIR NAME — a #!/bin/sh fake that logs "NAME argv..." to $FAKE_LOG (builtins only:
# PATH holds nothing but the fakes). The fake `id` also prints $FAKE_UID.
make_fake() {
  local f="$1/$2"
  {
    printf '#!/bin/sh\n'
    printf 'echo "%s $*" >> "$FAKE_LOG"\n' "$2"
    printf 'if [ -n "${FAKE_FAIL:-}" ]; then case "%s $*" in "$FAKE_FAIL"*) exit 1 ;; esac; fi\n' "$2"
    if [[ "$2" == id ]]; then printf 'echo "${FAKE_UID:-0}"\n'; fi
  } > "$f"
  chmod +x "$f"
}

# run_sut ARGS... — run the script under test in a fresh sandbox; sets LOG/OUT/ERR/RC.
run_sut() {
  CASE_NO=$((CASE_NO + 1))
  local d="$WORK/case$CASE_NO" t
  mkdir -p "$d/bin" "$d/net"
  for t in $CASE_TOOLS; do make_fake "$d/bin" "$t"; done
  for t in $CASE_TUNS; do mkdir -p "$d/net/$t"; done
  LOG="$d/log" OUT="$d/out" ERR="$d/err"
  : > "$LOG"
  if [[ -n "$CASE_SSHCONN" ]]; then
    SSH_CONNECTION="$CASE_SSHCONN" PATH="$d/bin" FAKE_LOG="$LOG" FAKE_UID="$CASE_UID" FAKE_FAIL="$CASE_FAIL" \
      IDNET_SYSFS_NET="$d/net" "$SH" "$SUT" "$@" > "$OUT" 2> "$ERR"
  else
    PATH="$d/bin" FAKE_LOG="$LOG" FAKE_UID="$CASE_UID" FAKE_FAIL="$CASE_FAIL" \
      IDNET_SYSFS_NET="$d/net" "$SH" "$SUT" "$@" > "$OUT" 2> "$ERR"
  fi
  RC=$?
}

# ---- assertions --------------------------------------------------------------------------
calls()     { grep -E '^(ufw|firewall-cmd|sudo) ' "$LOG" || true; }   # firewall-relevant calls (no `id`)
ufw_calls() { grep '^ufw ' "$LOG" | sed 's/^ufw //' || true; }
fw_calls()  { grep '^firewall-cmd ' "$LOG" | sed 's/^firewall-cmd //' || true; }
count()     { calls | grep -cE -- "$1" || true; }

dump() {
  echo "      rc=$RC"
  echo "      --- calls";  sed 's/^/      | /' "$LOG"
  echo "      --- stdout"; sed 's/^/      | /' "$OUT"
  echo "      --- stderr"; sed 's/^/      | /' "$ERR"
}

# check NAME COMMAND... — PASS when COMMAND succeeds.
check() {
  local name="$1"; shift
  if "$@"; then echo "PASS  $name"; else echo "FAIL  $name"; FAILS=$((FAILS + 1)); dump; fi
}

std_args=(--tcp 7443 --udp 7443)

# ---- (a) ufw: full sequence, SSH allow first, --force enable last ----------------------
new_case; CASE_TUNS="idnetE0"
run_sut "${std_args[@]}" --trust-proxy 172.31.99.0/24
expected_a="allow 22/tcp
allow 7443/tcp
allow 7443/udp
allow in on idnetE0
allow proto tcp from 172.31.99.0/24 to any port 8787
default deny incoming
default allow outgoing
--force enable"
check "a: exit 0"                               test "$RC" -eq 0
check "a: exact ufw call sequence"              test "$(ufw_calls)" = "$expected_a"
check "a: SSH allow is the first ufw call"      test "$(ufw_calls | head -n1)" = "allow 2222/tcp"
check "a: --force enable is the last ufw call"  test "$(ufw_calls | tail -n1)" = "--force enable"
check "a: routed policy left untouched"         test "$(count routed)" -eq 0

# ---- (b) SSH port: from SSH_CONNECTION or --ssh-port; unknown -> refuse ------------------
new_case; CASE_SSHCONN="1.2.3.4 5555 10.0.0.1 2222"
run_sut "${std_args[@]}"
check "b: SSH_CONNECTION server port -> allow 2222/tcp" test "$(ufw_calls | head -n1)" = "allow 2222/tcp"
check "b: no allow 22/tcp when SSH_CONNECTION says 2222" test "$(count '^ufw allow 22/tcp$')" -eq 0

new_case; CASE_SSHCONN=""; CASE_TOOLS="ufw firewall-cmd sudo id"; CASE_UID=1000
run_sut "${std_args[@]}"
check "b: SSH_CONNECTION unset, no --ssh-port -> exit 2"      test "$RC" -eq 2
check "b: refusal names --ssh-port and sudo"                  test "$(grep -c -- '--ssh-port' "$ERR")" -gt 0 -a "$(grep -c 'sudo' "$ERR")" -gt 0
check "b: refusal logs no ufw/firewall-cmd/sudo call"         test -z "$(calls)"

new_case; CASE_SSHCONN=""
run_sut "${std_args[@]}" --dry-run
check "b: dry-run with unknown SSH port -> exit 2"            test "$RC" -eq 2
check "b: dry-run refusal prints no '+' command line"         test "$(grep -c '^+ ' "$OUT")" -eq 0

new_case; CASE_SSHCONN="1.2.3.4 5555 10.0.0.1 2222"
run_sut "${std_args[@]}" --ssh-port 2022
check "b: --ssh-port overrides SSH_CONNECTION"   test "$(ufw_calls | head -n1)" = "allow 2022/tcp"
check "b: no rate-limited ssh rule (deploys open many ssh sessions)" test "$(count '^ufw limit ')" -eq 0

new_case; CASE_SSHCONN=""
run_sut "${std_args[@]}" --ssh-port 2022
check "b: --ssh-port with SSH_CONNECTION unset -> allow 2022/tcp" test "$(ufw_calls | head -n1)" = "allow 2022/tcp"

# ---- (c) mesh TUN interfaces ----------------------------------------------------------
new_case; CASE_TUNS="idnetE0 idnetE1"
run_sut "${std_args[@]}"
check "c: two TUNs -> two 'allow in on' rules"   test "$(count '^ufw allow in on ')" -eq 2
check "c: allow in on idnetE0"                   test "$(count '^ufw allow in on idnetE0$')" -eq 1
check "c: allow in on idnetE1"                   test "$(count '^ufw allow in on idnetE1$')" -eq 1

new_case
run_sut "${std_args[@]}"
check "c: no TUN -> exactly 'allow in on idnetE0'" test "$(ufw_calls | grep '^allow in on ')" = "allow in on idnetE0"
check "c: no TUN -> a note on stderr"            grep -q 'idnetE0' "$ERR"

# ---- (d) trusted reverse proxies -> web port ------------------------------------------
new_case
run_sut "${std_args[@]}" --trust-proxy 172.31.99.0/24 --trust-proxy 10.9.0.5
check "d: two --trust-proxy -> two web-port rules" test "$(count ' to any port 8787$')" -eq 2
check "d: rule for 172.31.99.0/24"   test "$(count '^ufw allow proto tcp from 172\.31\.99\.0/24 to any port 8787$')" -eq 1
check "d: rule for 10.9.0.5"         test "$(count '^ufw allow proto tcp from 10\.9\.0\.5 to any port 8787$')" -eq 1

new_case
run_sut "${std_args[@]}" --trust-proxy 172.31.99.0/24 --web-port 9000
check "d: --web-port moves the proxy rule"       test "$(count '^ufw allow proto tcp from 172\.31\.99\.0/24 to any port 9000$')" -eq 1

new_case
run_sut "${std_args[@]}"
check "d: no --trust-proxy -> zero web-port rules" test "$(count ' to any port ')" -eq 0

# ---- (e) firewalld branch -------------------------------------------------------------
new_case; CASE_TOOLS="firewall-cmd id"; CASE_TUNS="idnetE0"
run_sut "${std_args[@]}" --trust-proxy 172.31.99.0/24
check "e: exit 0"                                test "$RC" -eq 0
check "e: no ufw calls"                          test "$(count '^ufw ')" -eq 0
check "e: SSH port added permanently"            test "$(count '^firewall-cmd --permanent .*--add-port=22/tcp')" -eq 1
check "e: tcp port added"                        test "$(count '^firewall-cmd --permanent .*--add-port=7443/tcp')" -eq 1
check "e: udp port added"                        test "$(count '^firewall-cmd --permanent .*--add-port=7443/udp')" -eq 1
check "e: exactly ssh + tcp + udp ports added"   test "$(fw_calls | head -n1)" = "--permanent --add-port=22/tcp --add-port=7443/tcp --add-port=7443/udp"
check "e: TUN into the trusted zone"             test "$(count '^firewall-cmd --permanent --zone=trusted --add-interface=idnetE0$')" -eq 1
check "e: rich rule for the proxy CIDR"          test "$(count '^firewall-cmd --permanent --add-rich-rule=.*172\.31\.99\.0/24.*8787')" -eq 1
check "e: --reload is the last call"             test "$(fw_calls | tail -n1)" = "--reload"

new_case; CASE_TOOLS="ufw firewall-cmd id"
run_sut "${std_args[@]}"
check "e: ufw preferred when both exist"         test "$(count '^firewall-cmd ')" -eq 0 -a "$(count '^ufw ')" -gt 0

# ---- (f) neither ufw nor firewalld ----------------------------------------------------
new_case; CASE_TOOLS="id"
run_sut "${std_args[@]}"
check "f: exit 0"                                test "$RC" -eq 0
check "f: nothing executed"                      test -z "$(calls)"
check "f: manual note on stderr names the ports" grep -q '7443/tcp' "$ERR"
check "f: note names the udp port"               grep -q '7443/udp' "$ERR"

# ---- (j) direct web-port access (--web-allow) -----------------------------------------
new_case
run_sut "${std_args[@]}" --web-allow 192.168.1.0/24 --web-allow 10.0.0.0/8
check "j: two --web-allow -> two web-port rules" test "$(count ' to any port 8787$')" -eq 2
check "j: rule for the LAN CIDR"                 test "$(count '^ufw allow proto tcp from 192\.168\.1\.0/24 to any port 8787$')" -eq 1
check "j: rule for the second network"           test "$(count '^ufw allow proto tcp from 10\.0\.0\.0/8 to any port 8787$')" -eq 1

new_case
run_sut "${std_args[@]}" --trust-proxy 172.31.99.0/24 --web-allow 192.168.1.0/24
check "j: trust-proxy + web-allow both open the port" test "$(count ' to any port 8787$')" -eq 2

new_case
run_sut "${std_args[@]}" --web-allow not-a-cidr
check "j: invalid --web-allow -> exit 2"         test "$RC" -eq 2
check "j: invalid --web-allow names the option"  grep -q -- '--web-allow' "$ERR"

new_case
run_sut "${std_args[@]}" --web-allow
check "j: missing --web-allow value -> exit 2"   test "$RC" -eq 2

new_case; CASE_TOOLS="firewall-cmd id"
run_sut "${std_args[@]}" --web-allow 192.168.1.0/24
check "j: firewalld rich rule for --web-allow"   test "$(count '^firewall-cmd --permanent --add-rich-rule=.*192\.168\.1\.0/24.*8787')" -eq 1

new_case; CASE_TOOLS="id"
run_sut "${std_args[@]}" --web-allow 192.168.1.0/24
check "j: manual note names the web allow"       grep -q '192.168.1.0/24 (web allow)' "$ERR"

# ---- (g) --dry-run --------------------------------------------------------------------
new_case
run_sut "${std_args[@]}" --dry-run
check "g: exit 0"                                test "$RC" -eq 0
check "g: no firewall binary executed"           test -z "$(calls)"
check "g: prints the ufw ssh allow command"       grep -q 'ufw allow 22/tcp' "$OUT"
check "g: prints the ufw enable command"         grep -q 'ufw --force enable' "$OUT"

# ---- (h) an older caller's --dl PORT: accepted, ignored with a note ------------------
new_case
run_sut --tcp 7443 --udp 7443 --dl 8789
check "h: old --dl PORT -> exit 0"               test "$RC" -eq 0
check "h: old --dl PORT -> same rules as without --dl" test "$(ufw_calls)" = "$(printf '%s
' 'allow 22/tcp' 'allow 7443/tcp' 'allow 7443/udp' 'allow in on idnetE0' 'default deny incoming' 'default allow outgoing' '--force enable')"
check "h: old --dl PORT -> note on stderr"       grep -q 'note: --dl is ignored' "$ERR"

new_case
run_sut --tcp 7443 --udp 7443 --dl
check "h: bare --dl at the end -> exit 0"        test "$RC" -eq 0
check "h: bare --dl at the end -> note on stderr" grep -q 'note: --dl is ignored' "$ERR"

new_case
run_sut "${std_args[@]}"
check "h: works without --dl, no --dl note"      test "$RC" -eq 0 -a "$(grep -c -- '--dl' "$ERR")" -eq 0

# ---- (i) bad invocations --------------------------------------------------------------
new_case
run_sut --udp 7443
check "i: missing --tcp -> non-zero"             test "$RC" -ne 0

new_case
run_sut --tcp 7443 --udp abc
check "i: non-numeric port -> non-zero"          test "$RC" -ne 0
check "i: non-numeric port -> nothing executed"  test -z "$(calls)"

new_case
run_sut "${std_args[@]}" --bogus
check "i: unknown option -> non-zero"            test "$RC" -ne 0

# ---- (k) the removed built-in TLS surface (#252): no --tls, no 80/443 ------------------
new_case
run_sut "${std_args[@]}" --tls
check "k: --tls is rejected -> exit 2"            test "$RC" -eq 2
check "k: --tls rejection names the option"       grep -q -- 'unknown option: --tls' "$ERR"
check "k: --tls rejection prints the usage"       grep -q '^Usage: scripts/open-firewall.sh' "$ERR"
check "k: --tls rejection runs nothing"           test -z "$(calls)"

new_case
run_sut "${std_args[@]}" --dry-run
check "k: default dry-run opens no 80/443 rule"   test "$(grep -cE '(^|[^0-9])(80|443)/tcp' "$OUT")" -eq 0
check "k: default dry-run mentions no --tls"      test "$(grep -c -- '--tls' "$OUT")" -eq 0

new_case
run_sut --help
check "k: help lists no --tls"                    test "$(grep -c -- '--tls' "$OUT")" -eq 0

# ---- (m) docs contract: every documented invocation is runnable ----------------------------
# Every line that streams the script to a target — README.md and knowledge-base/guides/*.md — must
# carry the required --tcp/--udp and must not wrap it in sudo: sudo drops $SSH_CONNECTION, and the
# script refuses without --ssh-port (#424).
docs_streamed() { grep -hF '< scripts/open-firewall.sh' "$REPO_ROOT/README.md" "$REPO_ROOT"/knowledge-base/guides/*.md || true; }
docs_contract_ok() {
  local bad
  bad="$(docs_streamed | awk '!/--tcp/ || !/--udp/ || /sudo sh -s/')"
  [ -z "$bad" ] && return 0
  echo "      doc lines that stream open-firewall.sh without --tcp/--udp, or with sudo sh -s:"
  printf '%s\n' "$bad" | sed 's/^/      | /'
  return 1
}
check "docs: the script is documented with an invocation"     test -n "$(docs_streamed)"
check "docs: every invocation has --tcp/--udp, no sudo sh -s" docs_contract_ok

# ---- extra: sudo prefix + fail-fast ---------------------------------------------------
new_case; CASE_TOOLS="ufw id sudo"; CASE_UID=1000
run_sut "${std_args[@]}"
check "sudo: non-root -> every ufw call via sudo" test "$(count '^ufw ')" -eq 0 -a "$(count '^sudo ufw ')" -eq 7
check "sudo: first call is sudo ufw allow ssh"       test "$(calls | head -n1)" = "sudo ufw allow 22/tcp"

new_case; CASE_FAIL="ufw allow 22/tcp"
run_sut "${std_args[@]}"
check "fail-fast: failing ssh allow -> non-zero" test "$RC" -ne 0
check "fail-fast: ufw never enabled"             test "$(count '--force enable')" -eq 0

echo
if [[ $FAILS -eq 0 ]]; then echo "ALL PASS"; else echo "$FAILS check(s) FAILED"; exit 1; fi
