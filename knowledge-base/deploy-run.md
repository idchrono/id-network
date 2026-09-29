---
type: Guide
title: Deploy and run
description: End-to-end deployment guide: binary server deploy over SSH (deploy-server.sh / install-service-linux.sh), client join, verification, revocation, DNS, backups/restore, update/rollback, migrating the legacy container deploys in place.
tags: [deployment, operations, guide, systemd]
status: stable
generated: { by: agent/llama-cpp-gmk-96/Qwen3.8-27B-BF16, at: 2026-09-25T17:14:17Z }
---

# Deploy and run

How to run the server (the standalone **`idnet-server` binary under systemd** — containerization was removed;
hosts that ran the old container deploys are migrated in place by `deploy-server.sh`, see section 2), add clients,
and join nodes. Both binaries come from [`scripts/build.sh`](../scripts/build.sh) (`artifacts/idnet-server`,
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
minted if none is supplied (the built-in exit node and that network's clients use it; it persists in
`networks.json`, so restarts keep it).

From any dev machine, without SSHing in first — [`scripts/deploy-server.sh`](../scripts/deploy-server.sh) takes a
`user@host` and does the whole trip: builds the standalone binary locally for the target's architecture
(`linux-x64` / `linux-arm64`), rsyncs it + the installer to `/opt/idnet`, installs a **systemd unit**
(`idnet-server.service`) with the state in the host dir `/var/lib/idnet`, starts it and waits for the web port.

```bash
./scripts/deploy-server.sh root@1.2.3.4                      # plain server (web UI on 127.0.0.1:8787)
./scripts/deploy-server.sh root@1.2.3.4 --exit-node          # + embedded exit gateway (root, TUN, ip_forward persisted)
./scripts/deploy-server.sh vps --firewall                    # also open the ports on ufw/firewalld
```

Or locally on the VPS: `sudo scripts/install-service-linux.sh server` (`-n/--dry-run` previews; re-running updates in
place). The unit runs as a dedicated **`idnet`** system user (non-root, no PSK file — see above); `--exit-node`
switches it to root.

- The **server address** stamped into new configs and join links is auto-detected (IP-echo, then the observed
  client UDP source); pin it with `IDNET_PUBLIC_IP` (env) / `--public-ip` (flag) when auto-detection cannot work
  (CGNAT, no egress).
- The web UI **binds the host's loopback** (127.0.0.1:8787) — reach it with `ssh -L 8787:127.0.0.1:8787 vps`
  (deliberately never public). With `--exit-node` it additionally binds the gateway's **overlay IP** (mesh-only;
  the bind address is not configurable). The pinned admin token is the only guard; pass `--web-token CODE` to pin
  one (sent over ssh stdin, never argv/logs), else it is generated and printed once.
- **Backups** are a server feature in the web UI (schedule/retention, Create now, Download) — the archive is a
  full credential dump of `/var/lib/idnet` (0600, sha-256 in the listing). Restore it with
  `./scripts/deploy-server.sh vps --restore idnet-backup-….tar.gz` (uploaded over ssh stdin: stop → safety-copy the
  data dir to `/var/lib/idnet.pre-restore-<stamp>` → extract → fix ownership → start).
- **Update** = re-run the script: binary and unit are replaced in place. The version stamp lives inside the binary
  (`InformationalVersion`, `YYYY.MM.DD.HHMMSS`), not an image tag — build with a pinned `$BUILD_VERSION` for
  reproducible stamps; rollback is a re-run built from the older source state (data, PSK and web token survive).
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

- The implicit **`default`** network is `100.64.0.0/16` (the base network the built-in exit node registers into),
  undeletable; its PSK is the supplied one (or a minted one).
- Each created network gets its own PSK, its own device list, and its own `/24` in `100.65.0.0/16` (first is
  `100.65.1.0/24`).
- A client joins the network named in its config. Isolation is enforced server-side (directory,
  join/leave broadcasts, punch hints and relay are per-network; a keypair is rejected on its second network). See
  [security-and-limitations.md](./security-and-limitations.md) for what is *not* partitioned.

### DNS (server-controlled)

Configured in the web UI's **DNS** card (persisted to `<data>/dns.json`) — the old `--dns` / `--dns-port` /
`--dns-upstream` / `--dns-forward` serve flags are gone:

- The listener binds `0.0.0.0:<port>`; default port is **53** (needs root, e.g. a systemd unit or the exit-node
  variant) — a non-root server should pick a high port in the card (a bind failure is shown in the card's status
  block and leaves the settings saved).
- The zone: `<name>.<network>.idnet` → member's overlay IP (TTL 5 s; NXDOMAIN when offline). **Foreign names are
  forwarded** to the upstream — a DoH provider by default (Cloudflare/Google/AdGuard presets or a custom URL),
  falling back to an optional plain-UDP upstream, then SERVFAIL. The server is a full resolver, not just a zone.
- Device name = config `name` (web "Add device"), sanitized to a DNS label (lowercase, non-alnum → `-`, ≤ 63 chars); a
  collision in one network resolves to `<name>-<nodeId[:6]>` for the later joiner, so both names stay resolvable. The
  plain name is stable per device across restarts (re-claim, like IP leases).
- **The endpoint is served only while a gateway (exit node) is registered** — it is the gateway's overlay IP + port,
  delivered to members in `Registered` and pushed as a `DnsPolicy` on change. Without a gateway, members keep their
  normal DNS. Clients need no DNS settings: the Linux desktop redirects its system resolver to a local resolver
  that forwards through the mesh, and Android points the phone's VPN resolver at the endpoint (port 53 recommended —
  Android queries UDP/53).

## Legacy flow — REMOVED

The old shared-PSK + local-keypair join (a config with just `server`/`ports`/`pskHex`, no `nodeKeyHex`) no longer
exists: the server requires `Register.Network` on every join and a per-client `clients.json` record on **every**
network (the `default` network included), and client configs must carry `nodeKeyHex`/`clientId`/`network`
(`ClientConfig.Parse` rejects the old form). Old deployments' devices must be re-minted through the web UI
(**Add device**) and re-imported from the fresh join link; their old configs/profiles stop working at connect time
with a hint to import a fresh config. The default network's PSK still exists (the built-in exit node registers into
it), but it alone no longer admits a device.

Likewise, **containerization is removed**: `Dockerfile` / `Dockerfile.server`, `compose.yaml`, the entrypoint and
`scripts/container.sh` are gone from the repo, along with the container deploys (`deploy-container.sh`,
`deploy-client-container.sh`). The standalone binary deploy above is the only form. Hosts still running a container
install migrate in place — server via section 2's migration note; client by re-running `deploy-desktop.sh` /
`install-service-linux.sh desktop` (see below), which replaces the legacy `idnet-client.service`, moves its state from
`/var/lib/idnet-client` to `/root/.config/idnet` and reuses `/etc/idnet/client.json`.

## Notes & troubleshooting

- **Ports**: the VPS must accept inbound TCP *and* UDP on the control/data ports. Clients only make outbound
  connections. Behind a router/NAT, forward **both protocols** — forwarding only TCP is a classic trap: presence/join
  work (control plane is TCP) but no traffic ever flows (`ip -s link show <tun>` RX stays 0 on the gateway; overlay
  pings fail). Verify with `sudo tcpdump -ni any udp port 7443` while a client sends something.
- **Secret mismatch / revoked** → a node registers but is rejected (bad MAC, or `client revoked`) and never gets an
  overlay IP; the server logs the refusal reason (`[mesh] ! refused … : <reason>`). For a revoked device, re-add it.
- **No direct path** (symmetric NAT): traffic transparently falls back to server relay — connectivity still works, just
  slower.
- **Server restart**: live membership is in-memory; all nodes re-register and re-handshake automatically on their next
  activity. `clients.json`/`networks.json` persist under `/var/lib/idnet`, so records survive.

## Run the client as a systemd service (Debian/Ubuntu)

To run the **desktop client** at boot instead of in the foreground, use
[`scripts/install-service-linux.sh`](../scripts/install-service-linux.sh). It installs the binary to `/usr/local/bin/`, writes and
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
needed there; config travels over ssh stdin): [`scripts/deploy-client-exit.sh`](../scripts/deploy-client-exit.sh)
installs an **exit-node** host (`--exit-node`, forwarding/NAT enabled), and
[`scripts/deploy-client-node.sh`](../scripts/deploy-client-node.sh) installs a **consumer full-tunnel node** — all of
its traffic routes through the mesh's exit-nodes, with runtime exit-node selection available in its web UI
(`GET /api/gateways`, `POST /api/gateway/select`). Both take `<user@host>`, require `--config FILE` (the server-web-UI
device config), and support `--firewall`, `--web-port/--web-token`, `-n/--dry-run`, `--remove [--purge-data]`.

`--exit-node` writes `/etc/sysctl.d/90-idnet.conf` (`ip_forward=1`) so forwarding survives reboots; the node itself
installs idempotent MASQUERADE/FORWARD rules for the overlay space at startup. The exit node sees tunneled plaintext
— only run it on hosts you trust. See [node-agent.md](./node-agent#exit-node--full-tunnel) for how routing and
loop-avoidance work. (The VPS server's own exit role is `deploy-server.sh` / `install-service-linux.sh server --exit-node` —
see section 2 above.)
