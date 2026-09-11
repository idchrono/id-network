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


