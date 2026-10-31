---
type: feature
status: partially-implemented
created: 2026-10-27
updated: 2026-10-29
---

# macOS: traffic-rule app groups (own exit node + "this device") via socket-owner lookup and a pf-fed local relay

> Phase 1 (identity + node pinning) is implemented and verified on macOS 26. Phase 2 is **re-planned (2026-10-29)**: the utun
> reflection design failed on the real host (see [Host verification & rollback](#host-verification--rollback-2026-10-29-macos-2662-arm64)),
> and "this device" for app groups now goes through a **user-space relay**. pf `route-to (lo0)` + `rdr` feed it TCP; the
> daemon relays UDP and ICMP echo itself (Approach steps 9–14). The engine, MeshNode, API and UI parts of phase 2 already
> landed and are reused as they are. The feature stays shipped-disabled (`AppLocalPendingReason`) until the relay passes its
> spike on a macOS 26 host. **Relay code landed 2026-10-29** (uncommitted) — see [Relay run](#relay-run-2026-10-29).

## Summary

Bring Routing → Traffic rules → **App groups** to the macOS client with the same semantics as Linux cgroup v2: an app group
can send its apps through **its own exit node** or **directly out this device**, ahead of the domain rules. Today the
section is inactive on macOS ("app selection is not available on this device") because `MacPlatform` implements neither
`IAppSplitTunnel` nor `IAppFlowGateways`. Darwin has no cgroups, no `fwmark`, no iptables, and pf cannot match by process,
so the app is identified **per flow, on the packet that already arrived in the utun**: the daemon looks up the socket owner
in the kernel's PCB list (`net.inet.{tcp,udp}.pcblist_n` → pid → `proc_pidpath` → bundle id or executable path) and feeds
the existing `AppFlowGatewayResolver` (the Android 10+ design). A "this device" verdict is **relayed** by the daemon
through its own sockets, bound to the physical interface with `IP_BOUND_IF`:
- **TCP:** the packet is written back into the utun. The pf marker block `PfAppDirect` `route-to`s it onto `lo0`, and an
  `rdr` there hands the connection to a local listener. The kernel terminates the app's TCP, and the relay splices it to an
  outbound socket on en0.
- **UDP and ICMP echo:** the daemon sends the payload out its own en0 socket and writes the synthesized replies back into
  the utun, the same path inbound mesh traffic takes.

The original design wrote packets back and NATed them out en0. That failed on macOS 26: xnu never delivers the un-NATed
reply to the app. Packaging stays one self-contained binary under launchd — no NetworkExtension, kext, Developer ID or Full
Disk Access.

## Context

- Origin: a `find-a-way` discussion on 2026-10-27. Option **B** was chosen (owner lookup + pf reflection), with the
  "target this device + app groups" case resolved as **B2 limited to app mode** (see Approach), macOS **26** as the minimum
  and spike host (the user said "25", which does not exist — the 2025 release is macOS 26 Tahoe, the version the client is
  already verified on: `MacTun`, `MacNetConfig`, `route(8)` comments), CLI tools allowed as "apps" by executable path, and
  no signed `.app` / Developer ID. Every decision below is settled unless listed under *Risks & Open Questions*.
- Predecessor plans (archived): `plans/archive/features/traffic-rules-app-groups.md` (removed from the tree — see git a120a62) (63867ac — app groups, Linux SNAT
  slots, Android owner lookup, `AppFlowGatewayResolver`, `IAppFlowGateways`, `FlowGatewayFor`, `FragmentAffinity`),
  `plans/archive/features/full-tunnel-app-domain-rules.md` (removed from the tree — see git a120a62) (b652ffd — rule order), `plans/archive/features/linux-per-app-split-tunnel.md` (removed from the tree — see git a120a62).
- Knowledge base: `knowledge-base/features/exit-routing/route-modes.md` (rule order, "Per platform" matrix — macOS column
  is "—" for app groups today, engine gating, the flow hook), `routing-settings.md`, `local-exit-node.md`,
  `exit-node-domain-routing.md`, `knowledge-base/clients/macos-client.md`, `knowledge-base/clients/desktop-client.md`.
- What exists today:
  - `src/IdNet.Client.Mac/MacPlatform.cs` — utun + `/1` split (TUN base) or LOCAL base; per-destination host routes
    (`AddDirectRoute` / `AddTunnelRoute`); pf marker blocks `PfDnsRedirect` and `PfNat` (`src/IdNet.Core/Net/`), the latter
    already NATing the overlay space out the WAN for the exit-node role (`ExitNodeUnsupported => null`; the
    `macos-client.md` claim that the exit node is refused on macOS is stale).
  - `src/IdNet.Client.Core/App/HostCapabilities.cs` — `AppRoutes`, `IAppInventory`, `IAppSplitTunnel`
    (`AppSplitUnsupported`, `Inventory`, `AppRoutesProvider`), `IAppFlowGateways.GatewayFor(FlowKey)` (contract: never
    `"local"`).
  - `src/IdNet.Client.Core/App/AppFlowGatewayResolver.cs` — pure, takes `ownerUid: Func<FlowKey,int?>`,
    `packagesForUid: Func<int,IReadOnlyList<string>>`, `routes: Func<AppRoutes>`; flow cache (8 192, UDP 2 min / TCP 30 min),
    uid cache `UidTtlMs` 10 min, rate-limited warnings. Today used by `AndroidPlatform` only.
  - `ClientHost.WireAppSplitTunnel` — publishes `Inventory` as `DesktopApp.Apps`, wires `AppRoutesProvider =
    app.SessionAppRoutes()`, logs the connect note. `Engine.FlowGatewayHookFor` hands `IAppFlowGateways.GatewayFor` to
    `MeshNode.Options.FlowGatewayFor` for `RulesApply` sessions.
  - `src/IdNet.Core/Mesh/MeshNode.cs` — outbound path (~line 704): full-tunnel non-DNS packet → `PickFlowExitPeer` /
    `PickExitPeer`; a `"local"` app / rule / default answer **falls through** today (on the TUN base a `local` rule's
    destination never reaches the TUN thanks to the direct `/32` carve-out route).
  - `DesktopApp.GetState().platform` — `apps`, `appsReason`, `appExitNodes`, `appExitNodesReason`, `localExit`.
  - Web UI: `GatewayOptions.tsx` ("this device (own internet)" needs `platform.apps`), `AddAppModal.tsx` (inventory search
    only), `AppGroupsEditor.tsx`, `TrafficRulesPanel.tsx` (host hint), `utils.ts`.
- GitNexus impact (2026-10-27): `MacPlatform` upstream risk LOW (3 direct callers, tests; lower bound — interface dispatch);
  `MeshNode.PickExitPeer` upstream risk **CRITICAL** (52 processes); `AppFlowGatewayResolver` not in the index (stale) —
  callers checked by hand: `AndroidPlatform` + `AppFlowGatewayResolverTests` / `AppFlowGatewayPickTests`.
- Prior art: Mullvad's macOS split tunnel (extra tunnel interface, Endpoint Security process tracking with Full Disk
  Access, pf `route-to` + BPF; cannot exclude Safari; overhead for every app while enabled).

## Scope

Included:
- macOS app inventory (`.app` bundles) and per-flow app identity (bundle id, or executable path for non-bundle binaries).
- App groups on macOS with a node gateway (pinned per flow), "this device" (reflected direct), and "follow the Connection
  page target" for migrated `""` groups — the Linux cgroup v2 rule order.
- "App mode" on macOS: TUN base for every Full session with app routes; every "direct" verdict (local app, `local` domain
  rule, target "this device") made per flow and relayed (TCP via pf → `lo0` → local listener; UDP and ICMP echo by the
  daemon). Other IP protocols with a direct verdict are dropped and counted.
- "Add by path" for CLI tools in the Add app modal (macOS only, behind a capability flag).
- New capability flags `platform.appLocal(+Reason)` and `platform.appPaths`; `MeshNode.Options.LocalEgress`; widened
  `IAppFlowGateways` contract (may answer `local`).
- Cleanup (`CleanupRouting`, teardown), doctor routing probe, docs (route-modes per-platform matrix, macos-client).

Excluded:
- Windows (no change; stays "app selection is not available").
- NetworkExtension / system extension / signed `.app` / MDM per-app VPN.
- IPv6 per-app routing (the macOS full tunnel is IPv4 `/1` split; IPv6 behaviour unchanged).
- A Linux-style `run` helper for macOS.
- Process-tree tracking (Endpoint Security) — identity is socket-owner based only.
- Changing the `routing.json` shape or the app-group API shape (only the app-id content gains absolute paths on macOS).

## Acceptance Criteria

Phase 1 — identity + node pinning:
- [x] `GET /api/apps` on macOS lists the `.app` bundles from `/Applications`, `/Applications/Utilities`,
      `/System/Applications`, `/System/Applications/Utilities`, `/Users/*/Applications` as `{ label, package }` with
      `package` = `CFBundleIdentifier` (binary and XML Info.plist both read), label = `CFBundleDisplayName` ›
      `CFBundleName` › bundle file stem; stable order; duplicate bundle ids listed once.
- [x] `/api/state.platform` on macOS: `apps: true`, `appExitNodes: true`, `appPaths: true`; `appLocal: false` with a reason
      until phase 2 ships, then `true`.
- [ ] A Full session with an app group whose gateway is node X: every new IPv4 TCP/UDP flow of that app (including
      helper processes inside the bundle, e.g. `Google Chrome Helper`) exits through X (exit IP check); other apps keep the
      rule › target › auto order; open connections keep their node when the group's gateway changes.
- [ ] A CLI tool added by path (e.g. `/usr/bin/curl`) is pinned the same way; a symlinked path is stored resolved.
- [x] `AppFlowGatewayResolver` tests (Android) stay green after the owner-key generalisation; new Mac resolver wiring tests
      (owner pid → bundle id / path → node) pass off-macOS.
- [x] The PCB-list parser is unit-tested off-macOS against recorded `pcblist_n` dumps from a macOS 26 host (TCP + UDP,
      `so_e_pid` ≠ `so_last_pid` case included).
- [x] Owner lookup failure (sysctl error, unknown layout) answers no opinion and logs at most one warning per minute — the
      session keeps working with the plain pick order.

Phase 2 — "this device" via the local relay (code ships disabled; the flip is gated on the relay spike):
- [ ] ~~Reflection spike~~ — FAILED 2026-10-29, superseded by the relay design (see Host verification & rollback).
- [ ] Relay spike result recorded in this plan. On macOS 26 a TCP packet with the host's own overlay source, written back
      into the utun, is `route-to`'d onto `lo0` and `rdr`'d to a `127.0.0.1` listener. The app then completes the handshake,
      transfers data both ways and sees half-close and RST. A UDP socket reaches two destinations from one source port
      through the daemon's datagram relay. Ping works through the ICMP echo relay. Throughput and first-byte latency are
      recorded.
- [x] `PfAppDirect` emits the relay block (TCP-only `route-to (lo0 127.0.0.1)` pass rule plus the `rdr on lo0` to the
      relay port; no `nat` line). It refuses to install when the user's pf.conf has `set skip on lo0`, with a clear error.
      Stripping leaves the `PfNat` / `PfDnsRedirect` blocks byte-for-byte. Covered by `PfAppDirectTests`.
- [x] `MacLocalRelay` passes off-macOS tests on loopback:
      - TCP: pending-flow lookup by source port, bidirectional splice with half-close, RST to the app when the upstream
        connect fails, expiry of unclaimed entries;
      - UDP: one session per source port reaching several destinations, synthesized replies with correct IPv4/UDP
        checksums, idle expiry, session cap;
      - ICMP echo: the reply keeps the request's id and sequence;
      - other protocols and IP fragments: dropped and counted.
- [ ] An app in a "this device" group reaches the internet with the host's physical public IP while the session is Full
      with target auto / a node; it still reaches mesh peers and advertised LAN subnets through the tunnel.
- [ ] Target "this device" + a node app group: non-app traffic exits directly (physical IP), the node group's apps exit
      through their node, a `local` domain rule is direct for non-app traffic but does NOT divert a node app.
- [x] A `local` domain rule in app mode is enforced per flow (no direct `/32` carve-out routes installed in app mode).
- [x] Without app groups the macOS session behaves exactly as before (LOCAL / TUN base, carve-out routes, no
      `PfAppDirect` block, `LocalEgress` not wired).
- [ ] Disconnect, `cleanup-routing` and a `kill -9` + restart leave no `PfAppDirect` block in `/etc/pf.conf` and no relay
      listener. The doctor's routing probe reports the block as expected in app mode and as a leftover otherwise.
- [ ] The Web UI offers "this device (own internet)" for app groups on macOS; Save, apply badges and hints read correctly
      (next connect for entering/leaving app mode; live for group edits).
- [ ] `dotnet build IdNet.slnx` with zero warnings; `dotnet test` green; UI `npm test` green; `dotnet format` clean.
- [x] Knowledge base updated: `route-modes.md` per-platform matrix + a "macOS owner lookup and reflection" section,
      `macos-client.md` (app groups, pf block, stale exit-node claim fixed), `desktop-client.md` capability list.
- [x] Knowledge base reflects the relay design: the "macOS owner lookup and pf reflection" section is rewritten as a relay
      section; `macos-client.md` describes the new `PfAppDirect` block and the relay limitations (TCP is terminated
      locally, UDP fragments and non-TCP/UDP/ICMP-echo protocols are dropped); `log.md` has an entry.

## Approach

### Diagrams

Phase 1 — node pinning (before / after):

```mermaid
flowchart LR
  subgraph Before
    A1[app socket] --> U1[utun /1] --> P1{PickExitPeer} --> R1[domain rule › target › auto]
  end
  subgraph After
    A2[app socket] --> U2[utun /1] --> H2["NEW: MacSocketOwner pcblist → pid → bundle id / path"] --> P2{PickExitPeer} --> N2[group's node]
    P2 --> R2[domain rule › target › auto]
  end
  classDef changed stroke-width:3px
  class H2,N2 changed
```

Phase 2 — "direct" verdicts in app mode. Before = the landed reflection design, which failed on macOS 26. After = the
re-plan:

```mermaid
flowchart LR
  subgraph Before["Before (reflection — failed)"]
    A1[app] --> U1[utun] --> H1{owner → group} -->|local| W1[LocalEgress → write back to utun] --> PF1["PfAppDirect: route-to en0 + nat"] --> E1[en0]
    E1 -. "reply un-NATed, never delivered" .-> A1
  end
  subgraph After["After (relay)"]
    A2[app] --> U2[utun] --> H2{owner → group}
    H2 -->|node| M2[mesh / group's node]
    H2 -->|local| R2["NEW: MacLocalRelay.Handle"]
    R2 -->|TCP| W2[write back to utun] --> PF2["NEW PfAppDirect: route-to lo0 + rdr → 127.0.0.1:P"] --> L2["NEW: relay listener ⇄ en0 socket (IP_BOUND_IF)"] --> E2[en0 → internet]
    R2 -->|"UDP / ICMP echo"| S2["NEW: per-flow en0 socket"] --> E2
    S2 -->|"reply synthesized → utun write"| A2
  end
  classDef changed stroke-width:3px
  class R2,PF2,L2,S2 changed
```

Reply paths:
- **TCP:** relay socket → `lo0` (destination is the overlay IP, a local address) → pf undoes the `rdr` (source becomes the
  original destination) → delivered locally to the app socket. Nothing is rewritten from one local address to another on
  an inbound interface, which is the case that broke reflection.
- **UDP / ICMP:** the reply arrives on the daemon's en0 socket. The daemon builds an IPv4 packet (source = remote,
  destination = overlay IP and the app's port) and writes it into the utun, exactly like an inbound mesh packet.

### Settled design decisions

- **Identity.** New flow in the utun → key `(protocol, overlay IP, src port)` → PCB list → owner pid: `so_e_pid` when
  non-zero and different (delegated socket), else `so_last_pid` → `proc_pidpath(pid)` → if the path lies inside a `.app`,
  the **outermost** `.app`'s `CFBundleIdentifier`; otherwise the **real** (symlink-resolved) absolute executable path.
  Group app ids on macOS are therefore bundle ids (`com.google.Chrome`) or absolute paths (`/usr/bin/curl`).
- **Rule order** is the Linux one: LAN bypass and mesh / advertised LAN subnets first, then the app group, then the domain
  rule, then the target. "This device" apps keep reaching the mesh and advertised LANs.
- **App mode** = a Full, non-exit-node session whose `SessionAppRoutes()` is non-empty at connect. In app mode the macOS
  session always uses the **TUN base**, installs **no** direct `/32` carve-outs, and every direct verdict is reflected. A
  live target flip in app mode only changes the default verdict — no routing change. Entering / leaving app mode applies at
  the next connect (edits inside app mode apply live to new flows). Without app routes nothing changes on macOS.
- **Cost accepted:** in app mode all direct traffic of the Mac passes through the daemon. TCP crosses the utun twice and is
  then spliced by the relay. UDP and ICMP echo go through one daemon socket per flow.
- **Relay design (re-plan 2026-10-29, user decision "rdr→lo0 relay"):**
  - **TCP:** pf `route-to (lo0 127.0.0.1)` plus `rdr on lo0`, terminated by the kernel and spliced by the relay.
  - **Original TCP destination:** taken from the daemon's own pending-flow table. `Handle` records the SYN's destination
    keyed by the overlay source port, and the accepted socket's peer port claims it. No `DIOCNATLOOK` / `/dev/pf` ioctl.
  - **UDP:** no pf at all. A single `rdr` relay port cannot tell apart several destinations from one source port, because
    pf's state keys collide.
  - **Upstream sockets:** bound to the physical interface with `IP_BOUND_IF` (`IPPROTO_IP` 25). macOS scoped routing then
    ignores the utun `/1`s, so no extra routes are needed.
- **Contract change:** `IAppFlowGateways.GatewayFor` may answer `Gateway.Local` ("local"). Linux and Android never do
  (their "this device" apps never enter the TUN); the MeshNode treats `local` as fall-through unless `LocalEgress` is wired.
- **Capabilities:** `IAppSplitTunnel` gains `string? AppLocalUnsupported => null` (default null — Linux/Android unchanged)
  and `bool AppPaths => false`; mirrored as `platform.appLocal` / `appLocalReason` / `appPaths`.
- **Delivery in two phases**: phase 1 ships with `AppLocalUnsupported` = "this device for app groups on macOS needs …"
  (the UI disables the option, the API refuses it). Phase 2 flips it to null after the spike passes. Re-plan: the relay
  code lands with the flag still on `AppLocalPendingReason`, and the flip happens only after the relay spike passes on a
  macOS 26 host.

### Steps

Phase 1 — identity and node pinning

1. **Generalise the resolver** (`src/IdNet.Client.Core/App/AppFlowGatewayResolver.cs`): rename the uid notion to an owner
   key (`ownerOf: Func<FlowKey,int?>`, `appsOf: Func<int,IReadOnlyList<string>>`), make the owner TTL a constructor
   parameter (default 10 min = today's `UidTtlMs`; macOS passes 30 s because pids are reused). Keep Android behaviour
   byte-identical; update `AndroidPlatform` call site and the doc comment. Tests: existing resolver tests unchanged in
   meaning; add a TTL-parameter test.
2. **PCB-list reader** — new `src/IdNet.Client.Mac/MacSocketOwner.cs`: `sysctlbyname("net.inet.tcp.pcblist_n" /
   "net.inet.udp.pcblist_n")` via `[LibraryImport]` (house style from `MacTun`), a **pure** parser
   `ParsePcbList(ReadOnlySpan<byte>) → (lport, laddr, lastPid, ePid)` over the `xinpgen` / `xinpcb_n` / `xsocket_n`
   records (kind-tagged, length-prefixed — skip unknown kinds), and `OwnerPid(FlowKey)`: match on local IPv4 = flow
   source and local port = flow source port. One sysctl per cache miss; a snapshot is reused for ≤ 50 ms so a burst of new
   flows costs one read. Tests: `tests/IdNet.Tests/MacSocketOwnerTests.cs` over dumps recorded on macOS 26
   (`tests/IdNet.Tests/Fixtures/mac-pcblist-*.bin`).
3. **pid → app** — `MacSocketOwner.AppsOf(pid)`: `proc_pidpath` → real path → outermost `.app` → bundle id (cached per
   bundle path), else the path itself; returns `[id]` or `[]`. The bundle-id lookup reuses the inventory's plist reader.
4. **Inventory** — new `src/IdNet.Client.Mac/MacAppInventory.cs : IAppInventory`: scan the five roots (depth ≤ 2 for
   `Utilities` / nested folders), read Info.plist (XML directly; binary via a minimal bplist reader in
   `src/IdNet.Client.Mac/BinaryPlist.cs`, pure + unit-tested — no `plutil` subprocess on the hot path), dedupe by bundle id,
   sort by label. Tests: `MacAppInventoryTests` over a temp-dir tree with XML and binary plists.
5. **Wire `MacPlatform`**: implement `IAppSplitTunnel` (`AppSplitUnsupported => null`, `Inventory`, `AppRoutesProvider`)
   and `IAppFlowGateways` (`GatewayFor` → an `AppFlowGatewayResolver` built with `MacSocketOwner.OwnerPid` /
   `AppsOf` / the routes provider, owner TTL 30 s); `AppExitNodesUnsupported => null`; `AppLocalUnsupported` = phase-1
   reason; `AppPaths => true`. `ClientHost.WireAppSplitTunnel` needs no change beyond logging.
6. **Capabilities**: `HostCapabilities.cs` (`IAppSplitTunnel.AppLocalUnsupported`, `AppPaths`), `DesktopApp.GetState()`
   (`appLocal`, `appLocalReason`, `appPaths`), `RoutingApi` validation: a `local` group gateway on a host with
   `AppLocalUnsupported` → 400 `app group “X”: this device is not available on <platform> — <reason>`; an app id that is an
   absolute path on a host without `AppPaths` → 400 `app “/x”: paths are not supported on this platform`; on macOS a path
   is resolved with `realpath` before it is stored (missing file → 400 `app “/x” does not exist`). Tests in
   `DesktopWebApiTests` / `RoutingSettingsTests`.
7. **Web UI** (`src/IdNet.Client.Core/Web/ui/src`): `types.ts` (new platform fields), `GatewayOptions.tsx` ("this device
   (own internet)" requires `platform.appLocal !== false`, disabled with `appLocalReason`), `AddAppModal.tsx` (with
   `platform.appPaths`: an "add by path" input `#add-app-path`, absolute path required, added to the draft like an
   inventory pick; member rows show the path as the label), `TrafficRulesPanel.tsx` host hint for macOS ("app groups
   apply to new connections; entering or leaving app mode applies at the next connect; Safari/WebKit and system
   background downloads may not be attributed"), `utils.ts` `trafficSavedMessage` macOS branch, demo fixtures for a macOS
   platform. Tests: `app-groups.test.tsx` (macOS gates, add by path), `fakeServer.ts`. Rebuild `Web/static/index.html`
   with `scripts/ui-build.sh`.
8. **Phase-1 docs**: `route-modes.md` per-platform matrix gets a macOS column (app groups ✅, own node ✅, this device —
   phase 2), `macos-client.md` app-identity section.

Phase 2 — "this device" via the local relay (re-planned 2026-10-29)

Landed during the reflection run and **reused as-is** (no change unless a step below says so):
- `MeshNode.Options.LocalEgress` / the live `LocalEgress` property, `PickEgressPeer` / `RuleOrDefaultEgress`, the
  `reflected=N` stats counter (the name stays; it now counts packets handed to the local relay), and `FragmentAffinity`
  following a local verdict.
- The resolver's `reportLocal` / `ReportLocal`.
- In the engine: `IAppLocalEgress`, `ConnectParams.AppMode`, the forced TUN base, `LocalExitRouter` `noCarveOuts`,
  rollback on a failed install, re-install on an overlay-IP change, and `RemoveAppDirect` on teardown.
- The `RoutingApi` and UI gating on `appLocal`, the `CleanupRouting` call, and the doctor's `MacProbe.HasAppDirectBlock` /
  `AppDirectVerdict`.

Superseded by the steps below: the old step 9 (reflection spike, failed), the `PfAppDirect` rule text (old step 10) and the
body of `MacPlatform.Reflect` (old step 13).

9. **Relay spike (gates the flip only; the code is written in parallel)** on a macOS 26 host, outside the codebase
   (`.tmp/`):
   - **Setup:** a utun with an overlay address and the `/1` split; a pf block with
     `pass in quick on utunN route-to (lo0 127.0.0.1) inet proto tcp from <overlay>/32 to ! 100.64.0.0/10 keep state`;
     in the translation section, `no rdr on lo0 inet proto tcp from <overlay>/32 to { <overlay>/32, 127.0.0.0/8 }` and
     `rdr on lo0 inet proto tcp from <overlay>/32 to any -> 127.0.0.1 port <P>`; a tiny listener on `127.0.0.1:<P>`
     that splices to an `IP_BOUND_IF=en0` socket; a reader that writes the utun's TCP packets back unchanged.
   - **Record:** curl HTTPS end to end; a bulk transfer (throughput vs no tunnel); first-byte latency; half-close and RST;
     that the accepted socket's peer is `<overlay>:<app port>`; the exact rule text pfctl accepts on the stock
     `/etc/pf.conf`; behaviour with `set skip on lo0`.
   - **UDP / ICMP:** confirm that a datagram synthesized into the utun with destination = overlay IP reaches a UDP
     socket bound to the overlay route (this is the mesh-inbound path, so it is expected to pass), and that a
     `SOCK_DGRAM`/`IPPROTO_ICMP` socket bound to en0 preserves the echo id.
   - If TCP fails, stop and re-plan around the Mullvad-style raw socket + BPF design (Alternatives).
10. **`PfAppDirect` rewrite** (`src/IdNet.Core/Net/PfAppDirect.cs`): same marker pair and two placements.
    - **Translation half:** the `no rdr on lo0 …` exclusion plus `rdr on lo0 inet proto tcp from <overlay>/32 to any ->
      127.0.0.1 port <P>`, placed via `PfDnsRedirect.InsertInTranslationSection`. The `nat` line is dropped.
    - **Filtering half:** `pass in quick on <utun> route-to (lo0 127.0.0.1) inet proto tcp from <overlay>/32 to !
      100.64.0.0/10 keep state`.
    - **API:** `Install(string utun, IPAddress overlay, int relayPort)` (no WAN or gateway any more). A pure
      `HasSkipLo0(string pfConf)` check makes `Install` throw `pf skips lo0 ("set skip on lo0" in /etc/pf.conf) — the
      app-direct relay needs pf on lo0`.
    - The exact rule text follows the spike once it has run.
    - **Tests (`PfAppDirectTests`):** block text, placement, strip leaves the other blocks byte-for-byte, the `set skip`
      refusal.
11. **`MacLocalRelay`**, new in `src/IdNet.Client.Mac/MacLocalRelay.cs`. One instance per app-mode session, created by
    `InstallAppDirect`, disposed by `RemoveAppDirect`.
    - **`Handle(ReadOnlySpan<byte> packet) → RelayAction` (`WriteBack` | `Consumed` | `Dropped`):** synchronous, never
      throws, and copies whatever it keeps — the span is the TUN pump's pooled buffer.
    - **TCP:** a SYN (without ACK) records `srcPort → (dst, dstPort, tick)` in a bounded pending table (cap 8 192, entries
      expire after 30 s). Every TCP packet answers `WriteBack`.
      - A listener on `127.0.0.1:0` accepts. The peer port claims the pending entry; with no entry the connection is
        closed with RST (`LingerState(true, 0)`).
      - Then it connects an `IP_BOUND_IF` socket to the original destination. On failure it RSTs the accepted socket.
      - Otherwise both directions are spliced with half-close (the `Socks5Server.PumpAsync` pattern, factored out or
        copied — no behaviour change for SOCKS5).
    - **UDP:** one session per overlay source port (endpoint-independent: one unconnected en0 socket, `SendTo` any
      destination). A receive loop synthesizes `UdpOverIpv4.Build(remote, overlay, remotePort, srcPort, payload)` and
      writes it through the session's `ITun` (the same `MacTun.Write` + `UtunFraming` path). Sessions idle out after
      2 min (the resolver's UDP TTL), capped at 1 024 with least-recently-used eviction. Answers `Consumed`.
    - **ICMP echo request:** one `SOCK_DGRAM`/`IPPROTO_ICMP` en0 socket per session. Replies are matched on id + sequence
      and rebuilt with the original id; answers `Consumed`.
    - **Fragments, other protocols and ICMP types:** `Dropped`, counted, and warned at most once a minute.
    - **Seams:** an upstream-socket factory (tests use plain loopback sockets; the macOS default applies `IP_BOUND_IF`) and
      the `ITun` sink.
    - **`IP_BOUND_IF` helper:** `SocketMarking.TryBindInterface(Socket, int ifIndex, diag)`, the macOS sibling of
      `TryMark` using the same handle seam. The interface index comes from `if_nametoindex(wan)`.
    - **Tests (`MacLocalRelayTests`, off-macOS, loopback):** everything in the phase-2 relay acceptance criterion. TCP
      tests seed the pending table through `Handle` with a synthetic SYN, then connect to the listener from a socket bound
      to the matching source port.
12. **Rewire `MacPlatform`** (`IAppLocalEgress`):
    - **`InstallAppDirect`:** resolve the WAN (as today) → start `MacLocalRelay` bound to it → `PfAppDirect.Install(utun,
      overlay, relay.Port)` → `ReportLocal = true`. On a re-install (overlay-IP change), keep the relay and rewrite only
      the block. On failure, dispose the relay before rethrowing.
    - **`RemoveAppDirect`:** `ReportLocal = false` → remove the block → dispose the relay, which closes every session and
      listener.
    - **`Reflect`:** `relay.Handle(packet)`. `WriteBack` → today's `MacTun.Write`; no relay → drop with the existing
      once-a-minute warning.
    - The `AppDirectInstaller` / `AppDirectRemover` test seams get the new signature, and `_physicalGw` is no longer
      needed by app-direct.
    - `AppLocalUnsupported` stays `AppLocalPendingReason`.
    - Update the doc comments on `IAppLocalEgress`, `MeshNode.Options.LocalEgress` and `MacPlatform` (reflection →
      relay).
    - Optional: the doctor probe note names the relay listener port while installed.
    - Tests: `MacPlatformTests` (install order, rollback, re-install keeps the relay); the engine tests stay untouched.
13. **Docs** via the `knowledge-base` skill: rewrite the `route-modes.md` "macOS owner lookup and pf reflection" section as
    the relay design with its limitations; update `macos-client.md` (the `PfAppDirect` block text, relay, `set skip on lo0`
    refusal) and `pf-nat.md` (the app-direct block no longer adds a `nat` line); add a `log.md` entry.
14. **Verification:** a net10.0 test build with zero warnings, `dotnet test` (baseline failures excluded), UI tests
    (unchanged), `dotnet format`, GitNexus `detect_changes`. Manual on macOS 26:
    - the spike (step 9);
    - after it passes, the flip: `AppLocalUnsupported => null`, re-applying the UI-fixture and docs parts of the reverted
      55f56ae (`git show 55f56ae`);
    - the phase-2 manual acceptance criteria.

## Alternatives Considered

- **A — owner lookup with node pinning only** (no "this device" for app groups, groups inert under target "this device"):
  kept as phase 1, rejected as the end state because it delivers only half of the feature.
- **B1 — keep the LOCAL base under target "this device"** (node groups inert there): rejected in favour of app mode
  (B2-limited) for parity with Linux, where target "this device" + node groups works.
- **C — NetworkExtension system extension (`NETransparentProxyProvider`)**: exact attribution (signing id, Safari
  included) but needs a signed `.app`, Developer ID, notarization, a Swift toolchain and user approval — the user ruled out
  signing.
- **Per-app VPN (`NEAppRule`)**: needs MDM on macOS.
- **pf `user` matching**: per-uid only; GUI apps cannot be run under a dedicated uid.
- **Mullvad-style Endpoint Security + BPF egress**: needs Full Disk Access, heavier than the pf-fed relay, still cannot
  exclude Safari. A lighter variant is the fallback if the relay spike's TCP leg fails: the daemon NATs packets itself,
  sends them with a raw `IP_HDRINCL` socket bound to en0, captures replies with BPF and has pf block the kernel's RSTs.
- **utun reflection + pf `route-to en0` + `nat`** (the original phase 2, landed in the first run): FAILED on macOS 26.6.2.
  pf NATs the SYN out and the state reaches ESTABLISHED, but xnu never locally delivers the un-NATed reply, whose
  destination pf rewrote from one local address (WAN) to another (overlay). See Host verification & rollback.
- **One `rdr` relay port for UDP too**: rejected. Several destinations from one app source port map to the same
  post-`rdr` stack key, so pf refuses the second state. The daemon's datagram relay keeps endpoint-independent mapping
  without pf.
- **`DIOCNATLOOK` on `/dev/pf` for the original TCP destination**: rejected. The daemon already saw the SYN; its own
  pending-flow table avoids a semi-private ioctl struct layout.

## Risks & Open Questions

- **Reflection spike: RESOLVED, it failed** (2026-10-29) → re-planned to the relay.
- **Relay spike (blocks the flip):** does an inbound-on-utun TCP packet with our own overlay source follow
  `route-to (lo0 127.0.0.1)`, get `rdr`'d on `lo0`, and does the relay's reply (overlay destination, via `lo0`) get
  un-`rdr`'d and delivered to the app's socket? Inbound `route-to` from the utun is proven (the reflection spike's SYN left
  en0), and `route-to lo0` + `rdr` is the standard macOS transparent-proxy pattern. The new combination is the overlay
  (utun) address as the app's source. If it fails: the raw-socket + BPF fallback (Alternatives), as a new decision.
- **TCP semantics change:** the kernel completes the app's handshake before the relay connects upstream. A refused or
  unreachable destination shows up as an RST after "connected", not as a failed connect. TCP options (window scaling,
  ECN, MSS) are negotiated per leg. Documented as a limitation.
- **`set skip on lo0`** in a user's pf.conf disables the `rdr`: `Install` refuses with a clear error (the session runs
  without "this device" for app groups, as with any install failure).
- **Dropped traffic in app mode:** IP fragments of direct UDP, non-TCP/UDP protocols (GRE, ESP — other VPN clients) and
  ICMP other than echo are dropped when their verdict is direct. With target "this device" + app groups that means all
  such host traffic. Counted, warned once a minute, documented.
- **Pending-table races:** a SYN retransmit or a reused source port replaces the entry (last SYN wins). An accept that
  finds no entry is RST, and the app retries.
- **Attribution gaps:** Safari / WebKit (`com.apple.WebKit.Networking`) and `nsurlsessiond` background transfers may
  resolve to system binaries; whether `so_e_pid` names the originating app must be checked on macOS 26 — if not, document
  as a limitation in the UI hint and the KB.
- **ABI stability:** `xinpcb_n` / `xsocket_n` layout is semi-private; pin it with recorded macOS 26 dumps and fail soft
  (no opinion + one warning per minute) on an unknown layout.
- **Hot path:** the `MeshNode` outbound branch is on `PickExitPeer` (impact CRITICAL); the change must stay behind the
  `LocalEgress` / hook null checks so Linux, Android, Windows and the server's embedded exit node are unaffected.
- **Performance:** in app mode direct TCP crosses user space three times: utun read, write back, and the relay splice.
  UDP and ICMP cross it twice. A sysctl per owner-cache miss delays the first packet of a new flow. Measure throughput and
  first-byte latency on the spike host; acceptable cost was agreed.
- **pid reuse:** owner TTL 30 s and per-flow caching bound misattribution; a reused pid within the TTL can mis-route a new
  flow until the entry expires.
- **Interpreters:** a path id for `/usr/bin/python3` covers every script it runs — documented, not solved.
- **Unverified build/test hosts:** the authoring host is Windows; macOS-only code paths are verified by pure-parser tests
  plus the manual macOS 26 checks.

## Implementation Result

**Status:** partial · **Date:** 2026-10-27 · **Commit:** feat(client): bring traffic-rule app groups to macOS

Scope decision (user, 2026-10-27): implement phase 1 and the phase 2 code; "this device" for app groups on macOS ships
**disabled** (`MacPlatform.AppLocalUnsupported => AppLocalPendingReason`, one-line enable) because the step 9 spike needs a
macOS 26 host and the authoring host is Windows. All code tasks are done; what remains is host verification.

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Core: owner-keyed resolver + capabilities + API validation | done | `AppFlowGatewayResolver` takes `ownerOf` / `appsOf` / `ownerTtlMs` (`DefaultOwnerTtlMs` 10 min); `IClientPlatform` defaults `AppLocalUnsupported`, `AppPaths`, `NormalizeAppId` (on `IClientPlatform`, not `IAppSplitTunnel`, because Android is not an `IAppSplitTunnel`); `/api/state.platform` `appLocal` / `appLocalReason` / `appPaths`; `RoutingApi` 400s for a refused local gateway, path ids without `AppPaths` and `NormalizeAppId` errors — all before the first write |
| 2 | macOS identity: PCB list, pid → app, bplist, inventory | done | `MacSocketOwner` (`pcblist_n` parser with the xnu offsets cited, ≤ 50 ms snapshot + one re-read on a miss, remote-address match against TIME_WAIT port reuse), `BinaryPlist`, `MacAppInventory`; tests use layout-derived synthetic blobs |
| 3 | Wire MacPlatform (phase 1) | done | `MacPlatform : IAppSplitTunnel, IAppFlowGateways`; lazy resolver (owner TTL 30 s); `AppExitNodesUnsupported` null, `AppPaths` true, `NormalizeAppId` = full realpath + must exist; "this device" refused with `AppLocalPendingReason` |
| 4 | Web UI: appLocal gate, add by path, hints | done | "this device (own internet)" disabled with the reason when `appLocal === false` (+ `#app-groups-local-unavailable`), `#add-app-path` / `#add-app-path-add`, macOS hint `#traffic-hint-macos`, demo `macos` platform; static bundle regenerated (the orchestrator later reworded the macOS hint so "next connect" is said only when `appLocal` is on) |
| 5 | Phase 2 core: MeshNode LocalEgress | done | `MeshNode.Options.LocalEgress` + `LocalGatewayId`; `PickEgressPeer` / `RuleOrDefaultEgress` only when wired (not wired = one extra null check); `reflected=N` in the minute `stats:` line (kept out of `/api/stats`); fragments follow a local verdict; resolver `reportLocal` / `ReportLocal` |
| 6 | Phase 2 engine: app mode | done | `IAppLocalEgress`; `ConnectParams.AppMode` (from `DesktopApp.ConnectAppMode()`), `Engine.AppMode`; TUN base forced, `LocalExitRouter` `noCarveOuts`, `InstallAppDirect` then a live `MeshNode.LocalEgress` property (deviation: node options are fixed before registration, and the pf block needs the overlay IP), rollback on install failure, re-install on overlay-IP reassignment, `RemoveAppDirect` on teardown |
| 7 | Phase 2 macOS: PfAppDirect + reflection (disabled) | done | `PfAppDirect` (nat line in the translation section via the now-internal `PfDnsRedirect.InsertInTranslationSection`, `pass in quick … route-to` at the end; shared `EnsurePfEnabled`), `MacPlatform : IAppLocalEgress` (`Reflect` → `MacTun.Write`), `CleanupRouting` removes the block, doctor `MacProbe.HasAppDirectBlock` / `AppDirectVerdict` |
| 8 | Update the knowledge base | done | `route-modes.md` (macOS column, "macOS owner lookup and pf reflection"), `macos-client.md` (app identity, three pf blocks, stale exit-node claim fixed), `desktop-client.md`, `pf-nat.md` (known issue below), `index.md`, `README.md`, `log.md` |

**Changed areas:**
- `IdNet.Client.Core`: resolver, platform seam, `DesktopApp`, `RoutingApi`, `Engine`, `LocalExitRouter`, `HostCapabilities`,
  Web UI + regenerated `Web/static/index.html`.
- `IdNet.Client.Mac`: `MacPlatform`; new `MacSocketOwner`, `BinaryPlist`, `MacAppInventory`.
- `IdNet.Core`: `MeshNode`, `FragmentAffinity`, `TrafficStats`, `PfDnsRedirect`, `MacProbe`; new `PfAppDirect`.
- Tests (`IdNet.Tests`, UI `__tests__`) and the knowledge base.

**Verification:** `dotnet build IdNet.slnx` cannot run on the authoring host (android workload missing — pre-existing);
`dotnet build tests/IdNet.Tests -p:TargetFrameworks=net10.0`: 0 warnings, 0 errors. `dotnet test`: 2005 passed / 73 failed —
72 are the pre-existing baseline failures (62 `ApiContractGoldenTests` CRLF/LF goldens, `DesiredConnectionSupervisorTests` ×2,
`WinNetConfigTests.Best_Route…`, `EmbeddedExitNodeTests.Up_Path…`, `DesktopWebApiTests.Stats_Idle…`); the one new failure
(`RouteModeEngineTests.App_Mode_Survives_A_Failed_Reflection_Install_Without_Wiring_The_Sink`, a load-dependent call count) was
hardened by the orchestrator and its class passes 25/25; other load-flaky tests (PortForward UDP, TcpTransport,
DesiredConnectionSupervisor, AppFlowGatewayPick) pass when re-run alone. UI `npm test`: 323/323. The Droid project was not
compiled (no edit was needed there). GitNexus rated `MeshNode.OnTunPacketAsync`, `Engine.ConnectCore`,
`LocalExitRouter.ApplyLocked`, `DesktopApp.RequestConnect`, `IClientPlatform` and `GetState` CRITICAL — the changes are
additive or behind null checks; run `detect_changes` before committing.

**Manual checks remaining:**
- macOS 26 spike (Approach step 9): a utun-reflected packet → pf `route-to` + NAT → reply delivered to the socket (TCP, UDP;
  also whether `net.inet.ip.forwarding` matters); if it passes, set `MacPlatform.AppLocalUnsupported` to null.
- Record real `pcblist_n` dumps on macOS 26 and replace the layout-derived blobs in `MacSocketOwnerTests`; confirm `so_e_pid`
  attribution for Safari/WebKit and `nsurlsessiond`.
- macOS 26 host, phase 1: a node app group's apps (helpers included) exit via that node; `/usr/bin/curl` added by path is
  pinned; open connections keep their node on a gateway change; a failing owner lookup degrades to the plain pick.
- macOS 26 host, after enabling: a "this device" app → physical IP and still reaches mesh + advertised LANs; target this
  device + a node group; a `local` rule does not divert a node app; no-group sessions unchanged; disconnect /
  `cleanup-routing` / `kill -9` leave no `PfAppDirect` block; doctor probe; `pfctl -f` accepts the edited stock `pf.conf`.
- Browser pass of Routing → Traffic rules via `npm run dev:demo` with the `macos` platform (disabled "this device", add by
  path) at 400/768/1280 px dark+light.
- Full `dotnet build IdNet.slnx` + `dotnet test` on a host with the android workload.

**Side finding (pre-existing, not fixed):** `PfNat` appends its `nat` line at the end of `/etc/pf.conf`, after Apple's filter
anchor in the stock file, which pf may reject on a real macOS exit node — recorded in
`knowledge-base/features/exit-routing/pf-nat.md`.

### Relay run (2026-10-29)

**Status:** partial (code complete; host verification and the flip remain) · **Date:** 2026-10-29 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | MacLocalRelay: TCP relay + IP_BOUND_IF helper | done | New `MacLocalRelay`. `Handle` → `WriteBack` / `Consumed` / `Dropped`. A SYN pending table (8 192, 30 s), a `127.0.0.1:0` listener and a half-close splice to an upstream socket, with RST when there is no entry or the upstream fails. `SocketMarking.TryBindInterface` (`IP_BOUND_IF`) is added beside `TryMark`, which is unchanged. The SOCKS5 pump is copied, so `Socks5Server` is unchanged. |
| 2 | MacLocalRelay: UDP datagram relay | done | One session per overlay source port, endpoint-independent. Replies are synthesized with a computed UDP checksum (`UdpOverIpv4.Build` writes 0 and is unchanged). 2-min idle, cap 1 024 with LRU eviction. Fragments are dropped. The factory is `Func<SocketType, ProtocolType, Socket>`; the reply sink is `Action<byte[]>`. |
| 3 | MacLocalRelay: ICMP echo relay + drop accounting | done | ICMP echo goes out a `Dgram`/`Icmp` socket; the reply keeps the original id and seq, and the parser accepts replies with or without an IP header. Drops are counted per reason (fragments, protocol, ICMP type, malformed) and warned once a minute. The socket-level echo test returns early on Windows. |
| 4 | PfAppDirect relay block + MacPlatform wiring | done | The block is now `no rdr` / `rdr on lo0 → 127.0.0.1:P` plus `pass in quick on <utun> route-to (lo0 127.0.0.1) … tcp`, with no `nat` line, and `HasSkipLo0` refuses `set skip on lo0`. `InstallAppDirect` starts the relay, then writes the block; a re-install keeps the relay. `RemoveAppDirect` removes the block and disposes the relay. `Reflect` hands the packet to `relay.Handle`. The `PhysicalGateway` seam is gone. `AppLocalUnsupported` is still `AppLocalPendingReason`. |
| 5 | Update the knowledge base | done | `route-modes.md` "macOS owner lookup and the local relay" (with a history note on the failed reflection); `macos-client.md` "App groups (app identity and the local relay)"; `pf-nat.md`; anchors in `desktop-client.md` / `android-client.md`; `index.md`, `README.md`, `log.md`. |

**Changed areas:**
- `IdNet.Client.Mac`: new `MacLocalRelay`; `MacPlatform` (`IAppLocalEgress` wiring).
- `IdNet.Core`: `PfAppDirect` (rewritten block), `SocketMarking.TryBindInterface`; doc comments only in `MeshNode` and `MacProbe`.
- `IdNet.Client.Core`: doc comment on `IAppLocalEgress`.
- Tests: new `MacLocalRelayTests` (20); updated `PfAppDirectTests`, `MacPlatformTests`, `MacProbeAppDirectTests`.
- `knowledge-base/`.

**Verification:**
- `dotnet build tests/IdNet.Tests -p:TargetFrameworks=net10.0`: 0 warnings, 0 errors.
- `dotnet test`: 2070 passed / 72 failed of 2142. The baseline at the start of this run was 2038 / 72 of 2110. The failures are the same pre-existing set (66 CRLF `ApiContractGoldenTests` goldens plus host- and load-flaky tests). The two not in the baseline, `DesiredConnectionSupervisorTests.Fatal_Rejection…` and `IntegrationTests.Session_Recovers_After_Peer_Restart`, pass when re-run alone.
- `dotnet format … whitespace --verify-no-changes` is clean on the touched files.
- The full `dotnet build IdNet.slnx` still cannot run here (android workload).
- GitNexus: the index is stale and `analyze --index-only` failed with an inconsistent `file_fts`. Callers were confirmed by text search; re-index and run `detect_changes` before committing.

**Manual checks remaining:**
- The macOS 26 relay spike (step 9). TCP through `route-to lo0` + `rdr` + the relay: handshake, transfer, half-close, RST, throughput and first-byte latency. Also UDP to two destinations, the ICMP echo id, the exact pf text `pfctl` accepts on the stock `pf.conf`, and `set skip on lo0`.
- After it passes: set `MacPlatform.AppLocalUnsupported` to null and re-apply the UI-fixture and docs parts of 55f56ae.
- Run `MacLocalRelayTests` on macOS; `Icmp_Echo_To_Loopback_Comes_Back_With_The_Original_Id_And_Seq` only exercises the real socket there.
- The phase-2 host acceptance criteria and the phase-1 leftovers listed under the first run above.
- Follow-up wording, out of scope here: the Engine log line still says "direct traffic is reflected through pf", and the `reflected=N` counter keeps its old name.

## Host verification & rollback (2026-10-29, macOS 26.6.2 / arm64)

**Spike step 9: FAILED — `AppLocalPendingReason` restored.** The enablement flip (commit 55f56ae, incl. its Enablement
section, UI-fixture and docs changes) was reverted on the same day by this decision; phase 2 stays shipped-disabled.

What passed on the real host: full `dotnet test` **2110/2110** after fixing four Windows-authored host-dependent test
classes (`sun_path` > 104 chars in `$TMPDIR`, unprivileged loopback-alias binds, the off-macOS exit-NAT assertion actually
running sysctl on-Mac, `/var → /private/var`); UI vitest 361/361; live root daemon reports apps/appExitNodes/appPaths true
with `appLocal` correctly gated by the platform flag; **phase-1 identity pipeline verified end-to-end** — a CLI tool added to
a group by path got its per-flow verdict through owner lookup (`reflected=` moved only for that binary), hot-reload both
ways, missing-path 400s; mesh DNS + overlay connectivity healthy while app routes were active; `MacSocketOwner.ParsePcbList`
parses REAL macOS 26 `pcblist_n` dumps recorded as root (TCP 46 entries with pid attribution, UDP 35) — ABI confirmed
(dumps kept out-of-tree pending sanitization before committing them as fixtures).

Why reflection fails: a flow answered "this device" is written back into utun and pf processes it exactly as designed — SYN
leaves en0 source-NATed, `pfctl -s states` advances the state to ESTABLISHED (the reply was seen and rewritten). But the
un-NATed SYN-ACK never reaches the application socket; curl retransmits until timeout. Ruled out on-host: `ip.forwarding=1`
(makes no difference), Application Firewall (disabled), NECP/content filters (none installed), checksum/drop counters (no
movement anywhere). Conclusion: xnu does not locally deliver an inbound packet whose destination pfil rewrote from one local
address (WAN) to another local address (overlay) — unlike FreeBSD, where this route-to pattern works. Re-plan candidates
(Risks section): user-space relay fed by `rdr … route-to (lo0 …)` for group-local flows (proven macOS pattern; TCP easy,
UDP needs datagram relay), or the Mullvad-style raw-socket + Endpoint Security design. Phase-1 node pinning ships as-is —
it needs no reflection.

**Re-plan decision (user, 2026-10-29):** the `rdr → lo0` relay. Approach steps 9–14 and the phase-2 acceptance criteria
were rewritten for it. Of the first run's tasks, 5 and 6 (MeshNode `LocalEgress`, engine app mode) and the API/UI gating
stay as they are. Task 7's `PfAppDirect` rule text and `MacPlatform.Reflect` body are replaced, and task 8's knowledge-base
section is rewritten (step 13).
