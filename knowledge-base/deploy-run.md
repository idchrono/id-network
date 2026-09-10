# Run the mesh from standalone artifacts

How to start a coordination server and join nodes using the **self-contained binaries** produced by [`scripts/build.sh`](../scripts/build.sh). These bundle the .NET runtime, so target hosts need no dependencies installed.

## 0. Build once (any dev machine)

```bash
./scripts/build.sh            # -> artifacts/server/idnet-server , artifacts/node/idnet-node
# version is stamped YYYY.MM.DD.HHMMSS; pin with --version V or $BUILD_VERSION if you want reproducible builds.
```

## 1. Distribute the binaries

`idnet-server` → the VPS (public IP); `idnet-node` → every device joining the mesh:

```bash
scp -3 artifacts/server/idnet-server vps:/usr/local/bin/ && ssh vps 'chmod +x /usr/local/bin/idnet-server'
scp    artifacts/node/idnet-node     user@client:~/bin/  # then chmod +x there
```

## 2. One shared network secret (PSK)

Generate **once** and share it securely — every member must use the identical value. It is a bearer credential for joining; never commit it.

```bash
PSK=$(openssl rand -hex 32); echo "$PSK"     # keep this safe / distribute out-of-band
```

> The server takes the secret via `--psk-hex` (or `--psk-file`, read as raw bytes). **The node binary has no PSK flag** — it reads only env `IDNET_PSK_HEX` or `IDNET_PSK_FILE`. Using a hex string on both sides (`--psk-hex "$PSK"` and `IDNET_PSK_HEX="$PSK"`) is the least error-prone option.

## 3. Start the server (on the VPS)

Open **both** TCP and UDP for the control/data ports in your firewall (defaults below are `7443`):

```bash
idnet-server --tcp 7443 --udp 7443 --psk-hex "$PSK"
# prints: idnet-server listening  control(tcp)=:7443  data(udp)=:7443   -> ready
```

## 4. Join a node (on each device, Linux)

Needs **root or CAP_NET_ADMIN** — the agent creates the TUN interface and edits routes itself (`ip addr/link/route`). Pass the secret through `sudo`'s environment with an absolute key path so it isn't created under `/root`:

```bash
# 1) create this host's identity as your normal user (key at ~/.config/idnet/key.json):
idnet-node init

# 2) connect to the server:
sudo env IDNET_PSK_HEX="$PSK" idnet-node up --server <vps-ip-or-dns> \
     --tcp-port 7443 --udp-port 7443 --key "$HOME/.config/idnet/key.json"

# log shows, e.g.: mesh up: idnet0 = 100.64.x.y/16
```

Without privileges the TUN step fails fast with a clear message. To avoid `sudo` entirely, grant just what's needed once per binary:

```bash
sudo setcap cap_net_admin+ep ./idnet-node     # then run it unprivileged (still needs IDNET_PSK_HEX=…)
```

## 5. Verify the mesh

From any member, ping another node's overlay address (the `100.64.x.y` printed at join time):

```bash
ping 100.64.x.y        # traffic is encrypted end-to-end; direct if possible, else via server relay
ip addr show idnetN    # this host's mesh IP
```

## Notes & troubleshooting

- **Ports**: the VPS must accept inbound TCP *and* UDP on `--tcp`/`--udp`. Clients only make outbound connections.
- **Secret mismatch** → a node registers but is rejected (bad MAC) and never gets an overlay IP; double-check both sides use the same PSK bytes.
- **No direct path** (symmetric NAT): traffic transparently falls back to server relay — connectivity still works, just slower. See [security-and-limitations.md](./security-and-limitations.md).
- **Server restart**: state is in-memory; all nodes re-register and re-handshake automatically on their next activity.
- Prefer the wrappers? `scripts/run-server.sh` / `join-mesh.sh` do build + PSK-file handling for you (they generate/read `./idnet-psk.hex`).
