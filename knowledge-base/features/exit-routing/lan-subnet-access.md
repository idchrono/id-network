---
type: Domain
title: LAN access through an exit node (advertised subnets)
description: 'Reach the physical LAN behind a gateway: manual CIDR declaration, LanSubnets directory propagation, subnet-aware exit pick and into-tunnel rules (v1 = Linux desktop full tunnel).'
tags: [client, server, protocol, routing, exit-node]
status: stable
generated: { by: agent/qwen3.8-flash, at: 2026-11-11T20:15:00+05:00 }
sources:
  - id: plan-144
    resource: https://github.com/idchrono/id-network/issues/144
    title: 'Client web UI: rebuild the SPA with Storybook primitives'
  - id: plan-state-to-action
    resource: https://github.com/idchrono/id-network/issues/72
    title: 'Client UX 2/4: from state to action — doctor entry, actionable errors, empty states, inline validation'
  - id: cidr
    resource: src/IdNet.Core/Protocol/LanCidr.cs
    title: Shared CIDR parse/policy/match helper (canonical form, MinPrefix, overlay-space rejection)
  - id: protocol
    resource: src/IdNet.Core/Protocol/Control.cs
    title: Register.LanSubnets / PeerEntry.LanSubnets wire fields (+ MeshPeer carry-through)
  - id: server
    resource: src/IdNet.Core/Coordination/CoordinationServer.cs
    title: Server-side authority — SanitizeLanSubnets (gateways only, drop malformed), directory emission
  - id: meshnode
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: _subnetRoutes snapshot + AdvertisedSubnetRoutesChanged event; PickExitPeer subnet step; InAdvertisedSubnet (the app step yields to it)
  - id: router
    resource: src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs
    title: Into-tunnel CIDR rules for the LOCAL-default base (applied set, state file, PNSE degrade)
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: OnAdvertisedSubnetsChanged — re-applies the router and calls IClientPlatform.AdvertisedSubnetsChanged for rule-applying sessions; TunnelRouting.AdvertisedSubnets live reader
  - id: netconfig
    resource: src/IdNet.Core/Net/NetConfig.cs
    title: Rt.PrioTunnelSubnet + Add/RemoveTunnelSubnet (ip rule at priority 101, lookup 200); AppLocalSubnetCommand (to <cidr> fwmark 0x4946/0xffff priority 97 lookup 200)
  - id: linux
    resource: src/IdNet.Client.Linux/LinuxPlatform.cs
    title: SyncAppLocalSubnets — the "this device" apps' advertised-LAN rules, installed with app mode and kept equal to the directory's list
  - id: store
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: routing.json advertisedSubnets slot (validated on save, WhenWritingNull)
---

# Purpose

A mesh device behind an exit node can already reach the *mesh* and (via NAT through that gateway) the internet — but not the **physical LAN** sitting behind the gateway's WAN interface (the VM running `idnet-client-linux --exit-node`, a NAS, printers). This feature lets each gateway declare which CIDRs are its local LAN; every client then routes matching destinations to *that* gateway and, under the LOCAL-default base ([local exit node](local-exit-node.md)), pulls those subnets into the tunnel so they actually traverse it. The server's embedded exit node is not a candidate here: it advertises no LAN subnets (there is no desktop routing surface on the server), so LAN access always needs an **external** gateway running the client's exit role.

v1 scope: **Linux desktop full-tunnel clients** (the only platform with a working local-exit router). macOS/Windows refuse subnet installation by name and degrade cleanly; split-mode routes and other platforms are deferred to v2.

# How it works, end to end

> **#144 UI:** the **Advertised LANs** card was removed from the Traffic page. The `advertisedSubnets` field, API, validation and connect-time behavior remain; edit it via `routing.json` / `PUT /api/routing`.

1. **Declaration.** The gateway operator lists CIDRs in `routing.json` (`advertisedSubnets`, Routing page → "Advertised LANs" card — visible only while this device is an exit node). Saved via the same tri-state PUT as every other routing slot (absent = keep, present replaces/clears) and validated by [LanCidr](#lancidr-policy) before anything reaches disk. The card mirrors that acceptance into the draft as you type (plan #72): `validateCidrList` in the web UI re-checks each comma-separated segment through LanCidr's parse + policy gates and quotes the server's refusal verbatim under the field (bad form, prefix broader than /8, overlap of the mesh overlay — canonical masked form), flags the input (`input-error` + `aria-invalid`) and keeps the save button disabled until every segment passes; an empty segment is skipped, clearing stays legal.
2. **Capture at connect.** The list rides `ConnectParams.AdvertisedLanSubnets` → `MeshNode.Options.LanSubnets`. It is captured once per connection, so an edit takes effect on the next re-registration (no live push in v1).
3. **Registration + directory propagation.** `Register.LanSubnets` carries it to the server; the server applies its authority — a non-gateway's list is stripped even if present, malformed entries are dropped individually (never fatal), duplicates collapse by canonical form — and every member sees the result in `PeerEntry.LanSubnets` via `Registered.Peers` / `peer-joined`. The field is self-declared — the session handshake authenticates who registers, not what it advertises: same trust level as the `Gateway` flag itself ([security notes](../../core/security-and-limitations.md)).
4. **Pick.** `MeshNode.PickExitPeer(destinationIp, flow)` walks, in order: the exit node of the flow's app assignment ([full tunnel](full-tunnel.md#engine-gating)) → matched per-domain rules → **advertised LAN subnet containing that IP (longest prefix wins)** → preferred gateway (Connection-page pick) → policy candidates → anchored/first available ([rules concept](exit-node-domain-routing.md)). The subnet step only fires for a known destination outside the overlay space; an advertiser whose peer is gone simply contributes no route, so traffic falls through to normal selection — never blackholed. **An advertised LAN outranks an app's node** (plans traffic-rules-app-groups + [#119](https://github.com/idchrono/id-network/issues/119)): the app step is skipped — the host is not even asked — when a LAN subnet of a CURRENTLY advertised gateway contains the destination (`InAdvertisedSubnet`), because only that subnet's advertiser can reach the address.
5. **Into-tunnel rules (LOCAL-default base).** When this client's exit routing runs on the local-exit base, `LocalExitRouter` installs each advertised subnet as a CIDR rule pointing at the tunnel (`ip rule add to <cidr> priority 101 lookup 200`, `PrioTunnelSubnet = 101`). Under TUN-default there is nothing to do — the global default already sends everything through. The applied set lives in the router's state file (crash-recovery mirror, removed by `cleanup-routing`) and tracks provider changes live via `MeshNode.AdvertisedSubnetRoutesChanged` → `Apply()`.
6. **"This device" apps keep the advertised LANs (Linux, either base — plan traffic-rules-app-groups).** An app assigned to "this device" marks its connections `0x4946` and sends them out the main table by the local rule at prio 98 (`fwmark 0x4946/0xffff lookup main`, [full tunnel](full-tunnel.md#linux-ip-rule-and-snat-slots)) — without more, their traffic to an advertised LAN would leave physically, where that LAN is not reachable. So while app mode is on, `LinuxPlatform` keeps one rule per advertised LAN ahead of it: `ip rule add to <cidr> fwmark 0x4946/0xffff priority 97 lookup 200` (`NetConfig.AppLocalSubnetCommand`), in the TUN base AND the LOCAL base. The list comes from the session's live reader (`TunnelRouting.AdvertisedSubnets` = the node's advertised subnet routes); `Engine.OnAdvertisedSubnetsChanged` calls `IClientPlatform.AdvertisedSubnetsChanged()` for every rule-applying session (default no-op elsewhere) and `SyncAppLocalSubnets` diffs the installed set against it under the app-session gate (a failed add is retried on the next change). The initial set is installed before the scope watcher marks anything; teardown and `cleanup-routing` drain every `fwmark 0x4946/0xffff` rule by its selector, so no CIDR has to be known after a crash. Such a flow then enters the tunnel, where the subnet step above picks the advertiser. On Android a "this device" app is outside the tunnel and reaches neither the mesh nor an advertised LAN.

# LanCidr policy

One shared helper (`IdNet.Core/Protocol/LanCidr.cs`) is the single source of truth for what counts as an advertisable subnet — used by the store's save-time validation, the server sanitizer and the client route builder:

- Explicit CIDR form `a.b.c.d/prefix` only (bare IPs rejected); host bits are masked at parse time so storage/matching always see the canonical network address.
- Prefix must be ≥ 8 (`MinPrefix`) — no whole-octet-and-broader sweeps.
- Must not overlap the overlay space `100.64.0.0/10` (advertising it would shadow mesh traffic).

# The priority-slot hazard

The subnet rule sits at **priority 101, lookup 200** — deliberately *above* `PrioMarked = 99` so SO_MARK-tagged tunnel-escape packets never match a subnet rule and loop back into the TUN. It must also NOT share slot 100 with the global-tunnel-default install/remove: those operations delete non-selectively at their priority, which would silently tear out every advertised-subnet rule (and vice versa). The plan originally suggested 99; that was wrong for exactly this reason — see `Rt.PrioTunnelSubnet`'s doc comment.

The "this device" apps' LAN rules (step 6) sit at 97, ahead of `PrioMarked`, but they compare the mark (`fwmark 0x4946/0xffff`), so idnet's own `0x4944` sockets never match them; they share the slot with the tunnel apps' rule (`fwmark 0x4945/0xffff`), and every add / delete names its destination and fwmark selector, so neither touches the other.

# Platform behavior & degradation

| Platform | Subnet rules | Notes |
|---|---|---|
| Linux desktop (full tunnel) | installed/removed via NetConfig | the v1 target; state-file tracked, crash-recovered; with app groups on a cgroup v2 host also the "this device" apps' rules at 97 in both bases (step 6) |
| macOS / Windows | `AddTunnelSubnet` throws `PlatformNotSupportedException` by name | `LocalExitRouter` catches it **once**, logs once and skips subnets for the session lifetime (no log flood); per-IP exit routing keeps working. Remove is a no-op stub so teardown paths stay uniform |
| Android | n/a | no local-exit router at all; directory fields still flow harmlessly. The pick's subnet step still outranks an app's node for apps inside the tunnel; "this device" apps sit outside the tunnel and reach no advertised LAN |

# Limitations & deferred work

- **Remote-LAN DNS names are unresolvable** under the `dns-forwarding` client-DNS mode (any entry transport): a name that only resolves on the gateway's LAN never reaches that resolver from this machine (and in the default `system` mode no machine-wide resolver forwards anything at all). Reach such hosts by IP (or add an explicit per-domain rule pointing at the gateway — [client DNS modes](../system-dns/client-dns-modes.md)).
- **Capture-at-connect**: editing `advertisedSubnets` mid-session changes nothing until re-registration; the UI says so on save.
- v2 candidates from the plan: split-mode (per-subnet) routes instead of into-tunnel, macOS/Windows subnet installation, live push of advertisement changes without reconnecting.
