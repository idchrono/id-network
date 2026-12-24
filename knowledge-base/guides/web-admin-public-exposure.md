---
type: Guide
title: Exposing the web admin publicly (Nginx Proxy Manager)
description: The supported public-HTTPS path — Nginx Proxy Manager in front of the loopback admin (host-network or Docker bridge + hostloop DNAT), SSE settings, trusted-proxy headers, NPM hardening and a go-live checklist — plus the upgrade note for the removed built-in TLS (#233).
tags: [deployment, security, reverse-proxy, nginx, docker, firewall, guide]
status: stable
generated: { by: agent/128-qwen4-35b-a3b, at: 2026-12-24T18:06:38Z }
sources:
  - id: spec-439
    resource: https://github.com/idchrono/id-network/issues/439
    title: 'Server: an unreadable security.json silently turns 2FA off — fail closed for web sign-in with a named recovery, keep serving'
  - id: spec-424
    resource: https://github.com/idchrono/id-network/issues/424
    title: 'Scripts: documented open-firewall.sh commands omit --tcp/--udp and sudo drops $SSH_CONNECTION — fix them, refuse an unknown SSH port'
  - id: spec-409
    resource: https://github.com/idchrono/id-network/issues/409
    title: 'A saved bind address the host cannot bind crash-looped the whole server — the bind card refuses an address this host does not carry (and the node''s own overlay IP, and :: without IPv6) on save, and a boot that cannot bind the saved address falls back to loopback with one Error line and a `bind failed` notice instead of exiting'
  - id: spec-461
    resource: https://github.com/idchrono/id-network/issues/461
    title: 'GitHub Releases as the only update source — the server serves no /downloads/ any more and announces no update source; a proxy needs nothing for client updates'
  - id: spec-314
    resource: https://github.com/idchrono/id-network/issues/314
    title: 'Close the web-admin 2FA gaps: pre-2FA sessions, TOTP brute force and replay, unbounded login body'
  - id: spec-252
    resource: https://github.com/idchrono/id-network/issues/252
    title: "Remove the built-in Let's Encrypt subsystem (#233): the Access-page TLS card, the tls endpoints, the public :443/:80 host, the --tls-* deploy pins and the unit's bind capability are gone — Nginx Proxy Manager is the only public-HTTPS path"
  - id: spec-236
    resource: https://github.com/idchrono/id-network/issues/236
    title: "Server CLI slim-down — exposure settings move to the Web UI (overview `server access` card): bind address (restart-applied), trusted proxies list (live), public address pin (live); env IDNET_WEB_TRUST_PROXY stays the boot override; public update source flag renamed --public-url"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: issue-120-server-nav-4-tabs
    resource: https://github.com/idchrono/id-network/issues/120
    title: 'Server web UI 4-tab collapse — the go-live steps read "Access page (2FA)" for TOTP enrollment and "Maintenance page (downloads)" for the update source (the seven tabs folded into Overview · Logs · Access · Maintenance)'
  - id: plan-server-ux-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/81
    title: "Server UX 1/4: eliminate silent-state traps (token dead-end, join-link burn, stale data, follow filters, form wipes)"
  - id: plan-downloads-on-web-port
    resource: https://github.com/idchrono/id-network/issues/40
    title: Client updates 404 behind Nginx Proxy Manager
  - id: plan-client-update-sources
    resource: https://github.com/idchrono/id-network/issues/38
    title: "Client update sources: persisted per-client source list, connected server auto-added, the selected source as the only origin of new versions (desktop + Android)"
  - id: plan-off-mesh-updates
    resource: https://github.com/idchrono/id-network/issues/28
    title: "Client updates without a mesh session"
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: plan-join-link-origin
    resource: https://github.com/idchrono/id-network/issues/13
    title: 'Server web: build the join-link URL from the request origin so it works behind Nginx Proxy Manager'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: plan-download-button
    resource: https://github.com/idchrono/id-network/issues/27
    title: "Server web UI: Download button for published artifacts in the Downloads tab"
  - id: open-firewall-script
    resource: scripts/open-firewall.sh
    title: scripts/open-firewall.sh default-deny; per --trust-proxy value `ufw allow proto tcp from <cidr> to any port <web-port>` / firewalld rich rule (plan vps-external-security-hardening); the 80/443 pair left with the removed built-in TLS host (#252)
  - id: server-install
    resource: src/IdNet.Server/Install/ServerInstallService.cs
    title: idnet-server install-service — repeatable --trust-proxy → one Environment=IDNET_WEB_TRUST_PROXY=… line in the server unit (since #236, no per-entry ExecStart flags); --web-token-stdin/--web-token-file written atomically to /etc/idnet/web.env (0600 root:root); re-runs keep the stored token (spec #215); a rewritten unit grants CAP_NET_ADMIN only (the bind-capability grant left with the removed built-in TLS, #252)
  - id: server-program
    resource: src/IdNet.Server/Program.cs
    title: --web-port/--public-url flags + envs (slimmed CLI since #236); AdminToken.MaskToken; weak-code Warn; trust-list parse errors; WriteWebTokenFile — generated code persisted 0600 to <data>/web-token (atomic tmp+move) + the one startup Warn naming the path
  - id: webserver
    resource: src/IdNet.Server/Web/WebServer.cs
    title: the forwarded-headers trust check atop MapRoutes for both hosts — ProxyTrustState per-request snapshot since #236, implicit known-proxy defaults always cleared
  - id: proxytrust
    resource: src/IdNet.Server/Web/ProxyTrust.cs
    title: IP-or-CIDR parsing of the trust entries
  - id: auth-endpoints
    resource: src/IdNet.Server/Web/AuthEndpoints.cs
    title: login lockout keyed on RemoteAddress (IPv6 grouped by /64 since #314), atomic admission; malformed or oversized (> 4 KiB) body counts as failed login
  - id: events-endpoint
    resource: src/IdNet.Server/Web/EventsEndpoint.cs
    title: SSE /api/events — X-Accel-Buffering no, pinned 15 s ping
  - id: clients-endpoints
    resource: src/IdNet.Server/Web/ClientsEndpoints.cs
    title: join-link URL = {ctx.Request.Scheme}://{ctx.Request.Host}/join/{token} (request origin, no WAN IP/port); missing Content-Type → 400 not 500
  - id: backup-service
    resource: src/IdNet.Server/Backup/BackupService.cs
    title: root-level security.json excluded from every archive
  - id: issue-192-server-web-host
    resource: https://github.com/idchrono/id-network/issues/192
    title: 'Server web UI: opt-in bind address with deploy and firewall support (replaced by the Web UI bind setting — settings.json webHost — in #236)'
---

# Purpose

The server's admin UI/API binds **`127.0.0.1:<web-port>` by default** (default `8787`, flag/env
`--web-port [PORT]` / `IDNET_WEB_PORT`; the only way to move the bind is the **bind address field of the overview "server access" card** — the `webHost` setting applied on restart (#236, `src/IdNet.Server/Program.cs`),
which over loopback and `0.0.0.0` accepts only `::` on an IPv6 host or an address this server carries, never the
embedded node's own overlay IP — anything else is refused with `400` and the store is left as it was (#409); a saved
non-loopback address that stops binding at boot falls back to `127.0.0.1` with one Error line and a `bind failed` notice on the
card, so a proxy in front of loopback keeps working instead of the server exiting)
and normally you reach it via `ssh -L` ([deploy-run](deploy-run.md)). This guide covers the one supported shape of
publishing it to the internet over **HTTPS**: **Nginx Proxy Manager (NPM)** in front of the loopback endpoint —
whether NPM runs on the host's network namespace or in a Docker bridge container — and what plan
**admin-public-exposure-hardening** changed so this can be done without losing per-client lockout or leaking
credentials into logs and archives. Everything from
[Server side: flags](#server-side-flags-to-set-before-creating-the-proxy-host) down is that path.

Plain HTTP stays the protocol of the admin port itself — NPM (or any TLS terminator you run) terminates TLS in front
of loopback; the token/TOTP story is in [security-and-limitations](../core/security-and-limitations.md) and the
endpoint shapes in [web-api-contract](../server/web-api-contract.md).

## Removing the built-in TLS (spec #252)

The server's **built-in Let's Encrypt** path ([#233](https://github.com/idchrono/id-network/issues/233)) is gone: the
**TLS card on the Access page** and the `--tls-domain` / `--tls-email` / `--tls-ca-staging` deploy pins (env
`IDNET_TLS_*`) no longer exist, and nothing binds the public :443/:80 any more. Upgrading a host that used it:

- **A unit still passing `--tls-*` exits 2** after the binary update (unknown option, usage echo) — the supported
  fix is one re-run of `idnet-server install-service --force`, which rewrites the unit from the current flags.
- **An installed unit keeps `CAP_NET_BIND_SERVICE`** until that `--force` rewrite (a re-run without it keeps the
  existing unit as is). It is no longer needed: a freshly written unit carries `CAP_NET_ADMIN` only.
- **`<data>/tls/` may be deleted** — nothing reads it any more, and backups never archived it. If you move to NPM you
  may instead **reuse the PEM pair** (`cert.pem` + `key.pem`) behind the proxy; automatic renewal stopped with the
  feature, so re-issue in NPM or keep renewing the certificate yourself.
- **(Historical, before #461)** a stored `https://<domain>/downloads/` public update source had to be repointed once
  NPM fronted the domain. Since [#461](https://github.com/idchrono/id-network/issues/461) the server announces no
  update source at all — clients update from GitHub Releases ([official update feed](../features/client-updates/official-update-feed.md)).

NPM is now the only supported public-HTTPS path — continue below.

## Server side: flags to set before creating the proxy host

- **Pin a strong admin code**: env `IDNET_WEB_TOKEN` — argv is never a token source (`--web-token` was removed by
  [#236](https://github.com/idchrono/id-network/issues/236); env `IDNET_WEB_TOKEN` > the 0600 `<data>/web-token` file > generated).
  An operator-supplied code is **never written to
  disk** and never leaves the mask in logs: every admin-code line prints only `AdminToken.MaskToken` (first 4 chars +
  `…`; ≤4 chars → just `…`; empty → `(none)`), e.g. `web ui : http://127.0.0.1:8787/   admin code: S3cr…`
  (`src/IdNet.Server/Program.cs`). An **operator-supplied** code shorter than 16 chars earns one non-fatal
  startup `Warn` carrying only its length ("use >=32 random characters"); the generated code can never trip it.
  On hosts installed by `idnet-server install-service` the pinned value
  is stored in **`/etc/idnet/web.env`** (written atomically, `0600 root:root`) and both unit templates carry
  `EnvironmentFile=-/etc/idnet/web.env` — the code never appears in `ExecStart`, `ps` or the journal, and re-running
  the installer keeps it there (`--remove --purge-data` deletes `/etc/idnet`, hence the file).

  - **No pin? The generated code is readable from a file, never from the log** (plan
    [#81](https://github.com/idchrono/id-network/issues/81)). With the web ui on and no env code and no stored file, the server mints a
    32-char hex code and persists it to **`<data>/web-token`** — written atomically (born `0600`, atomic move) —
    and prints **one** `Warn` naming the path right under the banner:
    `token file  : <path>   generated admin code stored here (0600) — the full code is never shown in the log; …`.
    The login gate says the same. Read it with e.g. `sudo cat /var/lib/idnet/web-token`.
  - **The file is an input too (since #236).** Resolution is env `IDNET_WEB_TOKEN` > `<data>/web-token` > freshly
    generated, so a generated code **survives restarts** — the old every-unpinned-boot re-mint is gone. A stored code
    an operator no longer trusts is replaced by stopping the server, changing/deleting the file, and starting again
    (a missing/empty/unreadable file mints fresh; an unreadable one warns). Pinning via `IDNET_WEB_TOKEN` stays the
    recommended way to keep the credential out of the data dir, but it is no longer the only way to keep one code
    across restarts.
  - **Backup/rotation consequences.** `<data>/web-token` lives in the data dir, so it **rides in every backup
    archive** (the exclusions are only `security.json`, `tls/`, `idnet.db*`, `bundle-extract/`, the backup dir and
    `*.tmp`): the archive is a
    credential dump including the admin code of the boot it snapshot — since #236 a **restored server keeps serving
    that archived code** (the file is read back). Treat archives like secrets, and note a pinned code (`web.env`
    beats the file) is what makes a restored host's credential differ from the archive's.
- **Tell the server which proxy to believe**: the **trust-proxy list** (plan
  admin-public-exposure-hardening task 04; edited on the Web UI `server access` card via `PUT /api/settings/trust-proxy`
  since [#236](https://github.com/idchrono/id-network/issues/236) — takes effect on the next request, no restart).
  Boot override: env
  `IDNET_WEB_TRUST_PROXY` (comma-separated entries) hard-overrides the persisted list for the process — `GET` on the card then reports `source: "env"` and a `PUT` only persists.
  A malformed env entry fails startup like any bad option (stderr message + usage, exit 2); a garbage persisted list only warns and starts with
  nothing trusted. Enabling trust with the web ui off logs a Warn and does nothing. Semantics
  (`src/IdNet.Server/Web/WebServer.cs`, `src/IdNet.Server/Web/ProxyTrust.cs`):

  | aspect | behavior |
  |---|---|
  | headers honored | `X-Forwarded-For` + `X-Forwarded-Proto` only |
  | trusted peers | **exclusively** your list — ASP.NET's implicit defaults (loopback/RFC1918) are cleared first |
  | untrusted peer sends the headers | dropped entirely — spoofing mints no fresh lockout bucket and hides no source |
  | where installed | top of the pipeline of BOTH web hosts (loopback + mesh listener), before the session gate |
  | effect on login lockout | `RemoteIpAddress` is rewritten to the real client, so the 5-failures-per-60 s lockout keys per client instead of collapsing onto the proxy address (`AuthEndpoints.RemoteAddress`) |
  | effect on join links | links are built from the request origin (`{request-scheme}://{request-host}/join/{token}`, `ClientsEndpoints`); `Request.Scheme` follows `X-Forwarded-Proto`, so "Add device" hands out `https://<your domain>/join/<token>` — the address the admin UI was opened on, no WAN IP or web port |
  | unset | forwarded headers are never trusted — direct-connect behavior, byte-for-byte unchanged |

## NPM setup

0. **Leave the bind loopback unless you have a reason.** This guide's shape is NPM on the same host hitting
   `127.0.0.1:<web-port>`; moving the bind (the Web UI `server access` card) does not add TLS, it only widens who can reach the plain-HTTP port. If a
   default-deny firewall runs ([Host hardening](deploy-run.md#host-hardening-server-vps)), a widened bind needs the matching
   `--web-allow <cidr>` — it opens the web port for that network without granting forwarded-header trust.

1. **Same host.** With the default bind the admin endpoint exists only on the server machine's loopback, so run NPM
   on that same host (or terminate its own tunnel there). (A deliberate non-loopback LAN bind (server access card, restart-applied) lets NPM live elsewhere,
   but it puts the admin UI on that network in plain HTTP — keep it to a trusted one.) The *Forward target* depends on
   how NPM runs:
   - **native nginx / NPM with `network_mode: host`** — NPM shares the host's network namespace, so
     `http://127.0.0.1:<web-port>` (default `8787`) reaches the admin directly.
   - **NPM in Docker on a bridge network** (the stock compose file) — `127.0.0.1` inside the container is the
     container itself, **not** the host, so a `127.0.0.1` target never reaches the admin. Forward to the bridge
     gateway (`http://172.31.99.1:<web-port>` / `http://host.docker.internal:<web-port>`) and add the hostloop DNAT
     from [Nginx Proxy Manager in Docker](#nginx-proxy-manager-in-docker-bridge-network).
2. **TLS.** Issue/select a certificate, enable **Force SSL**, and turn on **HTTP/2** and **HSTS** per your
   risk appetite. This is what makes logins and join-link fetches confidential in transit — plain HTTP to
   the browser leaks the token on every un-redirected request.
3. **SSE passthrough for `/api/events`.** The live-updates stream answers `Content-Type: text/event-stream`,
   `Cache-Control: no-cache` and an `X-Accel-Buffering: no` header, and pins a comment ping every 15 s so
   proxies don't drop idle streams (`src/IdNet.Server/Web/EventsEndpoint.cs`). nginx honors
   `X-Accel-Buffering` by default, but with NPM set it explicitly too under the proxy host's Custom
   Settings: `proxy_buffering off;` plus long read timeouts (e.g. `proxy_read_timeout 3600s;`) so the
   stream survives quiet periods. Verify after go-live: the Devices list must update within seconds of a
   peer connecting — if it only refreshes on reload, buffering/timeouts are still eating the stream.
4. **Match the trust-proxy list to NPM's source address as the server sees it.** Host-network/native NPM →
   `127.0.0.1`; NPM in Docker behind the hostloop DNAT → the compose network's subnet
   (e.g. `172.31.99.0/24` — DNAT rewrites only the destination, so the server sees the container's
   own address); NPM reached over another interface or tunnel → that IP or CIDR
   (e.g. `10.0.0.9`, or the env `IDNET_WEB_TRUST_PROXY=10.0.0.0/24`). List the proxy itself, not
   client ranges — clients' real IPs arrive *inside* the forwarded headers and never need trust entries.
   The list is edited live on the Web UI `server access` card (`PUT /api/settings/trust-proxy`, #236 — the next request already keys on it).
   Scripted at deploy: run `sudo ./idnet-server install-service --trust-proxy <IP|CIDR>` on the host (repeatable; non-secret,
   safe in argv) — the entries land in one `Environment=IDNET_WEB_TRUST_PROXY=` line in the unit (the env hard-overrides the
   persisted list while set). `--web-allow` belongs
   to the firewall script instead (`ssh root@<host> 'sh -s -- --tcp 7443 --udp 7443 --web-allow <cidr>' < scripts/open-firewall.sh`).
5. **Harden the proxy host** — the Advanced-tab snippet in [NPM hardening](#npm-hardening-advanced-tab) (no access
   log, security headers). Client updates need nothing from the proxy: since #461 clients fetch them from GitHub
   Releases, and the server serves no `/downloads/` any more.

## Nginx Proxy Manager in Docker (bridge network)

The usual NPM install is a compose project whose container sits on a Docker bridge network. The admin listens on
the host's `127.0.0.1` only, which a bridged container cannot reach — its `127.0.0.1` is its own. The layout that
works without opening the admin on any non-loopback address (example values; the subnet is arbitrary, pick one
that is free on the host):

```
browser ──443──▶ NPM container 172.31.99.x ──▶ 172.31.99.1:8787 (bridge gateway = the host)
                                                  │ nat PREROUTING DNAT (hostloop) → 127.0.0.1:8787
                                                  ▼ host INPUT on the bridge — needs the ufw rule below
                                               idnet-server admin 127.0.0.1:8787 (sees source 172.31.99.x)
```

1. **Pin the network and `host.docker.internal`** in the NPM compose file (e.g. `/opt/npm/docker-compose.yml`), so the
   gateway address never changes and the proxy host can name it:

   ```yaml
   services:
     app:
       image: jc21/nginx-proxy-manager:2.16.0   # pinned tag — never :latest (see NPM hardening)
       restart: unless-stopped
       ports:
         - "80:80"
         - "443:443"
         - "127.0.0.1:8123:81"                  # NPM's own admin UI: loopback only → ssh -L 8123:127.0.0.1:8123 <host>
       volumes:
         - ./data:/data
         - ./letsencrypt:/etc/letsencrypt
       extra_hosts:
         - "host.docker.internal:172.31.99.1"   # the bridge gateway; "host-gateway" would resolve to docker0, not this network
       networks: [npm_net]
   networks:
     npm_net:
       name: npm_net
       ipam:
         config:
           - subnet: 172.31.99.0/24
             gateway: 172.31.99.1
   ```

   Proxy host → *Forward Hostname/IP* `172.31.99.1` (or `host.docker.internal`), port `8787`, scheme `http`.

2. **hostloop DNAT** — rewrite the container's connections to the gateway's web port onto the host loopback.
   Linux drops packets to `127.0.0.0/8` arriving on a non-loopback interface unless `route_localnet=1` is set on that
   interface; set it on **the NPM bridge only**, never on `all`/`default` — globally it would make every loopback-only
   service routable from any interface (the class of bug behind kube-proxy's CVE-2020-8558).

   ```bash
   sudo tee /opt/npm/hostloop.sh >/dev/null <<'EOF'
   #!/bin/sh
   # DNAT the NPM bridge network to the loopback-only idnet admin. Idempotent; run at boot by npm-hostloop.service.
   set -eu
   SUBNET=172.31.99.0/24   # the compose network's pinned subnet
   GW=172.31.99.1          # its gateway = the host's address on the bridge
   PORT=8787               # idnet web port
   i=0                     # the bridge (br-<id>) is the interface holding $GW; wait for docker to create it
   while :; do
     BR=$(ip -o -4 addr show | awk -v a="$GW/" 'index($4, a) == 1 { print $2; exit }')
     [ -n "$BR" ] && break
     i=$((i + 1)); [ "$i" -lt 30 ] || { echo "hostloop: no interface holds $GW" >&2; exit 1; }
     sleep 1
   done
   sysctl -qw "net.ipv4.conf.$BR.route_localnet=1"   # this bridge only
   set -- PREROUTING -i "$BR" -s "$SUBNET" -d "$GW" -p tcp --dport "$PORT" -j DNAT --to-destination "127.0.0.1:$PORT"
   iptables -t nat -C "$@" 2>/dev/null || iptables -t nat -I "$@"
   EOF
   sudo chmod 0755 /opt/npm/hostloop.sh
   ```

3. **Oneshot unit after Docker** — the DNAT rule and the sysctl are not persistent; re-apply them at every boot and
   every Docker restart (`PartOf=`):

   ```bash
   sudo tee /etc/systemd/system/npm-hostloop.service >/dev/null <<'EOF'
   [Unit]
   Description=DNAT the NPM bridge to the loopback idnet admin
   After=docker.service
   Wants=docker.service
   PartOf=docker.service

   [Service]
   Type=oneshot
   RemainAfterExit=yes
   ExecStart=/opt/npm/hostloop.sh

   [Install]
   WantedBy=multi-user.target
   EOF
   sudo systemctl daemon-reload && sudo systemctl enable --now npm-hostloop
   sudo iptables -t nat -S PREROUTING | grep '127.0.0.1:8787'   # the DNAT rule
   ```

   If the compose network is ever recreated (new `br-<id>`), run `sudo systemctl restart npm-hostloop`.

4. **Firewall rule** — after DNAT the packet enters the host's INPUT chain **on the bridge interface** (not `lo`, so
   ufw's loopback accept does not cover it) with the container's source address; a default-deny INPUT drops it.
   Deploy with the NPM subnet as trusted proxy — the same value serves both the server's trust-proxy list and the
   firewall ([Host hardening](deploy-run.md#host-hardening-server-vps)):

   ```bash
   ssh root@<host> 'sudo /usr/local/bin/idnet-server install-service --trust-proxy 172.31.99.0/24'   # forwarded headers + unit
   ssh root@<host> 'sh -s -- --tcp 7443 --udp 7443 --trust-proxy 172.31.99.0/24' < scripts/open-firewall.sh
   # the firewall step adds: ufw allow proto tcp from 172.31.99.0/24 to any port 8787
   ```

   NPM's own 80/443 need no ufw rule — Docker-published ports bypass ufw. There is no downloads port any more
   (issue #40), and since #461 no `/downloads/` route either. On a host deployed before issue #40, the separate downloads port is **removed — delete the stale
   rule** after the redeploy: `sudo ufw status numbered | grep 8789`, then `sudo ufw delete allow 8789/tcp`
   (firewalld: `sudo firewall-cmd --permanent --remove-port=8789/tcp && sudo firewall-cmd --reload`).

## NPM hardening (Advanced tab)

Proxy host → **Advanced** → *Custom Nginx Configuration* (lands in the generated `server {}` block). The complete
content, including the SSE settings from setup step 3:

```nginx
proxy_buffering off;                 # SSE /api/events (setup step 3)
proxy_read_timeout 3600s;
access_log off;                      # the SSE / backup-download URLs carry ?session= (or ?token=)
more_clear_headers Server;           # no "Server: openresty"
more_set_headers "X-Frame-Options: DENY";
more_set_headers "X-Content-Type-Options: nosniff";
more_set_headers "Referrer-Policy: no-referrer";
more_set_headers "Content-Security-Policy: frame-ancestors 'none'";
```

No `location /downloads/` block: since #461 the server serves no `/downloads/` (the path answers `404`). A host
configured before issue #40 may still carry `location /downloads/ { proxy_pass http://…:8789; … }` here — **delete the
stale block**: it proxies to a port nothing listens on any more.

- **Why `more_set_headers`, not `add_header`.** nginx inherits `add_header` from the server level into a location
  only if that location has **no** `add_header` of its own — and NPM's generated `location /` has one (HSTS, when
  enabled). Server-level `add_header` lines would therefore be silently dropped for every proxied response.
  `more_set_headers` (headers-more, compiled into NPM's openresty) is not subject to that rule and also applies to
  error responses (e.g. the `401`s of `/api/…`). **Fallback** if a build lacks headers-more (NPM marks the host
  *offline* because `nginx -t` fails on an unknown directive): drop the `more_*` lines and add a **Custom location**
  `/` forwarding to the same target, with `add_header X-Frame-Options "DENY" always;` (and likewise for the other
  three headers) plus the HSTS header again in its gear box — a location's own `add_header` replaces every
  inherited one.
- **Why access log off and `no-referrer`.** `EventSource` cannot send headers, so the SPA's live stream is
  `/api/events?session=<session>` (`?token=<admin code>` with 2FA off) and backup downloads use the same query
  fallback ([web-api-contract](../server/web-api-contract.md)). A session is a full admin credential for up to its
  30-minute sliding lifetime; NPM's per-host access logs keep these URLs in `data/logs/` (mode `0644`) and in their
  rotated copies. `access_log off;` stops recording them; `Referrer-Policy: no-referrer` keeps them out of `Referer`
  headers sent to any other site. **Delete the logs already written** (after saving the proxy host, so nothing new
  is appended):

  ```bash
  sudo zgrep -lE '[?&](session|token)=' /opt/npm/data/logs/proxy-host-*_access.log* | xargs -r sudo rm -f --
  ```

  If a `?token=` (the admin code itself) was in them, treat that code as burned and rotate it
  (re-run `idnet-server install-service --web-token-stdin` with the new code).
- **No `/downloads/` to expose (since [#461](https://github.com/idchrono/id-network/issues/461)).** Until #461 this
  proxy host also served the server's unauthenticated `/downloads/*` and the guide had the HTTPS root saved as the
  server's public update source. The server hosts no client downloads and announces no update source any more:
  clients update from the [official update feed](../features/client-updates/official-update-feed.md) (GitHub
  Releases) and the server updates itself from the Maintenance page's **Server updates** card, so nothing about
  updates goes through this proxy ([deploy-run → Moving to GitHub-only updates](deploy-run.md#moving-to-github-only-updates-spec-461)).
- **Pin the NPM image** (`image: jc21/nginx-proxy-manager:<release tag>`, never `:latest`), then
  `docker compose pull && docker compose up -d` in the compose dir. Upgrade deliberately: re-check `curl -sI` for the
  headers after every bump (the headers-more module is what this snippet relies on).
- **Verify**: `curl -sI https://<domain>/` and a `401` from e.g. `curl -sI https://<domain>/api/clients` both carry
  `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`,
  `Content-Security-Policy: frame-ancestors 'none'` and your HSTS header, and no `Server:` line. After a login and a
  few seconds of live updates, `sudo grep -c 'session=' /opt/npm/data/logs/proxy-host-*_access.log` → `0` (or no file).

## What changed for exposure (plan admin-public-exposure-hardening)

| area | before | now |
|---|---|---|
| startup log lines | full admin code printed (`admin code: <token>`) in all three web-UI lines | masked everywhere: first 4 chars + `…` (`AdminToken.MaskToken`, `src/IdNet.Server/Program.cs`) — journald, the stored logs in `<data>/idnet.db` and the Logs tab all see only the mask |
| weak operator codes | accepted silently | one startup Warn below 16 chars (length only; recommends ≥32 random), non-fatal |
| backup archives | contained root-level `security.json` (base32 TOTP secret) | excluded from every tar.gz (`src/IdNet.Server/Backup/BackupService.cs`) ⇒ **restoring an archive brings the admin up with 2FA OFF** — re-enroll via the Access page (2FA) or clear state with `--web-totp-reset` |
| auth/config POSTs with missing or malformed JSON body / Content-Type | raw 500 on some routes; login failures could bypass lockout accounting | defined client errors: `POST /api/auth/login` counts it as a failed login (uniform 1 s delay, 401, toward lockout); `/api/security/totp/confirm·disable`, `POST /api/clients`, `PATCH /api/backups/config` answer their existing 400s (`AuthEndpoints.cs`, `ClientsEndpoints.cs`, `BackupsEndpoints.cs`) |
| behind a reverse proxy | forwarded headers never honored — every client shared the proxy's address (one lockout bucket, http join links) | opt-in trust list via the trust-proxy setting (a flag when this plan shipped; Web UI list + env override since #236); unset keeps direct-connect behavior exactly |
| login brute force, code replay, login body size, pre-2FA sessions ([#314](https://github.com/idchrono/id-network/issues/314)) | lockout checked before the attempt was counted, so concurrent requests all got past it; one bucket per IPv6 address; a used code replayable for ~90 s; login read bodies up to Kestrel's 100 MB; sessions minted on the bare token while 2FA was off stayed valid after enabling it | atomic per-source admission (failures + in-flight attempts ≤ 5, else `429`), IPv6 sources grouped by `/64`; a server-wide budget — 10 correct-token/wrong-code logins in 15 min suspend code checks for 15 min with one `[security]` Warn naming a token compromise (a wrong token never counts); a used login/disable code is rejected (RAM-only, so a restart forgets it); login body capped at 4 KiB (oversize → uniform `401`, a failed login); confirming 2FA clears every session ([web-api-contract](../server/web-api-contract.md#post-apiauthlogin--obtain-a-session--token-code-)) |

## Go-live checklist

1. **Pin a strong token first**: env `IDNET_WEB_TOKEN` (argv is never a token source — the removed `--web-token` flag of #236 was its last argv shape), ≥32 random characters (below 16 the
   server Warns at start). Remember the code lives only in your env file now — logs show just the mask; on
   script-installed hosts that file is `/etc/idnet/web.env`. Without a pin the generated code is not in the log
   either: read it from `<data>/web-token` (0600, one Warn names the path) — since #236 that file is also read back, so the code
   survives restarts; pin anyway, before exposing anything, to keep the credential out of the data dir and its backups. A re-run of `idnet-server install-service` without a token keeps the
   token already stored there (`--web-token-stdin` / `--web-token-file` replaces it), so upgrades never rotate or lose
   your code.
2. **Rotate any code that ever appeared in pre-fix logs.** Masking protects fresh boots only: day files and
   journald written before the masking fix still contain the full old code, and `GET /api/logs` serves those lines
   back verbatim to anyone authenticated. If such a host was reachable beyond loopback, treat the code as
   burned: restart with a new one and prune/archive the old log files.
3. **Enroll TOTP BEFORE creating the public proxy host** — Access page (2FA) → setup → confirm
   (`/api/security/totp/setup·confirm`). Once the URL is on the internet, token-only auth means every bot
   on the net aims at your single static credential; sessions then guard everything under `/api/`. Since
   [#439](https://github.com/idchrono/id-network/issues/439) the guarantee holds even if `security.json`
   becomes unusable: the server no longer falls back to token-only — the gate stays up, sign-in is refused
   with a `503` naming the fix, and the recovery is host access (step 6).
4. **Put NPM's source IP/CIDR in the trust-proxy list** — live on the Web UI `server access` card (no restart), or scripted (`install-service --trust-proxy`, env override). Without it all login traffic shares one
   lockout bucket (NPM's address): five failures from any attacker 429 *every* admin for 60 s — and join
   links come out as `http://<your domain>/join/<token>`. With it, lockout is per real client and links are
   `https://<your domain>/join/<token>`.
5. **Smoke-test through the proxy**: login + SSE live updates (step 3 above), "Add device" shows a join link
   that is exactly `https://<your domain>/join/<token>` (no IP, no `:8787`) and opens from a phone, a backup
   create/download round-trip.
6. **Know the restore semantics**: archives no longer carry `security.json`, so a restored server answers
   with 2FA off until you re-enroll (or run once with `--web-totp-reset`) — a **missing** file stays
   "two-factor off", and that is what makes a clean restore work. A file that exists but cannot be used —
   invalid JSON, zero-length after a crash, or unreadable by the service user after a root-run copy or
   restore — **fails closed** since [#439](https://github.com/idchrono/id-network/issues/439): the gate
   stays up, sign-in is refused (`503` naming the fix; one Error line names the failure class), and the
   process keeps serving everything that does not depend on the admin UI. Recovery is host access: fix the
   file (readable by the service user, mode 0600) or remove it as root — equivalent to `--web-totp-reset`:
   two-factor then starts off; re-enroll — and restart.
7. **Harden the host first**: patching, key-only SSH + fail2ban and the default-deny `scripts/open-firewall.sh` from
   [Host hardening](deploy-run.md#host-hardening-server-vps).
8. **Dockerized NPM reaches the admin**: compose subnet + `host.docker.internal` pinned, `npm-hostloop.service`
   enabled (DNAT + `route_localnet` on the bridge only), deployed with `scripts/open-firewall.sh --trust-proxy <npm subnet>`
   ([Nginx Proxy Manager in Docker](#nginx-proxy-manager-in-docker-bridge-network)) — and it all survives a reboot.
9. **Advanced-tab hardening in place**: `access_log off;`, the four `more_set_headers` headers verified with
   `curl -sI`, old access logs with `session=`/`token=` deleted, NPM image tag pinned, no custom
   `location /downloads/` left from before issue #40 ([NPM hardening](#npm-hardening-advanced-tab)).


## Caveats

- The SSE/backups-download query fallbacks put the credential in a URL (`?token=` / `?session=`, by design —
  `EventSource` cannot set headers). If NPM access logs are enabled for this host, those URLs land in them:
  set `access_log off;` for the admin proxy host and delete the old logs
  ([NPM hardening](#npm-hardening-advanced-tab)).
- With an empty trust-proxy list the join link is `http://<your domain>/join/<token>`: the host follows the `Host` header
  NPM forwards, but the scheme is the raw `http` between NPM and the server. NPM's Force SSL redirects it to https,
  yet that first request — carrying the single-use token, i.e. the device's private key and the server public key
  (`serverPubHex`) it will trust — goes out in clear (an on-path attacker could read the key or swap the server key). Set the
  trust list (checklist step 4) so the link is `https://` from the start.
- Sessions are RAM-only: every server restart drops them and the SPA re-shows the login gate — expected, not
  a proxy bug ([web-api-contract](../server/web-api-contract.md)).
- The mesh listener (admin UI on the embedded server node's overlay IP) gets the same routes *and* the same
  forwarded-header treatment when the trust list is set; it stays mesh-internal either way
  ([server.md](../server/server.md)).
