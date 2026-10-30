---
type: task
status: completed
created: 2026-10-30
updated: 2026-10-31
---

# Harden the production VPS (109.107.176.99) against external attack

## Status: Completed (2026-10-31 — 030a3d1)

## Summary

An outside-in audit of the production server `root@109.107.176.99` (`idchrono-network.duckdns.org`, Ubuntu 24.04,
`idnet-server` + Nginx Proxy Manager in Docker) found that the idnet application surface is in good shape: admin
on loopback/mesh only, TOTP on, `/api/*` 401 without a session, `X-Forwarded-For` not spoofable, TLS 1.2/1.3 only.
The host around it is weak, though. There is no firewall (`INPUT ACCEPT`), root can log in over SSH with a
password (~15 000 failed attempts per 24 h, no fail2ban), and `unattended-upgrades` is removed with 130 security
updates pending (openssh, openssl, kernel, sudo, systemd). The admin token sits in argv and in a world-readable
systemd drop-in, a legacy private-key file is 0644, and NPM logs `?session=` values and sends no hardening headers.
This task closes those holes on the live host and teaches `scripts/deploy-server.sh --firewall` and the knowledge
base to produce a safe host by default, so a redeploy cannot reintroduce them.

## Context

Audit performed 2026-10-30, read-only, from outside (full TCP 1–65535 connect scan, curl/openssl probes) and from
inside over SSH (`ss -tulpn`, iptables, `sshd -T`, systemd units, NPM config, file modes, journald).

**Publicly reachable (expected):** 22/tcp sshd · 80,443/tcp NPM (docker-proxy) · 7443/tcp+udp idnet control/data ·
8789/tcp idnet downloads (plain HTTP, `IDNET_DL=1`) · ephemeral UDP (34818 at audit time) of the embedded exit
node's mesh socket (`MeshNode.cs:446`, binds `0.0.0.0`). TCP/53 looked open from the auditor's network but a
server-side tcpdump saw no packets — local DNS interception, not a server finding.

**Verified OK (keep as-is, re-check after changes):**
- Admin web 8787 binds `127.0.0.1` + mesh IP `100.64.0.12` only (`src/IdNet.Server/Web/WebServer.cs:77,105-128`);
  NPM admin (81) published on `127.0.0.1:8123` only; SOCKS5 1080 / HTTP proxy 3128 on the mesh IP only.
- Bare-IP HTTP gets an empty reply, bare-IP/wrong-SNI HTTPS gets a TLS alert (`/opt/npm/default-site.conf`).
- TLS 1.0/1.1 refused; Let's Encrypt cert valid to 2027-01-28; HTTP→HTTPS 301; HSTS `max-age=63072000; preload`.
- `GET /api/auth/status` → `{"totpRequired":true}`; every `/api/*` probed (incl. `?token=x`) → 401.
- Forwarded headers: only `172.31.99.0/24` trusted, stock defaults cleared (`WebServer.cs:212-227`), default
  `ForwardLimit=1` takes the rightmost `X-Forwarded-For` entry, which NPM appends — client spoofing is ignored.
- `/downloads` traversal (`../`, `%2f`, `%2e%2e`) → 404. Client auto-update verifies sha256 from the authenticated
  announcement, never from the public manifest (`src/IdNet.Client.Core/Updates/UpdateService.cs:310-367`).
- All accepted SSH logins since 2026-10-01 are publickey except 3 password logins from `91.230.227.99` (the
  operator's address). No sign of compromise.

**Findings (this task):**

| # | Severity | Finding | Evidence |
|---|----------|---------|----------|
| F1 | Critical | No host firewall | `ufw status` inactive; `iptables -S INPUT` → `-P INPUT ACCEPT`; same for IPv6 |
| F2 | Critical | SSH: root + password login, no brute-force throttling | `PermitRootLogin yes` (`/etc/ssh/sshd_config`), `PasswordAuthentication yes` (`/etc/ssh/sshd_config.d/50-cloud-init.conf`), `MaxAuthTries 6`, `X11Forwarding yes`; 15 029 Failed/Invalid lines in 24 h; fail2ban absent |
| F3 | Critical | No security patching | `unattended-upgrades` in `rc` state (removed; `20auto-upgrades` left behind); 130 `-security` upgrades pending incl. openssh-server 13.18→13.20, openssl/libssl3 3.0.13-0ubuntu3.16, linux-image 6.8.0-147, sudo, systemd |
| F4 | Medium | Admin token in argv and a 0644 unit drop-in | `/etc/systemd/system/idnet-server.service.d/10-nginx-proxy-manager.conf` overrides `ExecStart` with `--web-trust-proxy 172.31.99.0/24 --web-token <value>`; visible in `ps` and `systemctl cat`; differs from the token in `/etc/idnet/web.env`. The value was also seen by the auditing session → must be rotated |
| F5 | Medium | Legacy private key world-readable | `/var/lib/idnet/server-gateway-key.json` (0644, `PrivateHex`, dated 2026-09-27); not referenced anywhere in current `src/` (current key is `exit-node-key.json`, 0600) |
| F6 | Medium | Session ids in NPM access log | `/opt/npm/data/logs/proxy-host-1_access.log`: 30 lines with `?session=`/`&session=` (SSE `EventSource` URLs); logs 0644 |
| F7 | Medium | No hardening headers on the admin vhost | Response has only HSTS; missing `X-Frame-Options`/`frame-ancestors`, `X-Content-Type-Options`, `Referrer-Policy` (the latter matters because `?session=` URLs can leak via `Referer`); `Server: openresty` disclosed |
| F8 | Low | Binaries served over plain HTTP on 8789 | Manual first installs from `http://<ip>:8789/downloads/` are MITM-able (auto-update is not — hash comes from the authenticated channel) |
| F9 | Low | NPM image unpinned | `/opt/npm/docker-compose.yml` uses `jc21/nginx-proxy-manager:latest` (currently 2.16.0) |

**Host layout relevant to the firewall** (must survive the change):
- NPM container on bridge `npm_net` = `172.31.99.0/24` (gateway `172.31.99.1`, bridge `br-c972eb7bb126`). The NPM
  proxy host forwards to `172.31.99.1:8787`; `/opt/npm/hostloop.sh` (unit `npm-hostloop.service`) DNATs
  `172.31.99.0/24 → :8787` to `127.0.0.1:8787` with `route_localnet=1` on the bridge. After DNAT the packet hits
  the host **INPUT** chain on the bridge interface — a default-deny INPUT drops it unless explicitly allowed.
- Mesh TUN interface `idnetE0` (overlay `100.64.0.12`); mesh peers reach admin 8787, SOCKS 1080, HTTP proxy 3128
  over it → INPUT on `idnetE0` must stay open.
- `FORWARD` policy is already `DROP` (Docker) with `-A FORWARD -g IDFWD` (idnet exit-node forwarding) and
  `POSTROUTING -g IDNET` (MASQUERADE for `100.64.0.0/10`). Docker-published ports (80/443) bypass ufw via
  `DOCKER`/`DOCKER-USER` — expected and acceptable here.
- No global IPv6 on the host (`IPV6=yes` in `/etc/default/ufw` is harmless).
- Other root SSH key sources: `/root/.ssh/authorized_keys` (4 ed25519/rsa keys of the operator + 1 blank line).

**Related history:** archived `plans/archive/tasks/deploy-scripts-token-and-trust-proxy.md` (0837683) left as
deployment-time verification exactly the F4 items — redeploy with `--trust-proxy`, remove the hand-written NPM
drop-in, rotate the leaked admin token. `plans/archive/tasks/admin-public-exposure-hardening.md` (30b0f73) left the
live NPM battery. Guides: `knowledge-base/guides/deploy-run.md`, `knowledge-base/guides/web-admin-public-exposure.md`.
Current `scripts/deploy-server.sh` `open_firewall()` (lines 573-578) only runs `ufw allow` for the idnet ports — it
never enables ufw, sets no default policy, and does not allow SSH, the mesh TUN or the NPM subnet.

## Scope

**Included**
- Live host (109.107.176.99): SSH hardening + fail2ban (F2), ufw default-deny with the exact allow-set (F1),
  unattended-upgrades reinstalled + full upgrade + reboot (F3), redeploy via `deploy-server.sh` with
  `--trust-proxy` and a new `--web-token`, removal of the hand-written drop-in (F4), legacy key file removed (F5),
  NPM access log off for the admin host + old logs purged + hardening headers + pinned image (F6, F7, F9), HTTPS
  path for downloads through NPM (F8, additive — 8789 stays public).
- Repo: `scripts/deploy-server.sh --firewall` becomes a safe default-deny setup (SSH port first, idnet ports,
  downloads port, `in on` the mesh TUN, NPM subnet → web port when `--trust-proxy` is given, then enable);
  `knowledge-base/guides/deploy-run.md` gains a "Host hardening" section; `knowledge-base/guides/web-admin-public-exposure.md`
  gains the dockerized-NPM + hostloop DNAT layout, the ufw rule it needs, NPM Advanced-tab snippet (access log off,
  headers) and the session-in-URL note; `knowledge-base/log.md` entry.

**Excluded (follow-ups, file separately if wanted)**
- Code: with 2FA **off**, raw-token auth on any `/api/*` bypasses the login lockout (`ApiResults.cs:37-62` vs
  `SecurityService.cs:31-43`) — not exploitable on this host (TOTP on) but a real bug for others.
- Code: join links built as `{scheme}://{public IP}:{web port}/join/…` ignore the proxy host (`ClientsEndpoints.cs:46,53-54`).
- Code: `install-service-linux.sh:327` passes `--web-host`, which `Program.cs` does not parse (silently ignored).
- Closing 8789 publicly / moving the auto-update `BaseUrl` to HTTPS (needs announcement + client changes).
- SSH restricted to an IP allowlist or mesh-only; cloud-provider (VDSina) firewall; NPM access lists / basic auth
  in front of the admin; CSP beyond `frame-ancestors`; IDS/CrowdSec.

## Acceptance Criteria

- [ ] External full TCP scan (1–65535) from outside the mesh shows exactly 22, 80, 443, 7443, 8789 open; a fresh
      `ss -tulpn` shows no new `0.0.0.0`/`[::]` listener beyond those plus 7443/udp and the exit-node ephemeral UDP.
- [ ] `ufw status verbose` → active, `deny (incoming)`, `allow (outgoing)`, `deny (routed)`; rules match the
      allow-set in Approach step 3, and survive a reboot.
- [ ] `ssh -o PubkeyAuthentication=no -o PreferredAuthentications=password root@109.107.176.99` → `Permission denied (publickey)`;
      key login still works from the operator's machines; `sshd -T` shows `passwordauthentication no`,
      `permitrootlogin without-password`, `x11forwarding no`, `maxauthtries 3`.
- [ ] `fail2ban-client status sshd` shows the jail active (systemd backend) with bans accruing.
- [ ] `apt list --upgradable | grep -c -- -security` → 0 after the upgrade; `unattended-upgrades` installed (`ii`),
      `systemctl is-enabled unattended-upgrades` → enabled; host rebooted onto the new kernel (`uname -r`).
- [ ] `ps -o args -C idnet-server` and `systemctl cat idnet-server` contain no `--web-token`; the drop-in
      `10-nginx-proxy-manager.conf` is gone; `ExecStart` carries `--web-trust-proxy 172.31.99.0/24` from the
      installer; the token lives only in `/etc/idnet/web.env` (0600) and is a **new** value; login with new
      token + TOTP succeeds through `https://idchrono-network.duckdns.org`, the old token is rejected.
- [ ] `/var/lib/idnet/server-gateway-key.json` no longer exists on the host (copy kept in a root-only 0600 backup);
      `find /var/lib/idnet -type f -perm -o+r` lists no file containing a private key.
- [ ] After a login + SSE session through NPM, `grep -c 'session=' /opt/npm/data/logs/proxy-host-1_access.log*`
      → 0 (log off or file absent); pre-existing logs with session ids deleted.
- [ ] `curl -sI https://idchrono-network.duckdns.org/` (and an `/api/...` 401 response) carries
      `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`,
      `Content-Security-Policy: frame-ancestors 'none'` plus the existing HSTS.
- [ ] `https://idchrono-network.duckdns.org/downloads/manifest.json` returns the same bytes as `http://<ip>:8789/downloads/manifest.json`.
- [ ] `/opt/npm/docker-compose.yml` pins an explicit NPM version tag; container recreated and healthy.
- [ ] Regression battery green: admin through NPM incl. live SSE events; admin from a mesh peer at
      `http://100.64.0.12:8787`; SOCKS5/HTTP proxy from a mesh peer; a full-tunnel client egresses with the
      server's public IP via the embedded exit node; a client reconnects after `systemctl restart idnet-server`;
      lockout still keys on the real client IP (5 bad logins from one IP lock only that IP).
- [ ] `scripts/deploy-server.sh --dry-run … --firewall [--trust-proxy CIDR]` prints the new ufw sequence (SSH port
      allowed before `enable`, mesh TUN, NPM subnet rule only with `--trust-proxy`); `bash -n` and `shellcheck`
      clean on the changed script; a live `--firewall` redeploy on the VPS is idempotent (second run adds no rules).
- [x] Knowledge base updated (`deploy-run.md`, `web-admin-public-exposure.md`, `log.md`) via the knowledge-base skill.

## Approach

Ordered; each live step ends with its verification before the next starts. Keep a second root SSH session open
for every SSH/firewall step, and have the VDSina web console (VNC) reachable as out-of-band fallback.

0. **Pre-flight.**
   - Operator confirms `178.72.83.173` is theirs (1 483 publickey root logins + ~60 admin requests). If not: remove
     the matching key from `/root/.ssh/authorized_keys` and treat the host as suspect before anything else.
   - Operator confirms they have an SSH key on the `91.230.227.99` machine (it used password login 3×).
   - Provider snapshot of the VPS (VDSina panel) + `scripts/deploy-server.sh … --backup`-style data backup of
     `/var/lib/idnet` and `/opt/npm` to a root-only location.

1. **Patching (F3)** — first, so later steps run on patched openssh/openssl.
   - `apt-get update && apt-get install -y unattended-upgrades && dpkg-reconfigure -f noninteractive -plow unattended-upgrades`;
     keep `/etc/apt/apt.conf.d/20auto-upgrades` (`Update-Package-Lists "1"`, `Unattended-Upgrade "1"`).
   - `apt-get -y full-upgrade`, then reboot in an agreed window. After boot: `idnet-server`, `docker`, `npm-app-1`,
     `npm-hostloop` (oneshot, `After=docker.service`) all up; admin reachable via NPM; mesh peers rejoin.
   - `/etc/apt/apt.conf.d/52idnet-reboot`: `Unattended-Upgrade::Automatic-Reboot "true";`
     `Unattended-Upgrade::Automatic-Reboot-Time "04:00";` (decided 2026-10-31).

2. **SSH (F2).**
   - New `/etc/ssh/sshd_config.d/00-hardening.conf` (sorts before `50-cloud-init.conf`; sshd keeps the first value):
     ```
     PasswordAuthentication no
     KbdInteractiveAuthentication no
     PermitRootLogin prohibit-password
     X11Forwarding no
     MaxAuthTries 3
     LoginGraceTime 20
     ```
   - `sshd -t && systemctl reload ssh`; from a new session verify key login works and a password-only attempt gets
     `Permission denied (publickey)`. Remove the blank line in `authorized_keys` while there.
   - `apt-get install -y fail2ban`; `/etc/fail2ban/jail.local`: `[sshd] enabled = true, backend = systemd,
     maxretry = 5, findtime = 10m, bantime = 1h, bantime.increment = true`, `ignoreip = 127.0.0.1/8 100.64.0.0/10`.
     `systemctl enable --now fail2ban`; `fail2ban-client status sshd`.

3. **Firewall (F1)** — ufw, rules added **before** enable, SSH first:
   ```
   ufw default deny incoming
   ufw default allow outgoing
   ufw default deny routed
   ufw allow 22/tcp                       # SSH — plain allow, NOT `ufw limit` (a deploy opens ~47 ssh sessions; brute force = key-only + fail2ban)
   ufw allow 80/tcp ; ufw allow 443/tcp   # documents intent; Docker DNAT bypasses ufw anyway
   ufw allow 7443/tcp ; ufw allow 7443/udp
   ufw allow 8789/tcp                     # downloads (F8: stays public, see Open Questions)
   ufw allow in on idnetE0                # mesh peers → admin 8787, SOCKS 1080, HTTP 3128, ping
   ufw allow proto tcp from 172.31.99.0/24 to any port 8787   # NPM container → hostloop DNAT → 127.0.0.1:8787
   ufw --force enable
   ```
   - `deny routed` only affects the ufw chains appended after `-g IDFWD`/`DOCKER-*`, which are never reached for
     idnet/Docker traffic (goto + FORWARD already `DROP`) — verify exit-node egress anyway.
   - Embedded exit node ephemeral UDP: outbound-initiated flows pass via conntrack; inbound-first peers fall back
     to the server relay. Verify a full-tunnel client still gets direct or relayed connectivity.
   - Verify: external scan (`.tmp/portscan.py`), NPM admin login + SSE, mesh-peer admin/proxies, exit egress,
     reboot persistence (`ufw` + hostloop DNAT both present after boot).

4. **Admin token + trust-proxy via the scripted deploy (F4).**
   - Generate a new ≥32-char token locally (never echo into shell history/argv on the target).
   - `scripts/deploy-server.sh root@109.107.176.99 --trust-proxy 172.31.99.0/24 --web-token '<new>' --firewall`
     (token travels over ssh stdin → `/etc/idnet/web.env` 0600; `--firewall` exercises the new script logic from
     step 7 — run this step after step 7 lands, or do the token part manually first if step 7 slips).
   - `rm /etc/systemd/system/idnet-server.service.d/10-nginx-proxy-manager.conf` (and the dir if empty);
     `systemctl daemon-reload && systemctl restart idnet-server`; confirm `ExecStart` has `--web-trust-proxy`
     and `EnvironmentFile=-/etc/idnet/web.env`, no `--web-token` anywhere.
   - Log in with new token + TOTP; old token → 401/lockout path. Check the journal for no token value.

5. **Legacy key (F5).** Confirm no current code reads it (`grep -rn gateway-key src/` → only `exit-node-key.json`),
   move `/var/lib/idnet/server-gateway-key.json` into `/root/idnet-legacy/` (0700 dir, 0600 file), restart
   `idnet-server`, check mesh + exit node healthy; delete the copy after a week of stable running.

6. **NPM (F6, F7, F8, F9).** In the NPM UI (`ssh -L 8123:127.0.0.1:8123`), proxy host `idchrono-network.duckdns.org`:
   - **Advanced** tab:
     ```
     access_log off;
     more_clear_headers Server;
     more_set_headers "X-Frame-Options: DENY";
     more_set_headers "X-Content-Type-Options: nosniff";
     more_set_headers "Referrer-Policy: no-referrer";
     more_set_headers "Content-Security-Policy: frame-ancestors 'none'";
     location /downloads/ {
         proxy_pass http://172.31.99.1:8789;
         proxy_set_header Host $host;
         proxy_buffering on;
     }
     ```
     `more_set_headers` (headers-more, bundled in NPM's openresty) is used instead of `add_header` because the
     generated `location /` already has its own `add_header` (HSTS), which would silently drop server-level
     `add_header`s. If `more_set_headers` is unavailable, put the `add_header … always` lines into a custom
     location `/` instead. Verify with `curl -sI`.
   - `/downloads/` proxy reaches the host's `0.0.0.0:8789` from the bridge — covered by `ufw allow 8789/tcp`.
   - Delete existing `proxy-host-1_access.log*` files containing `session=`.
   - `/opt/npm/docker-compose.yml`: `image: jc21/nginx-proxy-manager:2.16.0` (or the then-current release tag);
     `docker compose pull && docker compose up -d`; re-run `systemctl restart npm-hostloop` if the bridge changed.

7. **Repo: `scripts/deploy-server.sh --firewall` (no automated harness for shell scripts exists — verify with
   `bash -n`, `shellcheck`, `--dry-run` output and the live run in step 4).**
   - `open_firewall()` for ufw: detect the SSH port the deploy is using (`ssh -G "$TARGET" | awk '/^port /'`,
     fallback 22) and `ufw allow <port>/tcp` (plain allow, not `ufw limit`) **first**; allow `${TCP_PORT}/tcp`, `${UDP_PORT}/udp`, `${DL_PORT}/tcp`;
     `ufw allow in on <mesh TUN>` (the exit-node TUN name pattern `idnet+` — confirm ufw accepts the `+`
     wildcard, else resolve the live name on the target); for every `--trust-proxy` CIDR add
     `ufw allow proto tcp from <cidr> to any port ${WEB_PORT}`; set `default deny incoming / allow outgoing`;
     `ufw --force enable` only after all allows; idempotent (`ufw` skips existing rules).
   - firewalld branch: same allow-set (`--add-port`, `--zone=trusted --add-interface=<tun>`, rich rule for the
     proxy CIDR), `--permanent` + reload.
   - `--help` text and the summary line (line ~701) describe the default-deny behaviour and the SSH safeguard;
     `--dry-run` prints every rule.

8. **Knowledge base** (via `.agents/skills/knowledge-base/SKILL.md`):
   - `guides/deploy-run.md`: "Host hardening" — SSH drop-in + fail2ban, `--firewall` default-deny semantics and
     the exact rule set, unattended-upgrades, Docker-published ports bypass ufw.
   - `guides/web-admin-public-exposure.md`: NPM-in-Docker layout (`npm_net` subnet, `host.docker.internal`,
     `hostloop.sh` DNAT + `route_localnet`, the ufw rule it needs), NPM Advanced snippet from step 6, why
     `Referrer-Policy: no-referrer` matters with `?session=` URLs, `/downloads/` over HTTPS.
   - `log.md` entry.

9. **Final battery** = every Acceptance Criterion, re-run after one more reboot.

```mermaid
flowchart LR
  subgraph Before
    I1[Internet] -->|22 password+root| S1[sshd]
    I1 -->|any port: INPUT ACCEPT| H1[host]
    I1 -->|80/443| N1[NPM :latest\naccess log w/ session=\nHSTS only]
    N1 --> A1[admin 127.0.0.1:8787\ntoken in argv]
  end
  subgraph After
    I2[Internet] -->|22 key-only, ufw allow, fail2ban| S2[sshd]
    I2 -->|7443 tcp/udp, 8789| U[ufw default deny]
    I2 -->|80/443| N2[NPM pinned\nno access log\nXFO/nosniff/no-referrer/CSP\n/downloads over HTTPS]
    N2 -->|172.31.99.0/24 allowed| A2[admin 127.0.0.1:8787\ntoken in web.env 0600, rotated]
    M[mesh idnetE0] -->|allowed| A2
  end
```

## Alternatives Considered

- **Provider (VDSina) cloud firewall instead of ufw** — not portable across hosts, not scriptable from
  `deploy-server.sh`, and does nothing for traffic arriving over the mesh/bridge. May be added later as an outer
  layer; ufw is the primary control.
- **Raw nftables/iptables rules** — finer control, but the deploy script already targets ufw/firewalld and the
  Docker/idnet chains coexist with ufw without extra work; hand-written rules would also need their own persistence.
- **Moving SSH to a non-standard port** — cuts log noise only; key-only auth + fail2ban removes the actual risk.
- **SSH only from the mesh / an IP allowlist** — strongest, but locks the operator out whenever the mesh or their
  dynamic IP changes; deferred (Excluded).
- **NPM access list / basic auth in front of the admin** — an extra factor, but TOTP is already on and the operator
  uses the admin from mobile networks; deferred.
- **Leaving the admin token in the drop-in and only `chmod 600` it** — still in `ps` argv; the scripted
  `EnvironmentFile` path from 0837683 already exists, so the drop-in is removed instead.
- **Closing 8789 now** — breaks clients whose update `BaseUrl` points at `http://<ip>:8789`; auto-update is
  hash-protected, so the HTTPS path is added alongside instead and the closure is a follow-up.
- **CrowdSec instead of fail2ban** — heavier and needs an agent/LAPI; fail2ban suffices for a single sshd.

## Risks & Open Questions

**Decisions (2026-10-31, operator):**
- `178.72.83.173` is the operator's address — no incident response needed; steps 2–3 unblocked.
- `/implement` run changes the **repo only** (steps 7–8). Every live-host step (0–6, 9) is executed by the operator
  as a manual checklist; the knowledge base must carry the exact commands for it.
- `unattended-upgrades` reboots automatically when required: `Unattended-Upgrade::Automatic-Reboot "true"`,
  `Unattended-Upgrade::Automatic-Reboot-Time "04:00"` (server time).

- ~~**Is `178.72.83.173` the operator's?**~~ Resolved above.
- **Lockout risk** on SSH/ufw changes — mitigated by a second open session, rules-before-enable, VNC console and a
  provider snapshot; the operator must have a key on every machine they log in from.
- **ufw vs mesh/exit-node** — default-deny INPUT could break inbound-first P2P to the exit node's ephemeral UDP
  port (relay fallback expected) or something not covered by `in on idnetE0`; the regression battery must pass
  before the task is closed.
- **ufw interface wildcard** — whether ufw accepts `idnet+`; if not, the script must resolve the TUN name on the
  target, which only exists while the server runs.
- **`more_set_headers` availability** in the pinned NPM openresty build — fallback is a custom `location /` with
  `add_header … always`.
- **Automatic reboots** — decided: on, 04:00 server time; the mesh drops for ~1 min per reboot.
- **Keep 8789 public?** Kept for now (auto-update depends on it); closing it needs an HTTPS `BaseUrl` in the
  update announcement — separate plan.
- ~~**No shell-script test harness**~~ — resolved: `scripts/tests/open-firewall.test.sh` drives
  `open-firewall.sh` against fake `ufw`/`firewall-cmd`/`sudo`/`id` binaries (written RED-first).

## Implementation Result

**Status:** completed (repo scope; live-host steps are operator manual checks by decision 2026-10-31) ·
**Date:** 2026-10-31 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Standalone default-deny firewall script + its test | done | New `scripts/open-firewall.sh` (POSIX sh, runs on the target: ufw → firewalld → manual note; SSH plain allow first, idnet + downloads ports, `in on idnetE*`, `--trust-proxy` → web port, default deny in / allow out, enable last; `--dry-run`, sudo prefix, input validation) + `scripts/tests/open-firewall.test.sh` (fake binaries on PATH, 50 checks, RED-first). Orchestrator follow-up: SSH `ufw limit` → `ufw allow` (deploy-server opens ~47 un-multiplexed ssh sessions; `ufw limit` would drop the operator after 6 in 30 s) |
| 2 | Wire open-firewall.sh into deploy-server.sh --firewall | done | `open_firewall()` streams the script over ssh stdin (`$SUDO sh -s -- … --ssh-port "${SSH_CONNECTION##* }"`, expanded target-side before sudo); dry-run prints the line; `--help` and the summary `ports :` line describe default-deny |
| 3 | Knowledge base: host hardening + dockerized NPM layout | done | `guides/deploy-run.md` new "Host hardening (server VPS)" (lockout safety, patching with 04:00 auto-reboot, SSH drop-in + fail2ban, `--firewall` rule table); `guides/web-admin-public-exposure.md` corrected for bridged-Docker NPM (DNAT `hostloop.sh`, `route_localnet`, ufw rule) + "NPM hardening (Advanced tab)" (`access_log off`, `more_set_headers` headers, `/downloads/` over HTTPS, image pin); `log.md`, `index.md` |

**Changed areas:** `scripts/open-firewall.sh` (new), `scripts/tests/open-firewall.test.sh` (new), `scripts/deploy-server.sh`
(`open_firewall`, `usage`, summary line), `knowledge-base/guides/deploy-run.md`, `knowledge-base/guides/web-admin-public-exposure.md`,
`knowledge-base/index.md`, `knowledge-base/log.md`.
**Verification:** `bash scripts/tests/open-firewall.test.sh` → ALL PASS (Git Bash; also dash under WSL Ubuntu-24.04);
`bash -n` / `sh -n` clean on all changed scripts; `deploy-server.sh --dry-run --no-clients --firewall --trust-proxy 172.31.99.0/24 root@203.0.113.5`
prints the `sh -s -- … --trust-proxy 172.31.99.0/24 --ssh-port "${SSH_CONNECTION##* }"` line, absent without `--firewall`;
21 added knowledge-base links resolve. shellcheck NOT run (absent in Git Bash and WSL; Docker daemon down). .NET suite not
run — it does not build on this host (NETSDK1147, android workload missing; pre-existing) and no C# changed.
**Manual checks remaining** (operator, on 109.107.176.99, following `knowledge-base/guides/deploy-run.md` "Host hardening"
and `web-admin-public-exposure.md`; plan Approach steps 0–6, 9):
- Snapshot + second SSH session + VNC console ready.
- Patching: unattended-upgrades installed, `52idnet-reboot` (04:00), `full-upgrade`, reboot, 0 pending `-security`.
- SSH `00-hardening.conf` + fail2ban sshd jail; password-only login refused.
- `deploy-server.sh root@109.107.176.99 --trust-proxy 172.31.99.0/24 --web-token '<new>' --firewall` — rotates the
  token, exercises the new `--firewall` live (check idempotency with a second run, and that the post-firewall
  `publish_clients` ssh calls succeed); then remove the drop-in `10-nginx-proxy-manager.conf`; no token in `ps` /
  `systemctl cat`; external scan shows only 22/80/443/7443/8789.
- Move `server-gateway-key.json` out of `/var/lib/idnet`.
- NPM: Advanced snippet (access log off, headers via `more_set_headers` — confirm the directive exists in the
  pinned build), delete old logs with `session=`, `/downloads/` over HTTPS, pin the image.
- Regression battery (admin via NPM incl. SSE, mesh-peer admin/proxies, exit-node egress, reconnect after restart,
  lockout per real IP) and persistence after a second reboot.
- Run shellcheck on `scripts/open-firewall.sh`, `scripts/tests/open-firewall.test.sh`, `scripts/deploy-server.sh`
  on a host that has it.
- Out-of-repo doc drift noticed: root `README.md:283` still says `--firewall` "opens the ports" and mentions a
  stale `--exit-node`.
