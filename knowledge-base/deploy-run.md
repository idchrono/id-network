# Run the mesh from a standalone artifact

How to start a coordination server and join nodes using the **self-contained binary** produced by [`scripts/build.sh`](../scripts/build.sh). It bundles the .NET runtime, so target hosts need no dependencies installed. The **same file** runs both roles — a subcommand picks one (`serve` for the server, `up`/`init` for a client). Linux only.

## 0. Build once (any dev machine)

```bash
./scripts/build.sh            # -> artifacts/idnet   (version stamped inside the binary)
# version is YYYY.MM.DD.HHMMSS; pin with --version V or $BUILD_VERSION if you want reproducible builds.
```

## 1. Distribute the binary

One file goes everywhere — the VPS and every joining device:

```bash
scp artifacts/idnet vps:/usr/local/bin/idnet   && ssh vps 'chmod +x /usr/local/bin/idnet'
scp artifacts/idnet user@client:~/bin/idnet    # then chmod +x there
```

Installing it as plain `idnet` keeps the examples below tidy.

## 2. One shared network secret (PSK)

Generate **once** and share it securely — every member must use the identical value. It is a bearer credential for joining; never commit it.

```bash
PSK=$(openssl rand -hex 32); echo "$PSK"     # keep this safe / distribute out-of-band
```

> Both roles accept the secret via `--psk-hex`/`--psk-file`, or env `IDNET_PSK_HEX`/`IDNET_PSK_FILE`. Using a hex string on both sides (`serve --psk-hex "$PSK"` and client env `IDNET_PSK_HEX="$PSK"`) is the least error-prone option.

## 3. Start the server (on the VPS)

Open **both** TCP and UDP for the control/data ports in your firewall (defaults below are `7443`):

```bash
idnet serve --tcp 7443 --udp 7443 --psk-hex "$PSK"
# prints: idnet serve listening  control(tcp)=:7443  data(udp)=:7443   -> ready
```

## 4. Join a node (on each device, Linux)

Needs **root or CAP_NET_ADMIN** — the agent creates the TUN interface and edits routes itself (`ip addr/link/route`). Pass the secret through `sudo`'s environment with an absolute key path so it isn't created under `/root`:

```bash
# 1) create this host's identity as your normal user (key at ~/.config/idnet/key.json):
idnet init

# 2) connect to the server:
sudo env IDNET_PSK_HEX="$PSK" idnet up --server <vps-ip-or-dns> \
     --tcp-port 7443 --udp-port 7443 --key "$HOME/.config/idnet/key.json"

# log shows, e.g.: mesh up: idnet0 = 100.64.x.y/16
```

Without privileges the TUN step fails fast with a clear message. To avoid `sudo` entirely, grant just what's needed once per binary:

```bash
sudo setcap cap_net_admin+ep ./idnet        # then run it unprivileged (still needs IDNET_PSK_HEX=…)
```

## 5. Verify the mesh

From any member, ping another node's overlay address (the `100.64.x.y` printed at join time):

```bash
ping 100.64.x.y        # traffic is encrypted end-to-end; direct if possible, else via server relay
ip addr show idnetN    # this host's mesh IP
```

## Multi-network, web UI and DNS (optional flags)

The base deployment above is a single shared-PSK mesh. The same binary also supports three optional add-ons — all off by default, so a stock VPS + clients setup is unchanged.

### Multiple networks (`serve --networks <file>`)

`idnet serve … --psk-file /etc/idnet/psk.hex --networks /etc/idnet/networks.json` hosts several independent meshes on one server:

- `--psk` / `--psk-file` is the PSK of the implicit **`default`** network (`100.64.0.0/16`) — clients that don't name a network keep working exactly as before.
- `networks.json` holds the rest — `{"networks":[{"id","name","pskHex","subnet"}]}`. Each created network gets a `/24` in `100.65.0.0/16` (first is `100.65.1.0/24`), its own PSK and its own device list.
- Files are loaded at startup and written back on changes (the web UI edits the same file); the legacy `networks.json` layout (`{"pskHex":…}`) is migrated automatically.
- A client joins one network per server: `idnet up --server … --network <id>`, or via a config file with `"network":"<id>"` — `idnet gen-config --server … --network <id> --name NAME` (or the web UI's "Add device") prints one.
- Isolation is enforced server-side (directory, join/leave broadcasts, punch hints and relay are per-network; a keypair is rejected on its second network). See [security-and-limitations.md](./security-and-limitations.md) for what is *not* partitioned.

### Web management UI (`serve --web [port]`)

```bash
idnet serve … --web 8787
# web ui    : http://127.0.0.1:8787/   admin token: 3f9c1d…   (printed once at startup)
```

- Binds **127.0.0.1** by default (override deliberately with `--web-host`). The admin token is generated at startup unless pinned with `--web-token` or env `IDNET_WEB_TOKEN`; it is the *only* guard — treat it like a credential.
- Capabilities: networks list/create/rename/delete, live device table (SSE), device remove, and "Add device" → generates a client config (network PSK + name + server) for download or QR.
- Typical access pattern: `ssh -L 8787:127.0.0.1:8787 vps` and open `http://127.0.0.1:8787/` in a browser.
- API contract: [web-api-contract.md](./web-api-contract.md).

### DNS by name (`serve --dns` / `--dns-port <p>`)

- `--dns` listens on UDP :53 (needs root, e.g. in a systemd unit or container with `--cap-add=NET_BIND_SERVICE`); `--dns-port 5353` avoids the privileged port.
- Zone `idnet.` only: `<name>.<network>.idnet` → member's overlay IP (TTL 5 s; NXDOMAIN when offline). Anything outside the zone is REFUSED — no upstream forwarding, so it is safe to list first in a resolver chain.
- Device name = config name (`gen-config --name` / web "Add device"), sanitized to a DNS label (lowercase, non-alnum → `-`, ≤ 63 chars); a collision in one network resolves to `<name>-<nodeId[:6]>` for the later joiner, so both names stay resolvable. The plain name is stable per device across restarts (re-claim, like IP leases).
- Client setup: point the system resolver at the VPS (`resolv.conf` / NetworkManager), or for a full-tunnel member pass `up --dns <vps-ip>` so `idnet.` queries traverse the mesh to an exit node.

## Notes & troubleshooting

- **Ports**: the VPS must accept inbound TCP *and* UDP on `--tcp`/`--udp`. Clients only make outbound connections. Behind a router/NAT, forward **both protocols** — forwarding only TCP is a classic trap: presence/join work (control plane is TCP) but no traffic ever flows (`ip -s link show <tun>` RX stays 0 on the gateway; overlay pings fail). Verify with `sudo tcpdump -ni any udp port 7443` while a client sends something.
- **Secret mismatch** → a node registers but is rejected (bad MAC) and never gets an overlay IP; double-check both sides use the same PSK bytes.
- **No direct path** (symmetric NAT): traffic transparently falls back to server relay — connectivity still works, just slower. See [security-and-limitations.md](./security-and-limitations.md).
- **Server restart**: state is in-memory; all nodes re-register and re-handshake automatically on their next activity.
- Prefer the wrappers? `scripts/run-server.sh` / `join-mesh.sh` do build + PSK-file handling for you (they generate/read `./idnet-psk.hex`).

## Run as a systemd service (Debian/Ubuntu)

To run either role at boot instead of in the foreground, use [`scripts/install-service.sh`](../scripts/install-service.sh). It installs the binary to `/usr/local/bin/idnet`, writes and enables a unit under `/etc/systemd/system/`, and starts it. Re-running updates the service; `-n/--dry-run` previews everything without touching the system or requiring root.

```bash
sudo ./scripts/install-service.sh server                          # -> idnet-server.service (VPS)
sudo ./scripts/install-service.sh client --server vps.example.com # -> idnet-node.service  (member)
# sudo ./scripts/install-service.sh <role> --remove               # stop/disable/remove the unit (--purge-data also deletes secrets)
```

Notes:
- **Server** runs as a dedicated unprivileged `idnet` account; its secret lives at `/etc/idnet/psk.hex` (generated on first install — copy it to every client). Open TCP/UDP 7443 in the firewall.
- **Client** defaults to running as root because it creates a TUN device and edits routes (`CAP_NET_ADMIN`); the unit documents how to switch to an unprivileged user with `AmbientCapabilities=CAP_NET_ADMIN`. It also drops `/etc/modules-load.d/idnet.conf` so the `tun` module loads at boot. The client's PSK must already be present (copied from the server) — it is never auto-generated here.
- Both units set `KillSignal=SIGINT` so `systemctl stop` triggers the CLI's graceful Ctrl+C shutdown path.

### Exit gateway & full tunnel via services

```bash
# egress host (e.g. the VPS): advertise as exit + enable forwarding/NAT automatically
sudo ./scripts/install-service.sh client --server vps.example.com --exit-node
# a member that sends ALL its traffic through that exit; unit adds ExecStopPost=idnet cleanup-routing
sudo ./scripts/install-service.sh client --server vps.example.com --full-tunnel
```

`--exit-node` writes `/etc/sysctl.d/90-idnet.conf` (`ip_forward=1`) and installs idempotent MASQUERADE/FORWARD rules for `100.64.0.0/16` in the unit's `ExecStartPre`. The exit node sees tunneled plaintext — only run it on hosts you trust. See [node-agent.md](./node-agent.md#exit-node--full-tunnel) for how routing and loop-avoidance work.


