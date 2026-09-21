# OpenWrt Client — idnet mesh client for OpenWrt routers

A standalone OpenWrt client (`idnet-openwrt`) that joins the mesh, creates a TUN interface, and integrates natively with OpenWrt's networking stack (UCI, netifd, dnsmasq, procd). No dependency on `IdNet.Desktop` code — only `IdNet.Core` protocol logic is reused as reference. Language: C (or Rust) to avoid .NET runtime dependency on router hardware.

## Target flows

**Install**
1. `opkg install idnet-openwrt.ipk` or manual copy of the binary + init script.
2. Binary lands in `/usr/bin/idnet-openwrt`, init script in `/etc/init.d/idnet`.

**Configure**
1. Admin uses UCI to set connection params: `uci set idnet.@client[0].host='...'`, `uci set idnet.@client[0].psk='...'`, etc. Or imports a one-time join link via CLI: `idnet-openwrt import <url>`.
2. Config persists in `/etc/config/idnet`.

**Run**
1. `/etc/init.d/idnet start` (procd-managed, auto-starts on boot if configured).
2. Client creates TUN, registers with mesh, gets overlay IP, configures routing via netifd/UCI.
3. DNS for `*.idnet` names is injected into dnsmasq automatically.

**Manage**
1. CLI: `idnet-openwrt status`, `idnet-openwrt connect`, `idnet-openwrt disconnect`, `idnet-openwrt peers`.
2. Optional LuCI applet (`luci-app-idnet`) for web UI management.

## Design decisions

- **Language**: C (preferred for OpenWrt footprint) or Rust (if cross-compilation toolchain allows). No .NET — routers lack the storage/RAM for the runtime. The mesh protocol logic from `IdNet.Core` (Noise handshake, wire format, registration) must be reimplemented or extracted into a shared C library.
- **Config store**: UCI (`/etc/config/idnet`), not JSON files. Native OpenWrt convention, survives sysupgrade, editable via CLI/LuCI/ubus.
- **Service manager**: procd init script (`/etc/init.d/idnet`), not systemd. procd handles respawn, stdout logging to syslog, PID tracking.
- **TUN device**: Linux `/dev/net/tun` (same ioctl as `LinuxTun` in Core). Interface named `idnet0` (fixed, not `%d` — OpenWrt netifd prefers predictable names).
- **Routing**: Use `ip route` / `ip rule` directly (same kernel API as `NetConfig`), but wrapped so netifd doesn't fight them. Alternatively, register the interface with netifd as a proto handler (`/lib/netifd/proto/idnet.sh`).
- **DNS integration**: Add dnsmasq server entry for `.idnet` domain pointing to local resolver on 127.0.0.1:5353 via UCI: `uci add_list dhcp.@dnsmasq[0].server='/idnet/127.0.0.1#5353'`, then `/etc/init.d/dnsmasq reload`. On disconnect: remove the entry + reload.
- **Local DNS resolver**: Same concept as `DnsServer` in Core — UDP listener on 127.0.0.1:5353, resolves `*.idnet` from peer directory, forwards everything else to upstream (dnsmasq or direct). Lightweight C implementation.
- **No Web UI**: CLI + UCI + optional LuCI applet. No embedded HTTP server by default (routers are resource-constrained). If needed, expose status via ubus objects instead.
- **No tray, no deep links, no single-instance socket**: Router daemon — none of these apply.
- **Firewall**: Register the TUN interface in an OpenWrt firewall zone (`uci add firewall zone` with `name='idnet'`, `network='idnet0'`). Allow forwarding rules per mesh policy.
- **Exit node mode**: Supported. Sets up iptables/nftables MASQUERADE + `net.ipv4.ip_forward=1` on start, tears down on stop. Same logic as `ExitNode.SetupNat()` but using OpenWrt's `fw4`/nftables or legacy iptables depending on the version.
- **SOCKS5 proxy mode**: Out of scope for v1 (routers typically don't need local SOCKS5; all LAN traffic can be routed through the mesh via policy routing). Can be added later if needed.
- **Self-update**: Out of scope for v1. OpenWrt packages are updated via `opkg` or attended sysupgrade.

## Components

### 1. Protocol library (`libidnet`)

C library implementing the mesh protocol (extracted/reimplemented from `IdNet.Core`):

- X25519 key generation and Noise handshake
- Wire framing (control + data channels)
- Mesh registration, peer presence, overlay IP assignment
- Control link keepalive, reconnect, link-lost/restored events
- Update offer reception (metadata only — download/install handled externally)
- Traffic counters

Builds as a shared library (`libidnet.so`) linked by the main binary. Crypto via mbedtls or libsodium (both available in OpenWrt feeds).

### 2. Main binary (`idnet-openwrt`)

Daemon + CLI multiplexer (like busybox pattern — behavior depends on argv[0] or subcommand):

**Daemon mode** (started by procd):
- Reads UCI config
- Creates TUN device (`idnet0`)
- Initializes `libidnet`, connects to server
- Waits for overlay IP, configures interface address via netlink/ip
- Starts local DNS resolver thread (127.0.0.1:5353)
- Injects dnsmasq config for `.idnet` resolution
- Sets up routing (split / full-tunnel / exit-node NAT) based on UCI config
- Runs event loop: peer changes → update DNS directory, link lost → log + reconnect
- On SIGTERM: teardown routing, remove dnsmasq entry, close TUN, exit

**CLI mode** (interactive):
- `status` — print current state, overlay IP, connected peers, traffic stats (reads from ubus or a control socket)
- `connect` / `disconnect` — signal the running daemon via ubus or unix socket
- `peers` — list mesh peers with overlay IPs
- `import <url|file>` — fetch one-time join config, parse it, write UCI entries
- `cleanup-routing` — emergency: remove leftover ip rules/routes

Communication between CLI and daemon: ubus object (`idnet`) or a unix socket at `/var/run/idnet.sock` (JSON or simple text protocol).

### 3. UCI config schema (`/etc/config/idnet`)

```
config client 'default'
    option host 'server.example.com'
    option tcp_port '8787'
    option udp_port '8787'
    option psk '<hex>'
    option node_key '<hex>'
    option network_id 'default'
    option device_name 'router-living-room'
    option full_tunnel '0'
    option stealth '0'
    option exit_node '0'
    list dns '1.1.1.1'
    list dns '9.9.9.9'
    list local_subnet '192.168.1.0/24'
    option enabled '1'
```

### 4. procd init script (`/etc/init.d/idnet`)

- `START=99` (after network is up)
- `USE_PROCD=1`
- `procd_set_param command /usr/bin/idnet-openwrt daemon`
- `procd_set_param respawn` (auto-restart on crash)
- `procd_set_param stdout 1` / `stderr 1` (logs go to syslog)
- `start()`: validate UCI config exists, call procd
- `stop()`: send SIGTERM, daemon handles teardown
- `reload()`: re-read UCI, signal daemon to reconfigure without full reconnect if possible

### 5. netifd proto handler (optional, `/lib/netifd/proto/idnet.sh`)

Registers `idnet` as a netifd protocol so the interface appears in `ubus call network.interface dump` and participates in normal OpenWrt interface lifecycle:

```sh
proto_idnet_init_config() { ... }
proto_idnet_setup() { ... }   # signals daemon or runs inline
proto_idnet_teardown() { ... }
```

Alternative: skip netifd integration entirely and manage the TUN interface directly in the daemon (simpler, less coupling). Decision: start without netifd proto handler, add later if interface visibility in LuCI/network dumps is needed.

### 6. DNS integration

On connect:
```sh
uci add_list dhcp.@dnsmasq[0].server='/idnet/127.0.0.1#5353'
uci commit dhcp
/etc/init.d/dnsmasq reload
```

On disconnect:
```sh
uci del_list dhcp.@dnsmasq[0].server='/idnet/127.0.0.1#5353'
uci commit dhcp
/etc/init.d/dnsmasq reload
```

The local resolver (port 5353) handles `*.idnet` from the peer directory and forwards all other queries to the system's existing upstream resolvers (read from dnsmasq or UCI `network.wan.dns`).

### 7. Firewall integration

On connect (exit node mode):
```sh
uci -q batch <<EOF
set firewall.idnet_zone=zone
set firewall.idnet_zone.name='idnet'
set firewall.idnet_zone.network='idnet0'
set firewall.idnet_zone.input='ACCEPT'
set firewall.idnet_zone.output='ACCEPT'
set firewall.idnet_zone.forward='ACCEPT'
set firewall.idnet_zone.masq='1'
EOF
uci commit firewall
/etc/init.d/firewall reload
```

On disconnect: reverse.

Non-exit-node mode: still create the zone for inter-mesh forwarding rules, but no masquerade.

### 8. Routing

Same kernel APIs as `NetConfig` in Core, invoked via `system()` or netlink:

- **Split mode** (default): only `100.64.0.0/16` (overlay subnet) routes via `idnet0`. No default route change.
- **Full tunnel**: default route via overlay gateway, policy routing for local subnets bypass. Uses `ip rule` + `ip route` with table IDs that don't conflict with OpenWrt's existing tables.
- **Exit node**: `sysctl -w net.ipv4.ip_forward=1` + nftables/iptables MASQUERADE on the WAN interface for overlay subnet source.

Cleanup on stop: remove all added rules/routes. Crash recovery: `idnet-openwrt cleanup-routing`.

### 9. LuCI applet (optional, `luci-app-idnet`)

- Package: separate opkg package, depends on `idnet-openwrt`
- Controller: reads ubus `idnet` object for status/peers/stats
- Model: CBI form mapping UCI config fields
- View: status page showing connection state, overlay IP, peer list, traffic graph
- Actions: Connect / Disconnect buttons (call ubus methods on the daemon)

Out of scope for v1 — CLI-first approach. LuCI applet is a phase 2 deliverable.

### 10. ubus API

Daemon exposes `idnet` ubus object:

| Method | Returns | Description |
|--------|---------|-------------|
| `status` | `{state, overlay_ip, server, uptime, peers_count}` | Current daemon state |
| `peers` | `[{name, overlay_ip, node_id}]` | Connected mesh peers |
| `stats` | `{tx_bytes, rx_bytes, tx_packets, rx_packets, drops}` | Traffic counters |
| `connect` | `{ok, error?}` | Start connection |
| `disconnect` | `{ok}` | Stop connection |
| `import` | `{ok, profile}` | Import config from URL/file |

Used by CLI, LuCI applet, and any external scripts.

## Changes by component

### New files

| Path | Description |
|------|-------------|
| `src/IdNet.OpenWrt/` | Top-level directory for the OpenWrt client |
| `src/IdNet.OpenWrt/CMakeLists.txt` | Build system (OpenWrt uses CMake/make) |
| `src/IdNet.OpenWrt/src/main.c` | Entry point: daemon/CLI dispatch, signal handling, procd integration |
| `src/IdNet.OpenWrt/src/uci_config.c` | Read/write UCI configuration |
| `src/IdNet.OpenWrt/src/tun.c` | TUN device creation and configuration via netlink/ioctl |
| `src/IdNet.OpenWrt/src/routing.c` | ip route/rule management, full-tunnel, split, exit-node NAT |
| `src/IdNet.OpenWrt/src/dns.c` | Local UDP resolver on 127.0.0.1:5353, *.idnet from peer directory |
| `src/IdNet.OpenWrt/src/dnsmasq.c` | UCI-based dnsmasq integration (add/remove server entries) |
| `src/IdNet.OpenWrt/src/ubus_api.c` | ubus object registration, method handlers, event broadcasting |
| `src/IdNet.OpenWrt/src/protocol.h` | Interface to libidnet (mesh protocol) |
| `src/IdNet.OpenWrt/files/idnet.init` | procd init script (`/etc/init.d/idnet`) |
| `src/IdNet.OpenWrt/files/idnet.config` | Default UCI config template (`/etc/config/idnet`) |
| `openwrt-feed/Makefile` | OpenWrt feed package definition for building .ipk |

### libidnet (new or extracted)

| Path | Description |
|------|-------------|
| `src/libidnet/` | C library: protocol implementation (or wrapper around a Rust core) |
| `src/libidnet/CMakeLists.txt` | Build as shared/static library |
| `src/libidnet/include/idnet.h` | Public API header |

If extracting from `IdNet.Core` is too costly, implement the minimum viable protocol subset in C: registration, data plane, peer presence, control link.

## Security notes

- PSK and node private key stored in UCI config (`/etc/config/idnet`) with permissions `0600` (root-only). UCI configs are world-readable by default — the init script must `chmod 600` the file or store secrets in a separate file referenced by UCI.
- Join link import (`idnet-openwrt import <url>`): same security model as Desktop — the URL is a bearer credential, consumed once. HTTPS preferred but not required (same transport caveat as join-links plan).
- TUN interface firewall zone defaults to rejecting inbound from WAN. Only mesh overlay traffic passes.
- Exit node mode: MASQUERADE only for overlay subnet sources. No open relay.

## Compatibility

- Targets OpenWrt 23.05+ (fw4/nftables) and 22.03 (fw3/iptables). Firewall commands abstract over both.
- Architectures: mipsel, mips, arm, aarch64, x86_64 (standard OpenWrt targets). Cross-compiled via OpenWrt SDK.
- Server protocol: identical to existing clients (uses `libidnet` which implements the same wire format as `IdNet.Core.MeshNode`). No server changes needed.
- Coexists with `IdNet.Desktop` on the same mesh network — they are just different clients of the same server.

## Docs

- `README.md` — mention OpenWrt client alongside Desktop/Droid/Mac
- `knowledge-base/openwrt-client.md` — full documentation: install, configure, UCI schema, ubus API, troubleshooting
- `plans/features/openwrt-client.md` — this plan

## Phases

1. **libidnet**: Implement or extract the mesh protocol C library. Verify against the existing server (interop test with `IdNet.Desktop` or `IdNet.Core` test harness). This is the largest and riskiest phase.
2. **Core daemon**: TUN creation, UCI config reading, libidnet integration, overlay IP assignment, basic split-mode routing. Manual testing: `idnet-openwrt daemon` + verify ping to another mesh peer.
3. **DNS + dnsmasq integration**: Local resolver on 5353, automatic dnsmasq UCI manipulation on connect/disconnect. Verify: `nslookup peer.network.idnet 127.0.0.1 -p 5353` and transparent resolution from LAN clients.
4. **Routing modes**: Full-tunnel and exit-node NAT. Cleanup-routing command. Verify: default route shifts on full-tunnel, LAN clients get internet through exit node.
5. **procd + UCI packaging**: Init script, CMakeLists, OpenWrt feed Makefile, .ipk build. Verify: `opkg install`, `/etc/init.d/idnet start`, auto-respawn on kill, syslog output.
6. **ubus API + CLI**: Daemon ubus object, CLI subcommands (status, peers, connect, disconnect, import). Verify: `ubus call idnet status`, `idnet-openwrt peers`.
7. **Join link import**: `idnet-openwrt import <url>` — HTTP fetch, config parse, UCI write. Reuses the same one-time link format as the rest of the ecosystem.
8. **LuCI applet** (optional): Web UI for config and status. Separate package.

Each phase ends with a buildable, testable artifact. Phase 1 is the critical path — everything else depends on having a working protocol library.

## Open questions

1. **Protocol library language**: Pure C vs Rust (with C FFI) vs extracting from `IdNet.Core` via some interop layer. C is safest for OpenWrt SDK compatibility. Rust requires cross-compilation setup but gives memory safety. Decision: evaluate after prototyping the handshake in C.
2. **netifd proto handler**: Start without it (manage TUN directly in daemon). Add later if interface visibility in standard OpenWrt tools is important.
3. **DoH support**: Out of scope for v1. Plain UDP forwarding through dnsmasq is sufficient for most router deployments. Can be added later if needed.
4. **Multi-profile**: UCI supports multiple `config client` sections. v1: only the first `default` section is used. Multi-profile switching is a future extension.
5. **Shared libidnet with other projects**: If `libidnet` is built as a standalone C library, it could theoretically be used by other non-.NET clients (embedded, IoT). Keep the API clean from day one.
