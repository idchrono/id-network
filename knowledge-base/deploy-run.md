---
type: Guide
title: Deploy and run
description: End-to-end deployment guide: one-SSH container deploy (server + client), client join, verification, revocation, DNS, backups/restore, update/rollback, client systemd service.
tags: [deployment, operations, guide, systemd]
status: stable
generated: { by: agent/llama-cpp-gmk-96/Qwen3.8-27B-UD-Q8_K_XL, at: 2026-09-24T00:00:00Z }
---

# Deploy and run

How to run the server (as a **container** — the only supported server deployment form; the standalone server
binary and its deploy scripts were removed), add clients, and join nodes. Client binaries come from
[`scripts/build.sh`](../scripts/build.sh) (`artifacts/idnet-desktop`, `artifacts/idnet-android.apk`);
they bundle the .NET runtime, so target hosts need no dependencies installed.
There are **two artifacts** — the server image and the client binaries — and clients are added through the
server's **web UI** rather than by distributing a shared secret.

> **TL;DR flow:** build the server image → `container.sh serve` on the VPS (no PSK needed) → open the web UI →
> **Add device** → a **one-time join link** + QR appear → open/scan the link (phone: "Open in idnet app"; Linux:
> `idnet-desktop --config <link>`). This is the ONLY join flow — every device is a per-client record (the removed
> legacy shared-PSK/local-keypair form is refused by the server).

## 0. Build (any dev machine)

```bash
# server image (the only server deployment form):
./scripts/container.sh build --server --push  # -> idchrono/idnet-server:latest on Docker Hub (version stamped via BUILD_VERSION)

# client binaries (self-contained single-file):
./scripts/build.sh                            # -> artifacts/idnet-desktop
# also artifacts/idnet-android.apk when an android toolchain is present (--android / --no-android)
# version is YYYY.MM.DD.HHMMSS; pin with --version V or $BUILD_VERSION if you want reproducible builds.
```

## 1. Distribute the client binaries

```bash
scp artifacts/idnet-desktop user@client:~/bin/    # then chmod +x there
```

(There is no server binary to distribute — the VPS runs the `idnet-server` image.)

## 2. Start the server (on the VPS, container)

Open **both** TCP and UDP for the control/data ports in your firewall (defaults `7443`). The server needs **no
shared secret** to admit clients (they are minted in the admin UI); a PSK for the implicit `default` network is
generated if none is supplied (the built-in exit node and that network's clients use it).

```bash
./scripts/container.sh build --server          # idnet-server:latest (non-root, /data volume, healthcheck)
./scripts/container.sh serve --tcp 7443 --udp 7443
# logs (incl. the one-time admin code):
./scripts/container.sh logs
# optional: --exit-node (the server also becomes the internet exit gateway — PSK via ./idnet-psk.hex or
# IDNET_PSK_HEX, mounted read-only)
```

Or from any dev machine, without SSHing in first — [`scripts/deploy-container.sh`](../scripts/deploy-container.sh)
takes a `user@host` and does the whole trip: builds the stamped image locally (or reuses it), transfers it with
`docker save | gzip | ssh docker load` (the engine is auto-installed when missing), installs a **systemd unit**
(`idnet-server.service`) driving an ephemeral container with the state in the host dir `/var/lib/idnet`, opens the
firewall ports (ufw/firewalld, default-on), starts it and waits for the image's healthcheck.

```bash
./scripts/deploy-container.sh root@1.2.3.4                      # plain server
./scripts/deploy-container.sh root@1.2.3.4 --exit-node          # + embedded exit gateway (PSK, TUN, ip_forward)
./scripts/deploy-container.sh vps --registry ghcr.io/me --auto-update   # + daily auto-update timer
```

- The plain server runs **non-root** (no PSK file — it mints its own into the data dir; a 0600 root file would be
  unreadable to it). `--exit-node` runs root with `NET_ADMIN` + `/dev/net/tun` and the network PSK mounted
  (`--psk-file PATH` installs yours, else one is generated on the target and kept there).
- The **server address** stamped into new configs and join links is auto-detected (IP-echo, then the observed
  client UDP source); pin it with `IDNET_PUBLIC_IP` (env in the unit) / `--public-ip` (flag) when auto-detection
  cannot work (CGNAT, no egress).
- The container is **host-networked**: control/data bind the host ports directly, and the web UI **binds the
  host's loopback** (127.0.0.1:8787) — reach it with `ssh -L 8787:127.0.0.1:8787 vps` (deliberately never public).
  With `--exit-node` it additionally binds the gateway's **overlay IP** (mesh-only; the bind address is not
  configurable). The pinned admin token is the only guard; pass `--web-token CODE` to pin one (sent over ssh
  stdin, never argv/logs), else it is generated and printed once.
- **Backups** are a server feature in the web UI (schedule/retention, Create now, Download) — the archive is a
  full credential dump of `/var/lib/idnet` (0600, sha-256 in the listing). Restore it with
  `./scripts/deploy-container.sh vps --restore idnet-backup-….tar.gz` (uploaded over ssh stdin, run through
  `/opt/idnet/idnet-restore`: stop → safety-copy the data dir → extract → start).
- **Update** = re-run the script: a new stamp (new `BUILD_VERSION`) transfers only when it differs, rewrites the
  env tag and restarts; data, the running container's web token and the backup config survive. Rollback = re-run
  with the older stamp (its image is still in the local store). `--auto-update` adds a daily systemd timer
  (`/opt/idnet/idnet-update.sh`) that pulls the registry's latest (or scans the local store), bumps the env tag,
  restarts and prunes to the two newest stamps; any failure keeps the running image. `--remove [--purge-data]`
  tears the unit (and optionally the data dir, PSK and images) down.

The `compose.yaml` profiles remain the LOCAL flow (multi-container on one machine); the deployed service is a plain
`docker run` under systemd — one container, one unit, easy to audit. Image details, co-located-server addressing
and podman caveats: [containerization.md](./containerization.md).

## 3. Add a client (in the web UI)

In the browser: pick a network → **Add device** → enter a name → the server mints the
device's X25519 node key, stores the record, and shows a **one-time join link**
(`http://<server>:<web-port>/join/<token>`) with a **QR code** and a live expiry countdown. The link is the credential
(it hands over the device's private key): 128-bit random token, **single-use** (the first import burns it), **valid
10 minutes**, never persisted or logged. The admin UI no longer shows the key itself — only the link.

- **phone**: scan the QR (camera → browser → join page) → tap **"Open in idnet app"** → the profile is imported; press
  Connect.
- **Linux desktop**: open the link in a browser → "Open in idnet app" (after `scripts/url-scheme.sh`), or headless:
  `idnet-desktop --config <link>`.
- **headless / Docker**: `--config <link>` (fetches the config over HTTP and burns the link), or the join page's
  "Download config (.json)" as the file fallback.

Treat the link like the old config file — credential material, never log it. An expired/used link is gone: revoke the
device and add it again.

## 4. Join a node (on each device, Linux)

Needs **root or CAP_NET_ADMIN** — the agent creates the TUN interface and edits routes itself (`ip addr/link/route`).
`--config` takes the one-time **join link** (or a saved config FILE); the link carries the key + PSK, so nothing else
is needed:

```bash
sudo idnet-desktop --config 'http://vps.example.com:8787/join/AbC…' --web off
# log shows, e.g.: mesh up: idnet0 = 100.64.x.y/16
```

To avoid `sudo` entirely, grant just what's needed once per binary:

```bash
sudo setcap cap_net_admin+ep ~/bin/idnet-desktop  # then run it unprivileged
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

- The listener binds `0.0.0.0:<port>`; default port is **53** (needs root, e.g. a systemd unit or a container with
  `--cap-add=NET_BIND_SERVICE`) — a non-root server should pick a high port in the card (a bind failure is shown in
  the card's status block and leaves the settings saved).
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

Likewise, the **standalone server binary deployment is removed**: the old `scripts/deploy-server.sh` (SSH binary +
systemd), `scripts/run-server.sh` (foreground runner) and the `server` role of `scripts/install-service.sh` are gone.
The server is the `idnet-server` container image only. An old binary install can be migrated: stop and remove
`idnet-server.service` + `/usr/local/bin/idnet-server` (its data in `/var/lib/idnet`), then run the container with
`/var/lib/idnet` as the data dir (`-v /var/lib/idnet:/data`) — client records and networks carry over.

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
  activity. `clients.json`/`networks.json` persist in the `idnet-data` volume, so records survive.

## Run the client as a systemd service (Debian/Ubuntu)

To run the **desktop client** at boot instead of in the foreground, use
[`scripts/install-service.sh`](../scripts/install-service.sh). It installs the binary to `/usr/local/bin/`, writes and
enables a unit under `/etc/systemd/system/`, and starts it. Re-running updates the service; `-n/--dry-run` previews
everything without touching the system or requiring root.

```bash
sudo ./scripts/install-service.sh desktop --config /var/lib/idnet/office-phone.json  # -> idnet-desktop.service
# --config also takes a one-time join link URL (fetched + burned at service start)
# sudo ./scripts/install-service.sh desktop --remove                                  # stop/disable/remove the unit
```

Notes:
- The unit runs as root by default because the client creates a TUN device and edits routes (`CAP_NET_ADMIN`). It also
  drops `/etc/modules-load.d/idnet.conf` so the `tun` module loads at boot. With `--config` the unit uses the config's
  node key + network PSK — the config is the whole credential.
- The unit sets `KillSignal=SIGINT` so `systemctl stop` triggers the graceful Ctrl+C shutdown path.

### Exit gateway & full tunnel via services

```bash
# egress host (e.g. a spare VPS): a client that also advertises as the exit + enables forwarding/NAT automatically
sudo ./scripts/install-service.sh desktop --config /etc/idnet/gw.json --exit-node
# a member that sends ALL its traffic through that exit; unit adds ExecStopPost=idnet-desktop cleanup-routing
sudo ./scripts/install-service.sh desktop --config /etc/idnet/office.json --full-tunnel
```

`--exit-node` writes `/etc/sysctl.d/90-idnet.conf` (`ip_forward=1`) so forwarding survives reboots; the node itself
installs idempotent MASQUERADE/FORWARD rules for the overlay space at startup. The exit node sees tunneled plaintext
— only run it on hosts you trust. See [node-agent.md](./node-agent#exit-node--full-tunnel) for how routing and
loop-avoidance work. (The VPS server's own exit role is the deploy script's `--exit-node` — see
[containerization.md](./containerization.md).)

## Run the client as a systemd container service (Debian/Ubuntu)

The container form of the binary flow above: [`scripts/deploy-client-container.sh`](../scripts/deploy-client-container.sh)
installs the `idnet` image under a generated **systemd unit** (`idnet-client.service`) on the user's own Linux
machine. The container runs on **`--network host`** with `NET_ADMIN` + `/dev/net/tun`, so — unlike the compose
`node` profile, which only covers the container's netns — the mesh tunnels the **whole host**: full-tunnel policy
routing, the system DNS redirect and exit-node NAT act on the host directly, exactly like the native binary.
The web UI lands on the host's `127.0.0.1:8788` (`ssh -L 8788:127.0.0.1:8788 host`); state lives in the host dir
`/var/lib/idnet-client`. The binary flow (`deploy-desktop.sh` / `install-service.sh`) stays untouched; when a
binary `idnet-desktop.service` is present the deploy removes it and says so.

```bash
# the config is the credential: the web UI's one-time join link (burned HERE, at deploy time) or a saved JSON:
./scripts/deploy-client-container.sh my-laptop --config 'http://vps.example.com:8787/join/AbC…'
./scripts/deploy-client-container.sh my-laptop --config ./office.json --full-tunnel   # whole host through the mesh
./scripts/deploy-client-container.sh exit-vps --config ./gw.json --exit-node          # egress for other members
# without --config the client starts config-less (web-UI driven, no mesh until a link is burned in the UI)
```

- `--full-tunnel` adds `ExecStopPost=… cleanup-routing` (crash recovery of the host's default route); caveat: with
  no exit node in the mesh yet, the host's internet is down until one joins — the deploy prints this.
- `--exit-node` persists `net.ipv4.ip_forward=1` on the host (the runtime NAT chains are installed by the client).
- **Privilege class**: host-net + `NET_ADMIN` = full control of the host's networking (it can remove the host's
  routes/rules) — the same class the native binary client already holds (`cap_net_admin+ep`), not a new one.
- **Update** = re-run the script (new `BUILD_VERSION` stamp → transfer only when it differs, restart). The
  in-app in-band self-update (web UI → Apply update) is **not** the container update path — it re-execs the
  container's binary and the image is restored on the next container start. `--remove [--purge-data]` tears the
  unit (and optionally the state dir + images) down; it never touches the server deploy's paths.
- Firewall is **opt-in** (`--firewall`, web port only): the client needs no inbound ports beyond the loopback web
  UI — mesh traffic is outbound + TUN.
