---
type: Guide
title: Deploy and run
description: End-to-end deployment guide: binary server deploy over SSH (deploy-server.sh / install-service-linux.sh), the target's root/passwordless-sudo requirement, client release publishing from the admin web UI for self-updates, client join, verification, revocation, DNS, the UDP/TCP data-plane transport choice, backups/restore, update/rollback, migrating the legacy container deploys in place.
tags: [deployment, operations, guide, systemd, sudo]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-15T13:30:00Z }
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
> per-client record (the removed legacy shared-PSK/local-keypair form is refused by the server).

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

Open **both** TCP and UDP for the control/data ports in your firewall (defaults `7443`). The server needs **no
shared secret** to admit clients (they are minted in the admin UI); a PSK for the implicit `default` network is
minted if none is supplied (that network's clients use it; it persists in `networks.json`, so restarts keep it).

From any dev machine, without SSHing in first — [`scripts/deploy-server.sh`](../../scripts/deploy-server.sh) takes a
`user@host` and does the whole trip: builds the standalone binary locally for the target's architecture
(`linux-x64` / `linux-arm64`), rsyncs it + the installer to `/opt/idnet`, installs a **systemd unit**
(`idnet-server.service`) with the state in the host dir `/var/lib/idnet`, starts it and waits for the web port.

```bash
./scripts/deploy-server.sh root@1.2.3.4                      # plain server (web UI on 127.0.0.1:8787); client-artifact publishing is OFF by default
./scripts/deploy-server.sh vps --firewall                    # also open the ports on ufw/firewalld (incl. the downloads port)
```

- **Client artifact publishing is OFF by default** (plan release-upload-web-ui): a plain `deploy-server.sh <host>` deploys the server binary only and the target keeps serving whatever is already in its downloads dir. Releases are published from the **admin web UI's Downloads card** (reach it via `ssh -L 8787:127.0.0.1:8787 <host>`): pick the release folder produced by `scripts/build.sh` or by `deploy-server.sh --publish-clients DIR`, upload its whitelisted artifacts, and the server writes `<dl-dir>/<version>/`, merges + prunes `manifest.json`, and hot-reloads the catalog — no restart. `--publish-clients DIR` is the local staging/publishing mode (all desktop builds under ONE release stamp, newest-3 retention, `jq` required locally; `CLIENT_RIDS` narrows the RID set). `--clients` re-enables the **legacy rsync path** during the transition (it drops in v2); `--no-clients` is the default (an accepted no-op). `--dl [PORT]` / `--dl-dir DIR` set the endpoint port/dir forwarded to the installer; the unit gets `IDNET_DL=1 IDNET_DL_PORT=<port> IDNET_DL_DIR=<dir>` and serves artifacts publicly at `http://<host>:8789/downloads/` — **open `<dl-port>/tcp` in your cloud provider's firewall too** (`--firewall` covers local ufw/firewalld only). The newest 3 version dirs are kept; rollback = delete a release from the card (or publish an older retained folder again) — clients never auto-downgrade. Details: [downloads endpoint](../features/client-updates/downloads-endpoint.md), [client self-update](../features/client-updates/client-self-update.md).

Or locally on the VPS: `sudo scripts/install-service-linux.sh server` (`-n/--dry-run` previews; re-running updates in
place). The unit runs as a dedicated **`idnet`** system user (non-root, no PSK file — see above). Internet exit is a
client duty — run an exit-role client on any host you trust (see [Exit gateway & full tunnel via services](#exit-gateway--full-tunnel-via-services) below).

- The **server address** stamped into new configs and join links is auto-detected (IP-echo, then the observed
  client UDP source); pin it with `IDNET_PUBLIC_IP` (env) / `--public-ip` (flag) when auto-detection cannot work
  (CGNAT, no egress).
- The web UI **binds the host's loopback** (127.0.0.1:8787) — reach it with `ssh -L 8787:127.0.0.1:8787 vps`
  (deliberately never public; the bind address is not configurable). The pinned admin token is the only guard; pass
  `--web-token CODE` to pin one (sent over ssh stdin, never argv/logs), else it is generated and printed once.
- **Backups** are a server feature in the web UI (schedule/retention, Create now, Download) — the archive is a
  full credential dump of `/var/lib/idnet` (0600, sha-256 in the listing). Restore it with
  `./scripts/deploy-server.sh vps --restore idnet-backup-….tar.gz` (uploaded over ssh stdin: stop → safety-copy the
  data dir to `/var/lib/idnet.pre-restore-<stamp>` → extract → fix ownership → start).
- **Update** = re-run the script: binary and unit are replaced in place. The version stamp lives inside the binary
  (`InformationalVersion`, `YYYY.MM.DD.HHMMSS`), not an image tag — build with a pinned `$BUILD_VERSION` for
  reproducible stamps; rollback is a re-run built from the older source state (data, PSK and web token survive).
  Clients can update themselves independently of server deploys: a release published through the admin UI is
  announced to each new registration from the hot-reloaded catalog, so they pick it up via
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

In the browser: pick a network → **Add device** → enter a name → the server mints the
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

## Multi-network, web UI and DNS

### Multiple networks

The server hosts several independent meshes; networks are created/renamed/deleted in the web UI (persisted to
`<data>/networks.json`):

- The implicit **`default`** network is `100.64.0.0/16`, undeletable; its PSK is the supplied one (or a minted one).
- Each created network gets its own PSK, its own device list, and its own `/24` in `100.65.0.0/16` (first is
  `100.65.1.0/24`).
- A client joins the network named in its config. Isolation is enforced server-side (directory,
  join/leave broadcasts, punch hints and relay are per-network; a keypair is rejected on its second network). See
  [security-and-limitations.md](../core/security-and-limitations.md) for what is *not* partitioned.

### DNS (exit-node served)

The **exit node** serves the mesh's DNS on its own overlay IP at port 53 while registered as a gateway:

- The zone: `<name>.<network>.idnet` → member's overlay IP from the live directory (TTL 5 s; NXDOMAIN when offline).
  **Foreign names are forwarded over DoH** — TLS to a provider, no plain-UDP leg. The exit node is a full resolver, not just a zone.
- Device name = config `name` (web "Add device"), sanitized to a DNS label (lowercase, non-alnum → `-`, ≤ 63 chars); a
  collision in one network resolves to `<name>-<nodeId[:6]>` for the later joiner, so both names stay resolvable. The
  plain name is stable per device across restarts (re-claim, like IP leases).
- **The capability is advertised only while it can actually listen**: `--exit-node` clients probe :53 before registering
  and set `Register.Dns`; a later bind failure degrades the listener and re-registers without the bit. Full-tunnel members
  need no DNS settings — core routing steers their :53 at the selected Dns-capable exit node, so lookups ride inside the
  encrypted session end-to-end (Noise in the mesh + TLS to the provider). Without a capable gateway, :53 exits through
  the NAT as ordinary traffic.
- Configuration lives **on the exit host**: `<config>/dns.json` (`enabled`, provider — Cloudflare / Google / AdGuard
  presets or any https URL), overridable at start-up with `--no-dns` and `--doh-url PROVIDER`. DNS is on by default;
  binding :53 needs root, which the exit role already requires. The old server-side listener (web UI "DNS" card,
  `<data>/dns.json`, plain-UDP upstream fallback) is gone — the server only coordinates and relays now.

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
install migrate in place — server via section 2's migration note; client by re-running `deploy-desktop.sh` /
`install-service-linux.sh desktop` (see below), which replaces the legacy `idnet-client.service`, moves its state from
`/var/lib/idnet-client` to `/root/.config/idnet` and reuses `/etc/idnet/client.json`.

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

Every one-SSH deploy script (`deploy-server.sh`, `deploy-desktop.sh`, `deploy-client-node.sh`,
`deploy-client-exit.sh`) installs a **systemd system unit**, so before it copies anything it probes the target:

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

### Exit gateway & full tunnel via services

```bash
# egress host (e.g. a spare VPS): a client that also advertises as the exit + enables forwarding/NAT automatically
sudo ./scripts/install-service-linux.sh desktop --config /etc/idnet/gw.json --exit-node
# a consumer node — every connection routes all of its traffic through the mesh's advertised exit;
# unit adds ExecStopPost=idnet-client-linux cleanup-routing
sudo ./scripts/install-service-linux.sh desktop --config /etc/idnet/office.json
```

The same two roles have one-SSH deploy scripts (build here → rsync → `install-service-linux.sh` on the target, no .NET
needed there; config travels over ssh stdin): [`scripts/deploy-client-exit.sh`](../../scripts/deploy-client-exit.sh)
installs an **exit-node** host (`--exit-node`, forwarding/NAT enabled), and
[`scripts/deploy-client-node.sh`](../../scripts/deploy-client-node.sh) installs a **consumer full-tunnel node** — all of
its traffic routes through the mesh's exit-nodes, with runtime exit-node selection available in its web UI
(`GET /api/gateways`, `POST /api/gateway/select`). Both take `<user@host>`, require `--config FILE` (the server-web-UI
device config), and support `--firewall`, `--web-port/--web-token`, `-n/--dry-run`, `--remove [--purge-data]`.

`--exit-node` writes `/etc/sysctl.d/90-idnet.conf` (`ip_forward=1`) so forwarding survives reboots; the node itself
installs idempotent MASQUERADE/FORWARD rules for the overlay space at startup. The exit node sees tunneled plaintext
— only run it on hosts you trust. See [node-agent.md](../core/node-agent.md#exit-node--full-tunnel) for how routing and
loop-avoidance work.
