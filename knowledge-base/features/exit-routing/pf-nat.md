---
type: Component
title: macOS exit-node NAT (pf)
description: The macOS form of the exit-node role — a marker block in /etc/pf.conf that NATs the overlay space out the WAN interface and passes its flows, plus ip forwarding on. The pf twin of Linux' iptables MASQUERADE; no kernel development.
tags: [core, net, nat, macos]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-29T08:19:09Z }
sources:
  - id: plan
    resource: plans/archive/features/desktop-platform-parity.md
    title: Feature plan (macOS exit node via pf NAT block)
  - id: component
    resource: src/IdNet.Core/Net/PfNat.cs
    title: Block builders, strip/build convergence, install/remove
  - id: linux-twin
    resource: src/IdNet.Core/Net/ExitNode.cs
    title: Linux reference (MASQUERADE + FORWARD chains, same overlay range)
---

# Purpose

A mesh member running `--exit-node` forwards other members' packets out its physical NIC — without source-NAT they carry 100.64.x.y sources no upstream accepts back from. On macOS the mechanism is a **marker-delimited block in /etc/pf.conf** plus ip forwarding on: the pf twin of Linux' `ExitNode` iptables MASQUERADE, with no kernel development (plan [desktop-platform-parity](../../../plans/archive/features/desktop-platform-parity.md)).

# How it works

- **The NAT line.** `nat on {wan} inet from 100.64.0.0/10 to any -> ({wan})` — pf's form of MASQUERADE: overlay sources leave as the WAN interface's own address. The range is the whole CGNAT block the overlay allocates from (`ExitNode.OverlaySpace`, shared constant) so every possible overlay address exits — a narrower rule would silently fail re-addressing.
- **The pass line.** `pass quick inet from 100.64.0.0/10 to any keep state` — new connections overlay→out only; replies ride the created states, so inbound-initiated flows into the mesh are never opened (the pf twin of Linux' RELATED,ESTABLISHED-only reverse rule).
- **WAN resolution.** The exit node does not full-tunnel itself, so there is no server IP to resolve against — `MacNetConfig.ResolveDefaultInterface()` reads the interface from `route -n get default` at install time. Re-installing over a crashed run or a changed uplink converges: strip-first, then append one fresh block (same pattern as [pf-dns-redirect](../system-dns/pf-dns-redirect.md)).
- **Coexistence.** The block uses its OWN marker pair in the same /etc/pf.conf — stripping it leaves the DNS-redirect block byte-for-byte and vice versa. `EnsurePfEnabled` is shared: one pf daemon serves both blocks, enabled once on either install path.
- **Forwarding split.** Runtime `sysctl -w net.inet.ip.forwarding=1` happens in `Install()` (throws with stderr if it fails — NAT without forwarding would be silently broken); persistence across reboots belongs to the exit profile: `scripts/install-service-macos.sh --exit-node` appends `net.inet.ip.forwarding=1` to /etc/sysctl.conf (append, never clobber — shared system file) and passes `--exit-node` through. Same split as Linux' ExitNode + install script.

# Teardown & crash recovery

`Remove()` never throws: strips only this client's exit-node block from /etc/pf.conf and reloads pf when it actually owned something (the running ruleset keeps a stale NAT rule until reloaded — harmless but cleaned). `MacPlatform.CleanupRouting()` runs all three pf-block removals (DNS redirect, exit NAT and the app-direct relay block `PfAppDirect` — see [macOS client](../../clients/macos-client.md#the-three-pf-blocks)) unconditionally, so `idnet-client-mac cleanup-routing` recovers a killed run.

# Known issue (not fixed)

`BuildFileContent` appends the whole block — the `nat` line included — at the END of /etc/pf.conf. On the stock macOS file that puts it after Apple's `anchor "com.apple/*"` filter statement, and pf requires translation rules before filter rules ("Rules must be in order"), so `pfctl -f` may reject the file on a real exit node. Found while building `PfAppDirect` (plan macos-app-groups), which puts its own translation half into the translation section through `PfDnsRedirect.InsertInTranslationSection` for exactly this reason — first a `nat` line, since the relay re-plan (2026-10-29) a `no rdr` + `rdr on lo0` to the local relay's port and no `nat` line at all, so `PfNat` is the only idnet block that NATs; `PfNat` was not changed and has not been verified on a stock macOS 26 pf.conf.

# Dependencies & scope

- Called by the Engine only when `ExitNodeUnsupported is null` (now true on macOS) and the session starts with `--exit-node`; an exit node skips local routing entirely (`FullTunnel: false`, forwards instead).
- Pure data (line/block builders, strip/build convergence incl. coexistence with the DNS block) is asserted off-macOS by `PfNatTests` + `MacNetConfigTests.Parse_Interface_*`; execution needs root + a Mac.
