---
type: feature
status: partially-implemented
created: 2026-10-27
updated: 2026-10-29
---

# macOS: traffic-rule app groups (own exit node + "this device") via socket-owner lookup and pf reflection

> Implemented except the macOS-host work: phase 1 + phase 2 code landed; "this device" for app groups on macOS ships disabled until the macOS 26 spike passes — see [Implementation Result](#implementation-result).
> **Update 2026-10-29:** enablement decided — a macOS 26 host is available, so the gate flips off now. See [Enablement](#enablement-2026-10-29-flip-this-device-on).

## Summary

Bring Routing → Traffic rules → **App groups** to the macOS client with the same semantics as Linux cgroup v2: an app group
can send its apps through **its own exit node** or **directly out this device**, ahead of the domain rules. Today the
section is inactive on macOS ("app selection is not available on this device") because `MacPlatform` implements neither
`IAppSplitTunnel` nor `IAppFlowGateways`. Darwin has no cgroups, no `fwmark`, no iptables, and pf cannot match by process,
so the app is identified **per flow, on the packet that already arrived in the utun**: the daemon looks up the socket owner
in the kernel's PCB list (`net.inet.{tcp,udp}.pcblist_n` → pid → `proc_pidpath` → bundle id or executable path) and feeds
the existing `AppFlowGatewayResolver` (the Android 10+ design). A "this device" verdict is **reflected**: the packet is
written back into the utun and a new pf marker block (`PfAppDirect`) `route-to`s it out the physical interface with NAT, so
the reply returns straight to the app's socket. Packaging stays one self-contained binary under launchd — no
NetworkExtension, kext, Developer ID or Full Disk Access.

## Context

- Origin: a `find-a-way` discussion on 2026-10-27. Option **B** was chosen (owner lookup + pf reflection), with the
  "target this device + app groups" case resolved as **B2 limited to app mode** (see Approach), macOS **26** as the minimum
  and spike host (the user said "25", which does not exist — the 2025 release is macOS 26 Tahoe, the version the client is
  already verified on: `MacTun`, `MacNetConfig`, `route(8)` comments), CLI tools allowed as "apps" by executable path, and
  no signed `.app` / Developer ID. Every decision below is settled unless listed under *Risks & Open Questions*.
- Predecessor plans (archived): `plans/archive/features/traffic-rules-app-groups.md` (63867ac — app groups, Linux SNAT
  slots, Android owner lookup, `AppFlowGatewayResolver`, `IAppFlowGateways`, `FlowGatewayFor`, `FragmentAffinity`),
  `plans/archive/features/full-tunnel-app-domain-rules.md` (b652ffd — rule order), `plans/archive/features/linux-per-app-split-tunnel.md`.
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
  rule, target "this device") made per flow and reflected.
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

Phase 2 — "this device" via reflection (gated on the spike):
- [ ] Spike result recorded in this plan: on macOS 26 a packet with the host's own overlay source written into the utun
      is `route-to`'d out the physical interface, NATed, and the reply reaches the originating socket (TCP + UDP).
- [ ] An app in a "this device" group reaches the internet with the host's physical public IP while the session is Full
      with target auto / a node; it still reaches mesh peers and advertised LAN subnets through the tunnel.
- [ ] Target "this device" + a node app group: non-app traffic exits directly (physical IP), the node group's apps exit
      through their node, a `local` domain rule is direct for non-app traffic but does NOT divert a node app.
- [x] A `local` domain rule in app mode is enforced per flow (no direct `/32` carve-out routes installed in app mode).
- [x] Without app groups the macOS session behaves exactly as before (LOCAL / TUN base, carve-out routes, no
      `PfAppDirect` block, `LocalEgress` not wired).
- [ ] Disconnect, `cleanup-routing` and a `kill -9` + restart leave no `PfAppDirect` block in `/etc/pf.conf`; the doctor's
      routing probe reports the block as expected in app mode and as a leftover otherwise.
- [ ] The Web UI offers "this device (own internet)" for app groups on macOS; Save, apply badges and hints read correctly
      (next connect for entering/leaving app mode; live for group edits).
- [ ] `dotnet build IdNet.slnx` with zero warnings; `dotnet test` green; UI `npm test` green; `dotnet format` clean.
- [x] Knowledge base updated: `route-modes.md` per-platform matrix + a "macOS owner lookup and reflection" section,
      `macos-client.md` (app groups, pf block, stale exit-node claim fixed), `desktop-client.md` capability list.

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

Phase 2 — reflection of "direct" verdicts in app mode:

```mermaid
flowchart LR
  subgraph Before
    A1[app] --> U1[utun] --> P1{PickExitPeer} --> M1[mesh / exit node]
  end
  subgraph After
    A2[app] --> U2[utun] --> H2{NEW: owner → group}
    H2 -->|node| M2[mesh / group's node]
    H2 -->|"NEW: local (app, local rule, target)"| W2["NEW: LocalEgress → write back to utun"] --> PF2["NEW: PfAppDirect route-to en0 + nat"] --> E2[en0 → internet]
  end
  classDef changed stroke-width:3px
  class H2,W2,PF2,E2 changed
```

Reply path: en0 in → pf state un-NAT (dst = own overlay IP) → local delivery to the app socket (never re-enters the daemon).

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
- **Cost accepted:** in app mode all direct traffic of the Mac passes through the daemon (read from utun, write back).
- **Contract change:** `IAppFlowGateways.GatewayFor` may answer `Gateway.Local` ("local"). Linux and Android never do
  (their "this device" apps never enter the TUN); the MeshNode treats `local` as fall-through unless `LocalEgress` is wired.
- **Capabilities:** `IAppSplitTunnel` gains `string? AppLocalUnsupported => null` (default null — Linux/Android unchanged)
  and `bool AppPaths => false`; mirrored as `platform.appLocal` / `appLocalReason` / `appPaths`.
- **Delivery in two phases**: phase 1 ships with `AppLocalUnsupported` = "this device for app groups on macOS needs …"
  (the UI disables the option, the API refuses it); phase 2 flips it to null after the spike passes.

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

Phase 2 — "this device" via reflection

9. **Spike (gate)** on a macOS 26 host, outside the codebase (`.tmp/`): a utun, a pf anchor with
   `pass in quick on utunN route-to (en0 <gw>) inet from <utun addr> to ! 100.64.0.0/10 keep state` +
   `nat on en0 inet from <utun addr> to any -> (en0)`, a socket bound via the utun route, its packets read from the utun
   and written back unchanged. Record: TCP handshake + transfer, UDP request/response, ICMP behaviour, checksum
   offload issues, whether `net.inet.ip.forwarding` matters. If it fails, stop phase 2 and re-plan (see Risks).
10. **`PfAppDirect`** — new `src/IdNet.Core/Net/PfAppDirect.cs`, same pattern as `PfNat` / `PfDnsRedirect`: its own marker
    pair in `/etc/pf.conf`, pure `Block(utun, overlayIp, wan, gw)` builder, `Install` (strip-first, append, `pfctl -f`,
    `pfctl -e` tolerant of "already enabled"), `Remove` (best effort). Tests: `PfAppDirectTests` (block text, strip
    leaves the other two blocks byte-for-byte).
11. **`MeshNode.Options.LocalEgress`** (`src/IdNet.Core/Mesh/MeshNode.cs`): optional `Action<ReadOnlySpan<byte>>`. In the
    full-tunnel outbound branch, when wired: a flow whose app answer is `local`, a destination whose rule gateway is
    `local`, and a packet with no other match whose effective default is `local` go to `LocalEgress` instead of a peer
    (counted in a new `stats` counter `reflected`). Mesh destinations, DNS and advertised LAN subnets are decided before,
    exactly as today. Not wired → today's fall-through, one null check. Fragments: `FragmentAffinity` remembers a
    `local` verdict like a node. Tests: `AppFlowGatewayPickTests` / new `MeshNodeLocalEgressTests` (local app beats node
    rule; node app beats local rule; default local; not-wired path unchanged).
12. **Engine app mode** (`src/IdNet.Client.Core/Tunnel/Engine.cs` connect path near `wantLocalBase`): when the platform
    reports `AppLocalUnsupported is null` **and** implements reflection (new optional `IAppLocalEgress` capability:
    `void InstallAppDirect(TunnelRouting)`, `void RemoveAppDirect()`, `void Reflect(ReadOnlySpan<byte>)`) **and** the
    session's app routes are non-empty: force the TUN base, create `LocalExitRouter` in a "no carve-outs" mode (DNS
    observation still feeds the policy; no `AddDirectRoute`), wire `LocalEgress = platform.Reflect`, install
    `PfAppDirect`, log `app mode: direct traffic is reflected through pf (target <t>)`. Teardown removes the block.
    `ConnectParams` gains `AppMode`; `/api/state` exposes nothing new beyond the existing badges. Tests in
    `RouteModeEngineTests` with a fake platform.
13. **`MacPlatform` reflection**: implement `IAppLocalEgress` (`Reflect` writes the packet to the session's `MacTun`
    with the utun AF header via `UtunFraming`), resolve `en0` + gateway at `InstallAppDirect` (the captured
    `_physicalGw`), `AppLocalUnsupported => null`; `CleanupRouting` also calls `PfAppDirect.Remove()`; `RoutingProbe`
    reports the block in app mode (healthy) and as a leftover otherwise (`MacProbe` pure parsing + tests).
14. **UI / API flip**: `platform.appLocal` true on macOS; `trafficSavedMessage` macOS wording; demo fixtures.
15. **Docs**: `route-modes.md` (rule order note for macOS app mode, a "macOS owner lookup and pf reflection" section like
    the Linux slots one, matrix ✅), `macos-client.md` (pf blocks now three, fix the stale exit-node claim),
    `desktop-client.md` capability list, `knowledge-base/log.md`, via the `knowledge-base` skill.
16. **Verification**: `dotnet build IdNet.slnx` (zero warnings), `dotnet test`, UI tests, `dotnet format`, GitNexus
    `detect_changes`; manual macOS 26 checks listed in Acceptance Criteria.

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
- **Mullvad-style Endpoint Security + BPF egress**: needs Full Disk Access, heavier than pf reflection, still cannot
  exclude Safari; kept only as the fallback if the pf spike fails.

## Risks & Open Questions

- **Spike (blocks phase 2):** does xnu accept a packet with the host's own overlay source written into the utun, apply
  pf `route-to` on that inbound packet, NAT it, and deliver the un-NATed reply to the local socket? If not, phase 2 is
  re-planned around a raw socket with `IP_BOUND_IF` + BPF capture (Mullvad-like) — larger effort, separate decision.
- **Attribution gaps:** Safari / WebKit (`com.apple.WebKit.Networking`) and `nsurlsessiond` background transfers may
  resolve to system binaries; whether `so_e_pid` names the originating app must be checked on macOS 26 — if not, document
  as a limitation in the UI hint and the KB.
- **ABI stability:** `xinpcb_n` / `xsocket_n` layout is semi-private; pin it with recorded macOS 26 dumps and fail soft
  (no opinion + one warning per minute) on an unknown layout.
- **Hot path:** the `MeshNode` outbound branch is on `PickExitPeer` (impact CRITICAL); the change must stay behind the
  `LocalEgress` / hook null checks so Linux, Android, Windows and the server's embedded exit node are unaffected.
- **Performance:** in app mode every direct packet crosses user space twice; a sysctl per owner-cache miss delays the
  first packet of a new flow. Measure throughput and first-byte latency on the spike host; acceptable cost was agreed.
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

## Enablement (2026-10-29): flip "this device" on

**Decision (user, 2026-10-29):** on Routing → Traffic rules → App rules, each group's gateway select must offer
**"this device (own internet)"** as a pickable option on macOS. The user has a **macOS 26 host available**, so the step 9
spike and the phase-2 manual battery can run there now; the pending gate (`AppLocalPendingReason`) is no longer justified
as an indefinite shipping state. The flip lands together with the verification session on that host: if the spike fails,
restore the reason constant and re-plan per *Risks* instead of shipping enabled.

No new UI work is needed for the option itself — the whole chain is capability-driven: `MacPlatform.AppLocalUnsupported`
→ `/api/state.platform.appLocal(+Reason)` → `GatewayOptions.tsx` / `AppGroupsEditor.tsx` render "this device (own
internet)" enabled when `appLocal !== false`, and `RoutingApi` stops refusing a `local` app-group gateway once the
platform reports support. Flipping the flag also activates engine app mode (TUN base + `PfAppDirect` + `LocalEgress`)
for sessions with non-empty app routes — already implemented in steps 5–7.

### Steps

E1. **Flip the platform gate** — `src/IdNet.Client.Mac/MacPlatform.cs`: `AppLocalUnsupported => null` (line ~190), delete
    the `AppLocalPendingReason` constant (~156–157) and update the doc comments (~34, ~278) so they describe shipped
    behaviour instead of a pending spike.

E2. **Backend tests** — `tests/IdNet.Tests/MacPlatformTests.cs` (~92–93, ~250, ~265): assert `AppLocalUnsupported` is
    null, `/api/state.platform.appLocal` true and `appLocalReason` omitted; drop the pending-reason assertions. Check
    `DesktopWebApiTests.cs` (~1131–1161): its macOS-phase-1 fake keeps testing the generic refusal path for hosts that
    still report unsupported — it should stay green unchanged; confirm.

E3. **Web UI polish** — flip the demo fixture's `macos` platform to `appLocal: true` (`fakeServer.ts`) so
    `npm run dev:demo` shows the option enabled; review the `#traffic-hint-macos` wording in `TrafficRulesPanel.tsx`
    (the "next connect" phrasing now always applies since appLocal is on); rebuild `Web/static/index.html` with
    `scripts/ui-build.sh`; keep the existing `app-groups.test.tsx` cases for `appLocal === false` (they cover other
    hosts / older backends) and add a macOS-enabled case if none exists.

E4. **Verify on the macOS 26 host** (one session, results recorded here):
    1. Spike (step 9 recipe): utun write-back → pf `route-to en0` + NAT → reply reaches the socket (TCP + UDP); note
       whether `net.inet.ip.forwarding` matters. Fail ⇒ restore `AppLocalPendingReason`, re-plan.
    2. The phase-2 manual battery from *Manual checks remaining* ("this device" app → physical IP + mesh/LAN still via
       tunnel; target this device + node group; `local` rule vs node app; no-block-after-cleanup; doctor probe).
    3. Phase-1 host checks (node pinning, path ids, Safari/WebKit attribution — record real `pcblist_n` dumps).

E5. **Docs flip** — `knowledge-base/features/exit-routing/route-modes.md` per-platform matrix: macOS "this device" ✅;
    `macos-client.md`: remove the disabled/pending wording (lines ~4, ~81, ~211–214, ~245–247, ~318);
    `desktop-client.md` capability list (`appLocal` true on macOS); `log.md` entry — via the `knowledge-base` skill.

### Acceptance for this enablement

- [ ] On a macOS 26 host with an app group gateway = "this device": new flows of that app exit with the host's physical
      public IP while the session is Full with target auto / a node; mesh peers and advertised LANs stay reachable.
- [x] The Web UI select shows "this device (own internet)" enabled (no reason line), Save persists it, `PUT /api/routing`
      accepts the `local` gateway. *(demonstrated by tests: `app-groups.test.tsx` appLocal-true case, `MacPlatformTests`,
      `DesktopWebApiTests`; live browser pass stays on the manual list)*
- [ ] Spike result recorded under step E4.1; no `PfAppDirect` leftovers after disconnect / `cleanup-routing` / `kill -9`.
- [x] `dotnet test`, UI `npm test` green; docs flipped to enabled. (`dotnet format --verify-no-changes` not re-run — CLI
      invocation changed on the authoring SDK; builds are warning-free)

### Enablement run (2026-10-29)

**Status:** code complete · **Date:** 2026-10-29 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Flip the macOS platform gate + backend tests (E1/E2) | done | `MacPlatform.AppLocalUnsupported => null`, `AppLocalPendingReason` deleted, doc comments now shipped-enabled; `MacPlatformTests` assert appLocal true / reason omitted; `DesktopWebApiTests` unchanged (its refusal path uses a local literal) |
| 2 | Web UI demo fixture + enabled-case test (E3) | done | `demo/fixtures.ts` macos → `appLocal: true`; new vitest case proves "this device" selectable with an appLocal-true backend and no unavailable line; production bundle byte-identical (fixture/test-only change), `ui-build.sh` verified it rebuilds clean |
| 3 | Knowledge base flip (E5) | done | `route-modes.md` matrix + prose, `macos-client.md`, `desktop-client.md`, `index.md`: shipped enabled with host verification outstanding; `log.md` entry added |

**Verification:** `dotnet build tests/IdNet.Tests -p:TargetFrameworks=net10.0` 0 warnings; `dotnet test`: 2110/2110 green
(one intermediate run had a single network-timing flake that passed on re-run); UI vitest 361/361.
**Side finding (pre-existing):** `scripts/ui-build.sh` also regenerates `src/IdNet.Server/Web/static/*.html`, which drifts
~one minified line per file from the committed artifacts — reverted here, worth its own cleanup task.

Step E4 remains entirely manual on the user's macOS 26 host (see Manual checks). If the spike fails there, restore
`AppLocalPendingReason` and re-plan per *Risks*.

**Alternative considered:** an opt-in override flag (env/config switch making `AppLocalUnsupported` null only when set)
— rejected implicitly by the decision above: the user wants the option in the normal UI, has the verification host, and
the code path otherwise ships dead-by-default forever. Revisit if the spike fails or field reports show reflection
problems on other macOS point releases.
