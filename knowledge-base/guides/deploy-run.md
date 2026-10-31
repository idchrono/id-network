---
type: Guide
title: Deploy and run
description: "End-to-end deployment guide: binary server deploy over SSH (deploy-server.sh / install-service-linux.sh), the target's root/passwordless-sudo requirement, host hardening of the server VPS (unattended-upgrades with 04:00 auto-reboot, key-only sshd drop-in + fail2ban, --firewall default-deny via scripts/open-firewall.sh), client release publishing from the admin web UI for self-updates, client join, verification, revocation, DNS, the UDP/TCP data-plane transport choice, setting the log level (IDNET_LOG_LEVEL / --log-level), backups/restore, update/rollback, migrating the legacy container deploys in place."
tags: [deployment, operations, guide, systemd, sudo, firewall, hardening]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-31T15:28:33Z }
sources:
  - id: logging-engine
    resource: src/IdNet.Core/Logging/IdNetLogging.cs
    title: IDNET_LOG_LEVEL, default debug, console minimum max(info, level), flag-over-env resolution
  - id: server-program
    resource: src/IdNet.Server/Program.cs
    title: server --log-level / IDNET_LOG_LEVEL; --verbose / IDNET_VERBOSE deprecated and ignored; masked admin code log lines, weak-code Warn, --web-trust-proxy (plan admin-public-exposure-hardening)
  - id: client-cli
    resource: src/IdNet.Client.Core/Cli/CliOptions.cs
    title: desktop client --log-level / IDNET_LOG_LEVEL
  - id: deploy-script
    resource: scripts/deploy-server.sh
    title: --trust-proxy forwarded verbatim to the installer; pinned-token reuse + migration from container.env / current unit ExecStart into /etc/idnet/web.env; binary reuse only on a clean-HEAD marker (plan deploy-scripts-token-and-trust-proxy); --firewall streams open-firewall.sh over ssh stdin after the health wait, --ssh-port from the target's $SSH_CONNECTION (plan vps-external-security-hardening)
  - id: open-firewall-script
    resource: scripts/open-firewall.sh
    title: default-deny host firewall run on the target — ufw (ssh plain allow first, idnet ports, downloads port, in on idnetE*, --trust-proxy → web port, default deny incoming / allow outgoing, enable last), else firewalld permanent rules + trusted zone + rich rules, else a manual note; --dry-run (plan vps-external-security-hardening)
  - id: installer-script
    resource: scripts/install-service-linux.sh
    title: repeatable --trust-proxy → per-entry --web-trust-proxy in the server unit's ExecStart (other roles note + ignore); --web-token written atomically to /etc/idnet/web.env (0600 root:root), units read it via EnvironmentFile=-
---

# Deploy and run

How to run the server (the standalone **`idnet-server` binary under systemd** — containerization was removed;
hosts that ran the old container deploys are migrated in place by `deploy-server.sh`, see section 2), add clients,
and join nodes. Both binaries come from [`scripts/build.sh`](../../scripts/build.sh) (`artifacts/idnet-server`,
`artifacts/idnet-client-linux`, plus `artifacts/idnet-android.apk`) — they bundle the .NET runtime, so target hosts need
no dependencies installed. Clients are added through the server's **web UI** rather than by distributing a shared
secret.

> **TL;DR flow:** build → deploy the server (`deploy-server.sh vps`, or locally `install-service-linux.sh server`; no PSK
> needed) → open the web UI → **Add device** → a **one-time join link** + QR appear → open/scan the link (phone:
> "Open in idnet app"; Linux: `idnet-client-linux --config <link>`). This is the ONLY join flow — every device is a
> per-client record (the removed legacy shared-PSK/local-keypair form is refused by the server). The deployed server
> IS the mesh's internet exit out of the box (embedded, always on) — one SSH trip gives you coordination, relay,
> admin UI and egress; no separate exit host is needed.

## 0. Build (any dev machine)

```bash
# both binaries (self-contained single-file):
./scripts/build.sh                            # -> artifacts/idnet-server + artifacts/idnet-client-linux (+ idnet-android.apk when an android toolchain is present; --android / --no-android)
# version is YYYY.MM.DD.HHMMSS, stamped inside each binary via InformationalVersion (not in the file name);
# pin with --version V or $BUILD_VERSION if you want reproducible builds.
```

## 1. Distribute the client binaries

```bash
scp artifacts/idnet-client-linux user@client:~/bin/    # then chmod +x there
```

(The server binary is not distributed by hand — `deploy-server.sh` builds and ships it to the VPS itself.)

## 2. Start the server (on the VPS)

Open **both** TCP and UDP for the control/data ports in your firewall (defaults `7443`) — `--firewall` does it on the
host as part of a default-deny setup, see [Host hardening](#host-hardening-server-vps). The server needs **no
shared secret** to admit clients (they are minted in the admin UI); a PSK for the implicit `default` network is
minted if none is supplied (that network's clients use it; it persists in `networks.json`, so restarts keep it).

From any dev machine, without SSHing in first — [`scripts/deploy-server.sh`](../../scripts/deploy-server.sh) takes a
`user@host` and does the whole trip: builds the standalone binary locally for the target's architecture
(`linux-x64` / `linux-arm64`), rsyncs it + the installer to `/opt/idnet`, installs a **systemd unit**
(`idnet-server.service`) with the state in the host dir `/var/lib/idnet`, starts it and waits for the web port.

```bash
./scripts/deploy-server.sh root@1.2.3.4                      # server + desktop clients, one command (web UI on 127.0.0.1:8787)
./scripts/deploy-server.sh root@1.2.3.4 --no-clients         # server only (skip the client staging + publish)
./scripts/deploy-server.sh vps --firewall                    # also enable a DEFAULT-DENY ufw/firewalld allowing only ssh, the idnet + downloads ports, the mesh TUN (see Host hardening)
```

- **Server deploys publish desktop clients by default**: a plain `deploy-server.sh <host>` stages all desktop
  artifacts under ONE release stamp (same `build.sh` passes as `--publish-clients`; `jq` required locally;
  `CLIENT_RIDS` narrows the RID set), deploys the server, then publishes the staged release into the target's
  downloads dir (`<dl-dir>/<stamp>/`, newest-3 retention + merged `manifest.json` written over ssh) — one command
  ships server + clients. `--no-clients` skips staging + publishing (the target keeps serving whatever is already
  there); `--remove` / `--restore` never touch client artifacts. Staging happens BEFORE the server deploy, so a
  failed client build never touches a running server, and the staged linux-x64 `idnet-server` is reused by the
  deploy step on a clean tree (nothing compiles twice). Alternatively, releases can still be published from the
  **admin web UI's Downloads card** (reach it via `ssh -L 8787:127.0.0.1:8787 <host>`): pick a release folder
  (`scripts/build.sh` output or `deploy-server.sh --publish-clients DIR`), upload its whitelisted artifacts, and
  the server writes `<dl-dir>/<version>/`, merges + prunes `manifest.json`, and hot-reloads the catalog — no
  restart. `--publish-clients DIR` remains a local-only staging mode (staging into the dir you pick, newest-3
  retention + merged manifest there) — it never touches the server. `--dl [PORT]` / `--dl-dir DIR` set the
  endpoint port/dir forwarded to the installer; the unit gets `IDNET_DL=1 IDNET_DL_PORT=<port> IDNET_DL_DIR=<dir>`
  and serves artifacts publicly at `http://<host>:8789/downloads/` — **open `<dl-port>/tcp` in your cloud
  provider's firewall too** (`--firewall` covers local ufw/firewalld only). The newest 3 version dirs are kept;
  rollback = delete a release from the card (or publish an older retained folder again) — clients never
  auto-downgrade. Details: [downloads endpoint](../features/client-updates/downloads-endpoint.md), [client self-update](../features/client-updates/client-self-update.md).

Or locally on the VPS: `sudo scripts/install-service-linux.sh server` (`-n/--dry-run` previews; re-running updates in
place, and rewriting `/etc/sysctl.d/90-idnet.conf` is idempotent). The unit runs as a dedicated **`idnet`** system user
(non-root, no PSK file — see above) and grants `CAP_NET_ADMIN` + `/dev/net/tun` for the embedded exit node (the
server's one mesh member). Internet
exit is BUILT IN: the server always joins its own mesh as the `exit-node` device — it NATs members' internet traffic
out this host. No exit flags exist; an external exit-role client on another
host is optional ([External exit gateway & full tunnel via services](#external-exit-gateway--full-tunnel-via-services) below).

- **Exit boot persistence**: the installer writes `net.ipv4.ip_forward=1` to `/etc/sysctl.d/90-idnet.conf`, so a
  reboot restores forwarding before the service starts; the NAT chains + host shape are re-applied at every server
  start (install-only — never removed on shutdown).
- **VPS sizing**: exit traffic transits the server TWICE (public in → relay → loopback data-link out) with an extra
  encrypt/decrypt per frame versus a remote gateway. Public-NIC bandwidth is unchanged either way, but CPU per frame
  roughly doubles — and the exit is always on. Size CPU (not just bandwidth) accordingly; the per-minute stats counters
  (debug lines in `<data>/idnet.db` and the admin Logs tab while the [log level](#log-level) is `debug`) and [`GET /api/server/mesh`](../server/web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-admin)
  show whether the exit is up.

- The **server address** stamped into new configs and join links is auto-detected (IP-echo, then the observed
  client UDP source); pin it with `IDNET_PUBLIC_IP` (env) / `--public-ip` (flag) when auto-detection cannot work
  (CGNAT, no egress).
- The web UI **binds the host's loopback** (127.0.0.1:8787) — reach it with `ssh -L 8787:127.0.0.1:8787 vps`
  (deliberately never public; the bind address is not configurable). The pinned admin token is the only guard; pass
  `--web-token CODE` to pin one (sent over ssh stdin, never argv/logs) — on the target it lands in
  **`/etc/idnet/web.env`** (`0600 root:root`, written atomically); units read it via `EnvironmentFile=-/etc/idnet/web.env`,
  so it appears in no `ExecStart` / `ps` anymore. Without a pinned code the server generates one and logs it **masked**
  in every log line (`admin code: S3cr…` — first 4 chars + …), so an unpinned generated code is never printed in full
  anywhere: pin your own. An operator-supplied code under 16 chars warns once at startup (≥32 random recommended).
  Exposing the UI publicly through a TLS reverse proxy is documented in
  [web-admin-public-exposure](web-admin-public-exposure.md); trusted proxies are set per deploy with repeatable
  `deploy-server.sh --trust-proxy <IP|CIDR>` (forwarded verbatim to the installer → one `--web-trust-proxy` entry each
  in the server unit's `ExecStart`).
- **Backups** are a server feature in the web UI (schedule/retention, Create now, Download) — the archive is a
  full credential dump of `/var/lib/idnet` (0600, sha-256 in the listing) except two deliberate exclusions: root-level
  `security.json` (the TOTP secret) — restoring brings the web admin up with 2FA OFF, re-enroll via the Security tab or
  `--web-totp-reset` — and the live SQLite store `idnet.db*` (logs + traffic/host metrics; a hot WAL database cannot be
  archived consistently), so a restored node comes up with **empty logs and empty dashboard history**. Restore it with
  `./scripts/deploy-server.sh vps --restore idnet-backup-….tar.gz` (uploaded over ssh stdin: stop → safety-copy the
  data dir to `/var/lib/idnet.pre-restore-<stamp>` → extract → fix ownership → start).
- **Update** = re-run the script: binary and unit are replaced in place; a token pinned in an older unit's
  `ExecStart`/drop-in is picked up (`systemctl cat`) and moved into `/etc/idnet/web.env` automatically (precedence:
  explicit `--web-token` > legacy container.env > current unit). The version stamp lives inside the binary
  (`InformationalVersion`, `YYYY.MM.DD.HHMMSS`), not an image tag — build with a pinned `$BUILD_VERSION` for
  reproducible stamps; rollback is a re-run built from the older source state (data, PSK and web token survive).
  Clients can update themselves independently of server deploys: a release published through the admin UI is pushed
  live over the control channel (`update-notify`) and seeded at each new registration from the hot-reloaded catalog,
  so connected clients pick it up without reconnecting via
  self-update ([client self-update](../features/client-updates/client-self-update.md)).
  `--remove [--purge-data]` tears the unit down (+ optionally `/etc/idnet`, `/var/lib/idnet`).

### Migrating a host off the old container deploy

Hosts that ran the removed `deploy-container.sh` keep working until you migrate them — just run
`./scripts/deploy-server.sh <host>`: it detects the container-driven `idnet-server.service` (its ExecStart runs
docker/podman), stops the unit + the optional update timer, removes the ephemeral container and
`/etc/idnet/container.env`, keeps `/var/lib/idnet` (re-owned to the service user) and reuses the pinned web token —
existing clients keep working without re-joining. `--remove` on a migrated host also cleans up any leftover
container install best-effort. The old deploy scripts staged under `/opt/idnet` are removed with it; uninstalling
the docker/podman engine itself is left to the operator (optional).

## 3. Add a client (in the web UI)

In the browser: **Add device** → enter a name → the server mints the
device's X25519 node key, stores the record, and shows a **one-time join link**
(`http://<server>:<web-port>/join/<token>`) with a **QR code** and a live expiry countdown. The link is the credential
(it hands over the device's private key): 128-bit random token, **single-use** (the first import burns it), **valid
10 minutes**, never persisted or logged. The admin UI no longer shows the key itself — only the link.

- **phone**: scan the QR (camera → browser → join page) → tap **"Open in idnet app"** → the profile is imported; press
  Connect.
- **Linux desktop**: open the link in a browser → "Open in idnet app" (after `scripts/url-scheme.sh`), or headless:
  `idnet-client-linux --config <link>`.
- **headless**: `--config <link>` (fetches the config over HTTP and burns the link), or the join page's
  "Download config (.json)" as the file fallback.

Treat the link like the old config file — credential material, never log it. An expired/used link is gone: revoke the
device and add it again.

## 4. Join a node (on each device, Linux)

Needs **root or CAP_NET_ADMIN** — the agent creates the TUN interface and edits routes itself (`ip addr/link/route`).
`--config` takes the one-time **join link** (or a saved config FILE); the link carries the key + PSK, so nothing else
is needed:

```bash
sudo idnet-client-linux --config 'http://vps.example.com:8787/join/AbC…' --web off
# log shows, e.g.: mesh up: idnet0 = 100.64.x.y/16
```

To avoid `sudo` entirely, grant just what's needed once per binary:

```bash
sudo setcap cap_net_admin+ep ~/bin/idnet-client-linux  # then run it unprivileged
```

## 5. Verify the mesh

From any member, ping another node's overlay address (the `100.64.x.y` printed at join time):

```bash
ping 100.64.x.y        # traffic is encrypted end-to-end; direct if possible, else via server relay
ip addr show idnetN    # this host's mesh IP
```

## Revoke a client

In the web UI, **Revoke** on a client row: the server marks the record revoked, drops the live session, and refuses the
device's next (re)registration (`client revoked`). Any **unspent join link** of the device dies with it (revocation is
checked when the link is redeemed); the record stays for the audit trail (and its name can be re-minted).

## One network, web UI and DNS

### The single `default` network

The server hosts exactly ONE network — the implicit **`default`** (`100.64.0.0/16`); there is no network management
(create/rename/delete are gone from the API and the web UI) and no per-network anything. Every client joins
`default`; its PSK is the supplied one (or a minted one), persisted in `<data>/networks.json`:

- Client configs carry `network: "default"` (the wire field stays); an old default-network client reconnects with no
  re-import.
- **Upgrading a deployment that created networks**: a created network's clients stop connecting — their MACs verify
  against a PSK the single-network server no longer hosts. Re-import a config for each such device from the server
  web UI (the refusal reason says so). The upgrade itself is lossless for the data dir: an old `networks.json` with
  created rows loads fine — the `default` row's PSK is used and the created rows are ignored with a logged warning;
  old `clients.json` rows (extra `network` field) deserialize-tolerated. See
  [security-and-limitations.md](../core/security-and-limitations.md) for what the single network changes in the trust model.

### DNS (client-side; plan dns-two-mode-unification)

The server serves no DNS — there is no `:53` on the exit node, no `Register.Dns` capability, no DNS push on the
wire, and no `--doh-url` / `IDNET_DOH_URL` flag. DNS is a per-client choice made on each device
([client DNS modes](../features/system-dns/client-dns-modes.md)):

- **`system` (default)** — the client never touches the machine's DNS; `*.idnet` names do not resolve for
  applications (peers stay reachable by overlay IP). Full-tunnel exit egress carries :53 like any other traffic.
- **`direct-doh`** — the client runs a zone-only resolver (`*.idnet` → overlay IP from its live peer list; the
  device-name conventions below still hold) plus DoH forwarding for foreign names from the client's own connection,
  and redirects the machine's system DNS at it (Linux `IDNETDNS` iptables chain, macOS pf block, Windows adapter
  DNS override; Android points the VPN's resolver at the in-tunnel responder). Failures degrade to `system`
  automatically.
- Device name = config `name` (web "Add device"), sanitized to a DNS label (lowercase, non-alnum → `-`, ≤ 63 chars); a
  collision resolves to `<name>-<nodeId[:6]>` for the later joiner, so both names stay resolvable. The
  plain name is stable per device across restarts (re-claim, like IP leases).

## Legacy flow — REMOVED

The old shared-PSK + local-keypair join (a config with just `server`/`ports`/`pskHex`, no `nodeKeyHex`) no longer
exists: the server requires `Register.Network` on every join and a per-client `clients.json` record on **every**
network (the `default` network included), and client configs must carry `nodeKeyHex`/`clientId`/`network`
(`ClientConfig.Parse` rejects the old form). Old deployments' devices must be re-minted through the web UI
(**Add device**) and re-imported from the fresh join link; their old configs/profiles stop working at connect time
with a hint to import a fresh config. The default network's PSK still exists, but it alone no longer admits a device.

Likewise, **containerization is removed**: `Dockerfile` / `Dockerfile.server`, `compose.yaml`, the entrypoint and
`scripts/container.sh` are gone from the repo, along with the container deploys (`deploy-container.sh`,
`deploy-client-container.sh`). The standalone binary deploy above is the only form. Hosts still running a container
install migrate in place — server via section 2's migration note; client by re-running
`install-service-linux.sh desktop` (see below; the consumer role deploy uses `deploy-client-node.sh`), which replaces the legacy `idnet-client.service`, moves its state from
`/var/lib/idnet-client` to `/root/.config/idnet` and reuses `/etc/idnet/client.json`.

## Log level

Every node keeps `debug | info | warn | error` lines; the effective level is the minimum written to its SQLite log
store, ring and web UI Logs view ([file logging](../features/logging/file-logging.md#levels)). Resolution:
`--log-level LEVEL` flag, else env **`IDNET_LOG_LEVEL`**, else the persisted setting (`settings.json` under the data
dir on the server / config dir on a client), else the code default **`debug`**. An invalid flag/env value refuses to
start (usage error, exit 2). The stdout/stderr mirror — what journald sees — never carries debug (minimum `info`, or
the configured level if higher), so read debug lines from the Logs UIs or the database.

**The level is realtime**: each side's Web UI Logs view has a level selector (`PUT /api/logs/level`) that takes effect
without a restart and persists to settings.json — surviving reboots as long as no flag/env overrides it (a startup
flag/env wins for the whole boot and the UI says so with a warning). Use the env/flag route below when you want a
setting that survives even UI changes and re-deploys pinned in the unit.

**Current stage: stabilization / trial operation.** The default `debug` is deliberate — every node writes the full
diagnostic trail without any setting. **At the end of trial operation** (operator decision) switch deployed nodes to
`info` — either flip it live from each web UI (persists; nothing to restart), or set `IDNET_LOG_LEVEL=info` and
restart them — no rebuild, no redeploy. A later release will flip the code default to `info` (separate future task);
nodes that already configured a level are unaffected by it.

| node | how to set the level |
|---|---|
| server (systemd) | drop-in so re-deploys keep it: `sudo systemctl edit idnet-server` → `[Service]` / `Environment=IDNET_LOG_LEVEL=info`, then `sudo systemctl restart idnet-server` (or add `--log-level info` to `ExecStart` for a manual run) |
| Linux desktop client (systemd) | same drop-in on `idnet-client-linux`: `Environment=IDNET_LOG_LEVEL=info`; foreground runs: `--log-level info` or the env |
| macOS client | `--log-level info` on the command line, or `IDNET_LOG_LEVEL` in the environment of the process (e.g. the LaunchDaemon's `EnvironmentVariables`) |
| Windows service | add `"--log-level","info"` to the generated `service-args.json` beside the exe (re-running the installer regenerates the file, dropping the edit), or set the service's own environment: `reg add HKLM\SYSTEM\CurrentControlSet\Services\idnet-client-win /v Environment /t REG_MULTI_SZ /d IDNET_LOG_LEVEL=info`; restart the service |
| Android | no flag/env and nothing persists: the in-app Logs view can move the level for the current run only; the default changes only with a release |

**`IDNET_VERBOSE` / `--verbose` are deprecated and ignored**: still accepted so old units start, but they no longer
change anything — diagnostics follow the log level. Remove them from units at the next touch.

## Notes & troubleshooting

- **`ssh user … is not root and has no passwordless sudo`** → the deploy script's pre-flight probe (section
  "Remote host permissions"); fix the target's sudoers, or deploy as `root@<host>`. Typing the command with a stray
  character glued to `--web-token '<code>'` (e.g. `…f1c0'Z`) silently changes the pinned token — drop it.
- **Ports**: the VPS must accept inbound TCP *and* UDP on the control/data ports. Clients only make outbound
  connections. Behind a router/NAT, forward **both protocols** — forwarding only TCP is a classic trap: presence/join
  work (control plane is TCP) but no traffic ever flows (`ip -s link show <tun>` RX stays 0 on the gateway; overlay
  pings fail). Verify with `sudo tcpdump -ni any udp port 7443` while a client sends something. (Nodes on the
  [tcp transport](#tcp-data-plane-transport) need only the TCP port — their whole data plane rides it.)
- **Secret mismatch / revoked** → a node registers but is rejected (bad MAC, or `client revoked`) and never gets an
  overlay IP; the server logs the refusal reason (`[mesh] ! refused … : <reason>`). For a revoked device, re-add it.
- **No direct path** (symmetric NAT): traffic transparently falls back to server relay — connectivity still works, just
  slower.
- **Server restart**: live membership is in-memory; all nodes re-register and re-handshake automatically on their next
  activity. `clients.json`/`networks.json` persist under `/var/lib/idnet`, so records survive. tcp-transport nodes
  re-open their data-link with the new registration's token on their own.

### TCP data-plane transport

Each client chooses its data-plane transport (plan tcp-data-transport): **`udp`** (default — direct peer-to-peer where
NAT allows, server relay otherwise) or **`tcp`** — every mesh frame of that client rides ONE TCP connection (the
*data-link*) to the server's existing control port (`7443/tcp`, no extra port or firewall rule) and is relayed by the
server, even between two peers that could talk directly. udp and tcp clients interoperate freely; the server needs no
configuration (a current server always offers data-links; an older server simply leaves tcp-configured clients on UDP —
the desktop log then shows `mesh up: … · tcp→udp (server lacks data-link)`).

- **When to use tcp**: only where UDP is the problem — UDP blocked or policed, aggressive UDP NAT timeouts, a UDP
  forward you can't fix. It is a manual "UDP is bad here" switch; there is no automatic UDP→TCP fallback.
- **TCP-over-TCP caveat**: on randomly lossy links inner TCP flows can do WORSE than over UDP (the outer TCP stream
  blocks every peer behind one lost segment — head-of-line — and both layers retransmit). All of a client's peers
  share its one link.
- **Server load**: every tcp client's traffic — including its exit-node traffic, and an exit node running tcp
  carries ALL its clients' exit traffic through the server — transits the VPS, with one extra TCP connection per tcp
  client. Watch bandwidth/CPU; the server logs `data-link: rx=… relayed=… dropped=…` every minute and the admin UI's
  clients table marks online tcp clients with a `tcp` badge.
- **How to set it**: desktop — Connection page transport selector (or `"Transport": "tcp"` in
  `~/.config/idnet/routing.json`, `/root/.config/idnet/` for the service), or `--transport udp|tcp` for one run
  (works with `--exit-node`); Android — the **TCP transport** checkbox. Applies at the next connect. Confirm with the
  `mesh up: … · tcp` log line (desktop) / `transport=tcp` (Android) and the heartbeat's `transport=tcp`.

## Remote host permissions (sudo requirement)

Every one-SSH deploy script (`deploy-server.sh`, `deploy-client-node.sh`)
installs a **systemd system unit**, so before it copies anything it probes the target:

1. `systemctl` exists and `/run/systemd/system` is present (else `no systemd on <target>` — container hosts fail here),
2. the SSH user is **root**, or `sudo -n true` succeeds. Otherwise the script aborts with
   `error: ssh user '<user>' on <host> is not root and has no passwordless sudo.` — this check runs *before* the
   remote dir, the binary or the config are touched, so nothing is half-installed when it fires.

The target user must therefore be a **passwordless** sudoer; an interactive password prompt cannot be answered over the
script's non-tty SSH session, and `sudo -n` is exactly what distinguishes the two. On Fedora/RHEL the wheel group grants
sudo *with* a password by default, so a fresh Fedora Server user needs an explicit NOPASSWD grant:

```bash
ssh <user>@<host>
groups                                              # wheel present? else: su -c 'usermod -aG wheel <user>'
echo "$USER ALL=(ALL) NOPASSWD: ALL" | sudo tee /etc/sudoers.d/idnet-deploy
sudo chmod 440 /etc/sudoers.d/idnet-deploy
sudo visudo -c                                      # syntax check — a broken file locks out sudo
sudo -n true && echo OK                             # must print OK; this is the script's own probe
```

Alternatives to granting NOPASSWD: deploy as `root@<host>` (then no sudo path is taken at all), or run the installer
locally on the host instead of over SSH — `sudo scripts/install-service-linux.sh desktop|server` uses the interactive
`sudo` you already have. Debian/Ubuntu cloud images ship `<user> ALL=(ALL) NOPASSWD:ALL` in
`/etc/sudoers.d/90-cloud-init-users`, which is why the check normally passes there and surprises on Fedora.

## Host hardening (server VPS)

The deploy scripts install idnet; they do not make the rest of the VPS safe. A fresh cloud image typically ships with
no firewall (`INPUT ACCEPT`), root + password SSH (cloud-init's `/etc/ssh/sshd_config.d/50-cloud-init.conf` sets
`PasswordAuthentication yes`) and, on some providers, `unattended-upgrades` removed. Do the steps below once per host,
in this order: patching first (later steps then run on a patched openssh/openssl), then SSH, then the firewall. The
commands target Debian/Ubuntu (Ubuntu 24.04 tested); `<host>` is your server, the example values (`7443`, `8789`, web
port `8787`, NPM subnet `172.31.99.0/24`, mesh TUN `idnetE0`) are the defaults / a typical layout.
Plan vps-external-security-hardening (`plans/archive/tasks/vps-external-security-hardening.md`, removed from the tree — see git a120a62) has the audit behind it.

### Lockout safety (before every SSH or firewall step)

- Keep a **second root SSH session open** for the whole step and log in from a **new** terminal to test; close the
  spare session only after the new login works.
- Take a **provider snapshot** of the VPS (cloud panel) and a root-only copy of `/var/lib/idnet` (and `/opt/npm` if
  you run Nginx Proxy Manager).
- Make sure the provider's **web/VNC console** works — it is the way back in when SSH is cut off. From the console:
  `ufw disable` undoes the firewall, `rm /etc/ssh/sshd_config.d/00-hardening.conf && systemctl reload ssh` undoes the
  SSH change.
- Before SSH goes key-only, every machine you log in from needs a key in `/root/.ssh/authorized_keys`
  (`ssh-copy-id root@<host>`); review that file and remove keys you don't recognize.

### Patching: unattended-upgrades with automatic reboot

```bash
sudo apt-get update
sudo apt-get install -y unattended-upgrades
sudo dpkg-reconfigure -f noninteractive -plow unattended-upgrades
cat /etc/apt/apt.conf.d/20auto-upgrades     # must contain: APT::Periodic::Update-Package-Lists "1"; APT::Periodic::Unattended-Upgrade "1";
sudo tee /etc/apt/apt.conf.d/52idnet-reboot >/dev/null <<'EOF'
Unattended-Upgrade::Automatic-Reboot "true";
Unattended-Upgrade::Automatic-Reboot-Time "04:00";
EOF
sudo DEBIAN_FRONTEND=noninteractive apt-get -y -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold full-upgrade
sudo reboot
```

- `52idnet-reboot` sorts after the package's `50unattended-upgrades`, so its values win. With it, a security update
  that needs a reboot (kernel, libc, systemd) reboots the host at 04:00 **server time**; the mesh drops for about a
  minute and every node reconnects on its own.
- After the reboot: `uname -r` shows the new kernel; `systemctl is-active idnet-server` (plus `docker npm-hostloop` if
  you run [NPM in Docker](web-admin-public-exposure.md#nginx-proxy-manager-in-docker-bridge-network)) → `active`;
  `apt list --upgradable 2>/dev/null | grep -c -- -security` → `0`; `systemctl is-enabled unattended-upgrades` → `enabled`.

### SSH: key-only + fail2ban

sshd keeps the **first** value it reads for each keyword, and Ubuntu's `/etc/ssh/sshd_config` includes
`/etc/ssh/sshd_config.d/*.conf` at its top in name order. So a drop-in named `00-…` wins over both cloud-init's
`50-cloud-init.conf` and `PermitRootLogin yes` in the main file (check `grep -n '^Include' /etc/ssh/sshd_config` shows
the include before any other setting).

```bash
sudo tee /etc/ssh/sshd_config.d/00-hardening.conf >/dev/null <<'EOF'
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin prohibit-password
X11Forwarding no
MaxAuthTries 3
LoginGraceTime 20
EOF
sudo sshd -t && sudo systemctl reload ssh    # the unit is "sshd" on Fedora/RHEL
sudo sshd -T | grep -Ei '^(passwordauthentication|kbdinteractiveauthentication|permitrootlogin|x11forwarding|maxauthtries|logingracetime) '
# expect: passwordauthentication no, kbdinteractiveauthentication no, permitrootlogin without-password
#         (= prohibit-password), x11forwarding no, maxauthtries 3, logingracetime 20
```

From a **new** terminal on your machine: `ssh root@<host> true` still works with your key, and a password-only attempt
is refused before any password prompt:

```bash
ssh -o PubkeyAuthentication=no -o PreferredAuthentications=password root@<host>
# root@<host>: Permission denied (publickey).
```

fail2ban bans sources that keep failing SSH auth. `backend = systemd` reads sshd's journal (no dependency on
`/var/log/auth.log`); `ignoreip` keeps loopback and the mesh overlay range (`100.64.0.0/10`) from ever being banned.
Successful key logins never count, so the many short sessions of a `deploy-server.sh` run are safe.

```bash
sudo apt-get install -y fail2ban python3-systemd
sudo tee /etc/fail2ban/jail.local >/dev/null <<'EOF'
[DEFAULT]
ignoreip = 127.0.0.1/8 ::1 100.64.0.0/10
bantime = 1h
bantime.increment = true
findtime = 10m
maxretry = 5

[sshd]
enabled = true
backend = systemd
EOF
sudo systemctl enable --now fail2ban && sudo systemctl restart fail2ban
sudo fail2ban-client status sshd             # jail active, "Currently banned" grows on an internet-facing host
```

If a machine of yours with a static address could keep failing auth (a stale key in a script), add that address to
`ignoreip` too.

### Firewall: `--firewall` is default-deny

`deploy-server.sh --firewall` runs [`scripts/open-firewall.sh`](../../scripts/open-firewall.sh) on the target (streamed
over ssh stdin as `sh -s -- …`, no copy left behind) **after** the deploy and the health wait, so the mesh TUN already
exists. It turns the host firewall into **default-deny incoming** with exactly this allow-set:

```bash
./scripts/deploy-server.sh root@<host> --firewall                                 # no reverse proxy
./scripts/deploy-server.sh root@<host> --firewall --trust-proxy 172.31.99.0/24   # + dockerized NPM → admin web port
```

ufw (preferred when installed) — the rules in the order they are applied:

| # | ufw command | why |
|---|---|---|
| 1 | `ufw allow <ssh-port>/tcp` | **first**, so the session running the script is never cut off. Port = the server port of the current ssh connection (`$SSH_CONNECTION`, expanded on the target before sudo, so ssh-config aliases and `--port` work), else `22`. A plain allow, **not** `ufw limit`: a deploy opens dozens of short un-multiplexed ssh sessions and `ufw limit` drops a source after 6 connections in 30 s — it would lock out your own deploy. Brute force is handled by key-only auth + fail2ban (above) |
| 2 | `ufw allow <tcp>/tcp` · `ufw allow <udp>/udp` | idnet control / data ports (`--tcp` / `--udp`, default `7443`) |
| 3 | `ufw allow <dl-port>/tcp` | client downloads endpoint (default `8789`) |
| 4 | `ufw allow in on idnetE0` | everything from mesh peers: admin web on the overlay IP, SOCKS5 1080, HTTP proxy 3128, ping. One rule per `idnetE*` interface present; when none exists yet, `idnetE0` with a note |
| 5 | `ufw allow proto tcp from <cidr> to any port <web-port>` | one per `--trust-proxy` value — a reverse proxy whose traffic reaches the loopback admin port, e.g. [NPM in Docker](web-admin-public-exposure.md#nginx-proxy-manager-in-docker-bridge-network) |
| 6 | `ufw default deny incoming` · `ufw default allow outgoing` | the policy; the routed (FORWARD) policy is left untouched — FORWARD is already `DROP` with idnet's/Docker's own jumps |
| 7 | `ufw --force enable` | **last**, when every allow is in place |

- **firewalld** (when ufw is absent): the same set as permanent rules — one `--add-port` call for ssh + idnet +
  downloads ports, the TUN(s) into the `trusted` zone, a rich rule per `--trust-proxy` (`ipv4`/`ipv6` by the value),
  then `--reload`; the public zone is already default-deny. **Neither**: the script prints what to open and exits 0.
- **Idempotent**: re-running `--firewall` (every redeploy) adds no duplicate rules — ufw/firewalld skip existing ones.
  A rule you added by hand stays.
- **Docker-published ports bypass ufw.** A `ports:` mapping (e.g. NPM's `80:80` / `443:443`) is DNATed in the nat
  table and goes through FORWARD/`DOCKER-USER`, never ufw's INPUT chain — so 80/443 of a dockerized proxy stay
  reachable without a rule, and **any port you publish in compose is public whatever ufw says**: bind admin-ish ports
  to loopback (`127.0.0.1:8123:81`). A proxy that is *not* in Docker (native nginx, `network_mode: host`) needs
  `sudo ufw allow 80/tcp && sudo ufw allow 443/tcp` by hand.
- **Embedded exit node**: its mesh socket's ephemeral UDP port gets no rule. Replies to flows it starts pass via
  conntrack; peers that would reach it inbound-first fall back to the server relay.
- **Cloud firewall**: still open the idnet ports (and 80/443, the downloads port) in the provider's firewall if it
  has one — `--firewall` only manages the host.
- **Preview** without changing anything — the deploy's dry run prints the exact remote command, and the script has
  its own `--dry-run` you can pipe to the host by hand (it prints every `ufw`/`firewall-cmd` call it would make):

```bash
./scripts/deploy-server.sh root@<host> --dry-run --no-clients --firewall --trust-proxy 172.31.99.0/24
ssh root@<host> 'sh -s -- --tcp 7443 --udp 7443 --dl 8789 --trust-proxy 172.31.99.0/24 --dry-run' < scripts/open-firewall.sh
# drop --dry-run to apply it without a redeploy; --ssh-port N overrides the detected port, --web-port N the 8787 default
```

Verify with `sudo ufw status verbose` (`Status: active`, `deny (incoming), allow (outgoing)`, the rules above), a new
SSH login, mesh peers still reaching the admin/proxies on the overlay IP, and a full-tunnel client still egressing.
The rules persist across reboots (ufw is enabled at boot).

## Run the client as a systemd service (Debian/Ubuntu)

To run the **desktop client** at boot instead of in the foreground, use
[`scripts/install-service-linux.sh`](../../scripts/install-service-linux.sh). It installs the binary to `/usr/local/bin/`, writes and
enables a unit under `/etc/systemd/system/`, and starts it. Re-running updates the service; `-n/--dry-run` previews
everything without touching the system or requiring root.

```bash
sudo ./scripts/install-service-linux.sh desktop --config /var/lib/idnet/office-phone.json  # -> idnet-client-linux.service
# --config also takes a one-time join link URL (fetched + burned at service start)
# sudo ./scripts/install-service-linux.sh desktop --remove                                  # stop/disable/remove the unit
```

Notes:
- The unit runs as root by default because the client creates a TUN device and edits routes (`CAP_NET_ADMIN`). It also
  drops `/etc/modules-load.d/idnet.conf` so the `tun` module loads at boot. With `--config` the unit uses the config's
  node key + network PSK — the config is the whole credential. Without `--config` it starts web-UI driven (import a
  link in the UI); if `/etc/idnet/client.json` exists from a legacy container client, it is picked up automatically.
- The unit sets `KillSignal=SIGINT` so `systemctl stop` triggers the graceful Ctrl+C shutdown path.

### Migrating off the old container client deploy

A host that ran the removed `deploy-client-container.sh` (unit `idnet-client.service`, state in `/var/lib/idnet-client`)
is replaced by either entry point of this section — `install-service-linux.sh desktop` detects the legacy unit by its
docker/podman ExecStart, stops and removes it (+ container + `/etc/idnet/client.env`), moves `/var/lib/idnet-client` to
the binary client's state dir (`/root/.config/idnet`, only when that target is empty) and reuses
`/etc/idnet/client.json` as `--config`. The profiles carry over, so the host keeps its mesh membership.

### External exit gateway & full tunnel via services

The deployed server already IS the exit — these roles are for an **additional** external gateway (e.g. a different
egress geography) and for consumers:

```bash
# egress host (e.g. a spare VPS): a client that also advertises as an additional exit + enables forwarding/NAT automatically
sudo ./scripts/install-service-linux.sh desktop --config /etc/idnet/gw.json --exit-node
# a consumer node — every connection routes all of its traffic through the mesh's advertised exit (the built-in
# one by default); unit adds ExecStopPost=idnet-client-linux cleanup-routing
sudo ./scripts/install-service-linux.sh desktop --config /etc/idnet/office.json
```

The consumer role has a one-SSH deploy script, [`scripts/deploy-client-node.sh`](../../scripts/deploy-client-node.sh)
(build here → rsync → `install-service-linux.sh` on the target, no .NET needed there; config travels over ssh stdin): it
installs a **consumer full-tunnel node** — all of its traffic routes through the mesh's exit-nodes, with runtime
exit-node selection available in its web UI (`GET /api/gateways`, `POST /api/gateway/select`). It takes `<user@host>`,
requires `--config FILE` (the server-web-UI device config), and supports `--firewall`, `--web-port/--web-token`,
`-n/--dry-run`, `--remove [--purge-data]`. The exit-node role (the code block above) is deployed by running
`install-service-linux.sh desktop --exit-node` on the target itself.

`--exit-node` writes `/etc/sysctl.d/90-idnet.conf` (`ip_forward=1`) so forwarding survives reboots; the node itself
installs idempotent MASQUERADE/FORWARD rules for the overlay space at startup. The exit node sees tunneled plaintext
— only run it on hosts you trust. See [node-agent.md](../core/node-agent.md#exit-node--full-tunnel) for how routing and
loop-avoidance work.
