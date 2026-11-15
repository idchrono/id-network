---
type: Component
title: macOS exit-node NAT (pf)
description: 'macOS exit-node role: a marker block in /etc/pf.conf that NATs the overlay space out the WAN and passes its flows, plus ip forwarding (the pf twin of Linux MASQUERADE).'
tags: [core, net, nat, macos]
status: stable
generated: { by: agent/128-qwen3.8-flash-next, at: 2026-11-08T09:12:00+05:00 }
sources:
  - id: component
    resource: src/IdNet.Core/Net/PfNat.cs
    title: Block builders, strip/build convergence, install/remove
  - id: linux-twin
    resource: src/IdNet.Core/Net/ExitNode.cs
    title: Linux reference (MASQUERADE + FORWARD chains, same overlay range)
---

# Purpose

A mesh member running `--exit-node` forwards other members' packets out its physical NIC — without source-NAT they carry 100.64.x.y sources no upstream accepts back from. On macOS the mechanism is a **marker-delimited block in /etc/pf.conf** plus ip forwarding on: the pf twin of Linux' `ExitNode` iptables MASQUERADE, with no kernel development (plan desktop-platform-parity).

# How it works

- **The NAT line.** `nat on {wan} inet from 100.64.0.0/10 to any -> ({wan})` — pf's form of MASQUERADE: overlay sources leave as the WAN interface's own address. The range is the whole CGNAT block the overlay allocates from (`ExitNode.OverlaySpace`, shared constant) so every possible overlay address exits — a narrower rule would silently fail re-addressing.
- **The pass line.** `pass quick inet from 100.64.0.0/10 to any keep state` — new connections overlay→out only; replies ride the created states, so inbound-initiated flows into the mesh are never opened (the pf twin of Linux' RELATED,ESTABLISHED-only reverse rule).
- **Placement.** `BuildFileContent` hands the block to the seam [pf-dns-redirect](../system-dns/pf-dns-redirect.md) uses — `PfDnsRedirect.InsertInTranslationSection` — so it lands **before the first top-level filter statement** (`anchor "com.apple/*"` in the stock macOS file) and never between another idnet block's markers. pf enforces rule order — options, normalization, queueing, translation (`nat`/`rdr`), filtering — and refuses the whole file ("Rules must be in order") when a `nat` line trails a filter statement, which is what an append at EOF did on the stock file; the block's own `pass quick` line is legal at that slot because filter statements may follow translation rules. A config with no top-level filter statement keeps the append-at-EOF behavior. Verified on macOS 26.6.2 with `pfctl -nf` (parse only, no root): the built file is accepted, the appended shape rejected — `PfNatTests.Pfctl_Accepts_The_Placed_Block_And_Rejects_The_Old_Append_At_Eof`.
- **WAN resolution.** The exit node does not full-tunnel itself, so there is no server IP to resolve against — `MacNetConfig.ResolveDefaultInterface()` reads the interface from `route -n get default` at install time. Re-installing over a crashed run or a changed uplink converges: strip-first, then re-insert one fresh block in the translation section (same pattern as [pf-dns-redirect](../system-dns/pf-dns-redirect.md)).
- **Coexistence.** The block uses its OWN marker pair in the same /etc/pf.conf — stripping it leaves the DNS-redirect block byte-for-byte and vice versa. `EnsurePfEnabled` is shared: one pf daemon serves both blocks, enabled once on either install path.
- **Forwarding split.** Runtime `sysctl -w net.inet.ip.forwarding=1` happens in `Install()` (throws with stderr if it fails — NAT without forwarding would be silently broken); persistence across reboots belongs to the exit profile: `idnet-client-mac install-service --exit-node` appends `net.inet.ip.forwarding=1` to /etc/sysctl.conf once (append, never clobber — shared system file) and passes `--exit-node` through. Same split as Linux' ExitNode + install-service.

# Teardown & crash recovery

`Remove()` never throws: strips only this client's exit-node block from /etc/pf.conf and reloads pf when it actually owned something (the running ruleset keeps a stale NAT rule until reloaded — harmless but cleaned). `MacPlatform.CleanupRouting()` runs the pf-block removals (DNS redirect, exit NAT, plus the cleanup-only `PfAppDirect` strip of a stale pair — see [macOS client](../../clients/macos-client.md#the-pf-blocks)) unconditionally, so `idnet-client-mac cleanup-routing` recovers a killed run.

# Dependencies & scope

- Called by the Engine only when `ExitNodeUnsupported is null` (now true on macOS) and the session starts with `--exit-node`; an exit node skips local routing entirely (`FullTunnel: false`, forwards instead).
- Pure data (line/block builders, strip/build convergence incl. coexistence with the DNS block) is asserted off-macOS by `PfNatTests` + `MacNetConfigTests.Parse_Interface_*`; execution needs root + a Mac.
