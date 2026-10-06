---
type: feature
status: completed
created: 2026-09-24
completed: 2026-10-06 (closed out; implementation landed in b751d00)
updated: 2026-09-28 (references refreshed against current tree; implementation status unchanged)
---

# Mesh Inter-Device Access

## Status: Completed (2026-09-25 — b751d00; manual device checks remain as deployment-time verification)

## Summary

Enable seamless SSH, RDP, and arbitrary TCP/UDP access between devices in an IdNet mesh network. The overlay already provides flat L3 connectivity (direct P2P with relay fallback) and `*.idnet` DNS resolution — this feature ensures the routing, firewall, and UX layers on Desktop and Android clients fully expose that capability to end users without extra configuration. Includes optional per-peer access control (allow/block by device or port) as a safety layer for multi-user meshes.

## Context

- **Existing mesh transport is sufficient.** `MeshNode.SendFrameAsync()` (`src/IdNet.Core/Mesh/MeshNode.cs:525`) already implements direct P2P with hole-punching and server-relay fallback. No protocol changes needed.
- **Overlay subnet:** `100.64.0.0/16` (CGNAT), assigned sequentially by `CoordinationServer.AllocateIp()` (`src/IdNet.Core/Coordination/CoordinationServer.cs:574`).
- **DNS already works.** `DnsServer` (`src/IdNet.Core/Dns/DnsServer.cs`) resolves `<device>.<network>.idnet` → overlay IP with 5s TTL. Desktop redirects system DNS via iptables (`src/IdNet.Core/Net/DnsRedirect.cs`); Android injects the resolver into VpnService.Builder.
- **No inter-peer firewall exists today.** All authenticated members of a network can reach all others freely. This is fine for single-user meshes but risky when multiple untrusted devices share a network.
- **Routing gap on Desktop (split mode).** In non-full-tunnel mode only the joined network's overlay subnet routes through the TUN (`src/IdNet.Core/Net/NetConfig.cs:28-34`). This is correct for mesh access, but local subnets bypass the tunnel — so a user on `192.168.1.0/24` cannot reach a peer whose LAN is also `192.168.1.0/24` without full-tunnel or explicit route. This plan does NOT solve LAN-to-LAN — that is tracked separately in `plans/features/exit-node-lan-access.md`; this one focuses on overlay-to-overlay access.
- **Android gap.** VpnService.Builder adds the `100.64.0.0/16` route (`src/IdNet.Droid/IdNetVpnService.cs:132`, repeated at :208), so overlay IPs are reachable. However, Android's VpnService captures app traffic — SSH/RDP apps must not be excluded by split-tunnel `AllowedApps`. Current UX doesn't surface this clearly.
- **Scope platforms:** Linux desktop client (`IdNet.Client.Linux`) and Android (`IdNet.Droid`). The macOS client shares `IdNet.Client.Core`'s web UI, so the peers panel comes along without extra work. Server changes are out of scope; OpenWrt is a separate effort (its plan was removed from this repo).

## Scope

**Included:**
- Verification and documentation that overlay-to-overlay TCP/UDP (SSH, RDP, HTTP, etc.) works out-of-the-box on both platforms in split and full-tunnel modes.
- Optional per-peer access control: allowlist/blocklist by device identity and/or port range, enforced at the TUN packet handler level in `MeshNode.OnTunPacketAsync()`.
- Desktop UI: "Mesh Peers" panel showing connected peers with overlay IP, device name, online status, and quick-copy actions. Optional per-peer allow/block toggle.
- Android UI: Peer list in MainActivity or dedicated screen with same info + copy overlay IP / copy DNS name actions.
- CLI: `idnet peers` command (Desktop) listing peers with IPs and DNS names.
- Documentation: user-facing guide on how to SSH/RDP to a mesh peer using `ssh user@device.network.idnet`.

**Excluded:**
- LAN-to-LAN routing between peers' local subnets (requires full-tunnel or explicit subnet exchange — separate feature).
- Server-side changes (relay and coordination already work).
- OpenWrt client support (separate effort).
- Port forwarding / NAT traversal for inbound connections from outside the mesh.
- SOCKS5 or HTTP proxy for mesh access (users connect directly via overlay IP/DNS).
- Per-app mesh routing (covered by Extended Mode: `plans/archive/features/extended-mode.md`).

## Acceptance Criteria


- [ ] From a Desktop client in split-tunnel mode, `ssh user@peer.network.idnet` connects successfully to another mesh peer running sshd. *(manual — real devices; the packet path it rides is covered by the integration tests below)*
- [ ] From a Desktop client in full-tunnel mode, `ssh user@100.64.x.x` connects successfully. *(manual — same as above)*
- [ ] From an Android client, an SSH app (e.g., Termius, JuiceSSH) can connect to `peer.network.idnet` or `100.64.x.x` when the SSH app is included in AllowedApps (or when no app filter is active). *(manual — real phone; the AllowedApps caveat is surfaced in knowledge-base/mesh-access.md)*
- [ ] RDP connection from Desktop to a Windows mesh peer via `xfreerdp /v:device.network.idnet` succeeds. *(manual — same transport as SSH)*
- [x] Arbitrary TCP/UDP traffic between mesh peers flows without manual route or firewall configuration. *(MeshConnectivityTests + MeshAccessControlTests: direct delivery of raw IP packets, incl. port-carrying TCP payloads, on a live two-node fixture; no rules = allow-all baseline asserted explicitly)*
- [x] Desktop "Mesh Peers" panel displays all connected peers with: device name, overlay IP, DNS name (`<name>.<network>.idnet`), online/offline status. *(Devices section of the web UI + `GET /api/peers`; copy actions for IP/DNS/SSH command; per-peer block/unblock toggle)*
- [x] Android peer list displays the same information with copy-to-clipboard actions. *(PeerListActivity, opened from MainActivity's "Peers…" button; polls LivePeers while visible)*
- [x] Desktop CLI `idnet peers` outputs a table of peers with name, IP, and DNS name. *(`idnet-client-linux peers [--web-port N] [--web-token T | $IDNET_WEB_TOKEN]`; plus `access-rules list|add|remove` on the shared rule file)*
- [x] When per-peer access control is enabled, blocked peers cannot receive any traffic from the local node (enforced in `OnTunPacketAsync`). *(silent drop + DropAccessBlocked counter; integration-tested: wildcard block drops everything incl. portless traffic, a port-range allow overrides it for its ports)*
- [x] Access control rules persist across reconnects and restarts. *(`~/.config/idnet/access-rules.json` / SharedPreferences; reloaded at startup — round-trip tested; hot-reload of external edits also tested)*
- [x] No regressions in existing single-profile, exit-node selection, full-tunnel, or split-tunnel functionality. *(full suite green incl. all pre-existing connectivity/exit-node/DNS/stats coverage)*
- [x] DNS resolution for `*.idnet` names returns correct overlay IPs within 5s TTL window. *(pre-existing DnsServer behavior — covered by the DNS integration tests; peer panels now also display each peer's `<name>.<network>.idnet` label computed from the same normalization rules)*

## Approach

### 1. Verify Existing Connectivity (Phase 0)

Before writing code, confirm that overlay-to-overlay access already works:
- Two Desktop clients on the same mesh: `ping 100.64.x.x`, `nc -l 2222` + `nc 100.64.x.x 2222`.
- Desktop → Android: ping overlay IP from Desktop while Android client is connected.
- DNS: `nslookup device.network.idnet 127.0.0.1 -p 5353` on Desktop; verify Android resolves via VpnService DNS.

If anything fails, fix the root cause before proceeding. Likely candidates: iptables FORWARD chain blocking TUN traffic, Android VpnService not including SSH app in allowed list.

### 2. Per-Peer Access Control (Core)

Add optional access control in `IdNet.Core`:

**Model** (`AccessControl.cs` in `IdNet.Core`):
```csharp
public sealed record PeerAccessRule(
    string NodeId,        // target peer's public key hex
    PeerAccessAction Action, // Allow | Block
    IReadOnlyList<PortRange>? Ports = null  // null = all ports
);

public enum PeerAccessAction { Allow, Block }

public sealed record PortRange(int Start, int End);
```

Persisted in `~/.config/idnet/access-rules.json` (Desktop) / SharedPreferences (Android). Default policy: **allow all** (backward compatible).

**Enforcement point:** `MeshNode.OnTunPacketAsync()` (`src/IdNet.Core/Mesh/MeshNode.cs:342-402`). After destination IP lookup yields a peer, check rules before forwarding:
1. Lookup destination peer's NodeId from directory.
2. Match against rules (most specific wins: port-specific > wildcard).
3. If blocked: drop silently (no ICMP unreachable — avoids leaking topology).
4. If allowed or no rule: proceed as today.

Rules are loaded once on connect and hot-reloaded on file change (FileSystemWatcher on Desktop, ContentObserver or manual refresh on Android).

### 3. Desktop Peer Panel & CLI

**Web UI** (`src/IdNet.Client.Core/Web/`: ClientWebServer.cs, PeersEndpoints.cs, static/app.js):
- New API endpoint: `GET /api/peers` → `[{nodeId, name, overlayIp, dnsName, online, lastSeen}]`.
- New API endpoints for access rules: `GET/POST/PUT/DELETE /api/access-rules`.
- Frontend: "Peers" tab/panel with sortable table, copy buttons (IP, DNS name, SSH command template), per-peer block/allow toggle.
- SSE event `peers` for live updates (reuse existing SSE infrastructure).

**CLI** (`IdNet.Client` or separate `idnet` binary):
- `idnet peers` — calls local web API `/api/peers`, prints table.
- `idnet access-rules list|add|remove` — manage rules.

### 4. Android Peer List

**UI** (new `PeerListActivity` or fragment in `MainActivity`):
- RecyclerView showing peers: name, overlay IP, DNS name, online indicator.
- Long-press or menu: copy IP, copy DNS name, copy SSH command (`ssh user@name.network.idnet`).
- Optional: per-peer block/allow toggle (calls web API same as Desktop).

**Data source:** Same `/api/peers` endpoint exposed by the embedded `ClientWebServer` (already runs on Android for settings UI).

### 5. Documentation

- Update `README.md`: add "Accessing Mesh Peers" section with SSH/RDP examples.
- Create `knowledge-base/mesh-access.md`: detailed guide covering split vs full-tunnel behavior, DNS usage, troubleshooting (ping fails → check peer online, check access rules, check iptables).

## Risks & Open Questions

- **Split-tunnel + local subnet collision.** If a peer's LAN uses the same subnet as the local machine (e.g., both on `192.168.1.0/24`), split-tunnel won't help — traffic stays local. Users must use full-tunnel or explicit routes. Document this limitation clearly; do not attempt to solve in v1.
- **Android app filtering.** In split-tunnel mode with `AllowedApps`, SSH/RDP apps must be explicitly included. The peer list UI should warn users if their SSH app is excluded. Alternatively, always include well-known SSH/RDP package names by default.
- **Access control is local-only.** Rules are enforced on the sending node, not the receiving node or the server. A malicious peer can ignore its own rules. This is acceptable for defense-in-depth but not a security boundary. Document accordingly.
- **DNS TTL = 5s.** Short TTL means frequent re-resolution. For long-lived SSH sessions this is fine (connection established, DNS not re-queried). For scripts that resolve per-request, latency may be noticeable. Acceptable for v1.
- **IPv6.** Overlay is IPv4-only. SSH/RDP over IPv6 is not supported. Out of scope.
- **Performance.** Direct P2P path has minimal overhead. Relay path adds server hop + encryption layer. Users on restrictive NATs may experience higher latency. Document relay fallback behavior.
- **No inbound from outside mesh.** This feature only enables access *between* mesh members. Accessing a mesh peer from the public internet requires exit-node or port-forwarding (separate feature).
