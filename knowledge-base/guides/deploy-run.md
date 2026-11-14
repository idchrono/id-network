---
type: Guide
title: Deploy and run
description: 'End-to-end deployment: server deploy over SSH, VPS hardening, release publishing, client join, verification, revocation, transport and log-level choice, backups, update/rollback.'
tags: [deployment, operations, guide, systemd, sudo, firewall, hardening]
status: stable
generated: { by: agent/kimi-k3, at: 2026-11-15T02:55:00+05:00 }
sources:
  - id: issue-205
    resource: https://github.com/idchrono/id-network/issues/205
    title: 'Service mode re-imports --config on every start: a deleted profile is resurrected and auto-connected after self-update / restart'
  - id: spec-202
    resource: https://github.com/idchrono/id-network/issues/202
    title: "Deploy scripts: git-keyed build reuse (client .idnet-client.built marker), RID-honest pre-seed (.server.<rid> stashes), --no-macos/--no-windows deploy builds; guarded by scripts/tests/deploy-build.test.sh"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: plan-132-per-platform-retention
    resource: https://github.com/idchrono/id-network/issues/132
    title: "Client updates: deploy-server.sh retains one latest artifact per platform and skips a byte-identical publish (nothing changed → no rsync, no stamp, manifest untouched)"
  - id: plan-server-ux-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/81
    title: "Server UX 1/4: eliminate silent-state traps — generated server admin code persisted 0600 to <data>/web-token (Warn names the path, never printed)"
  - id: plan-downloads-on-web-port
    resource: https://github.com/idchrono/id-network/issues/40
    title: Client updates 404 behind Nginx Proxy Manager
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: deploy-server
    resource: scripts/deploy-server.sh
    title: deploy-server.sh — no key flags; the server mints <data>/server-key.json on first start
  - id: plan-join-link-origin
    resource: https://github.com/idchrono/id-network/issues/13
    title: 'Server web: build the join-link URL from the request origin so it works behind Nginx Proxy Manager'
  - id: logging-engine
    resource: src/IdNet.Core/Logging/IdNetLogging.cs
    title: IDNET_LOG_LEVEL, default debug, console minimum max(info, level), flag-over-env resolution
  - id: server-program
    resource: src/IdNet.Server/Program.cs
    title: server --log-level / IDNET_LOG_LEVEL; masked admin code log lines, weak-code Warn, --web-trust-proxy (plan admin-public-exposure-hardening)
  - id: client-cli
    resource: src/IdNet.Client.Core/Cli/CliOptions.cs
    title: desktop client --log-level / IDNET_LOG_LEVEL
  - id: deploy-script
    resource: scripts/deploy-server.sh
    title: --trust-proxy forwarded verbatim to the installer; --web-token stored in /etc/idnet/web.env on the target (kept when the flag is omitted); binary reuse only on a clean-HEAD marker (plan deploy-scripts-token-and-trust-proxy); --firewall streams open-firewall.sh over ssh stdin after the health wait, --ssh-port from the target's $SSH_CONNECTION (plan vps-external-security-hardening)
  - id: open-firewall-script
    resource: scripts/open-firewall.sh
    title: default-deny host firewall run on the target — ufw (ssh plain allow first, idnet ports, in on idnetE* — no downloads port since #40, --trust-proxy → web port, default deny incoming / allow outgoing, enable last), else firewalld permanent rules + trusted zone + rich rules, else a manual note; --dry-run (plan vps-external-security-hardening)
  - id: installer-script
    resource: scripts/install-service-linux.sh
    title: repeatable --trust-proxy → per-entry --web-trust-proxy in the server unit's ExecStart (other roles note + ignore); --web-token written atomically to /etc/idnet/web.env (0600 root:root), units read it via EnvironmentFile=-
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: issue-192-server-web-host
    resource: https://github.com/idchrono/id-network/issues/192
    title: 'Server web UI: opt-in bind address (`--web-host` / `IDNET_WEB_HOST`) with deploy and firewall support'
---

# Deploy and run

How to run the server (the standalone **`idnet-server` binary under systemd** — the only deploy form), add clients,
and join nodes. Both binaries come from [`scripts/build.sh`](../../scripts/build.sh) (`artifacts/idnet-server`,
`artifacts/idnet-client-linux`, plus `artifacts/idnet-android.apk`) — they bundle the .NET runtime, so target hosts need
no dependencies installed. Clients are added through the server's **web UI** rather than by distributing a shared
secret.

> **TL;DR flow:** build → deploy the server (`deploy-server.sh vps`, or locally `install-service-linux.sh server`; no
> secret to supply — the server mints its own key) → open the web UI → **Add device** → a **one-time join link** + QR appear → open/scan the link (phone:
> "Open in idnet app"; Linux: `idnet-client-linux --config <link>`). This is the ONLY join flow — every device is a
> per-client record minted by the server; a config without a node key is refused. The deployed server
> gives you coordination, relay and the admin UI in one SSH trip; the web UI and the proxies also answer on the mesh
> via its own `server` node. It is NOT an internet exit (#189) — egress needs an external `desktop --exit-node` host.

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
shared secret** to admit clients (they are minted in the admin UI): on first start it mints its own X25519 key
(`<data>/server-key.json`) and every client authenticates it in a per-client session handshake — see
[Per-client session keys](#per-client-session-keys-server-key-file-and-reissuing-configs).

From any dev machine, without SSHing in first — [`scripts/deploy-server.sh`](../../scripts/deploy-server.sh) takes a
`user@host` and does the whole trip: builds the standalone binary locally for the target's architecture
(`linux-x64` / `linux-arm64`), rsyncs it + the installer to `/opt/idnet`, installs a **systemd unit**
(`idnet-server.service`) with the state in the host dir `/var/lib/idnet`, starts it and waits for the web port.

```bash
./scripts/deploy-server.sh root@1.2.3.4                      # server + desktop clients, one command (web UI on 127.0.0.1:8787)
./scripts/deploy-server.sh root@1.2.3.4 --no-clients         # server only (skip the client staging + publish)
./scripts/deploy-server.sh vps --firewall                    # also enable a DEFAULT-DENY ufw/firewalld allowing only ssh, the idnet ports, the mesh TUN (see Host hardening)
```

- **Server deploys publish desktop clients by default**: a plain `deploy-server.sh <host>` stages all desktop
  artifacts under ONE release stamp (same `build.sh` passes as `--publish-clients`; `jq` required locally;
  `CLIENT_RIDS` narrows the RID set), deploys the server, then publishes the staged release into the target's
  downloads dir (`<dl-dir>/<stamp>/`, one latest artifact retained per platform + merged `manifest.json` written over
  ssh; a byte-identical re-publish is skipped) — one command
  ships server + clients. `--no-clients` skips staging + publishing (the target keeps serving whatever is already
  there); `--remove` / `--restore` never touch client artifacts. Staging happens BEFORE the server deploy, so a
  failed client build never touches a running server; staging also keeps the built server per target architecture
  (hidden stashes `.server.linux-x64` / `.server.linux-arm64` in the release dir — never published, the rsync and
  the manifest take the `ARTIFACT_NAMES` files only), and on a clean tree the deploy reuses **the stash matching the
  target's own arch** — the reuse marker names that RID, so a narrowed `CLIENT_RIDS` can never seed a wrong-arch
  binary (#202). Deploy-time rebuilds are target-RID only (`build.sh -r <rid> --no-macos --no-windows --no-android`)
  — nothing compiles twice and no macOS/Windows cross (or wintun download) rides a server deploy. The `.release-stamp`
  reuse key is recorded only for a clean HEAD: a release staged from dirty sources is never reused by a later clean
  run. Alternatively, releases can still be published from the
  **admin web UI's Downloads card** (reach it via `ssh -L 8787:127.0.0.1:8787 <host>`): pick a release folder
  (`scripts/build.sh` output or `deploy-server.sh --publish-clients DIR`), upload its whitelisted artifacts, and
  the server writes `<dl-dir>/<version>/`, retains one latest artifact per platform, merges `manifest.json`, and
  hot-reloads the catalog — no restart. `--publish-clients DIR` remains a local-only staging mode (staging into the
  dir you pick, per-platform retention — a byte-identical re-publish is skipped with a `nothing changed` line — plus
  merged manifest there) — it never touches the server. Downloads are always
  forwarded to the installer as `--dl --dl-dir <dir>` (`--dl-dir DIR` picks the dir); the unit gets
  `IDNET_DL=1 IDNET_DL_DIR=<dir>` (not with `--web off`: downloads live on the web host) and serves artifacts
  unauthenticated under the **web port's** `/downloads/` — on the mesh at `http://<overlay-ip>:8787/downloads/`, and
  publicly only through a reverse proxy in front of the web port (`https://<domain>/downloads/`,
  [web-admin-public-exposure](web-admin-public-exposure.md)). No port of its own and no firewall rule; an old
  `--dl PORT` is accepted and ignored with a note (both scripts). Across the dl root exactly one latest artifact per
  platform survives (plan #132; a platform a newer release skipped keeps its older copy);
  rollback = delete a release from the card (or publish an older retained folder again) — clients never
  auto-downgrade. Details: [downloads endpoint](../features/client-updates/downloads-endpoint.md), [client self-update](../features/client-updates/client-self-update.md).

Or locally on the VPS: `sudo scripts/install-service-linux.sh server` (`-n/--dry-run` previews; re-running updates in
place). The unit runs as a dedicated **`idnet`** system user
(non-root, no key file to supply — see above) and grants `CAP_NET_ADMIN` + `/dev/net/tun` for the embedded mesh node (the
server's one mesh member — device `server`). The server always joins its own mesh but as a **plain member** (#189):
no gateway role, no NAT, no `ip_forward` change; the web UI and the proxies answer on its overlay IP. An internet exit
is a deliberate, external choice — an exit-role client on another
host ([External exit gateway & full tunnel via services](#external-exit-gateway--full-tunnel-via-services) below).

- **Exit boot persistence belongs to exit hosts only**: `install-service-linux.sh` writes
  `net.ipv4.ip_forward=1` to `/etc/sysctl.d/90-idnet.conf` ONLY for a `desktop --exit-node` install (since #189 the
  server role never touches it; a file left by a pre-#189 server install is inert — remove it to disable forwarding).
- **VPS sizing**: relay traffic crosses the server once per hop like any relay design; with no embedded exit the server
  does no per-frame decrypt/NAT work of its own. The per-minute stats counters
  (debug lines in `<data>/idnet.db` and the admin Logs tab while the [log level](#log-level) is `debug`) and [`GET /api/server/mesh`](../server/web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-admin)
  show whether the node is up.

- The **server address** stamped into new configs (their `server` field) is auto-detected (IP-echo, then the observed
  client UDP source); pin it with `IDNET_PUBLIC_IP` (env) / `--public-ip` (flag) when auto-detection cannot work
  (CGNAT, no egress).
- The web UI **binds the host's loopback by default** (127.0.0.1:8787) — reach it with `ssh -L 8787:127.0.0.1:8787 vps`
  (deliberately never public by default). A deploy can opt into another address with `--web-host HOST` (forwarded
  to the installer; `0.0.0.0` or a LAN IP) — plain HTTP, so front it with TLS and keep 2FA on, and remember a
  default-deny `--firewall` still keeps the port closed unless you allow it. Since plan
  [#83](https://github.com/idchrono/id-network/issues/83) the startup banner itself spells the recipe under the
  `web ui` line: `(remote access: ssh -L <port>:127.0.0.1:<port> <host>  then open http://127.0.0.1:<port>)`, with
  `<host>` a literal the operator replaces. The pinned admin token is the only guard; pass
  `--web-token CODE` to pin one (sent over ssh stdin, never argv/logs) — on the target it lands in
  **`/etc/idnet/web.env`** (`0600 root:root`, written atomically); units read it via `EnvironmentFile=-/etc/idnet/web.env`,
  so it appears in no `ExecStart` / `ps` anymore. Without a pinned code the server generates one, logs it **masked**
  in every log line (`admin code: S3cr…` — first 4 chars + …) and persists it 0600 to **`<data>/web-token`** (one
  startup `Warn` names the path; the file is re-minted on every unpinned start and never read back —
  [#81](https://github.com/idchrono/id-network/issues/81)): still pin your own to keep one code across restarts. An operator-supplied code under 16 chars warns once at startup (≥32 random recommended).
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
- **Update** = re-run the script: binary and unit are replaced in place; without `--web-token` the token already in
  `/etc/idnet/web.env` on the target is kept (`--web-token` replaces it). The version stamp lives inside the binary
  (`InformationalVersion`, `YYYY.MM.DD.HHMMSS`), not an image tag — build with a pinned `$BUILD_VERSION` for
  reproducible stamps; rollback is a re-run built from the older source state (data — the server key included — and web token survive).
  Clients can update themselves independently of server deploys: a release published through the admin UI is announced
  live over the control channel (`update-notify`) and at each new registration from the hot-reloaded catalog, and that
  announcement makes connected clients check their update source at once — the server's own root, which every connect
  stores as that ONE source — so they pick it up without reconnecting
  ([client self-update](../features/client-updates/client-self-update.md)). Which root the server announces (e.g.
  `https://<domain>/downloads/` behind a reverse proxy) is its public update source — set on the admin Downloads page or
  pinned with `--public-downloads-url` / `IDNET_PUBLIC_DOWNLOADS_URL` (a loopback host is refused); with neither, it is
  the mesh root `http://<overlay-ip>:8787/downloads/`, so clients update only while connected — **off-mesh updates need
  the public source** ([downloads endpoint](../features/client-updates/downloads-endpoint.md#public-update-source)).
  Upgrading a host deployed before issue #40: the separate downloads port is removed — delete the stale `ufw` rule for
  it (`sudo ufw delete allow 8789/tcp`) and any NPM `location /downloads/` that proxied to it
  ([web-admin-public-exposure](web-admin-public-exposure.md#npm-hardening-advanced-tab)).

  `--remove [--purge-data]` tears the unit down (+ optionally `/etc/idnet`, `/var/lib/idnet`).

## 3. Add a client (in the web UI)

In the browser: **Add device** → enter a name → the server mints the
device's X25519 node key, stores the record, and shows a **one-time join link**
(`{scheme}://{host}/join/<token>` — the origin you opened the admin UI on: `http://127.0.0.1:8787/…` through the
`ssh -L` tunnel, `https://<domain>/…` behind the [reverse proxy](web-admin-public-exposure.md)) with a **QR code** and a live expiry countdown. The link is the credential
(it hands over the device's private key): 128-bit random token, **single-use** (the first import burns it), **valid
10 minutes**, never persisted or logged. The admin UI no longer shows the key itself — only the link.

- **phone**: scan the QR (camera → browser → join page) → tap **"Open in idnet app"** → the profile is imported; press
  Connect.
- **Linux desktop**: open the link in a browser → "Open in idnet app" (after `scripts/url-scheme.sh`), or headless:
  `idnet-client-linux --config <link>`.
- **headless**: `--config <link>` (fetches the config over HTTP and burns the link), or the join page's
  "Download config (.json)" as the file fallback.

Treat the link like the old config file — credential material, never log it. An expired/used link of a device that
has **never connected** is recoverable: **regenerate join link** on its Devices row (burns the old link, fresh
working one — plan [#81](https://github.com/idchrono/id-network/issues/81), [contract](../server/web-api-contract.md#post-apiclientsclientidjoin-link--re-issue-or-replace-a-join-link-81-197-iclientadminrotateclientidentity)).
Since plan [#197](https://github.com/idchrono/id-network/issues/197) the same action also recovers a device that has
**already connected** and lost its config (wiped phone, reinstalled OS, leaked config): the row asks first, then replaces
the device's identity — the previous config stops working immediately (its next handshake is refused), the live session
is dropped, and the device stays offline until it imports the new link, while its `clientId`, name and overlay IP (and
its selected-mode proxy allow-list entry) are kept. There is no need to revoke and re-add.

## 4. Join a node (on each device, Linux)

Needs **root or CAP_NET_ADMIN** — the agent creates the TUN interface and edits routes itself (`ip addr/link/route`).
`--config` takes the one-time **join link** (or a saved config FILE); the link carries the device key + the server's
public key, so nothing else is needed:

```bash
sudo idnet-client-linux --config 'https://admin.example.com/join/AbC…' --web off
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

In the web UI, **Revoke** on a client row: the server marks the record revoked, drops the live session, and silently
drops the device's next handshake (server log `refused silently — client revoked (c-…)`; the device shows "the server
did not accept the connection — … import a new config"). Any **unspent join link** of the device dies with it (revocation is
checked when the link is redeemed); the record stays for the audit trail (and its name can be re-minted).

## One network, web UI and DNS

### The single `default` network

The server hosts exactly ONE network — the implicit **`default`** (`100.64.0.0/16`); there is no network management
(create/rename/delete are gone from the API and the web UI) and no per-network anything. Every client joins
`default`; `<data>/networks.json` holds only its id / name / subnet:

- Client configs carry `network: "default"` (the wire field stays); a `Register` naming another network is refused
  silently.
- An older `networks.json` (created network rows, or the removed network-secret field) loads and is rewritten at boot
  to the single current row; old `clients.json` rows (extra `network` field) deserialize-tolerated. See
  [security-and-limitations.md](../core/security-and-limitations.md) for what the single network changes in the trust model.

### DNS (client-side; plan dns-two-mode-unification)

The server serves no DNS — there is no `:53` on the embedded node, no `Register.Dns` capability, no DNS push on the
wire, and no `--doh-url` / `IDNET_DOH_URL` flag. DNS is a per-client choice made on each device
([client DNS modes](../features/system-dns/client-dns-modes.md)):

- **`system` (default)** — the client never touches the machine's DNS; `*.idnet` names do not resolve for
  applications (peers stay reachable by overlay IP). Full-tunnel exit egress carries :53 like any other traffic.
- **`dns-forwarding`** — the client runs a zone-only resolver (`*.idnet` → overlay IP from its live peer list; the
  device-name conventions below still hold) plus DoH forwarding for foreign names from the client's own connection,
  and redirects the machine's system DNS at it (Linux `IDNETDNS` iptables chain, macOS pf block, Windows adapter
  DNS override; Android points the tunnel's resolver at the in-tunnel responder). Failures degrade to `system`
  automatically.
- Device name = config `name` (web "Add device"), sanitized to a DNS label (lowercase, non-alnum → `-`, ≤ 63 chars); a
  collision resolves to `<name>-<nodeId[:6]>` for the later joiner, so both names stay resolvable. The
  plain name is stable per device across restarts (re-claim, like IP leases).

## Per-client session keys: server key file and reissuing configs

Since [#17](https://github.com/idchrono/id-network/issues/17) every client talks to the server through its own Noise
IK session ([PROTOCOL.md](../core/PROTOCOL.md#session-layer-client--server)); there is no network-wide secret.

- **The server key file.** On first start the server mints an X25519 keypair into **`<data>/server-key.json`**
  (`/var/lib/idnet/server-key.json` on a deployed host; mode 0600, written atomically) and loads it on every later
  start. The startup log prints its public half: `server key : <64 hex>   (minted now|loaded — server-key.json; …)`.
  Every minted config / join link carries that public key as `serverPubHex`. A corrupt file is a startup error (exit 2)
  — the server never re-mints silently, because a new key invalidates every issued config. Backups include the file,
  so restoring a backup keeps every config working.
- **Losing the key** (data dir lost without a backup) = every device needs a new config. **A stolen key** lets the
  thief pose as the server to clients: restore from a trusted state or delete the file (a new key is minted), then
  reissue every config. Treat backups as secret — they contain this key
  ([residual risks](../core/security-and-limitations.md#residual-risks-of-the-session-layer)).
- **No key flags.** `--psk-file` / `--psk-hex` and the old network-secret file are removed: as the first argument
  the server rejects them as unknown options (exit 2); later on a command line the server does not validate flags, so
  an old unit line would start and ignore them — re-run the current installer / `deploy-server.sh` to rewrite the
  unit. The scripts no longer take or write them (`deploy-server.sh --psk-file` is an unknown argument), and an old
  `/etc/idnet/psk.hex` on a deployed host is simply unused (`--remove --purge-data` deletes `/etc/idnet`).
- **One-time step when upgrading to this release: reissue every device's config.** Configs issued before #17 carry no
  `serverPubHex`, so they cannot connect (the client refuses them with `profile '<name>': missing or malformed server key — import a
  fresh config from the server's web ui`; there is no compatibility mode). For **every** device: in the web UI **Revoke** it and **Add device**
  again (or create a new join link for it), then import the new link / config on the device. Plan a maintenance
  window: all devices must be reissued at once. The embedded server node re-registers by itself. The same step applies
  whenever the server key changes.
- **Serve the join link over TLS.** A join link delivers the device's private key and the server public key; over plain
  HTTP an on-path attacker can read it or swap `serverPubHex` for its own key. Hand links out through the `ssh -L`
  tunnel or publish the web UI behind a TLS reverse proxy ([web-admin-public-exposure](web-admin-public-exposure.md)).

## One-time steps when upgrading to the 2026-10-31 release

This release ([#5](https://github.com/idchrono/id-network/issues/5)) reads, writes and accepts only the current shapes
— no settings migration, old-flag tolerance or older-build cleanup runs any more. Do these once by hand:

- **Upgrade every peer together** (server and all clients): the protocol now requires the fields current builds always
  send (`Register.Network`, `Registered.DataToken`), so a mixed fleet does not connect.
- **Reinstall services whose arguments carry a removed flag** — a client with `--stealth` (launchd plist, Windows
  `service-args.json`) or a server unit with `--verbose` exits with a usage error (exit 2). Re-run the current
  installer (`install-service-macos.sh`, `install-service-windows.ps1`) or `deploy-server.sh`; drop `IDNET_VERBOSE`
  from server environments (it is ignored).
- **Linux hosts that ran builds from before 2026-10-27:** reboot once, or delete the old-build rules by hand
  (`sudo ip rule del fwmark 0x4945 priority 101 lookup 200`, plus any `to <LAN CIDR> priority 98 lookup main` rule
  without a fwmark) — `cleanup-routing` removes only the current rule forms. The tunnel-subnet rules that also live at
  101 are current; leave those.
- **Leak-guard debris after a killed guarded client (plan [#123](https://github.com/idchrono/id-network/issues/123)):**
  a client killed while its guard stood leaves the OS internet block in place — deliberately strict (the block IS the
  leak prevention). Restore internet the honest way in the UI (**Disconnect**), or drain the leftovers with
  `idnet-client-linux cleanup-routing` (same command on the other desktop builds): Linux deletes the `IDNETGUARD`/
  `IDNETGUARD6` chains and their OUTPUT jumps, macOS strips its `/etc/pf.conf` marker block, Windows deletes the
  `idnet leak guard` rule group and restores the pre-guard profile policy from the snapshot file. Reboot semantics
  differ: Linux/macOS blocks do not survive reboot (plain internet returns until the next guarded connect), the Windows
  policy flip DOES survive until cleanup/restore. `cleanup-routing` also runs on every service start before connecting.
- **Re-enter settings on devices that never ran a migrating build:** a desktop that skipped the 2026-09-27 build loses
  its per-profile LAN subnets and DNS choice, an Android phone upgrading straight from the pre-SPA APK loses its
  profiles, rules and port forwards, and a `routing.json` still carrying a top-level `AllowedApps` list, ungrouped exit
  rules or a bygone `RouteMode` value (`apps|domains`, later `full|mesh`) reads as defaults — the keys are ignored and
  vanish on the next save. Re-create what matters in the web UI.
- Container installs are no longer converted by the scripts: every host must already run the binary deploy with
  `/etc/idnet/web.env`.

## Log level

Every node keeps `debug | info | warn | error` lines; the effective level is the minimum written to its SQLite log
store, ring and web UI Logs view ([file logging](../features/observability/file-logging.md#levels)). Resolution:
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

Diagnostics follow the log level only — there is no separate verbose switch (`--verbose` is an unknown option).

## Notes & troubleshooting

- **`ssh user … is not root and has no passwordless sudo`** → the deploy script's pre-flight probe (section
  "Remote host permissions"); fix the target's sudoers, or deploy as `root@<host>`. Typing the command with a stray
  character glued to `--web-token '<code>'` (e.g. `…f1c0'Z`) silently changes the pinned token — drop it.
- **Ports**: the VPS must accept inbound TCP *and* UDP on the control/data ports. Clients only make outbound
  connections. Behind a router/NAT, forward **both protocols** — forwarding only TCP is a classic trap: presence/join
  work (control plane is TCP) but no traffic ever flows (`ip -s link show <tun>` RX stays 0 on the gateway; overlay
  pings fail). Verify with `sudo tcpdump -ni any udp port 7443` while a client sends something. (Nodes on the
  [tcp transport](#tcp-data-plane-transport) need only the TCP port — their whole data plane rides it.)
- **Revoked device / outdated config / changed server key** → the server drops the handshake silently and the node never
  gets an overlay IP; the client shows "the server did not accept the connection — the device may be revoked, or the
  config is outdated / the server key changed; import a new config" and stops retrying. The server logs the reason
  (`tcp: … refused silently — <reason>` and `[mesh] ! refused … : <reason>`; a wrong server key logs `handshake failed (…)
  — closing silently`). Revoke + re-add the device and import the new config.
- **NAT type does not matter for the relay**: frames go client → server → client, so a client needs only outbound UDP to
  the server's port (or the [tcp transport](#tcp-data-plane-transport)); only same-subnet peers take the [#178 LAN-direct
  lane](../core/PROTOCOL.md#lan-direct-data-plane-plan-178), and that needs no NAT traversal either — one shared LAN. The server's
  per-minute `udp: rx=… relayed=… dropped=…` debug line shows relaying; `dropped=` growth means it has no known
  endpoint/link for the destination yet.
- **Server restart**: live membership and sessions are in-memory; all nodes re-register with a fresh handshake
  automatically on their next activity. `server-key.json`/`clients.json`/`networks.json` persist under
  `/var/lib/idnet`, so the key and the records survive and configs keep working. tcp-transport nodes
  re-open their data-link with the new registration's token on their own.

### TCP data-plane transport

Each client chooses its data-plane transport (plan tcp-data-transport): **`udp`** (default — UDP to the server, which
relays every frame) or **`tcp`** — every mesh frame of that client rides ONE TCP connection (the
*data-link*) to the server's existing control port (`7443/tcp`, no extra port or firewall rule) and is relayed by the
server exactly like UDP frames. udp and tcp clients interoperate freely; the server needs no
configuration (a current server always offers data-links; an older server simply leaves tcp-configured clients on UDP —
the desktop log then shows `mesh up: … · tcp→udp (server lacks data-link)`).

- **When to use tcp**: only where UDP is the problem — UDP blocked or policed, aggressive UDP NAT timeouts, a UDP
  forward you can't fix. It is a manual "UDP is bad here" switch; there is no automatic UDP→TCP fallback.
- **TCP-over-TCP caveat**: on randomly lossy links inner TCP flows can do WORSE than over UDP (the outer TCP stream
  blocks every peer behind one lost segment — head-of-line — and both layers retransmit). All of a client's peers
  share its one link.
- **Server load**: the transport does not change WHAT transits the VPS (every client's relayed traffic does, either way —
  only #178 LAN-direct frames skip it, and those exist only between same-subnet udp clients); tcp adds one TCP connection
  per tcp client and the TCP stream processing. Watch bandwidth/CPU; the server logs `data-link: rx=… relayed=… dropped=…` every minute and the admin UI's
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
commands target Debian/Ubuntu (Ubuntu 24.04 tested); `<host>` is your server, the example values (`7443`, web
port `8787`, NPM subnet `172.31.99.0/24`, mesh TUN `idnetE0`) are the defaults / a typical layout.
Plan vps-external-security-hardening has the audit behind it.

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
./scripts/deploy-server.sh root@<host> --firewall --web-host 192.168.1.10 \
    --web-allow 192.168.1.0/24                                                   # LAN admin bind + the matching allow
```

ufw (preferred when installed) — the rules in the order they are applied:

| # | ufw command | why |
|---|---|---|
| 1 | `ufw allow <ssh-port>/tcp` | **first**, so the session running the script is never cut off. Port = the server port of the current ssh connection (`$SSH_CONNECTION`, expanded on the target before sudo, so ssh-config aliases and `--port` work), else `22`. A plain allow, **not** `ufw limit`: a deploy opens dozens of short un-multiplexed ssh sessions and `ufw limit` drops a source after 6 connections in 30 s — it would lock out your own deploy. Brute force is handled by key-only auth + fail2ban (above) |
| 2 | `ufw allow <tcp>/tcp` · `ufw allow <udp>/udp` | idnet control / data ports (`--tcp` / `--udp`, default `7443`) |
| 3 | `ufw allow in on idnetE0` | everything from mesh peers: admin web + `/downloads/` on the overlay IP, SOCKS5 1080, HTTP proxy 3128, ping. One rule per `idnetE*` interface present; when none exists yet, `idnetE0` with a note |
| 4 | `ufw allow proto tcp from <cidr> to any port <web-port>` | one per `--trust-proxy` value — a reverse proxy whose traffic reaches the loopback admin port (and with it the public `/downloads/`), e.g. [NPM in Docker](web-admin-public-exposure.md#nginx-proxy-manager-in-docker-bridge-network) — and one per `--web-allow` value, the firewall-only allow for a LAN `--web-host` bind (it grants no forwarded-header trust) |
| 5 | `ufw default deny incoming` · `ufw default allow outgoing` | the policy; the routed (FORWARD) policy is left untouched — FORWARD is already `DROP` with idnet's/Docker's own jumps |
| 6 | `ufw --force enable` | **last**, when every allow is in place |

There is no downloads-port rule (client downloads ride the web port since issue #40); an old caller's `--dl [PORT]` is
accepted and ignored with a note. A rule for the removed downloads port left on an older host is not deleted by the
script — remove it by hand (`sudo ufw delete allow 8789/tcp`).

- **firewalld** (when ufw is absent): the same set as permanent rules — one `--add-port` call for ssh + idnet
  ports, the TUN(s) into the `trusted` zone, a rich rule per `--trust-proxy` / `--web-allow` (`ipv4`/`ipv6` by the value),
  then `--reload`; the public zone is already default-deny. **Neither**: the script prints what to open and exits 0.
- **Idempotent**: re-running `--firewall` (every redeploy) adds no duplicate rules — ufw/firewalld skip existing ones.
  A rule you added by hand stays.
- **Docker-published ports bypass ufw.** A `ports:` mapping (e.g. NPM's `80:80` / `443:443`) is DNATed in the nat
  table and goes through FORWARD/`DOCKER-USER`, never ufw's INPUT chain — so 80/443 of a dockerized proxy stay
  reachable without a rule, and **any port you publish in compose is public whatever ufw says**: bind admin-ish ports
  to loopback (`127.0.0.1:8123:81`). A proxy that is *not* in Docker (native nginx, `network_mode: host`) needs
  `sudo ufw allow 80/tcp && sudo ufw allow 443/tcp` by hand.
- **Embedded server node**: its mesh socket's ephemeral UDP port needs no rule — it rides a loopback data-link, and
  every member reaches it through the server relay (a mesh member is never on the server's LAN; LAN-direct does not apply).
- **Cloud firewall**: still open the idnet ports (and 80/443 for a reverse proxy) in the provider's firewall if it
  has one — `--firewall` only manages the host.
- **Preview** without changing anything — the deploy's dry run prints the exact remote command, and the script has
  its own `--dry-run` you can pipe to the host by hand (it prints every `ufw`/`firewall-cmd` call it would make):

```bash
./scripts/deploy-server.sh root@<host> --dry-run --no-clients --firewall --trust-proxy 172.31.99.0/24
ssh root@<host> 'sh -s -- --tcp 7443 --udp 7443 --trust-proxy 172.31.99.0/24 --dry-run' < scripts/open-firewall.sh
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
# --config also takes a one-time join link URL (fetched + burned on the FIRST service start only — the import is
# bootstrap-only, #205: once a profile is stored, profiles.json is authoritative and the config is never re-read)
# sudo ./scripts/install-service-linux.sh desktop --remove                                  # stop/disable/remove the unit
```

Notes:
- The unit runs as root by default because the client creates a TUN device and edits routes (`CAP_NET_ADMIN`). It also
  drops `/etc/modules-load.d/idnet.conf` so the `tun` module loads at boot. With `--config` the unit uses the config's
  node key + the server's public key — the config is the whole credential. The `--config` import happens only on first
  boot (empty profile store, [#205](https://github.com/idchrono/id-network/issues/205)): later starts never re-read it —
  a deleted profile stays deleted across restarts/self-updates, a one-time link is burned once, and reconnect is the
  store's desired-state restore. Without `--config` it starts web-UI driven (import a
  link in the UI).
- The unit sets `KillSignal=SIGINT` so `systemctl stop` triggers the graceful Ctrl+C shutdown path.

### External exit gateway & full tunnel via services

The deployed server is NOT an exit (#189) — the exit role is exactly what these services add: an external gateway
(e.g. a VPS you trust with egress) and consumers that use it:

```bash
# egress host (e.g. a spare VPS): a client that advertises as the mesh's exit + enables forwarding/NAT automatically
sudo ./scripts/install-service-linux.sh desktop --config /etc/idnet/gw.json --exit-node
# a consumer node — every connection routes all of its traffic through the mesh's advertised exit (dropped while
# none is up); unit adds ExecStopPost=idnet-client-linux cleanup-routing
sudo ./scripts/install-service-linux.sh desktop --config /etc/idnet/office.json
```

The consumer role has a one-SSH deploy script, [`scripts/deploy-client-node.sh`](../../scripts/deploy-client-node.sh)
(build here → rsync → `install-service-linux.sh` on the target, no .NET needed there; re-runs **reuse** the built
binary while `artifacts/.idnet-client.built` matches the target RID + a clean HEAD — dirty tree, no git or a different
target arch always rebuild, the same rule as the server script, #202): it
installs a **consumer full-tunnel node** — all of its traffic routes through the mesh's exit-nodes, with runtime
exit-node selection available in its web UI (`GET /api/gateways`, `POST /api/gateway/select`). It takes `<user@host>`
and supports `--firewall`, `--web-port/--web-host/--web-token`, `-n/--dry-run`, `--remove [--purge-data]` and — since plan
[#181](https://github.com/idchrono/id-network/issues/181) — `--exit-node`: with the flag the script deploys an **exit-role
host** (the remote unit runs `idnet-client-linux --exit-node` — the process-wide role: advertised to every member, NAT
install at connect, honest Web UI), and its epilogue names the role ("exit node") plus the matching doctor hint; without
it the installed node is exactly the consumer full-tunnel member it always was. `--config FILE` (the server-web-UI device config) is optional: when supplied it travels over ssh stdin and lands at
`/etc/idnet/client.json`; without it the client installs unenrolled — enroll later through its own web UI (the summary
prints the URL: the `ssh -L` tunnel by default, or the bound address when `--web-host` widened it) by pasting the
config JSON or a one-time join link minted by the server's web UI. The role can still be set by hand on the target with
`install-service-linux.sh desktop --exit-node` (the code block above).

`--exit-node` writes `/etc/sysctl.d/90-idnet.conf` (`ip_forward=1`) so forwarding survives reboots; the node itself
installs idempotent MASQUERADE/FORWARD rules for the overlay space at startup. The exit node sees tunneled plaintext
— only run it on hosts you trust. See [node-agent.md](../core/node-agent.md#exit-node--full-tunnel) for how routing and
loop-avoidance work.
