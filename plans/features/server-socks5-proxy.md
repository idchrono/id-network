---
type: feature
status: draft
created: 2026-10-21
---

# Server SOCKS5 Proxy on the Mesh IP (+ inbound source-IP anti-spoofing)

> Implementation in progress — see [progress](server-socks5-proxy.tasks/PROGRESS.md)

## Summary

Embed a SOCKS5 proxy in `IdNet.Server` that listens **only on the server's overlay (mesh) IP** and egresses to the
**public internet only**. The goal: a client connected in **mesh-only** mode routes just the apps it chooses
through the server, by pointing them at `socks5h://user:pass@<exit-ip>:1080`. The administrator enables the
proxy, sets the port, sets one login/password and picks the allowed devices from a new **Proxy** tab in the
server web UI. All of it is persisted and applied live, without a server restart. The proxy's device allow-list
trusts the TCP source address, so the same feature also closes a gap in the data plane. Today `MeshNode.OnData`
writes every decrypted packet to the TUN without checking that its inner source IP belongs to the peer that sent
it. A new inbound source policy drops packets in which a peer claims another node's overlay address.

## Context

Decision record (find-a-way, 2026-10-21):

- **Kind:** feature
- **Goal:** a client in mesh-only mode sends only selected apps to the internet through the server, by
  configuring those apps with a SOCKS5 proxy on the server's mesh IP. No mesh member can spoof another
  member's overlay address.
- **Chosen option:** A — our own in-process SOCKS5 server, plus inbound source-IP validation in `MeshNode`.
  - No external dependencies and no deploy changes.
  - Hot management from the UI.
  - Full control over the destination filter, the allow-list and the limits.
- **Decisions:**
  - SOCKS5 CONNECT only, no UDP ASSOCIATE.
  - One login/password (RFC 1929), stored as a PBKDF2 hash.
  - Device allow-list.
  - Bind only to the mesh IP.
  - Internet-only destinations.
  - Brute-force protection and connection limits.
  - Minimal logging: start/stop, enable/disable, connect, lockout.
  - `Socks5Server` lives in Core, `ProxyService` in Server.
  - Web UI toggle with persisted settings.
  - Anti-spoofing on every node.
  - Every decision is detailed in Scope and Approach below.
- **User motivation:** run the client in mesh-only mode and use the proxy only in the apps that need it. Full
  tunnel via the embedded exit node already exists, but it is all-or-nothing.

How the system works today (verified in code, 2026-10-21):

- **The server already has a real mesh IP on a kernel TUN.**
  - `src/IdNet.Server/EmbeddedExitNode.cs` runs an in-process `MeshNode` on `LinuxTun("idnetE%d")` and registers
    as device `exit-node`.
  - `ExitNodeState` / `ExitNodeStatus {Disabled, Starting, Up}` exposes `OverlayIp`.
  - `EmbeddedExitNode.OverlayIpChanged` fires when the IP is reassigned; `WatchIpAsync` polls every 5 s.
  - A plain socket bound to that IP is reachable from every peer, because decrypted packets are written to the TUN
    (`MeshNode.OnData`, `src/IdNet.Core/Mesh/MeshNode.cs:1185-1236`). No userspace TCP/IP stack is involved.
- **The bind pattern to mirror is the mesh web listener** in `src/IdNet.Server/Program.cs` (~lines 330-375):
  - wait for `exit.Startup`;
  - bind `WebServer.StartMeshListener(overlayIp, port)` if `exit.State.Current.Status == Up`;
  - rebind on `exit.OverlayIpChanged`;
  - log the failure without touching anything else;
  - honour `cts.IsCancellationRequested`.
- **The closest relay code is `src/IdNet.Core/Net/PortForwarder.cs`.**
  - Accept loop, relay, limits (`MaxConnectionsPerRule = 64`), source check `PortForwarder.IsOverlaySource` (`100.64.0.0/10`).
  - Test hook `_allowLoopbackTests`.
  - Tests live in `tests/IdNet.Tests`.
- **Runtime-editable settings follow `src/IdNet.Server/Backup/BackupService.cs`.**
  - Record `BackupConfig`, property `Config`, method `UpdateConfig(...)`.
  - JSON under `<data>`, atomic write tmp+move with 0600.
  - Edited by `src/IdNet.Server/Web/BackupsEndpoints.cs` (`Map(WebApplication app, WebOptions o)`).
- **The web layer.**
  - `src/IdNet.Server/Web/WebServer.cs`: `WebOptions` record (line 36) and the route table (`*Endpoints.Map(app, o)`, lines ~199-205).
  - `ApiResults.Authorized/Ok/Err` with an admin-token gate. The contract is documented in `knowledge-base/server/web-api-contract.md`.
  - The React UI lives in `src/IdNet.Server/Web/ui/src`: `App.tsx` switches on `store.activeTab` across Devices / Backups / Downloads / Logs, with `components/TabBar.tsx`, `api.ts`, `types.ts` and `store.tsx`.
  - Built single-file pages are committed to `Web/static/*.html` via `scripts/ui-build.sh`.
- **Device identity.**
  - `src/IdNet.Core/Coordination/CoordinationServer.cs`: `SnapshotMembers()` returns `MemberSnapshot(NodeIdHex, Name, OverlayIp, …)`.
  - `src/IdNet.Core/Coordination/ClientStore.cs`: `AssignedIp`, `GetAssignedIps()`, `Revoked`.
- **Server public address.** `src/IdNet.Server/Net/PublicAddress.cs` (`PublicAddress.Current`, event `Changed`).
- **Data plane, inbound.** `MeshNode.OnData` checks only AEAD and replay (`peer.Recv?.Open(frame)`), then calls
  `AccountExitRx` → `_stats.TunPacketReceived` → `_tun.Write`. This is the only `_tun.Write` call site. Peer role
  data is already present:
  - `Peer.OverlayIp` and `Peer.IsGateway` (`MeshNode.cs:411-413`), refreshed from the directory in `UpsertPeer` (~587-606);
  - `Peer.LanSubnets` for LAN-advertising gateways (plan exit-node-lan-access).
- **Stats.** `src/IdNet.Core/Mesh/TrafficStats.cs` (record `TrafficStats(... DropUnroutable, ... RxAuthFailed, ...)`,
  with incrementers like `DropUnroutable()`), consumed by `src/IdNet.Client.Core/Storage/StatsStore.cs`.
- **Access control today.** `src/IdNet.Core/Mesh/AccessControl.cs` is enforced on the sender only. The KB states it
  is not a security boundary (`knowledge-base/guides/mesh-access.md`, `knowledge-base/core/security-and-limitations.md`).
- **Environment.**
  - The server runs on Linux only.
  - The systemd unit (`scripts/install-service-linux.sh server`) has only `CAP_NET_ADMIN`, so the proxy port must be ≥1024.
  - There is no server DNS, and `exit-node.default.idnet` resolves only in client `direct-doh` mode, so the UI shows the IP.
- **Related archived plans:** `server-mesh-web-ui`, `server-embedded-exit-node`, `single-server-mesh-identity`,
  `port-forwarding`, `exit-node-lan-access`, `mesh-inter-device-access`.
- **The GitNexus index is stale.** `impact` could not resolve `StartMeshListener` / `PortForwarder`. Re-index before
  editing (see Risks).

## Scope

**Included**

1. **Inbound source-IP anti-spoofing** in `MeshNode`, on every node and every platform, for IPv4 only. It adds a
   `DropSpoofedSource` counter.
2. **`Socks5Server` in `IdNet.Core/Net`.**
   - RFC 1928 CONNECT with ATYP IPv4, IPv6 and DOMAINNAME; the server resolves names (`socks5h` semantics).
   - RFC 1929 username/password, the only method offered.
   - Destination filter: public internet only.
   - Source gate through a pluggable device authorizer.
   - Limits and brute-force lockout.
3. **`ProxyService` in `IdNet.Server/Proxy`.**
   - Config persistence in `<data>/proxy.json`, PBKDF2 password hashing and the verified-credential cache.
   - The allow-list resolved through the registry.
   - Live start/stop/rebind with status: listening endpoint and active connections.
   - Starts at boot from `proxy.json`, independent of `--web`.
4. **Admin REST API:** `GET /api/proxy` and `PUT /api/proxy`, behind the admin token.
5. **Server web UI:** a new **Proxy** tab.
6. **Tests** for every new behaviour, plus gateway/LAN regression tests for the anti-spoofing change.
7. **knowledge-base updates.**

**Excluded**

- UDP ASSOCIATE, BIND, HTTP/HTTPS (CONNECT) proxying, and PAC files.
- Per-user accounts. There is exactly one login.
- Per-device bandwidth quotas and per-connection traffic accounting in the UI.
- Automatic system-proxy configuration on clients (WinINet, `networksetup`, gsettings, Android `ProxyInfo`).
  Clients do not change, except for the shared `MeshNode` check and the new stats counter.
- Proxying into the mesh (`100.64.0.0/10`), the LAN, or the server's own services.
- Any mesh protocol or wire-format change.
- A server DNS name for the proxy endpoint.
- A non-Linux server.

## Acceptance Criteria

**Anti-spoofing (all nodes)**

- [ ] An IPv4 packet from peer P whose source lies in `100.64.0.0/10` and is not `P.OverlayIp` is dropped before
  `_tun.Write`, and `TrafficStats.DropSpoofedSource` increments. This applies to every peer, gateways included.
- [ ] An IPv4 packet whose source lies outside `100.64.0.0/10` is dropped when P is not a gateway
  (`IsGateway == false`) and delivered when P is a gateway. Exit replies and LAN replies keep working.
- [ ] A packet from a peer with no known `OverlayIp`, or an IPv4 packet shorter than 20 bytes, is dropped.
- [ ] IPv6 packets and zero-length keepalives behave exactly as before.
- [ ] Drops produce at most one `Diag` line per peer per throttle window (30 s), never one line per packet.
- [ ] `DropSpoofedSource` appears in the stats snapshot as an additive field, and `StatsStore` and its consumers
  still deserialize older snapshots.
- [ ] Existing suites pass unchanged: `MeshConnectivityTests`, `LanSubnetAccessTests`, `MeshAccessControlTests`,
  `MeshOnlyModeTests`, `MeshStatsTests`. A new test proves a spoofed overlay source is dropped end-to-end between
  two in-process nodes.

**SOCKS5 server and service**

- [ ] With the proxy enabled and the exit node `Up`, a mesh peer on the allow-list can do
  `curl --socks5-hostname user:pass@<exit-ip>:1080 https://ifconfig.me` and sees the server's public IP.
- [ ] The listener binds only `<overlay-ip>:<port>`, and nothing listens on `0.0.0.0` or the WAN for the proxy
  (`ss -ltnp`).
- [ ] When the overlay IP is reassigned (`OverlayIpChanged`), the proxy rebinds automatically and logs the new
  endpoint.
- [ ] When the exit node is Disabled (no TUN or capability), the proxy does not bind, its status reports why, and
  the server keeps running.
- [ ] Only method `0x02` (username/password) is accepted. A client offering only `0x00` (no auth) gets `0xFF` and
  the connection is closed.
- [ ] The device gate runs before authentication. A source IP that is unknown, revoked, belongs to `exit-node`, or
  is not on the allow-list (in "selected" mode) is closed before any auth exchange.
- [ ] Destinations resolving to loopback, RFC1918, link-local, CGNAT/overlay (`100.64.0.0/10`), multicast,
  broadcast, unspecified, IPv6 ULA/link-local/loopback or IPv4-mapped equivalents, or any of the server's own
  addresses are refused with reply `0x02` (connection not allowed by ruleset). The connection goes to the IP that
  was validated, never to a second resolution.
- [ ] A DOMAINNAME that resolves to several addresses is filtered first; the server connects to the first allowed
  one, and refuses the request if none is allowed.
- [ ] Limits: at most 256 concurrent relays overall and 64 per device, enforced on accept and closed without
  affecting existing relays. Greeting, auth and request must complete within 10 s, or the connection is closed.
- [ ] Brute force:
  - a failed auth responds only after about 1 s;
  - 5 failures from one source within 60 s lock that source out for 5 minutes, with immediate close;
  - one warn log line per lockout.
- [ ] The password is stored only as PBKDF2-SHA256 (random 16-byte salt, iteration count persisted, 32-byte
  hash) in `<data>/proxy.json`, written atomically with mode 0600.
  - The first successful auth caches the SHA-256 of the accepted password in memory.
  - Later auths compare against that cache in constant time (`CryptographicOperations.FixedTimeEquals`).
  - A password change clears the cache.
- [ ] Enabling requires a username and a password of at least 12 characters. Ports below 1024 and the server's own
  web/coordination/download ports are rejected with 400.
- [ ] Settings applied through `PUT /api/proxy` take effect without a server restart:
  - enable or disable starts or stops the listener;
  - a port change rebinds;
  - a password or allow-list change applies to new connections, and existing relays continue.
- [ ] Logs contain only:
  - listener started (`ip:port`) and stopped;
  - enabled/disabled from the UI;
  - one line per successful connect (`<device-name> (<src-ip>) → host:port`);
  - one warn line per lockout.
  The password never appears.

**API and UI**

- [ ] `GET /api/proxy` returns enabled, port, username, `hasPassword`, allow mode (`all` | `selected`), allowed
  devices, and status: `listening` / `stopped` / `unavailable`, `endpoint`, `reason`, `activeConnections`. It never
  returns the password or its hash.
- [ ] `PUT /api/proxy` accepts partial updates. A password field sets a new password, and its absence keeps the
  current one. It returns the same shape as GET. The contract is documented in
  `knowledge-base/server/web-api-contract.md`.
- [ ] Both endpoints require the admin token and work on the loopback and mesh web listeners.
- [ ] The **Proxy** tab shows:
  - the enable toggle, port, username, and a password setter with a "generate" action;
  - the allow-mode switch and a device checklist built from the clients list (revoked devices and `exit-node` hidden);
  - live status and active connection count.
  After saving a new password it shows the full `socks5h://user:pass@ip:port` string once, with a copy button.
  Otherwise it shows the string without the password.
- [ ] `Web/static/*.html` is regenerated with `scripts/ui-build.sh`, and the existing UI tests pass.

**Docs**

- [ ] New page `knowledge-base/features/socks-proxy/socks-proxy.md`.
- [ ] `knowledge-base/server/server.md` updated (proxy section).
- [ ] `knowledge-base/core/security-and-limitations.md` updated with the anti-spoofing guarantee and the proxy trust
  model; `knowledge-base/guides/mesh-access.md` updated (receivers can now trust the overlay source).
- [ ] `knowledge-base/index.md` and `log.md` updated, all through the `knowledge-base` skill.

## Approach

Implement in this order. Step 1 is independent, and the proxy's device gate relies on it.

**0. Preparation**

- Run `node .gitnexus/run.cjs analyze --index-only`.
- Run `impact` (upstream) on:
  - `MeshNode.OnData`, `TrafficStats`, `StatsStore`;
  - `WebServer.MapRoutes` / `WebOptions`, `Program` (`Serve`), `PortForwarder.IsOverlaySource`.
- Report the risk, and warn on HIGH/CRITICAL.
- Treat UNKNOWN as unresolved and confirm with a text search.

**1. Inbound source policy (Core, all nodes)**

1. New `src/IdNet.Core/Mesh/InboundSourcePolicy.cs`. It is a static pure function, so it can be unit-tested
   without a node:

   ```csharp
   public enum InboundSourceVerdict { Allow, DropSpoofedOverlay, DropForeignSource, DropUnknownPeer, DropMalformed }
   public static InboundSourceVerdict Evaluate(ReadOnlySpan<byte> packet, IPAddress? peerOverlayIp, bool peerIsGateway)
   ```

   | src of IPv4 packet | regular peer | gateway peer (`IsGateway`) |
   |---|---|---|
   | `== peer.OverlayIp` | Allow | Allow |
   | other address in `100.64.0.0/10` | DropSpoofedOverlay | DropSpoofedOverlay |
   | outside `100.64.0.0/10` | DropForeignSource | Allow (internet / LAN replies) |
   | peer has no `OverlayIp` | DropUnknownPeer | DropUnknownPeer |
   | length < 20 or IHL invalid | DropMalformed | DropMalformed |

   - Version nibble 6 → Allow (unchanged; the overlay is IPv4-only).
   - Any other version → DropMalformed.
   - Reuse the overlay-space constant: `ExitNode.OverlaySpace` / `PortForwarder.IsOverlaySource` (`100.64.0.0/10`).
     Do not add a third copy of the CIDR; if needed, extract one shared helper.
2. `MeshNode.OnData`:
   - after the keepalive (`ipPacket.Length == 0`) branch, and before `AccountExitRx` / `TunPacketReceived` /
     `_tun.Write`, call `InboundSourcePolicy.Evaluate(ipPacket, peer.OverlayIp, peer.IsGateway)`;
   - on any Drop verdict, call `_stats.DropSpoofedSource()` and log a throttled `Diag`
     (`udp: dropped packet from {nodeIdHex} — {verdict} src={src}`), at most once per peer per 30 s, with the
     timestamp kept on `Peer`, and return.
3. `TrafficStats`: add field `DropSpoofedSource` (appended to the record, so it is additive) and the incrementer
   `DropSpoofedSource()`. Update `StatsStore` (`src/IdNet.Client.Core/Storage/StatsStore.cs`) so that a missing field
   in old snapshots defaults to 0. Optionally show the counter next to the existing drop counters on the client
   Statistics page, only if those counters are already rendered there; otherwise leave the UI unchanged.
4. Tests (`tests/IdNet.Tests`):
   - new `InboundSourcePolicyTests`: every cell of the table, plus IPv6, malformed and IHL cases;
   - new end-to-end case in `MeshConnectivityTests` or a new `MeshSourceSpoofingTests`: two in-process nodes; one
     injects a packet with a third node's overlay source; the packet is not delivered and the counter is 1;
   - run the existing gateway and LAN suites (`LanSubnetAccessTests`, exit-node tests) to prove that internet and
     LAN replies through gateways still arrive.

```mermaid
flowchart LR
  subgraph Before
    F1[frame from peer P] --> D1[Open: AEAD + replay] --> T1[_tun.Write]
  end
```
```mermaid
flowchart LR
  subgraph After
    F2[frame from peer P] --> D2[Open: AEAD + replay] --> V[NEW: InboundSourcePolicy<br/>src vs P.OverlayIp / P.IsGateway]
    V -->|Allow| T2[_tun.Write]
    V -->|Drop*| X[drop + DropSpoofedSource++ + throttled Diag]
  end
  classDef changed stroke-width:3px
  class V,X changed
```

**2. `Socks5Server` (Core)**

1. New `src/IdNet.Core/Net/Socks5Server.cs`, modelled on `PortForwarder`: an async accept loop and a bidirectional
   relay with half-close handling. It implements `IAsyncDisposable`, and disposal closes the listener and every
   relay.
   - Constructor inputs:
     - `IPEndPoint bind`;
     - `Socks5Options` (limits and timeouts, with defaults 256 / 64 / 10 s / 1 s / 5-in-60 s / 5 min);
     - `Func<IPAddress, Socks5Peer?> authorizeSource`, which returns the device id and name or null to reject;
     - `Func<string, string, ValueTask<bool>> verifyCredentials`;
     - `Socks5DestinationFilter filter`;
     - `Action<LogLevel, string>? log`;
     - a test hook equivalent to `_allowLoopbackTests`.
   - Per connection:
     1. Source check: `IsOverlaySource` (skipped only in the test hook), then the lockout check, then
        `authorizeSource`. Reject means immediate close.
     2. Per-device and global counters. Over the limit means immediate close.
     3. Greeting: VER 5. Pick `0x02` if offered; otherwise reply `0x05 0xFF` and close.
     4. RFC 1929 sub-negotiation and `verifyCredentials`. On failure: wait about 1 s, reply `0x01 0x01`, record the
        failure toward the lockout, and close.
     5. Request: CMD must be CONNECT (`0x01`), otherwise reply `0x07`. ATYP `0x01`/`0x04`/`0x03`; DOMAINNAME is
        resolved with `Dns.GetHostAddressesAsync` under the handshake deadline.
     6. Filter every resolved address and connect to the first allowed one with a connect timeout. Map failures to
        reply codes: not allowed `0x02`, network unreachable `0x03`, host unreachable `0x04`, refused `0x05`,
        TTL/timeout `0x06`, unsupported ATYP `0x08`.
     7. Reply success with the bound address, log `connect`, then relay until both directions finish.
   - Steps 1-5 run under one 10 s deadline (`CancellationTokenSource.CancelAfter`).
2. New `src/IdNet.Core/Net/Socks5DestinationFilter.cs`. It denies:
   - IPv4: loopback, `0.0.0.0/8`, RFC1918, `100.64.0.0/10`, link-local `169.254/16`, multicast, broadcast and reserved;
   - IPv6: loopback, unspecified, ULA `fc00::/7`, link-local `fe80::/10`, multicast, and IPv4-mapped/compatible
     forms checked as IPv4;
   - plus a dynamic `Func<IReadOnlyCollection<IPAddress>> ownAddresses`.
3. Tests, new `Socks5ServerTests` (loopback with the test hook):
   - greeting without `0x02` gets `0xFF`;
   - good and bad credentials;
   - the lockout after 5 failures;
   - handshake timeout;
   - the device gate rejects before auth;
   - each denied destination class, including a DOMAINNAME resolving to `127.0.0.1` and an IPv4-mapped IPv6;
   - global and per-device limits;
   - successful CONNECT relaying bytes both ways to a local echo server allowed only through a test filter override;
   - disposal closes active relays.
   Also add `Socks5DestinationFilterTests` (a table of addresses).

**3. `ProxyService` (Server)**

1. New `src/IdNet.Server/Proxy/ProxyConfig.cs`. It defines:
   - the record `ProxyConfig(bool Enabled, int Port, string? Username, ProxyPasswordHash? Password, ProxyAllowMode AllowMode, IReadOnlyList<string> AllowedDevices)`;
   - `ProxyPasswordHash(string SaltB64, string HashB64, int Iterations)`;
   - enum `ProxyAllowMode { All, Selected }`.
   Defaults: disabled, port 1080, mode `All`, empty list.
2. New `src/IdNet.Server/Proxy/ProxyService.cs`, modelled on `BackupService`:
   - Load `<data>/proxy.json` (a missing or invalid file means defaults plus a warning) and save atomically
     (tmp + move, 0600).
   - `UpdateConfig(...)` validates:
     - port in 1024-65535 and not one of the server's web/coordination/download ports;
     - a username and a password of at least 12 characters before enabling.
     It persists the config, then applies it.
   - Password: `Rfc2898DeriveBytes.Pbkdf2(password, salt16, iterations: 210_000, SHA256, 32)`.
     - The verifier compares the cached SHA-256 first (`FixedTimeEquals`) and falls back to PBKDF2 plus a constant-time compare.
     - On success it fills the cache. A password change replaces the hash and clears the cache.
     - The username is compared in constant time as well.
   - Device authorizer:
     - map the source IP to `NodeIdHex` via `CoordinationServer.SnapshotMembers()` (live) or `ClientStore.GetAssignedIps()`;
     - reject unknown, revoked (`ClientStore`) and `exit-node`;
     - in `Selected` mode, require membership in `AllowedDevices`.
     This is evaluated per connection, so revocation applies to new connections immediately.
   - Own addresses for the filter: `PublicAddress.Current` plus all local interface addresses
     (`NetworkInterface.GetAllNetworkInterfaces()`), refreshed on `PublicAddress.Changed` and cached briefly.
   - Lifecycle:
     - `AttachExitNode(EmbeddedExitNode exit)`: wait for `exit.Startup`, then bind if Up and enabled;
     - subscribe `OverlayIpChanged` to rebind;
     - `Apply()` starts, stops or rebinds `Socks5Server` from the current config;
     - every transition is logged and serialized under a lock;
     - status (`listening` / `stopped` / `unavailable` + reason + endpoint + activeConnections) is read by the API.
3. `src/IdNet.Server/Program.cs`:
   - construct `ProxyService(dataDir, server, clients, publicAddress, ...)` after `EmbeddedExitNode.Launch`,
     whether or not `--web` is on;
   - call `AttachExitNode(exitNode)`, following the mesh-web block (respect `cts`);
   - pass it into `WebOptions`;
   - dispose it in the `finally` block before the exit node.
4. Tests, new `ProxyServiceTests`:
   - persistence round trip with the hash only (assert that the JSON contains no plaintext);
   - file mode 0600 on Linux;
   - validation errors;
   - verify cache behaviour, including invalidation on change;
   - authorizer modes and revoked devices;
   - apply transitions: enable → listening, port change → rebind, disable → stopped;
   - exit node Disabled → `unavailable`.

**4. REST API**

1. New `src/IdNet.Server/Web/ProxyEndpoints.cs` with `Map(WebApplication app, WebOptions o)`, built on
   `ApiResults.Authorized/Ok/Err`:
   - `GET /api/proxy` → `{ enabled, port, username, hasPassword, allowMode: "all"|"selected", allowedDevices: [nodeIdHex], status: { state, endpoint?, reason?, activeConnections } }`;
   - `PUT /api/proxy` with a partial body `{ enabled?, port?, username?, password?, allowMode?, allowedDevices? }`
     → 200 with the same shape, or 400 `{ error }` on validation failure.
2. Add `Proxy: ProxyService? = null` to the `WebOptions` record (an additive optional parameter), and call
   `ProxyEndpoints.Map(app, o)` in the route table next to `BackupsEndpoints.Map`.
3. Tests: extend the server web API tests (the existing `MeshListenerWebApiTests` / server web test fixture) to cover:
   - 401 without the token;
   - GET shape, which never contains the password or hash;
   - partial PUT;
   - 400 cases.
   Document the endpoints in `knowledge-base/server/web-api-contract.md`.

**5. Web UI**

1. Add `ProxySettings` / `ProxyStatus` to `Web/ui/src/types.ts` and `getProxy` / `putProxy` to `api.ts`. Add a
   `"proxy"` tab to `store.tsx` / `components/TabBar.tsx`, and render it in `App.tsx`.
2. New `Web/ui/src/components/ProxyPage.tsx`, following `BackupsPage.tsx` for form and save conventions:
   - an enable toggle, port, and username;
   - a password field with a "Generate" button (crypto-random, 20 characters) and a "set new password" flow;
     `hasPassword` shows as "password set";
   - an allow-mode radio and a device checklist from the clients list, excluding revoked devices and `exit-node`;
   - a status line, `Listening on 100.64.0.1:1080 · N active`, or `Unavailable: <reason>`;
   - the connection string `socks5h://user@ip:port`. Right after a save with a new password it shows
     `socks5h://user:pass@ip:port` once, with Copy, and it is not kept in the store afterwards.
3. Add a UI test next to `__tests__/logs-modal.test.tsx`, using `fakeServer.ts`: the tab renders, a save sends a
   partial PUT, and the password is shown once.
4. Rebuild `Web/static/*.html` with `scripts/ui-build.sh` and commit it together with the sources.

```mermaid
flowchart LR
  subgraph Before
    App1[App on mesh-only client] -. no per-app internet path via server .-> X1((✗))
    Tun1[MeshNode / TUN idnetE0] --> Web1[Mesh Web UI :8787]
  end
```
```mermaid
flowchart LR
  subgraph After
    App2[App: socks5h://user:pass@mesh-ip:1080] --> Tun2[MeshNode / TUN idnetE0<br/>+ InboundSourcePolicy]
    Tun2 --> Web2[Mesh Web UI :8787]
    Tun2 --> S5[NEW: Socks5Server :1080<br/>device gate → auth → dest filter]
    S5 --> WAN[Internet via server WAN]
    UI[NEW: Proxy tab] -->|PUT /api/proxy| PS[NEW: ProxyService<br/>proxy.json]
    PS -->|start/stop/rebind| S5
  end
  classDef changed stroke-width:3px
  class S5,UI,PS,Tun2 changed
```

```mermaid
sequenceDiagram
  participant A as App (mesh-only client)
  participant S as Socks5Server (exit-ip:1080)
  participant P as ProxyService
  participant T as target.example
  A->>S: TCP SYN (src = client overlay IP, anti-spoof verified)
  S->>P: authorizeSource(src) → device / reject
  A->>S: greeting [0x02]
  S-->>A: 0x05 0x02
  A->>S: user/pass (RFC 1929)
  S->>P: verifyCredentials (cache → PBKDF2)
  S-->>A: 0x01 0x00
  A->>S: CONNECT target.example:443
  S->>S: resolve → filter (public only, not own addresses)
  S->>T: connect validated IP
  S-->>A: 0x05 0x00 …
  A<<->>T: relay
```

**6. Docs and wrap-up**

1. Use the `knowledge-base` skill to:
   - create `features/socks-proxy/socks-proxy.md` (purpose, mesh-only usage, settings, trust model, limits, logs, troubleshooting);
   - update `server/server.md` (proxy section; it starts with the exit node);
   - update `core/security-and-limitations.md` (inbound anti-spoofing invariant; proxy egress means the server sees the destination);
   - update `guides/mesh-access.md` (receiver-side source trust);
   - update `server/web-api-contract.md`, `index.md` and `log.md`.
2. Run `detect_changes({scope: "all"})` before committing.
3. Deployment-time checks (manual):
   - on the VPS, `ss -ltnp` shows the proxy only on the overlay IP;
   - `curl --socks5-hostname` from a mesh-only Linux/Windows client returns the server's egress IP;
   - a non-listed device is rejected;
   - a lockout triggers after 5 bad passwords;
   - full-tunnel and LAN-access clients still work after upgrading nodes to the anti-spoofing build.

## Alternatives Considered

- **B — external SOCKS daemon (3proxy/dante) supervised by the server.** Rejected because:
  - it adds a binary on the VPS plus distro dependency and version upkeep in `deploy-server.sh` /
    `install-service-linux.sh`, against the single self-contained server direction (containerization was removed);
  - the daemon's config holds the password in plaintext;
  - the child-process lifecycle and rebinding on IP change are fragile;
  - status and logs would have to be parsed from foreign output.
  B becomes the better choice only if UDP ASSOCIATE, multi-user accounting or per-user limits are needed later.
- **A .NET SOCKS5 server library.** Rejected: no mature, maintained one exists, and the destination filter, the
  allow-list and hot rebinding would still be ours to write.
- **HTTP CONNECT proxy, or SOCKS5 plus HTTP on one port.** The user chose SOCKS5 only.
- **No proxy; per-app egress via existing exit routing (domain rules).** Rejected: those rules are domain-based,
  not per-app, and do not help a client that stays mesh-only.
- **Plaintext password in `proxy.json`.** The user chose a PBKDF2 hash. The trade-off: the UI cannot show the
  password again, only once right after it is set.
- **Anti-spoofing: strict `src == peer.OverlayIp` for everyone.** Rejected: it breaks exit gateways (internet
  replies) and LAN-access gateways (LAN replies).
- **Anti-spoofing only on the server.** Rejected: client-side `PortForwarder`, receiver-side access rules and peer
  services would stay spoofable.

## Risks & Open Questions

- **Hot-path change on every node (medium risk).** A wrong rule in `InboundSourcePolicy` silently breaks exit and
  LAN traffic on all platforms. Mitigations: a pure function covered by table tests, the existing gateway and LAN
  suites as regression gates, and a manual post-deploy battery with full-tunnel and LAN-access clients.
- **Gateway promotion race.** For a few seconds after a peer becomes a gateway, before this node receives the
  directory update, its non-overlay-source replies are dropped. This is accepted as transient and documented in
  the KB.
- **Mixed versions.** Old nodes do not validate, so protection is only as wide as the upgraded set. There is no
  wire change and nothing breaks. The proxy's protection on the server holds as soon as the server is upgraded.
- **Stale GitNexus index.** `impact` returned "not found" for `StartMeshListener` / `PortForwarder` (risk UNKNOWN).
  Re-index and redo the impact analysis before editing (step 0). HIGH/CRITICAL results must be reported before
  proceeding.
- **PBKDF2 cost.** At 210k iterations, roughly 50-100 ms per verify on a small VPS. Only cache misses pay it: the
  first connection after a start or password change, and wrong passwords, which the 1 s delay and the lockout
  already throttle.
- **Trust model.** The server sees every proxied destination (hostname and port) and the plaintext of non-TLS
  traffic. Same standing as the exit node; to be documented.
- **Deferred / out of scope:** UDP ASSOCIATE, an HTTP proxy, client-side system-proxy auto-configuration, a server
  DNS name for the endpoint, and per-device usage stats.
- **Open questions:** none.
